using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using PrintLogApi.Caching;
using PrintLogApi.Extensions;
using PrintLogApi.Models;
using PrintLogApi.Profiles;

namespace PrintLogApi.Services.Spoolman;

public interface ISpoolmanInventoryService
{
    /// <summary>The user's Spoolman view: every filament-category spool, archived ones included, and its vendors.</summary>
    Task<SpoolmanInventory> GetInventoryAsync(long userId, long workspaceId, CancellationToken ct);
}

/// <summary>
/// Builds a user's Spoolman view of their inventory (#177), cached per user in HybridCache with
/// the user's <see cref="ICacheVersionService"/> GUID in the key, like the summary endpoints.
/// Mainsail and Fluidd re-read <c>/spool</c> often and unpaginated, so the whole inventory is one
/// entry and every filter, sort and page is applied to it in memory: one query per change to the
/// user's data, not one per refresh. Filament and print writes bump the version.
///
/// <para><b>Mapping.</b> Spoolman's ids are integers: <c>spool.id</c> and <c>filament.id</c> are both
/// the spool's <see cref="Filament.SpoolNumber"/> (one entity per spool here, so one filament per
/// spool), and <c>vendor.id</c> is <see cref="VendorId"/>. Weights are milligrams to grams and
/// lengths metres to millimetres. Remaining is the web app's figure
/// (<see cref="FilamentProfile.RemainingMg"/>), and used is everything taken off the spool by
/// prints <i>and</i> adjustments (<see cref="FilamentProfile.ConsumedMg"/>), so
/// <c>used_weight + remaining_weight = initial_weight</c> holds as Spoolman clients assume. With
/// prints alone, a weigh-in lowered remaining while used stayed put, and Home Assistant's
/// Spoolman integration read the drop as a burst of consumption. Only the <c>filament</c>
/// material category is a spool; resin and powder are left out.</para>
/// </summary>
public sealed class SpoolmanInventoryService(
    PrintLogContext context,
    HybridCache cache,
    CachedComputation computation,
    ICacheVersionService cacheVersion) : ISpoolmanInventoryService
{
    /// <summary>The material category that holds spools of filament.</summary>
    public const string FilamentCategory = "filament";

    /// <summary>Spoolman's own default density, used only when a spool records none.</summary>
    public const double FallbackDensity = 1.24;

    /// <summary>Used only when a spool records no diameter; Spoolman requires one.</summary>
    public const double FallbackDiameter = 1.75;

    public async Task<SpoolmanInventory> GetInventoryAsync(long userId, long workspaceId, CancellationToken ct)
    {
        var key = $"spoolman_inventory:{userId}:w{workspaceId}:{cacheVersion.WorkspaceAndUserVersion(workspaceId, userId)}";

        // CachedComputation's scope and HybridCache's token: see CachedComputation.
        return await cache.GetOrCreateAsync(
            key,
            (computation, workspaceId),
            static (state, token) => state.computation.RunAsync(
                (services, innerToken) => NumberAndLoadAsync(services, state.workspaceId, innerToken),
                token),
            cancellationToken: ct);
    }

    /// <summary>
    /// The cache-miss path. Unnumbered spools are numbered first, so the inventory built straight
    /// after includes them under their new numbers and <c>/use</c> can resolve them by number.
    ///
    /// <para><b>On a miss only (#195).</b> Only a spool the previous app version created while the
    /// #174 migration ran can be unnumbered, so outside that deploy window the numbering query
    /// never finds anything, and it is not cheap: <c>SpoolNumber IS NULL</c> cannot use the
    /// filtered <c>IS NOT NULL</c> index, so it walks every spool in the workspace. On every request
    /// it ran about every 5 s per printing printer, for <c>/use</c>. A straggler is picked up by
    /// the first miss after it appears; a new instance starts with an empty cache, any write
    /// bumps the version, and the entry's absolute expiry caps the wait at 15 minutes.</para>
    ///
    /// <para>Numbering bumps the cache version when it numbers anything (#234 review), so other
    /// cached views pick the numbers up. Inside this factory that orphans the entry being built
    /// under the old version: the next request rebuilds it once, finds nothing left to number,
    /// and caches normally. That only happens in the deploy window described above.</para>
    /// </summary>
    // The workspace's spools: spool numbers are unique per workspace, and a Spoolman client
    // addresses spools by number.
    private static async Task<SpoolmanInventory> NumberAndLoadAsync(IServiceProvider services, long workspaceId, CancellationToken ct)
    {
        await services.GetRequiredService<IFilamentService>().NumberUnnumberedSpoolsAsync(workspaceId, ct);
        return await LoadAsync(services.GetRequiredService<PrintLogContext>(), workspaceId, ct);
    }

    private static async Task<SpoolmanInventory> LoadAsync(PrintLogContext db, long workspaceId, CancellationToken ct)
    {
        var rows = await db.Filaments
            .AsNoTracking()
            .Where(f => f.WorkspaceId == workspaceId
                && f.MaterialCategoryNickname == FilamentCategory
                && f.SpoolNumber != null)
            .Select(Projection)
            .ToListAsync(ct);

        // First and last use from the prints: a print's start, or when it was created if it has
        // none. One row per spool, aggregated in SQL (#309); reading every usage row and grouping
        // here was most of a 1.9 s p95 on a miss.
        var uses = await UseDatesQuery(db, workspaceId).ToListAsync(ct);
        var useDates = new Dictionary<Guid, (DateTime First, DateTime Last)>();
        foreach (var use in uses)
        {
            // A spool's rows all have a start, or none do, or some do: every group has at least
            // one of each pair, so neither fallback below is ever reached.
            var first = Earlier(use.FirstStart?.UtcDateTime, Utc(use.FirstUndated));
            var last = Later(use.LastStart?.UtcDateTime, Utc(use.LastUndated));
            if (use.FilamentId is { } id && first is { } f && last is { } l)
            {
                useDates[id] = (f, l);
            }
        }

        var vendors = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Brand))
            .GroupBy(r => NormalizeBrand(r.Brand!))
            .Select(g => new SpoolmanVendor(VendorId(g.Key), Utc(g.Min(r => r.CreatedDate)), g.OrderBy(r => r.CreatedDate).First().Brand!.Trim()))
            .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var vendorsByKey = vendors.ToDictionary(v => NormalizeBrand(v.Name));

        var spools = rows
            .OrderBy(r => r.SpoolNumber)
            .Select(r => ToSpool(r, r.Brand is { } brand && !string.IsNullOrWhiteSpace(brand) ? vendorsByKey[NormalizeBrand(brand)] : null,
                useDates.TryGetValue(r.Id, out var used) ? used : null))
            .ToList();

        // Spool numbers are unique per user. TryAdd keeps a duplicate from failing every request.
        var filamentIds = new Dictionary<int, Guid>(rows.Count);
        foreach (var row in rows)
        {
            filamentIds.TryAdd(row.SpoolNumber, row.Id);
        }

        return new SpoolmanInventory(spools, vendors, filamentIds);
    }

    /// <summary>
    /// Each of the user's filament spools that a print used, with the earliest and latest start
    /// of those prints, and the earliest and latest creation time of the undated ones.
    ///
    /// <para>The starts are split from the creation times rather than coalesced, so the start's
    /// own type is compared. SQL Server compares a <c>datetimeoffset</c> by its UTC instant, which
    /// is what grouping in memory compared, so production picks the same prints it did. SQLite,
    /// which runs the tests, stores one as its wall-clock ticks plus the offset
    /// (<c>PrintLogContext</c>'s converter), so there two starts in different offsets less than
    /// the difference between those offsets apart can compare the wrong way round. No test
    /// depends on that, and none should.</para>
    ///
    /// <para>Explicit joins, grouped by the spool's own (non-nullable) id. Grouping the nullable
    /// <c>PrintFilament.FilamentId</c> through the <c>Print</c> navigation made EF write each
    /// aggregate as a correlated subquery that read every print in the database
    /// (<c>SpoolmanUseDatesTranslationTests</c>).</para>
    /// </summary>
    internal static IQueryable<UseDatesRow> UseDatesQuery(PrintLogContext db, long workspaceId) =>
        from pf in db.PrintFilament.AsNoTracking()
        join f in db.Filaments on pf.FilamentId equals (Guid?)f.Id
        join p in db.Prints on pf.PrintId equals p.Id
        where f.WorkspaceId == workspaceId && f.MaterialCategoryNickname == FilamentCategory
        group new { p.StartDate, p.CreatedDate } by f.Id into g
        select new UseDatesRow
        {
            FilamentId = g.Key,
            FirstStart = g.Min(u => u.StartDate),
            LastStart = g.Max(u => u.StartDate),
            FirstUndated = g.Min(u => u.StartDate == null ? (DateTime?)u.CreatedDate : null),
            LastUndated = g.Max(u => u.StartDate == null ? (DateTime?)u.CreatedDate : null),
        };

    /// <summary>One spool's use dates, as <see cref="UseDatesQuery"/> aggregates them.</summary>
    internal sealed class UseDatesRow
    {
        public Guid? FilamentId { get; init; }
        public DateTimeOffset? FirstStart { get; init; }
        public DateTimeOffset? LastStart { get; init; }
        public DateTime? FirstUndated { get; init; }
        public DateTime? LastUndated { get; init; }
    }

    private static DateTime? Earlier(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a < b ? a : b;

    private static DateTime? Later(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;

    private static DateTime? Utc(DateTime? value) => value is { } v ? Utc(v) : null;

    private static readonly System.Linq.Expressions.Expression<Func<Filament, SourceRow>> Projection = BuildProjection();

    private static System.Linq.Expressions.Expression<Func<Filament, SourceRow>> BuildProjection()
    {
        // Composes the two shared figures into one projection, so the SQL computes remaining and
        // used exactly as the rest of the product does.
        return ExpressionSplice.With<Filament, long?, long, SourceRow>(
            (x, remainingMg, consumedMg) => new SourceRow
            {
                Id = x.Id,
                SpoolNumber = x.SpoolNumber!.Value,
                DisplayName = x.DisplayName,
                Brand = x.Brand,
                MaterialType = x.MaterialType,
                Density = x.MaterialDensityGramPerCubicCm,
                DiameterMm = x.DiameterMm,
                ColorHex = x.ColorHex,
                Colors = x.Colors,
                RecommendedTemp = x.RecommendedTemp,
                RecommendedBedTemp = x.RecommendedBedTemp,
                IsActive = x.IsActive,
                StorageLocation = x.StorageLocation,
                Notes = x.Notes,
                PurchasePriceValue = x.PurchasePriceValue,
                CreatedDate = x.CreatedDate,
                InitialNominalWeightMg = x.InitialNominalWeightMg,
                SpoolWeightMg = x.SpoolWeightMg,
                RemainingMg = remainingMg,
                UsedMg = consumedMg,
            },
            FilamentProfile.RemainingMg,
            FilamentProfile.ConsumedMg);
    }

    internal static SpoolmanSpool ToSpool(SourceRow row, SpoolmanVendor? vendor, (DateTime First, DateTime Last)? used)
    {
        var density = row.Density > 0 ? row.Density : FallbackDensity;
        var diameter = row.DiameterMm is > 0 ? row.DiameterMm.Value : FallbackDiameter;
        var registered = Utc(row.CreatedDate);
        var initialGrams = Grams(row.InitialNominalWeightMg);
        var remainingGrams = row.RemainingMg.HasValue ? Math.Max(0, row.RemainingMg.Value / 1000.0) : (double?)null;
        var usedGrams = Math.Max(0, row.UsedMg / 1000.0);
        var (colorHex, multiColorHexes) = Colors(row);

        var filament = new SpoolmanFilament(row.SpoolNumber, registered, density, diameter)
        {
            Name = row.DisplayName,
            Vendor = vendor,
            Material = string.IsNullOrWhiteSpace(row.MaterialType) ? null : row.MaterialType,
            Weight = initialGrams is > 0 ? initialGrams : null,
            SpoolWeight = Grams(row.SpoolWeightMg),
            SettingsExtruderTemp = Temperature(row.RecommendedTemp),
            SettingsBedTemp = Temperature(row.RecommendedBedTemp),
            ColorHex = colorHex,
            MultiColorHexes = multiColorHexes,
            MultiColorDirection = multiColorHexes is null ? null : "coaxial",
        };

        return new SpoolmanSpool(
            row.SpoolNumber,
            registered,
            filament,
            usedGrams,
            LengthMm(usedGrams, density, diameter),
            Archived: !row.IsActive)
        {
            FirstUsed = used?.First,
            LastUsed = used?.Last,
            Price = Price(row.PurchasePriceValue),
            RemainingWeight = remainingGrams,
            InitialWeight = initialGrams,
            SpoolWeight = Grams(row.SpoolWeightMg),
            RemainingLength = remainingGrams.HasValue ? LengthMm(remainingGrams.Value, density, diameter) : null,
            Location = string.IsNullOrWhiteSpace(row.StorageLocation) ? null : row.StorageLocation,
            Comment = string.IsNullOrWhiteSpace(row.Notes) ? null : row.Notes,
        };
    }

    /// <summary>
    /// A stable per-user vendor id for a brand: a positive 31-bit hash of its normalized name.
    /// Derived from the name alone, not from first use, so it cannot shift when the spool that
    /// introduced a brand is deleted; a client that filtered or remembered by vendor id keeps
    /// working. 31 bits keeps it a plain int in every client. Collisions between two brands of one
    /// user are possible in principle and harmless in practice: they would share a vendor id.
    /// </summary>
    public static int VendorId(string brand)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeBrand(brand)));
        var id = (int)(BitConverter.ToUInt32(hash, 0) & 0x7FFFFFFF);
        return id == 0 ? 1 : id;
    }

    private static string NormalizeBrand(string brand) => brand.Trim().ToUpperInvariant();

    /// <summary>
    /// <c>color_hex</c> for one colour, or <c>multi_color_hexes</c> (comma-separated, coaxial) for
    /// several. Spoolman forbids both at once. Upper-case, no <c>#</c>, 6 or 8 hex digits, as
    /// Spoolman sanitizes; anything else is dropped rather than failing the list.
    /// </summary>
    internal static (string? ColorHex, string? MultiColorHexes) Colors(SourceRow row)
    {
        var colors = (row.Colors ?? [])
            .Select(SanitizeHex)
            .OfType<string>()
            .ToList();
        if (colors.Count >= 2)
        {
            return (null, string.Join(",", colors));
        }

        return (colors.FirstOrDefault() ?? SanitizeHex(row.ColorHex), null);
    }

    private static string? SanitizeHex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var hex = value.Trim().TrimStart('#').ToUpperInvariant();
        return hex.Length is 6 or 8 && hex.All(Uri.IsHexDigit) ? hex : null;
    }

    /// <summary><c>PurchasePriceValue</c> is free text; a price is reported only when it is a non-negative number.</summary>
    internal static double? Price(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().TrimStart('$', '€', '£', '¥').Trim();
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var price)
            && double.IsFinite(price) && price >= 0
            ? price
            : null;
    }

    private static double? Grams(long? milligrams) => milligrams.HasValue ? milligrams.Value / 1000.0 : null;

    private static int? Temperature(double? celsius) =>
        celsius is { } value && double.IsFinite(value) && value >= 0 ? (int)Math.Round(value) : null;

    /// <summary>Spoolman's <c>length_from_weight</c>: grams to millimetres of filament.</summary>
    internal static double LengthMm(double grams, double density, double diameterMm)
    {
        var areaMm2 = Math.PI * (diameterMm / 2) * (diameterMm / 2);
        // grams / (g/cm3) = cm3; * 1000 = mm3; / mm2 = mm.
        return grams / density * 1000.0 / areaMm2;
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>What the inventory query reads per spool.</summary>
    internal sealed class SourceRow
    {
        public Guid Id { get; init; }
        public int SpoolNumber { get; init; }
        public string? DisplayName { get; init; }
        public string? Brand { get; init; }
        public string? MaterialType { get; init; }
        public double Density { get; init; }
        public double? DiameterMm { get; init; }
        public string? ColorHex { get; init; }
        public List<string>? Colors { get; init; }
        public double? RecommendedTemp { get; init; }
        public double? RecommendedBedTemp { get; init; }
        public bool IsActive { get; init; }
        public string? StorageLocation { get; init; }
        public string? Notes { get; init; }
        public string? PurchasePriceValue { get; init; }
        public DateTime CreatedDate { get; init; }
        public long? InitialNominalWeightMg { get; init; }
        public long? SpoolWeightMg { get; init; }
        public long? RemainingMg { get; init; }
        public long UsedMg { get; init; }
    }
}
