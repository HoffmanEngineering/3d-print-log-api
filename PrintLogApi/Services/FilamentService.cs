using AutoMapper;
using AutoMapper.QueryableExtensions;
using Microsoft.ApplicationInsights;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Enums;
using PrintLogApi.Exceptions;
using PrintLogApi.Extensions;
using PrintLogApi.Mcp;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Filament;
using PrintLogApi.Models.DTOs.SpoolTags;
using PrintLogApi.Models.SortEnums;
using PrintLogApi.Profiles;
using PrintLogApi.SpoolTags;
using PrintLogApi.Workspaces;
using static PrintLogApi.Services.MeasurementUtilities;

namespace PrintLogApi.Services;

public class FilamentService(
    PrintLogContext context,
    IMapper mapper,
    TelemetryClient telemetry,
    ICacheVersionService cacheVersionService,
    IBlobStorageService blobStorage,
    IWorkspaceAccess workspaceAccess,
    ILogger<FilamentService> logger) : IFilamentService
{
    private static readonly TimeSpan SasBucket = TimeSpan.FromHours(6);
    private static readonly TimeSpan SasCacheMaxAge = TimeSpan.FromHours(5);

    /// <summary>
    /// Signs thumbnail URLs for a materialized page of summaries.
    /// Signing cannot live in AutoMapper: the list is built inside a ProjectTo
    /// expression paginated in SQL, and SAS generation is async. Keeping it here also
    /// keeps signed URLs out of the anonymous print responses that reuse
    /// FilamentSummaryDto. See the design doc, section 6.
    /// </summary>
    public async Task HydrateImageUrlsAsync(
        IList<FilamentSummaryDto> summaries, CancellationToken ct = default)
    {
        if (summaries.Count == 0) return;

        var ids = summaries.Select(s => s.Id).ToList();

        // One query for the whole page, never one per row.
        var defaults = await context.FilamentImages
            .AsNoTracking()
            .Where(fi => ids.Contains(fi.FilamentId) && fi.IsDefault)
            .Select(fi => new
            {
                fi.FilamentId,
                fi.ContentType,
                OriginalPath = fi.File.Path,
                ThumbnailPath = fi.ThumbnailFile != null ? fi.ThumbnailFile.Path : null
            })
            .ToListAsync(ct);

        var byFilament = defaults.ToDictionary(d => d.FilamentId);

        foreach (var summary in summaries)
        {
            if (!byFilament.TryGetValue(summary.Id, out var image)) continue;

            var path = image.ThumbnailPath ?? image.OriginalPath;
            if (path is null) continue;

            var contentType = image.ThumbnailPath is not null ? "image/webp" : image.ContentType;

            try
            {
                summary.DefaultImageThumbnailUrl = (await blobStorage.GenerateSasInlineUrlAsync(
                    BlobContainers.FilamentImages, Path.GetFileName(path),
                    contentType, SasBucket, SasCacheMaxAge)).ToString();
            }
            catch (Exception ex)
            {
                // The DTO documents this field as nullable on signing failure. One bad
                // blob must not fail the user's entire material list.
                logger.LogWarning(ex, "Failed to sign filament image URL for {FilamentId}", summary.Id);
            }
        }
    }

    /// <summary>
    /// Signs the full image set for one filament's detail response. Same reasoning as
    /// <see cref="HydrateImageUrlsAsync"/>: explicit and post-materialization, never a
    /// member mapping.
    /// </summary>
    public async Task HydrateDetailImageUrlsAsync(
        FilamentDetailDto detail, CancellationToken ct = default)
    {
        var images = await context.FilamentImages
            .AsNoTracking()
            .Where(fi => fi.FilamentId == detail.Id)
            // (DisplayOrder, Id): two concurrent uploads may share a DisplayOrder, so
            // ordering on it alone is not deterministic.
            .OrderBy(fi => fi.DisplayOrder).ThenBy(fi => fi.Id)
            .Select(fi => new
            {
                fi.Id,
                fi.IsDefault,
                fi.DisplayOrder,
                fi.ContentType,
                OriginalPath = fi.File.Path,
                ThumbnailPath = fi.ThumbnailFile != null ? fi.ThumbnailFile.Path : null
            })
            .ToListAsync(ct);

        var hydrated = new List<FilamentImageDto>(images.Count);

        foreach (var image in images)
        {
            var dto = new FilamentImageDto
            {
                Id = image.Id,
                IsDefault = image.IsDefault,
                DisplayOrder = image.DisplayOrder
            };

            dto.Url = await SignOrNullAsync(image.OriginalPath, image.ContentType, detail.Id, ct);

            // Falls back to the original when thumbnail generation failed at upload time.
            dto.ThumbnailUrl = image.ThumbnailPath is null
                ? dto.Url
                : await SignOrNullAsync(image.ThumbnailPath, "image/webp", detail.Id, ct);

            hydrated.Add(dto);
        }

        detail.Images = hydrated;
    }

    /// <summary>
    /// Signs one just-uploaded image into its response DTO. Same explicit-hydration rule as
    /// the list and detail paths; the upload response would otherwise carry no usable URL.
    /// </summary>
    public async Task<FilamentImageDto> HydrateImageDtoAsync(
        FilamentImage image, CancellationToken ct = default)
    {
        // The File rows were just written by FilamentImageService inside this same scope, so
        // read them back rather than assuming the navigations were loaded.
        var paths = await context.FilamentImages
            .AsNoTracking()
            .Where(fi => fi.Id == image.Id)
            .Select(fi => new
            {
                OriginalPath = fi.File.Path,
                ThumbnailPath = fi.ThumbnailFile != null ? fi.ThumbnailFile.Path : null
            })
            .FirstOrDefaultAsync(ct);

        var dto = new FilamentImageDto
        {
            Id = image.Id,
            IsDefault = image.IsDefault,
            DisplayOrder = image.DisplayOrder
        };

        if (paths is null) return dto;

        dto.Url = await SignOrNullAsync(paths.OriginalPath, image.ContentType, image.FilamentId, ct);
        dto.ThumbnailUrl = paths.ThumbnailPath is null
            ? dto.Url
            : await SignOrNullAsync(paths.ThumbnailPath, "image/webp", image.FilamentId, ct);

        return dto;
    }

    private async Task<string?> SignOrNullAsync(
        string? path, string contentType, Guid filamentId, CancellationToken ct)
    {
        if (path is null) return null;

        try
        {
            return (await blobStorage.GenerateSasInlineUrlAsync(
                BlobContainers.FilamentImages, Path.GetFileName(path),
                contentType, SasBucket, SasCacheMaxAge)).ToString();
        }
        catch (Exception ex)
        {
            // Each URL is signed independently so one unsignable blob costs one image,
            // not the whole detail response.
            logger.LogWarning(ex, "Failed to sign filament image URL for {FilamentId}", filamentId);
            return null;
        }
    }

    private IQueryable<FilamentSummaryDto> OwnedInventoryForMcp(
        long workspaceId, string? material, string? color, bool includeInactive)
    {
        var query = context.Filaments.AsNoTracking().InWorkspace(workspaceId);

        if (!includeInactive)
        {
            query = query.Where(f => f.IsActive);
        }
        // Word-boundary matching, NOT exact: users write the same material as "PLA", "PLA
        // (Polylactic Acid)" or "PLA+", and colors as "Light Blue" rather than "Blue". Exact
        // matching missed roughly a third of real inventory.
        //
        // Gate on null (omitted), NOT on whitespace. An explicitly supplied but empty filter is
        // rejected by RequireFilter rather than silently ignored: treating "" or "   " as "no
        // filter" hands back the ENTIRE inventory to a caller who believes it filtered.
        if (material is not null)
        {
            query = query.Where(McpTextMatch.MaterialMatches(material));
        }
        if (color is not null)
        {
            query = query.Where(McpTextMatch.ColorMatches(color));
        }

        return query.ProjectTo<FilamentSummaryDto>(mapper.ConfigurationProvider);
    }

    public async Task<McpPage<MaterialInventoryItem>> GetMaterialInventoryForMcp(
        WorkspaceCaller caller, int page, int pageSize, string? material, string? color,
        bool includeInactive, CancellationToken ct)
    {
        var projected = OwnedInventoryForMcp(caller.ActiveWorkspaceId, material, color, includeInactive);

        var totalCount = await projected.CountAsync(ct);

        var rows = await projected
            .OrderBy(f => f.DisplayName).ThenBy(f => f.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(f => new
            {
                f.Id,
                f.DisplayName,
                f.Brand,
                f.MaterialType,
                f.ColorName,
                f.FilamentRemaining,
                f.IsActive,
                f.StorageLocation,
                f.DiameterMm,
            })
            .ToListAsync(ct);

        // Negative RemainingGrams are reported as-is: they indicate a real data problem
        // (usage logged beyond the spool's initial weight) that the user should be able to see
        // and fix. Only find_material clamps them, and only when summing availability. Null
        // means the spool is not tracked (#230).
        var items = rows.Select(r => new MaterialInventoryItem(
            r.Id, r.DisplayName!, r.Brand, r.MaterialType!, r.ColorName,
            McpUnits.MgToGramsOrNull(r.FilamentRemaining), r.IsActive,
            r.StorageLocation, r.DiameterMm)).ToList();

        var totalPages = pageSize > 0 ? (int)System.Math.Ceiling(totalCount / (double)pageSize) : 0;
        return new McpPage<MaterialInventoryItem>(items, page, pageSize, totalCount, totalPages);
    }

    public async Task<double?> GetRemainingGramsForMcp(WorkspaceCaller caller, Guid materialId, CancellationToken ct)
    {
        var remainingMg = await context.Filaments.AsNoTracking()
            .InWorkspaces(caller.WorkspaceIds)
            .Where(f => f.Id == materialId)
            .ProjectTo<FilamentSummaryDto>(mapper.ConfigurationProvider)
            .Select(f => f.FilamentRemaining)
            .FirstOrDefaultAsync(ct);
        return McpUnits.MgToGramsOrNull(remainingMg);
    }

    public async Task<MaterialDetail> GetOwnMaterialDetailForMcp(WorkspaceCaller caller, Guid materialId, CancellationToken ct)
    {
        var material = await context.Filaments.AsNoTracking()
            .InWorkspaces(caller.WorkspaceIds)
            .FirstOrDefaultAsync(f => f.Id == materialId, ct);
        if (material == null)
        {
            throw McpToolException.NotFound("Material not found.");
        }

        var remaining = await GetRemainingGramsForMcp(caller, materialId, ct);
        return ToMaterialDetail(material, remaining);
    }

    /// <summary>
    /// Projects an owned material to the MCP detail shape. The caller has ALREADY established
    /// ownership; this method does not re-check it and must never be handed a foreign row.
    /// </summary>
    private static MaterialDetail ToMaterialDetail(Filament f, double? remainingGrams)
    {
        // The authoritative amount, in the unit the user actually entered. Storage keeps length in
        // METERS while the MCP boundary is mm.
        double? initialInSourceUnit = f.Source switch
        {
            Filament.SourceMeasurement.Length => f.InitialNominalLengthM * 1000.0,
            Filament.SourceMeasurement.Volume => f.InitialNominalVolumeMl,
            _ => f.InitialNominalWeightMg.HasValue ? McpUnits.MgToGrams(f.InitialNominalWeightMg) : null,
        };

        return new MaterialDetail(
            f.Id, f.DisplayName, f.Brand, f.MaterialType, f.MaterialCategoryNickname,
            f.MaterialDensityGramPerCubicCm, f.DiameterMm,
            f.ColorName, f.ColorHex,
            f.Colors ?? new List<string>(),
            f.ColorPattern?.ToString(), f.FinishType?.ToString(),
            (f.Effects ?? new List<FilamentEffect>()).Select(e => e.ToString()).ToList(),
            f.Source.ToString(),
            initialInSourceUnit,
            f.InitialNominalWeightMg.HasValue ? McpUnits.MgToGrams(f.InitialNominalWeightMg) : null,
            f.InitialTotalWeightMg.HasValue ? McpUnits.MgToGrams(f.InitialTotalWeightMg) : null,
            f.SpoolWeightMg.HasValue ? McpUnits.MgToGrams(f.SpoolWeightMg) : null,
            remainingGrams, f.InitialNominalWeightMg.HasValue,
            f.TempRangeStart, f.TempRangeEnd, f.RecommendedTemp, f.RecommendedBedTemp,
            f.InitialLayerTimeS, f.LayerTimeS, f.MeltingTemperature,
            f.InertGas, f.MaterialRefreshRatio,
            f.IsActive, f.IsFavorite, f.Notes,
            f.PurchaseDate, f.StorageLocation,
            f.PurchaseLocation, f.PurchasePriceValue, f.PurchasePriceCurrency, f.PurchaseNotes);
    }

    /// <summary>
    /// Loads the category by nickname, rejecting an unknown one instead of AddFilament's silent
    /// fallback to "filament" — an agent must never be told its resin was created when the row
    /// says otherwise. Also enforces the category's diameter requirement.
    /// </summary>
    private async Task<MaterialCategory> RequireCategory(string? nickname, double? diameterMm, CancellationToken ct)
    {
        var category = await context.MaterialCategories
            .FirstOrDefaultAsync(c => c.Nickname == nickname, ct);
        if (category == null)
        {
            // Name the valid options: nothing lists material categories, so a bare rejection
            // leaves an agent guessing. They are a small fixed seed shared by every user, so the
            // extra query costs nothing on the happy path and only runs when already failing.
            var known = await context.MaterialCategories
                .Select(c => c.Nickname).OrderBy(n => n).ToListAsync(ct);
            throw McpToolException.InvalidArguments(
                $"Unknown material category '{nickname}'. Valid categories: {string.Join(", ", known)}.");
        }
        if (category.HasDiameter && !diameterMm.HasValue)
        {
            throw McpToolException.InvalidArguments("This material category requires a positive diameterMm.");
        }
        return category;
    }

    /// <summary>
    /// Rejects a capacity whose converted weight cannot be stored, BEFORE anything is persisted.
    /// UpdateFilamentMeasurements derives InitialNominalWeightMg through an unchecked long cast,
    /// so an unguarded Length/Volume amount (or a huge density) would silently store garbage
    /// rather than fail. Mirrors the exact formula the fill will use.
    /// <para>
    /// A Length source with no diameter is rejected here rather than defaulted: the fill's early
    /// return only covers diameter-TRACKING categories (see UpdateFilamentMeasurements), so a
    /// resin with a Length source reaches DiameterMm.Value and throws. Substituting 0 would be
    /// worse — it converts to a 0 mg capacity and looks valid.
    /// </para>
    /// </summary>
    private static void RequireRepresentableCapacity(
        McpMeasurementSource source, double initialAmount, double density, double? diameterMm)
    {
        if (source == McpMeasurementSource.Length && !diameterMm.HasValue)
        {
            throw McpToolException.InvalidArguments(
                "A Length source requires diameterMm, which this material category does not track.");
        }

        double mg = source switch
        {
            // The throw above rejects a Length source without a diameter, so this is stated as
            // a throwing fallback rather than a `when` clause: a `when` would fall through to
            // the Weight arm and treat millimetres as grams, which is worse than failing.
            McpMeasurementSource.Length =>
                GetAmountMgFromLengthUnrounded(
                    initialAmount / 1000.0,
                    diameterMm ?? throw new InvalidOperationException(
                        "A Length source reached conversion without a diameter; the guard above should have rejected it."),
                    density),
            McpMeasurementSource.Volume =>
                GetAmountMgFromVolumeUnrounded(initialAmount, density),
            _ => initialAmount * 1000.0,
        };
        // minMg: 1 — a capacity rounding to 0 mg is not "empty", it is a material claiming a
        // tracked capacity of nothing, which every later remaining calculation then believes.
        McpMaterialConversion.RequireMgInRange(mg, "initialAmount", minMg: 1);
    }

    /// <summary>
    /// The single-color/multi-color rule, resolved to the pair the entity actually stores.
    /// An explicit (even empty) 'colors' wins over 'colorHex'; a null 'colors' falls back to the
    /// single hex; an empty 'colors' means NO color, which must survive AddFilament's
    /// empty-means-absent backfill — hence resolving both fields together, never one of them.
    /// </summary>
    /// <remarks>
    /// The per-element null-forgive is load-bearing and NOT accurate: RequireHex only validates
    /// non-null entries, so a caller sending <c>["ff0000", null]</c> persists a null inside
    /// Filament.Colors today. Rejecting or dropping those elements is a runtime behaviour
    /// change, so it is tracked in #57 rather than smuggled in with an annotation.
    /// </remarks>
    private static List<string> ResolveColors(MaterialAttributesInput input) =>
        input.Colors != null
            ? input.Colors.Select(c => c!).ToList()
            : (input.ColorHex != null ? new List<string> { input.ColorHex } : new List<string>());

    private static string? ResolveColorHex(MaterialAttributesInput input)
    {
        var colors = ResolveColors(input);
        return colors.Count > 0 ? colors[0] : null;
    }

    public async Task<CreateMaterialResult> CreateMaterialForMcp(
        WorkspaceCaller caller, MaterialAttributesInput input, string? idempotencyKey, CancellationToken ct)
    {
        const string toolName = "create_material";

        if (string.IsNullOrWhiteSpace(input.DisplayName))
        {
            throw McpToolException.InvalidArguments("displayName is required.");
        }
        if (!input.Source.HasValue || !input.InitialAmount.HasValue)
        {
            throw McpToolException.InvalidArguments("source and initialAmount are required.");
        }
        if (!input.DensityGramPerCubicCm.HasValue)
        {
            throw McpToolException.InvalidArguments("densityGramPerCubicCm is required.");
        }

        // Captured here, before the Canonicalize() reassignment below resets what the compiler
        // knows about `input`. Safe to read pre-canonicalisation: Canonicalize only trims string
        // properties, so these three value types pass through its `with` untouched.
        var source = input.Source.Value;
        var density = input.DensityGramPerCubicCm.Value;
        var initialAmount = input.InitialAmount.Value;

        // Canonicalize ONCE, before both hashing and persistence. Anything the fingerprint
        // normalizes away must also be normalized in what we store, or the hash asserts an
        // equivalence the database contradicts.
        input = input.Canonicalize();
        McpMaterialValidation.ValidateAttributes(input);

        if (idempotencyKey != null)
        {
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                throw McpToolException.InvalidArguments("idempotencyKey cannot be blank.");
            }
            // Trim BEFORE the length check: the trimmed value is what gets stored and compared, so
            // that is the value the limit applies to.
            idempotencyKey = idempotencyKey.Trim();
            McpWriteValidation.RequireMaxLength(idempotencyKey, 200, "idempotencyKey");
        }

        string? fingerprint = null;
        if (idempotencyKey != null)
        {
            fingerprint = McpRequestFingerprint.ComputeCreateMaterial(input);
            var replay = await FindIdempotentMaterial(caller, toolName, idempotencyKey, fingerprint, ct);
            if (replay != null)
            {
                return replay;
            }
        }

        // After the replay: a retry of a create that succeeded replays even if the caller's role
        // has changed since, the same order CreatePrinterForMcp uses.
        if (!workspaceAccess.Can(caller, caller.ActiveWorkspaceId, WorkspaceAction.CreateSpool))
        {
            throw McpToolException.Forbidden("Your role in this workspace cannot add spools.");
        }

        var category = await RequireCategory(input.MaterialCategoryNickname, input.DiameterMm, ct);
        RequireRepresentableCapacity(source, initialAmount, density, input.DiameterMm);

        var dto = new AddFilamentDto
        {
            DisplayName = input.DisplayName,
            Brand = input.Brand,
            MaterialType = input.MaterialType,
            MaterialCategoryNickname = category.Nickname,
            MaterialDensityGramPerCubicCm = density,
            DiameterMm = input.DiameterMm,
            ColorName = input.ColorName,
            // Colors is authoritative. Resolve BOTH fields here rather than handing AddFilament a
            // disagreeing pair: it treats a null OR EMPTY Colors as "absent" and rebuilds it from
            // ColorHex, so passing { ColorHex = "1188FF", Colors = [] } would resurrect the color
            // instead of clearing it.
            ColorHex = ResolveColorHex(input),
            Colors = ResolveColors(input),
            ColorPattern = input.ColorPattern,
            FinishType = input.FinishType,
            Effects = (input.Effects ?? Array.Empty<FilamentEffect>()).Distinct().ToList(),
            Source = (Filament.SourceMeasurement)(int)source,
            IsActive = input.IsActive ?? true,
            IsFavorite = input.IsFavorite ?? false,
            StorageLocation = input.StorageLocation,
            Notes = input.Notes,
            SpoolWeightMg = input.SpoolWeightGrams.HasValue
                ? McpMaterialConversion.GramsToMg(input.SpoolWeightGrams.Value, "spoolWeightGrams")
                : null,
            InitialTotalWeightMg = input.InitialTotalWeightGrams.HasValue
                ? McpMaterialConversion.GramsToMg(input.InitialTotalWeightGrams.Value, "initialTotalWeightGrams")
                : null,
            TempRangeStart = input.TempRangeStartC,
            TempRangeEnd = input.TempRangeEndC,
            RecommendedTemp = input.RecommendedTempC,
            RecommendedBedTemp = input.RecommendedBedTempC,
            InitialLayerTimeS = input.InitialLayerTimeS,
            LayerTimeS = input.LayerTimeS,
            MeltingTemperature = input.MeltingTemperatureC,
            InertGas = input.InertGas,
            MaterialRefreshRatio = input.MaterialRefreshRatio,
            PurchaseDate = input.PurchaseDate,
            PurchaseLocation = input.PurchaseLocation,
            PurchasePriceValue = input.PurchasePriceValue,
            PurchasePriceCurrency = input.PurchasePriceCurrency,
            PurchaseNotes = input.PurchaseNotes,
            FilamentAdjustments = new List<FilamentAdjustmentDto>(),
        };

        switch (source)
        {
            case McpMeasurementSource.Weight:
                dto.InitialNominalWeightMg = McpMaterialConversion.GramsToMg(initialAmount, "initialAmount");
                break;
            case McpMeasurementSource.Length:
                dto.InitialNominalLengthM = initialAmount / 1000.0; // mm -> m
                break;
            case McpMeasurementSource.Volume:
                dto.InitialNominalVolumeMl = initialAmount; // ml
                break;
        }

        Filament created;
        if (idempotencyKey == null)
        {
            created = await AddFilament(dto, caller);
        }
        else
        {
            try
            {
                created = await CreateMaterialWithIdempotencyRecord(dto, caller, idempotencyKey, fingerprint, ct);
            }
            catch (DbUpdateException)
            {
                // Possible unique-index race: another identical call created the material first.
                // The transaction rolled back but the failed Added entities are still tracked;
                // clear them so the recovery query reads only committed state, then replay the
                // winner's result. If there is NO such record the failure was something else
                // entirely (a column overflow, a constraint we don't know about) — rethrow it
                // rather than reporting every write failure as an idempotency problem.
                context.ChangeTracker.Clear();
                var concurrent = await FindIdempotentMaterial(caller, toolName, idempotencyKey, fingerprint, ct);
                if (concurrent != null)
                {
                    return concurrent;
                }
                throw;
            }
        }

        cacheVersionService.InvalidateResourceCaches(caller.UserId, created.WorkspaceId);
        var remaining = await GetRemainingGramsForMcp(caller, created.Id, ct);
        return new CreateMaterialResult(ToMaterialDetail(created, remaining), WasReplayed: false);
    }

    /// <summary>
    /// Creates the material and its idempotency record atomically. Lets DbUpdateException escape:
    /// only the caller can tell a lost unique-index race (replayable) from a genuine write
    /// failure (not), because only it knows the key and fingerprint to look the winner up with.
    /// </summary>
    private async Task<Filament> CreateMaterialWithIdempotencyRecord(
        AddFilamentDto dto, WorkspaceCaller caller, string key, string? fingerprint, CancellationToken ct)
    {
        // SqlServerRetryingExecutionStrategy forbids user-initiated transactions unless they
        // run inside an execution strategy, so the whole tx is the retriable unit.
        var strategy = context.Database.CreateExecutionStrategy();
        Filament? created = null;
        await strategy.ExecuteAsync(async () =>
        {
            using var tx = await context.Database.BeginTransactionAsync(ct);
            created = await AddFilament(dto, caller);

            context.McpIdempotencyRecords.Add(
                McpIdempotencyRecordFactory.ForMaterial(caller.UserId, key, fingerprint, created.Id));
            await context.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        });
        // Null-forgiven: ExecuteAsync runs the delegate synchronously with respect to this
        // method, and AddFilament either assigns or throws.
        return created!;
    }

    private async Task<CreateMaterialResult?> FindIdempotentMaterial(
        WorkspaceCaller caller, string toolName, string key, string? fingerprint, CancellationToken ct)
    {
        var record = await context.McpIdempotencyRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.UserId == caller.UserId && r.ToolName == toolName && r.IdempotencyKey == key, ct);
        if (record == null)
        {
            return null;
        }

        // A key reused with a DIFFERENT payload is a caller bug, not a retry: replaying would
        // silently discard the new arguments. A null fingerprint is a legacy record with no
        // stored payload to compare, so it replays unconditionally.
        if (record.RequestFingerprint != null && record.RequestFingerprint != fingerprint)
        {
            throw McpToolException.Conflict("This idempotency key was already used with different arguments.");
        }

        var materialId = record.CreatedFilamentId;
        var material = materialId.HasValue
            ? await context.Filaments.AsNoTracking()
                .InWorkspaces(caller.WorkspaceIds)
                .FirstOrDefaultAsync(f => f.Id == materialId.Value, ct)
            : null;
        if (material == null)
        {
            throw McpToolException.NotFound("The prior result for this idempotency key no longer exists.");
        }

        var remaining = await GetRemainingGramsForMcp(caller, material.Id, ct);
        return new CreateMaterialResult(ToMaterialDetail(material, remaining), WasReplayed: true);
    }

    /// <summary>
    /// Validates the FINAL patched state — everything that depends on fields the caller may not
    /// have touched. Runs after the patches and before SaveChanges.
    /// <para>
    /// This exists because per-request validation is not enough on an update: a density-only edit
    /// supplies no amount yet still recomputes the derived weight (and could overflow), and a
    /// tempRangeStartC-only edit is compared against a stored end the request never mentions.
    /// Checking the request fragment alone would let both through.
    /// </para>
    /// </summary>
    private static void RequireValidFinalState(Filament f)
    {
        if (f.TempRangeStart.HasValue && f.TempRangeEnd.HasValue && f.TempRangeStart.Value > f.TempRangeEnd.Value)
        {
            throw McpToolException.InvalidArguments("tempRangeStartC must not be greater than tempRangeEndC.");
        }

        // The fill's early return only covers diameter-TRACKING categories, so a Length-source
        // material without a diameter reaches DiameterMm.Value and throws.
        if (f.Source == Filament.SourceMeasurement.Length && !f.DiameterMm.HasValue)
        {
            throw McpToolException.InvalidArguments(
                "A Length source requires diameterMm, which this material category does not track.");
        }

        double? mg = f.Source switch
        {
            Filament.SourceMeasurement.Length when f.InitialNominalLengthM.HasValue && f.DiameterMm.HasValue =>
                GetAmountMgFromLengthUnrounded(f.InitialNominalLengthM.Value, f.DiameterMm.Value, f.MaterialDensityGramPerCubicCm),
            Filament.SourceMeasurement.Volume when f.InitialNominalVolumeMl.HasValue =>
                GetAmountMgFromVolumeUnrounded(f.InitialNominalVolumeMl.Value, f.MaterialDensityGramPerCubicCm),
            _ => null,
        };
        if (mg.HasValue)
        {
            McpMaterialConversion.RequireMgInRange(mg.Value, "initialAmount", minMg: 1);
        }
    }

    public async Task<MaterialDetail> UpdateOwnMaterialForMcp(
        WorkspaceCaller caller, Guid materialId, MaterialAttributesInput input, ISet<string> clear, CancellationToken ct)
    {
        clear ??= new HashSet<string>();

        // Canonicalize ONCE, before validation and persistence — same rule as create.
        input = input.Canonicalize();
        McpMaterialValidation.ValidateAttributes(input);
        // Enforced HERE, not only in the tool wrapper: the service is the boundary every caller
        // goes through, so this is where "displayName is not clearable" is actually true.
        McpMaterialValidation.RequireClearableFields(clear);
        RequireNoSetAndClearCollision(input, clear);

        if (input.Source.HasValue != input.InitialAmount.HasValue)
        {
            throw McpToolException.InvalidArguments("source and initialAmount must be provided together.");
        }

        // Adjustments too: a density or diameter change re-derives them, as the web PUT does.
        var material = await context.Filaments
            .Include(f => f.MaterialCategory)
            .Include(f => f.FilamentAdjustments)
            .InWorkspaces(caller.WorkspaceIds)
            .FirstOrDefaultAsync(f => f.Id == materialId, ct);
        if (material == null)
        {
            throw McpToolException.NotFound("Material not found.");
        }

        RequireSpoolPermission(caller, material, WorkspaceAction.EditSpool);

        try
        {
            await ApplyMaterialPatch(material, input, clear, caller.UserId, ct);
        }
        catch (McpToolException)
        {
            // The patch mutates the TRACKED entity, so a rejection partway through leaves dirty
            // state that a later SaveChangesAsync on this same context would happily commit.
            // Nothing else saves within an MCP request today — but "rejected edits change
            // nothing" should be a property of the code, not of the current call graph.
            context.ChangeTracker.Clear();
            throw;
        }

        cacheVersionService.InvalidateResourceCaches(caller.UserId, material.WorkspaceId);

        var remaining = await GetRemainingGramsForMcp(caller, material.Id, ct);
        return ToMaterialDetail(material, remaining);
    }

    /// <summary>
    /// A spool the caller can see (it was loaded through <see cref="WorkspaceScoping.InWorkspaces"/>)
    /// but whose workspace role does not allow <paramref name="action"/>.
    /// </summary>
    private void RequireSpoolPermission(WorkspaceCaller caller, Filament material, WorkspaceAction action)
    {
        if (!workspaceAccess.Can(caller, material.WorkspaceId, action))
        {
            throw McpToolException.Forbidden("Your role in this workspace cannot change this spool.");
        }
    }

    /// <summary>
    /// Applies the patch to a tracked, already-ownership-checked entity and saves it. Throws
    /// before SaveChanges on any rejection; the caller discards the dirty tracked state.
    /// </summary>
    private async Task ApplyMaterialPatch(
        Filament material, MaterialAttributesInput input, ISet<string> clear, long userId, CancellationToken ct)
    {
        // Taken before any field changes, to tell what the edit did to the conversion inputs.
        var storedConversionInputs = AdjustmentConversionInputs.Of(material);
        var storedAdjustments = SnapshotAdjustments(material);

        // --- Non-clearable identity/computation fields: set only. ---
        if (input.DisplayName != null)
        {
            if (input.DisplayName.Length == 0)
            {
                throw McpToolException.InvalidArguments("displayName cannot be empty.");
            }
            material.DisplayName = input.DisplayName;
        }
        if (input.MaterialType != null)
        {
            material.MaterialType = input.MaterialType;
        }
        if (input.DensityGramPerCubicCm.HasValue)
        {
            material.MaterialDensityGramPerCubicCm = input.DensityGramPerCubicCm.Value;
        }
        if (input.IsActive.HasValue)
        {
            material.IsActive = input.IsActive.Value;
        }
        if (input.IsFavorite.HasValue)
        {
            material.IsFavorite = input.IsFavorite.Value;
        }

        // --- Diameter, then the category, so the requirement is checked against the FINAL pair. ---
        if (clear.Contains("diameterMm"))
        {
            material.DiameterMm = null;
        }
        else if (input.DiameterMm.HasValue)
        {
            material.DiameterMm = input.DiameterMm.Value;
        }

        if (input.MaterialCategoryNickname != null)
        {
            var category = await RequireCategory(input.MaterialCategoryNickname, material.DiameterMm, ct);
            material.MaterialCategoryNickname = category.Nickname;
            material.MaterialCategory = category;
        }
        else if (material.MaterialCategory.HasDiameter && !material.DiameterMm.HasValue)
        {
            // Clearing the diameter of a diameter-tracking material would silently disable every
            // later length conversion on it.
            throw McpToolException.InvalidArguments("This material category requires a positive diameterMm.");
        }

        // --- Colors. Colors and ColorHex are one field with two faces; they move together. ---
        if (clear.Contains("colorHex") || clear.Contains("colors"))
        {
            material.ColorHex = null;
            material.Colors = new List<string>();
        }
        else if (input.Colors != null)
        {
            // Null elements survive validation here too — see ResolveColors, tracked in #57.
            material.Colors = input.Colors.Select(c => c!).ToList();
            material.ColorHex = material.Colors.Count > 0 ? material.Colors[0] : null;
        }
        else if (input.ColorHex != null)
        {
            material.ColorHex = input.ColorHex;
            material.Colors = new List<string> { input.ColorHex };
        }

        PatchString(clear, "colorName", input.ColorName, v => material.ColorName = v);
        PatchString(clear, "brand", input.Brand, v => material.Brand = v);
        PatchString(clear, "storageLocation", input.StorageLocation, v => material.StorageLocation = v);
        PatchString(clear, "notes", input.Notes, v => material.Notes = v);
        PatchString(clear, "inertGas", input.InertGas, v => material.InertGas = v);
        PatchString(clear, "purchaseLocation", input.PurchaseLocation, v => material.PurchaseLocation = v);
        PatchString(clear, "purchasePriceValue", input.PurchasePriceValue, v => material.PurchasePriceValue = v);
        PatchString(clear, "purchasePriceCurrency", input.PurchasePriceCurrency, v => material.PurchasePriceCurrency = v);
        PatchString(clear, "purchaseNotes", input.PurchaseNotes, v => material.PurchaseNotes = v);

        PatchValue(clear, "colorPattern", input.ColorPattern, v => material.ColorPattern = v);
        PatchValue(clear, "finishType", input.FinishType, v => material.FinishType = v);
        PatchValue(clear, "purchaseDate", input.PurchaseDate, v => material.PurchaseDate = v);
        PatchValue(clear, "tempRangeStartC", input.TempRangeStartC, v => material.TempRangeStart = v);
        PatchValue(clear, "tempRangeEndC", input.TempRangeEndC, v => material.TempRangeEnd = v);
        PatchValue(clear, "recommendedTempC", input.RecommendedTempC, v => material.RecommendedTemp = v);
        PatchValue(clear, "recommendedBedTempC", input.RecommendedBedTempC, v => material.RecommendedBedTemp = v);
        PatchValue(clear, "initialLayerTimeS", input.InitialLayerTimeS, v => material.InitialLayerTimeS = v);
        PatchValue(clear, "layerTimeS", input.LayerTimeS, v => material.LayerTimeS = v);
        PatchValue(clear, "meltingTemperatureC", input.MeltingTemperatureC, v => material.MeltingTemperature = v);
        PatchValue(clear, "materialRefreshRatio", input.MaterialRefreshRatio, v => material.MaterialRefreshRatio = v);

        if (clear.Contains("effects"))
        {
            material.Effects = new List<FilamentEffect>();
        }
        else if (input.Effects != null)
        {
            material.Effects = input.Effects.Distinct().ToList();
        }

        if (clear.Contains("spoolWeightGrams"))
        {
            material.SpoolWeightMg = null;
        }
        else if (input.SpoolWeightGrams.HasValue)
        {
            material.SpoolWeightMg = McpMaterialConversion.GramsToMg(input.SpoolWeightGrams.Value, "spoolWeightGrams");
        }

        if (clear.Contains("initialTotalWeightGrams"))
        {
            material.InitialTotalWeightMg = null;
        }
        else if (input.InitialTotalWeightGrams.HasValue)
        {
            material.InitialTotalWeightMg = McpMaterialConversion.GramsToMg(input.InitialTotalWeightGrams.Value, "initialTotalWeightGrams");
        }

        // --- Capacity. The source names the authoritative field; the fill derives the rest. ---
        // The && is not a weakening: the mismatch check earlier in this method has already
        // rejected a request carrying one of the pair without the other, so Source non-null
        // implies InitialAmount non-null here.
        if (input.Source is { } source && input.InitialAmount is { } initialAmount)
        {
            material.Source = (Filament.SourceMeasurement)(int)source;
            switch (source)
            {
                case McpMeasurementSource.Weight:
                    material.InitialNominalWeightMg = McpMaterialConversion.GramsToMg(initialAmount, "initialAmount");
                    break;
                case McpMeasurementSource.Length:
                    material.InitialNominalLengthM = initialAmount / 1000.0; // mm -> m
                    break;
                case McpMeasurementSource.Volume:
                    material.InitialNominalVolumeMl = initialAmount; // ml
                    break;
            }
        }

        // Validate the FINAL merged state before touching the database, so a rejected edit leaves
        // the material exactly as it was.
        RequireValidFinalState(material);

        // Recompute weight and the other derived fields from the authoritative field and the
        // current density/diameter. This is the website's behavior, mirrored deliberately.
        UpdateFilamentMeasurements(material);

        // The web PUT's check (#232): an edit that leaves a converted adjustment unconvertible
        // (a category without a diameter under a length adjustment) would make it stop counting.
        try
        {
            RequireConvertibleAdjustments(material, storedAdjustments);
        }
        catch (BadRequestException)
        {
            throw McpToolException.InvalidArguments(UnconvertibleAdjustmentMessage);
        }

        await RederiveFromMaterial(material, storedConversionInputs, ct);

        material.UpdatedById = userId;
        await context.SaveChangesAsync(ct);
    }

    private static void PatchString(ISet<string> clear, string field, string? value, Action<string?> set)
    {
        if (clear.Contains(field))
        {
            set(null);
        }
        else if (value != null)
        {
            set(value);
        }
    }

    private static void PatchValue<T>(ISet<string> clear, string field, T? value, Action<T?> set) where T : struct
    {
        if (clear.Contains(field))
        {
            set(null);
        }
        else if (value.HasValue)
        {
            set(value);
        }
    }

    /// <summary>
    /// Setting and clearing the same field in one call is contradictory, so it is rejected rather
    /// than resolved by precedence — either resolution would silently do the opposite of half the
    /// request.
    /// </summary>
    private static void RequireNoSetAndClearCollision(MaterialAttributesInput input, ISet<string> clear)
    {
        void Check(string field, bool provided)
        {
            if (provided && clear.Contains(field))
            {
                throw McpToolException.InvalidArguments($"'{field}' cannot be both set and cleared.");
            }
        }

        Check("brand", input.Brand != null);
        Check("colorName", input.ColorName != null);
        Check("colorHex", input.ColorHex != null);
        Check("colors", input.Colors != null);
        // Colors and ColorHex clear jointly, so naming EITHER while setting the OTHER is the same
        // contradiction.
        Check("colors", input.ColorHex != null);
        Check("colorHex", input.Colors != null);
        Check("storageLocation", input.StorageLocation != null);
        Check("notes", input.Notes != null);
        Check("inertGas", input.InertGas != null);
        Check("purchaseLocation", input.PurchaseLocation != null);
        Check("purchasePriceValue", input.PurchasePriceValue != null);
        Check("purchasePriceCurrency", input.PurchasePriceCurrency != null);
        Check("purchaseNotes", input.PurchaseNotes != null);
        Check("purchaseDate", input.PurchaseDate.HasValue);
        Check("spoolWeightGrams", input.SpoolWeightGrams.HasValue);
        Check("initialTotalWeightGrams", input.InitialTotalWeightGrams.HasValue);
        Check("diameterMm", input.DiameterMm.HasValue);
        Check("tempRangeStartC", input.TempRangeStartC.HasValue);
        Check("tempRangeEndC", input.TempRangeEndC.HasValue);
        Check("recommendedTempC", input.RecommendedTempC.HasValue);
        Check("recommendedBedTempC", input.RecommendedBedTempC.HasValue);
        Check("initialLayerTimeS", input.InitialLayerTimeS.HasValue);
        Check("layerTimeS", input.LayerTimeS.HasValue);
        Check("meltingTemperatureC", input.MeltingTemperatureC.HasValue);
        Check("materialRefreshRatio", input.MaterialRefreshRatio.HasValue);
        Check("colorPattern", input.ColorPattern.HasValue);
        Check("finishType", input.FinishType.HasValue);
        Check("effects", input.Effects != null);
    }

    public async Task<MaterialWriteResult> AdjustMaterialRemainingForMcp(
        WorkspaceCaller caller, Guid materialId, McpMeasurementSource source, double delta, string? notes,
        CancellationToken ct)
    {
        McpWriteValidation.RequireFiniteAmount(delta);
        if (delta == 0)
        {
            throw McpToolException.InvalidArguments("delta must be non-zero.");
        }

        var material = await context.Filaments
            .Include(f => f.MaterialCategory)
            .InWorkspaces(caller.WorkspaceIds)
            .FirstOrDefaultAsync(f => f.Id == materialId, ct);
        if (material == null)
        {
            throw McpToolException.NotFound("Material not found.");
        }

        RequireSpoolPermission(caller, material, WorkspaceAction.UseSpool);

        // An untracked spool has no remaining amount (it is null on every surface, #230), so there
        // is nothing for a delta to correct and no floor or ceiling to check it against.
        if (!material.InitialNominalWeightMg.HasValue)
        {
            throw McpToolException.InvalidArguments(
                "This material has no starting amount, so its remaining amount is not tracked. " +
                "Set initialAmount with update_material to the spool's ORIGINAL size. If you only " +
                "know what is on it now, set initialAmount to any original size, then call " +
                "get_material and adjust_material_remaining by the difference: logged usage is " +
                "subtracted from initialAmount, so setting it to the current amount counts that " +
                "usage twice.", "material_untracked");
        }

        // The same check the web app's create and update paths make (#232).
        if (!AdjustmentConversionInputs.Of(material).CanConvert((FilamentAdjustment.SourceMeasurement)(int)source))
        {
            throw McpToolException.InvalidArguments(UnconvertibleAdjustmentMessage);
        }

        // Record the adjustment in the caller's source unit; the existing helper derives the rest,
        // including AmountMg — the weight the remaining calculation actually sums.
        var adjustment = new FilamentAdjustment
        {
            FilamentId = materialId,
            Source = (FilamentAdjustment.SourceMeasurement)(int)source,
            Notes = notes,
            CreatedById = caller.UserId,
            UpdatedById = caller.UserId,
        };
        switch (source)
        {
            case McpMeasurementSource.Weight:
                adjustment.AmountMg = checked((long)Math.Round(delta * 1000.0)); // g -> mg
                break;
            case McpMeasurementSource.Length:
                adjustment.LengthInM = delta / 1000.0; // mm -> m
                break;
            case McpMeasurementSource.Volume:
                adjustment.VolumeMl = delta; // ml
                break;
        }
        UpdateFilamentAdjustmentMeasurements(adjustment, material);

        var deltaGrams = McpUnits.MgToGrams(adjustment.AmountMg);
        // Tracked (checked above), so remaining has a value.
        var beforeGrams = (await GetRemainingGramsForMcp(caller, materialId, ct))!.Value;
        var afterGrams = Math.Round(beforeGrams + deltaGrams, 3, MidpointRounding.AwayFromZero);
        var capacityGrams = McpUnits.MgToGrams(material.InitialNominalWeightMg);

        if (afterGrams < 0)
        {
            throw McpToolException.InvalidArguments("Adjustment would drive remaining below zero.", "adjustment_out_of_range");
        }
        if (capacityGrams > 0 && afterGrams > capacityGrams)
        {
            throw McpToolException.InvalidArguments("Adjustment would exceed the material's original capacity.", "adjustment_out_of_range");
        }

        context.FilamentAdjustments.Add(adjustment);
        await context.SaveChangesAsync(ct);
        cacheVersionService.InvalidateResourceCaches(caller.UserId, material.WorkspaceId);

        return new MaterialWriteResult(materialId, beforeGrams, afterGrams);
    }

    public async Task<MaterialInventoryItem> SetMaterialActiveForMcp(WorkspaceCaller caller, Guid materialId, bool isActive, CancellationToken ct)
    {
        var material = await context.Filaments
            .InWorkspaces(caller.WorkspaceIds)
            .FirstOrDefaultAsync(f => f.Id == materialId, ct);
        if (material == null)
        {
            throw McpToolException.NotFound("Material not found.");
        }

        RequireSpoolPermission(caller, material, WorkspaceAction.EditSpool);

        material.IsActive = isActive;
        material.UpdatedById = caller.UserId;
        await context.SaveChangesAsync(ct);
        cacheVersionService.InvalidateResourceCaches(caller.UserId, material.WorkspaceId);

        var remaining = await GetRemainingGramsForMcp(caller, material.Id, ct);
        return new MaterialInventoryItem(
            material.Id, material.DisplayName!, material.Brand, material.MaterialType!, material.ColorName,
            remaining, material.IsActive, material.StorageLocation, material.DiameterMm);
    }

    public const int MaxGroups = 20;
    public const int MaxSpoolsPerGroup = 25;

    /// <summary>
    /// Grouping happens in memory (grouping free-text pairs is awkward to page in SQL), so the
    /// candidate set must be bounded in SQL first — otherwise a user with thousands of spools
    /// materializes all of them.
    ///
    /// Sized from production (measured 2026-07-13, 4,022 users): p50 2 spools, p95 27, p99 78,
    /// max 571. A 500 cap truncated the largest real account; 1000 clears it with headroom while
    /// still bounding what a single call can materialize. Truncation past this is not a wrong
    /// answer — it surfaces as CandidatesTruncated and an indeterminate sufficiency result — so
    /// this cap is a quality bound, not a correctness one.
    /// </summary>
    public const int MaxCandidates = 1000;

    public async Task<FindMaterialResult> FindMaterialForMcp(
        WorkspaceCaller caller, string? material, string? color, double? requiredGrams, CancellationToken ct)
    {
        // Untracked spools are left out (#230): their remaining is null, and counting one as 0 or
        // as anything else would make an availability answer up. Filtered on the column, not on
        // the projected FilamentRemaining, so SQL Server does not evaluate the correlated usage
        // sums in the WHERE as well as the SELECT. The two agree: remaining is null exactly when
        // InitialNominalWeightMg is.
        var projected = OwnedInventoryForMcp(caller.ActiveWorkspaceId, material, color, includeInactive: false)
            .Where(f => f.InitialNominalWeightMg != null);

        // Order by remaining weight so that if the candidate set is truncated, the spools most
        // likely to satisfy the requirement are the ones that survive.
        var candidates = await projected
            .OrderByDescending(f => f.FilamentRemaining)
            .ThenBy(f => f.Id)
            .Take(MaxCandidates + 1) // +1 detects truncation without a second COUNT
            .Select(f => new SpoolItem(
                f.Id, f.DisplayName!, f.Brand, f.MaterialType!, f.ColorName,
                f.DiameterMm, McpUnits.MgToGrams(f.FilamentRemaining), f.StorageLocation))
            .ToListAsync(ct);

        var candidatesTruncated = candidates.Count > MaxCandidates;
        var spools = candidates.Take(MaxCandidates).ToList();

        var groups = spools
            .GroupBy(s => new { s.Material, s.Color })
            .Select(g => BuildGroup(
                g.Key.Material, g.Key.Color, g.ToList(), requiredGrams, candidatesTruncated))
            .ToList();

        // When a requirement is given, rank groups that satisfy it from a SINGLE spool first.
        // Ordering by total grams alone can truncate away the only unattended solution: twenty
        // groups of ten 100 g spools all outrank one group holding a single 600 g spool.
        groups = requiredGrams.HasValue
            ? groups
                .OrderByDescending(g => g.SufficientOnLargestSpool == true)
                .ThenByDescending(g => g.LargestSpoolGrams)
                .ThenByDescending(g => g.TotalGrams)
                .ThenBy(g => g.Material)
                .ToList()
            : groups
                .OrderByDescending(g => g.TotalGrams)
                .ThenBy(g => g.Material)
                .ToList();

        return new FindMaterialResult(
            requiredGrams,
            groups.Take(MaxGroups).ToList(),
            groups.Count > MaxGroups,
            candidatesTruncated);
    }

    private static MaterialGroup BuildGroup(
        string material, string? color, List<SpoolItem> spools, double? requiredGrams,
        bool candidatesTruncated)
    {
        // Largest first: guarantees a spool that alone meets the requirement is never the one
        // dropped by the per-group cap.
        var ordered = spools.OrderByDescending(s => s.RemainingGrams).ThenBy(s => s.Id).ToList();

        // A negative remaining weight is a data error (more logged as used than the spool held).
        // Clamp it to zero when summing so one corrupt spool cannot cancel out good ones and
        // make a printable job look unprintable.
        var total = ordered.Sum(s => Math.Max(0, s.RemainingGrams));
        var largest = ordered.Count > 0 ? Math.Max(0, ordered[0].RemainingGrams) : 0;

        List<SpoolItem>? combination = null;
        if (requiredGrams is { } required && total >= required)
        {
            // Minimal prefix that reaches the requirement — the evidence behind the claim, so
            // the agent can say "120 g from this spool and 180 g from that one".
            combination = new List<SpoolItem>();
            var running = 0d;
            foreach (var spool in ordered)
            {
                if (running >= required)
                {
                    break;
                }

                combination.Add(spool);
                running += Math.Max(0, spool.RemainingGrams);
            }
        }

        // Truncation drops the SMALLEST spools (candidates are ordered by remaining weight), so:
        //  - largest >= required stays trustworthy: the biggest spools always survive.
        //  - total >= required stays trustworthy when TRUE: a subset proving it was found.
        //  - total >= required is UNKNOWABLE when false: the dropped spools might have closed
        //    the gap. Reporting a confident `false` there is a wrong answer, so report null
        //    (indeterminate) instead and let candidatesTruncated explain why.
        bool? meetsByCombining = null;
        if (requiredGrams is { } needed)
        {
            var reached = total >= needed;
            meetsByCombining = reached || !candidatesTruncated ? reached : null;
        }

        return new MaterialGroup(
            material,
            color,
            ordered.Count,
            total,
            largest,
            ordered.Take(MaxSpoolsPerGroup).ToList(),
            ordered.Count > MaxSpoolsPerGroup,
            requiredGrams.HasValue ? largest >= requiredGrams.Value : null,
            meetsByCombining,
            combination);
    }

    public async Task<PagedList<FilamentSummaryDto>> GetFilamentSummaryInWorkspace(
        long workspaceId,
        SortDirection sortDirection,
        FilamentSummarySortColumn sortColumn,
        int pageNumber,
        int pageSize,
        // All three are optional filters the controller binds from the query string, so null
        // is the normal "not filtering on this" case -- the guards below have always handled
        // it. The annotation records that rather than changing it (#45).
        string? searchText,
        string? filterByMaterialCategoryNickname,
        string? filterByStorageLocation,
        bool? includeInactive,
        bool? showFavoritesOnly,
        bool? showLoadedFilamentOnly,
        List<ColorPatternType>? colorPatterns = null,
        List<FilamentFinishType>? finishTypes = null,
        List<FilamentEffect>? effects = null)
    {
        // Tighter than PagedRequest.MaxPageSize (250, #314), which this predates: hydration
        // signs one URL per row, so a page is a request-thread cost as well as a
        // response-size one.
        const int MaxPageSize = 100;
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        var filament = context.Filaments
            .Include(f => f.MaterialCategory)
            .InWorkspace(workspaceId);

        // Filter out unloaded-filaments if requested.
        if (showLoadedFilamentOnly.HasValue && showLoadedFilamentOnly.Value == true)
        {
            // Only a load on a printer the spool's owner owns, as LoadedInPrinter reports it.
            filament = filament.Where(ExpressionSplice.Inline<Filament, Func<PrinterFilament, bool>, bool>(
                (f, counts) => f.PrinterFilaments!.Where(pf => !pf.UnloadedDateTime.HasValue).Any(counts),
                SpoolOwnership.LoadedRowCounts));
        }

        if (!string.IsNullOrEmpty(filterByMaterialCategoryNickname))
        {
            filament = filament.Where(f => f.MaterialCategory.Nickname == filterByMaterialCategoryNickname);
        }

        if (!string.IsNullOrEmpty(filterByStorageLocation))
        {
            if (filterByStorageLocation == "__unassigned__")
                filament = filament.Where(f => f.StorageLocation == null || f.StorageLocation == "");
            else
                filament = filament.Where(f => f.StorageLocation == filterByStorageLocation);
        }

        if (colorPatterns is { Count: > 0 })
        {
            filament = filament.Where(f =>
                f.ColorPattern != null && colorPatterns.Contains(f.ColorPattern.Value));
        }

        if (finishTypes is { Count: > 0 })
        {
            filament = filament.Where(f =>
                f.FinishType != null && finishTypes.Contains(f.FinishType.Value));
        }

        if (effects is { Count: > 0 })
        {
            // Any-match: filament has at least one of the requested effects
            filament = filament.Where(f => f.Effects != null && f.Effects.Any(e => effects.Contains(e)));
        }

        var filamentsBase = filament
            .ProjectTo<FilamentSummaryDto>(mapper.ConfigurationProvider)
            .AsNoTracking();

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            // Split on any spaces and search separately.
            var criterias = searchText.Split('"')
                 .Select((element, index) => index % 2 == 0  // If even index
                                       ? element.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)  // Split the item
                                       : new string[] { element })  // Keep the entire item
                 .SelectMany(element => element).ToList();
            foreach (var text in criterias)
            {
                filamentsBase = filamentsBase.Where(f => f.DisplayName!.Contains(text) || f.Brand!.Contains(text) || f.ColorName!.Contains(text) || f.MaterialType!.Contains(text) || f.Notes!.Contains(text));
            }

        }



        // Filter out inactives unless specified
        if (!includeInactive.HasValue || includeInactive.Value == false)
        {
            filamentsBase = filamentsBase.Where(f => f.IsActive == true);
        }

        // Filter out non-favorites if requested.
        if (showFavoritesOnly.HasValue && showFavoritesOnly.Value == true)
        {
            filamentsBase = filamentsBase.Where(f => f.IsFavorite == true);
        }

        if (sortColumn == FilamentSummarySortColumn.DisplayName)
        {
            if (sortDirection == SortDirection.Asc)
            {
                filamentsBase = filamentsBase.OrderBy(f => PrintLogContext.fnNaturalSort(f.DisplayName!)).ThenBy(f => f.CreatedDate).ThenBy(f => f.Id);
            }
            else
            {
                filamentsBase = filamentsBase.OrderByDescending(f => PrintLogContext.fnNaturalSort(f.DisplayName!)).ThenByDescending(f => f.CreatedDate).ThenByDescending(f => f.Id);
            }
        }
        else if (sortColumn == FilamentSummarySortColumn.FilamentRemaining)
        {
            if (sortDirection == SortDirection.Asc)
            {
                filamentsBase = filamentsBase.OrderBy(f => f.FilamentRemaining).ThenBy(f => f.DisplayName).ThenBy(f => f.CreatedDate).ThenBy(f => f.Id);
            }
            else
            {
                filamentsBase = filamentsBase.OrderByDescending(f => f.FilamentRemaining).ThenByDescending(f => f.DisplayName).ThenByDescending(f => f.CreatedDate).ThenByDescending(f => f.Id);
            }
        }
        else if (sortColumn == FilamentSummarySortColumn.MaterialType)
        {
            if (sortDirection == SortDirection.Asc)
            {
                filamentsBase = filamentsBase.OrderBy(f => f.MaterialType).ThenBy(f => f.DisplayName).ThenBy(f => f.CreatedDate).ThenBy(f => f.Id);
            }
            else
            {
                filamentsBase = filamentsBase.OrderByDescending(f => f.MaterialType).ThenByDescending(f => f.DisplayName).ThenByDescending(f => f.CreatedDate).ThenByDescending(f => f.Id);
            }

        }
        else if (sortColumn == FilamentSummarySortColumn.Brand)
        {
            if (sortDirection == SortDirection.Asc)
            {
                filamentsBase = filamentsBase.OrderBy(f => f.Brand).ThenBy(f => f.DisplayName).ThenBy(f => f.CreatedDate).ThenBy(f => f.Id);
            }
            else
            {
                filamentsBase = filamentsBase.OrderByDescending(f => f.Brand).ThenByDescending(f => f.DisplayName).ThenByDescending(f => f.CreatedDate).ThenByDescending(f => f.Id);
            }

        }
        else if (sortColumn == FilamentSummarySortColumn.Color)
        {
            if (sortDirection == SortDirection.Asc)
            {
                filamentsBase = filamentsBase.OrderBy(f => f.ColorName).ThenBy(f => f.DisplayName).ThenBy(f => f.CreatedDate).ThenBy(f => f.Id);
            }
            else
            {
                filamentsBase = filamentsBase.OrderByDescending(f => f.ColorName).ThenByDescending(f => f.DisplayName).ThenByDescending(f => f.CreatedDate).ThenByDescending(f => f.Id);
            }

        }
        else if (sortColumn == FilamentSummarySortColumn.StorageLocation)
        {
            if (sortDirection == SortDirection.Asc)
            {
                filamentsBase = filamentsBase.OrderBy(f => f.StorageLocation).ThenBy(f => f.DisplayName).ThenBy(f => f.CreatedDate).ThenBy(f => f.Id);
            }
            else
            {
                filamentsBase = filamentsBase.OrderByDescending(f => f.StorageLocation).ThenByDescending(f => f.DisplayName).ThenByDescending(f => f.CreatedDate).ThenByDescending(f => f.Id);
            }

        }

        var page = await PagedList<FilamentSummaryDto>.CreateAsync(filamentsBase, pageNumber, pageSize);

        // After materialization, never inside the ProjectTo expression.
        await HydrateImageUrlsAsync(page.Items);

        return page;
    }

    public Task<Filament?> GetFilamentWithoutPrints(Guid id) =>
        context.Filaments
            .AsNoTracking()
            .Where(f => f.Id == id)
            .Include(f => f.FilamentAdjustments)
            .Include(f => f.Tags)
            .AsSplitQuery()
            .SingleOrDefaultAsync();

    public async Task<bool> HydrateUsageFiguresAsync(FilamentDetailDto dto, CancellationToken ct = default)
    {
        var figures = await context.Filaments
            .Where(f => f.Id == dto.Id)
            .Select(FilamentProfile.DetailFigures)
            .SingleOrDefaultAsync(ct);
        if (figures is null)
        {
            return false;
        }

        dto.FilamentRemaining = figures.RemainingMg;
        dto.TotalUsedMg = figures.UsedMg;
        dto.PrintCount = figures.PrintCount;
        return true;
    }

    public async Task<Filament?> GetFilamentById(Guid id)
    {
        return await context.Filaments
                .Where(f => f.Id == id)
                .Include(f => f.FilamentAdjustments)
                // Print and its Printer: which usage rows count is decided by the printer's
                // workspace (SpoolOwnership.UsageRowCounts), for the remaining figure and for
                // DeleteFilament.
                .Include(f => f.PrintFilaments!)
                    .ThenInclude(pf => pf.Print)
                        .ThenInclude(p => p.Printer)
                .Include(f => f.MaterialCategory)
                .Include(f => f.Tags)
                .AsSplitQuery()
                .SingleOrDefaultAsync();
    }

    public async Task<Filament?> GetFilamentByTag(long userId, string uid)
    {
        var normalized = TagUid.Normalize(uid) ?? throw InvalidTagUid(uid);

        var filamentId = await context.FilamentTags
            .Where(t => t.UserId == userId && t.Uid == normalized)
            .Select(t => (Guid?)t.FilamentId)
            .SingleOrDefaultAsync();

        return filamentId.HasValue ? await GetFilamentById(filamentId.Value) : null;
    }

    public async Task<Filament?> GetFilamentBySpoolNumber(long workspaceId, int spoolNumber, CancellationToken ct = default)
    {
        await NumberUnnumberedSpoolsAsync(workspaceId, ct);

        var filamentId = await context.Filaments
            .Where(f => f.WorkspaceId == workspaceId && f.SpoolNumber == spoolNumber)
            .Select(f => (Guid?)f.Id)
            .SingleOrDefaultAsync(ct);

        return filamentId.HasValue ? await GetFilamentById(filamentId.Value) : null;
    }

    public async Task NumberUnnumberedSpoolsAsync(long workspaceId, CancellationToken ct = default)
    {
        // Only a spool the previous app version created while the #174 migration ran can be
        // unnumbered, so this normally finds nothing. It is still not cheap: the only SpoolNumber
        // index is filtered IS NOT NULL, so IS NULL walks every filament in the workspace through
        // IX_Filaments_WorkspaceId. Keep it off hot paths (#195).
        var unnumbered = await context.Filaments
            .Where(f => f.WorkspaceId == workspaceId && f.SpoolNumber == null)
            .OrderBy(f => f.CreatedDate).ThenBy(f => f.Id)
            .Select(f => new { f.Id, f.CreatedById })
            .ToListAsync(ct);

        var numbered = 0;
        foreach (var spool in unnumbered)
        {
            var id = spool.Id;
            var number = await ReserveSpoolNumberAsync(workspaceId, spool.CreatedById, ct);

            // Conditional, so two lookups racing to number the same spool cannot both win and
            // the second overwrite the first; the loser's reserved number becomes a gap.
            numbered += await context.Filaments
                .Where(f => f.Id == id && f.SpoolNumber == null)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.SpoolNumber, number), ct);
        }

        // ExecuteUpdate bypasses SaveChanges, so nothing else bumps the version for these rows,
        // and every cached view showing spool numbers (the summaries, the sync snapshot) would keep
        // reporting them unnumbered. Only when something was numbered: this normally finds
        // nothing, and a bump on every call would flush the user's caches for no change.
        if (numbered > 0)
        {
            foreach (var creator in unnumbered.Select(s => s.CreatedById).Distinct())
            {
                cacheVersionService.InvalidateUserCache(creator);
            }

            cacheVersionService.InvalidateWorkspaceCache(workspaceId);
        }
    }

    /// <summary>
    /// Takes the workspace's next spool number (#174, per workspace since workspaces). The counter
    /// is bumped and read back in one statement, so two simultaneous creates always get different
    /// numbers with no retry loop and no explicit transaction (<c>CreateMaterialForMcp</c> already
    /// holds one around this call, and a nested <c>BeginTransaction</c> would throw).
    ///
    /// <para><b>A personal workspace reserves on its owner's <see cref="User.LastSpoolNumber"/>
    /// first.</b> The release before workspaces (during a deploy, or after a rollback) numbers
    /// spools with one atomic increment of that counter, and its spools have no WorkspaceId yet,
    /// so the unique <c>(WorkspaceId, SpoolNumber)</c> index cannot catch a duplicate. Bumping the
    /// same row puts both releases behind the same row lock, so neither can take a number the
    /// other already took. The bump starts from the larger of the two counters, then the
    /// workspace's counter is raised to the number taken (conditionally, so concurrent creates
    /// never wind it back). A crash between the two statements leaves the workspace's counter
    /// behind, which the next reservation's larger-of-the-two corrects. Kind 0 is
    /// <see cref="WorkspaceKind.Personal"/>.</para>
    ///
    /// <para><b>A shared workspace</b> bumps its own counter, then raises
    /// <paramref name="legacyUserId"/>'s (the spool's creator's) counter to at least that number,
    /// so a rolled-back release, which numbers per user, does not reissue it.</para>
    ///
    /// <para>The high-water mark, not <c>max + 1</c>: spools are hard-deleted, so <c>max + 1</c>
    /// would hand the deleted spool's number to the next one. The unique index backs this up
    /// rather than being the mechanism.</para>
    ///
    /// <para>Raw SQL because EF has no translation for an update that returns a value. The two
    /// dialects differ only in where the returned column goes: <c>OUTPUT</c> on SQL Server,
    /// <c>RETURNING</c> on SQLite (3.35+), which the integration suite runs on. The column is
    /// aliased <c>Value</c>, which is what <c>SqlQuery&lt;int&gt;</c> reads. The user counter and
    /// this two-path reservation go in the cleanup migration (spec section 12).</para>
    /// </summary>
    private async Task<int> ReserveSpoolNumberAsync(long workspaceId, long legacyUserId, CancellationToken ct = default)
    {
        var sqlServer = context.Database.IsSqlServer();

        var personal = await SingleValueAsync(sqlServer
            ? context.Database.SqlQuery<int>(
                $"""
                UPDATE [Users] SET [LastSpoolNumber] = 1 + CASE
                    WHEN (SELECT [w].[LastSpoolNumber] FROM [Workspaces] AS [w] WHERE [w].[Id] = {workspaceId}) > [LastSpoolNumber]
                    THEN (SELECT [w].[LastSpoolNumber] FROM [Workspaces] AS [w] WHERE [w].[Id] = {workspaceId})
                    ELSE [LastSpoolNumber] END
                OUTPUT INSERTED.[LastSpoolNumber] AS [Value]
                WHERE [Id] = (SELECT [w].[CreatedById] FROM [Workspaces] AS [w] WHERE [w].[Id] = {workspaceId} AND [w].[Kind] = 0)
                """)
            : context.Database.SqlQuery<int>(
                $"""
                UPDATE "Users" SET "LastSpoolNumber" = 1 + CASE
                    WHEN (SELECT "w"."LastSpoolNumber" FROM "Workspaces" AS "w" WHERE "w"."Id" = {workspaceId}) > "LastSpoolNumber"
                    THEN (SELECT "w"."LastSpoolNumber" FROM "Workspaces" AS "w" WHERE "w"."Id" = {workspaceId})
                    ELSE "LastSpoolNumber" END
                WHERE "Id" = (SELECT "w"."CreatedById" FROM "Workspaces" AS "w" WHERE "w"."Id" = {workspaceId} AND "w"."Kind" = 0)
                RETURNING "LastSpoolNumber" AS "Value"
                """), ct);

        if (personal is { } taken)
        {
            await context.Workspaces
                .Where(w => w.Id == workspaceId && w.LastSpoolNumber < taken)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.LastSpoolNumber, taken), ct);
            return taken;
        }

        var shared = await SingleValueAsync(sqlServer
            ? context.Database.SqlQuery<int>(
                $"""
                UPDATE [Workspaces] SET [LastSpoolNumber] = [LastSpoolNumber] + 1
                OUTPUT INSERTED.[LastSpoolNumber] AS [Value]
                WHERE [Id] = {workspaceId}
                """)
            : context.Database.SqlQuery<int>(
                $"""
                UPDATE "Workspaces" SET "LastSpoolNumber" = "LastSpoolNumber" + 1
                WHERE "Id" = {workspaceId}
                RETURNING "LastSpoolNumber" AS "Value"
                """), ct);

        if (shared is not { } value)
        {
            throw new InvalidOperationException($"Workspace {workspaceId} does not exist, so no spool number can be reserved.");
        }

        await context.Users
            .Where(u => u.Id == legacyUserId && u.LastSpoolNumber < value)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LastSpoolNumber, value), ct);

        return value;
    }

    /// <summary>
    /// Runs an UPDATE that returns one column and reads it. AsAsyncEnumerable rather than a LINQ
    /// operator: anything composed on top would make EF wrap the statement in a SELECT, which an
    /// UPDATE cannot sit inside.
    /// </summary>
    private static async Task<int?> SingleValueAsync(IQueryable<int> update, CancellationToken ct)
    {
        int? value = null;
        await foreach (var number in update.AsAsyncEnumerable().WithCancellation(ct))
        {
            value = number;
        }

        return value;
    }

    private const int MaxTagReadingsPerRequest = 10;

    private static void ThrowIfTooManyTagReadings(ICollection<TagReadingInputDto>? readings)
    {
        if (readings is { Count: > MaxTagReadingsPerRequest })
        {
            throw new BadRequestException($"A request can carry at most {MaxTagReadingsPerRequest} tag readings.");
        }
    }

    private static BadRequestException InvalidTagUid(string? uid) =>
        new($"'{uid}' is not a tag UID. Expected hex bytes, such as 04:A2:3F:11.");

    /// <summary>
    /// Normalizes a requested tag list (#147), dropping duplicates that differ only in case or
    /// separators. Throws <see cref="BadRequestException"/> for an invalid UID or too many tags.
    /// </summary>
    private static List<string> NormalizeTagUids(IEnumerable<string?> requested)
    {
        var normalized = new List<string>();
        foreach (var uid in requested)
        {
            var value = TagUid.Normalize(uid) ?? throw InvalidTagUid(uid);
            if (!normalized.Contains(value))
            {
                normalized.Add(value);
            }
        }

        if (normalized.Count > TagUid.MaxPerFilament)
        {
            throw new BadRequestException($"A spool can carry at most {TagUid.MaxPerFilament} tags.");
        }

        return normalized;
    }

    /// <summary>
    /// Throws <see cref="TagUidConflictException"/> naming a spool of <paramref name="ownerId"/>,
    /// other than <paramref name="filamentId"/>, that already carries one of <paramref name="uids"/>.
    /// </summary>
    private async Task ThrowIfTagsHeldElsewhere(long ownerId, Guid? filamentId, IReadOnlyCollection<string> uids)
    {
        if (uids.Count == 0)
        {
            return;
        }

        var held = context.FilamentTags
            .AsNoTracking()
            .Where(t => t.UserId == ownerId && uids.Contains(t.Uid));
        if (filamentId is { } own)
        {
            held = held.Where(t => t.FilamentId != own);
        }

        var holder = await held
            .OrderBy(t => t.Uid)
            .Select(t => new { t.Uid, t.FilamentId, t.Filament.DisplayName })
            .FirstOrDefaultAsync();

        if (holder is not null)
        {
            throw new TagUidConflictException(holder.Uid, holder.FilamentId, holder.DisplayName);
        }
    }

    /// <summary>
    /// Makes <paramref name="filament"/>'s tags exactly <paramref name="uids"/>, keeping the rows
    /// (and any <see cref="FilamentTag.Format"/>) of the ones it already has.
    /// </summary>
    private void ReplaceTags(Filament filament, IReadOnlyCollection<string> uids)
    {
        foreach (var tag in filament.Tags.Where(t => !uids.Contains(t.Uid)).ToList())
        {
            filament.Tags.Remove(tag);
            context.FilamentTags.Remove(tag);
        }

        foreach (var uid in uids.Where(uid => filament.Tags.All(t => t.Uid != uid)).ToList())
        {
            filament.Tags.Add(new FilamentTag
            {
                Uid = uid,
                UserId = filament.CreatedById,
                CreatedDate = DateTime.UtcNow,
            });
        }
    }

    /// <summary>
    /// Keeps the decoded readings a client sent with a spool's tags. A reading applies only to a
    /// tag whose UID is in <paramref name="uids"/> (the normalized set), is sanitized first, and
    /// is skipped when it does not fit the stored size cap, so the tag keeps what it had. The
    /// last reading for a UID wins. Returns the tags that took a reading, for the SKU votes.
    /// </summary>
    private static List<FilamentTag> ApplyTagReadings(
        Filament filament, IReadOnlyCollection<string> uids, IEnumerable<TagReadingInputDto>? readings)
    {
        var applied = new List<FilamentTag>();
        foreach (var input in readings ?? [])
        {
            var uid = TagUid.Normalize(input?.Uid);
            if (uid is null || input?.Reading is null || !uids.Contains(uid))
            {
                continue;
            }

            var tag = filament.Tags.FirstOrDefault(t => t.Uid == uid);
            if (tag is null)
            {
                continue;
            }

            var reading = TagReadingSanitizer.Sanitize(input.Reading);
            if (TagReadingJson.Serialize(reading) is not { } json)
            {
                continue;
            }

            tag.Format = reading.Format ?? tag.Format;
            tag.DecodedJson = json;
            tag.DecoderVersion = reading.DecoderVersion == 0 ? tag.DecoderVersion : reading.DecoderVersion;
            tag.LastReadAt = DateTime.UtcNow;
            if (!applied.Contains(tag))
            {
                applied.Add(tag);
            }
        }

        return applied;
    }

    /// <summary>
    /// Records the user's vote that each tag's SKU is <paramref name="catalogEntryId"/>: one row per
    /// (format, sku, user), pointed at the entry the user just chose. Saved with the filament.
    /// </summary>
    private async Task CastSkuVotes(long userId, string catalogEntryId, IEnumerable<FilamentTag> tags)
    {
        var votes = new Dictionary<(string Format, string Sku), string>();
        foreach (var tag in tags)
        {
            if (string.IsNullOrEmpty(tag.Format) || TagReadingJson.Deserialize(tag.DecodedJson)?.Sku is not { Length: > 0 } sku)
            {
                continue;
            }

            votes[(tag.Format, sku)] = catalogEntryId;
        }

        foreach (var ((format, sku), entryId) in votes)
        {
            var vote = await context.FilamentCatalogSkus
                .SingleOrDefaultAsync(s => s.UserId == userId && s.Format == format && s.Sku == sku);
            if (vote is null)
            {
                context.FilamentCatalogSkus.Add(new FilamentCatalogSku
                {
                    Format = format,
                    Sku = sku,
                    CatalogEntryId = entryId,
                    UserId = userId,
                    CreatedAt = DateTime.UtcNow,
                });
            }
            else
            {
                vote.CatalogEntryId = entryId;
            }
        }
    }

    /// <summary>
    /// SaveChanges, reporting a lost race on the (UserId, Uid) index as the same conflict the
    /// pre-check raises. Any other failure is rethrown unchanged.
    /// </summary>
    private async Task SaveTaggedFilamentChanges(Filament filament, IReadOnlyCollection<string>? uids)
    {
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException && uids is { Count: > 0 })
        {
            try
            {
                await ThrowIfTagsHeldElsewhere(filament.CreatedById, filament.Id, uids);
            }
            catch (TagUidConflictException conflict)
            {
                throw new TagUidConflictException(conflict.TagUid, conflict.FilamentId, conflict.FilamentDisplayName, ex);
            }

            throw;
        }
    }

    /// <summary>
    /// Add Filament
    /// </summary>
    /// <param name="filament">The filament to add</param>
    /// <param name="caller">The user adding the filament; it goes into their active workspace.</param>
    /// <returns></returns>
    /// <exception cref="ForbiddenException">The caller's role there cannot create spools.</exception>
    public async Task<Filament> AddFilament(AddFilamentDto filament, WorkspaceCaller caller)
    {
        if (!workspaceAccess.Can(caller, caller.ActiveWorkspaceId, WorkspaceAction.CreateSpool))
        {
            throw new ForbiddenException();
        }

        var userId = caller.UserId;
        var workspaceId = caller.ActiveWorkspaceId;

        // Before anything else, so an invalid or taken tag rejects the whole create (#147).
        var tagUids = NormalizeTagUids(filament.TagUids ?? []);
        ThrowIfTooManyTagReadings(filament.TagReadings);
        await ThrowIfTagsHeldElsewhere(userId, null, tagUids);

        // Only a create sets the catalog entry. Removed entries are soft-deleted, so they are unknown here.
        filament.CatalogEntryId = string.IsNullOrWhiteSpace(filament.CatalogEntryId) ? null : filament.CatalogEntryId.Trim();
        if (filament.CatalogEntryId is { } catalogEntryId
            && !await context.FilamentCatalogEntries.AnyAsync(e => e.Id == catalogEntryId && e.RemovedAt == null))
        {
            throw new BadRequestException("Unknown catalog entry.");
        }

        // Backward-compat: old clients send ColorHex only — normalize to Colors array
        if ((filament.Colors == null || filament.Colors.Count == 0) && !string.IsNullOrWhiteSpace(filament.ColorHex))
        {
            filament.Colors = new List<string> { filament.ColorHex };
            filament.ColorPattern ??= ColorPatternType.Solid;
            filament.FinishType ??= FilamentFinishType.Standard;
        }

        // Always keep ColorHex in sync with Colors[0]
        if (filament.Colors != null && filament.Colors.Count > 0)
        {
            filament.ColorHex = filament.Colors[0];
            filament.ColorPattern ??= ColorPatternType.Solid;
            filament.FinishType ??= FilamentFinishType.Standard;
        }

        var newFilament = mapper.Map<Filament>(filament);

        var materialCategory = await context.MaterialCategories.FirstOrDefaultAsync(f => f.Nickname == newFilament.MaterialCategoryNickname);

        if (materialCategory == null)
        {
            // Todo, throw error?
            materialCategory = await context.MaterialCategories.FirstOrDefaultAsync(f => f.Nickname == "filament");
        }

        newFilament.MaterialCategory = materialCategory!;

        UpdateFilamentMeasurements(newFilament);

        RequireConvertibleAdjustments(newFilament);

        foreach (var adjustment in newFilament.FilamentAdjustments!)
        {
            adjustment.CreatedById = userId;
            adjustment.UpdatedById = userId;

            UpdateFilamentAdjustmentMeasurements(adjustment, newFilament);
        }

        newFilament.CreatedById = userId;
        newFilament.UpdatedById = userId;
        newFilament.WorkspaceId = workspaceId;

        ReplaceTags(newFilament, tagUids);
        var readTags = ApplyTagReadings(newFilament, tagUids, filament.TagReadings);
        if (filament.CatalogEntryId is { } votedEntryId)
        {
            await CastSkuVotes(userId, votedEntryId, readTags);
        }

        // Reserved before the insert, so a create that then fails (a tag conflict) leaves a gap
        // rather than a number someone else could be given later. Gaps are harmless; reuse is not.
        newFilament.SpoolNumber = await ReserveSpoolNumberAsync(workspaceId, userId);

        context.Filaments.Add(newFilament);
        await SaveTaggedFilamentChanges(newFilament, tagUids);

        var filamentId = newFilament.Id;

        // Every cached view of the inventory is stale now, the Spoolman one (#177) included. The
        // MCP paths that call this invalidate again afterwards; that is harmless.
        cacheVersionService.InvalidateResourceCaches(userId, workspaceId);

        telemetry.TrackEvent("FilamentAdd");

        // Null-forgiven: the filament was just persisted, so the re-read always finds it.
        return (await GetFilamentById(filamentId))!;
    }

    private const string UnconvertibleAdjustmentMessage =
        "This material is missing the density/diameter needed to convert the adjustment to a weight.";

    /// <summary>
    /// What converting an adjustment to AmountMg depends on. Remaining-weight figures sum
    /// adjustments by AmountMg alone, so one that can't be converted would be saved and then
    /// silently count for nothing (#232). The MCP tool and the web app's create and update
    /// paths all ask <see cref="CanConvert"/> before saving one.
    /// </summary>
    private readonly record struct AdjustmentConversionInputs(double Density, double? DiameterMm, bool HasDiameter)
    {
        public static AdjustmentConversionInputs Of(Filament filament) =>
            new(filament.MaterialDensityGramPerCubicCm, filament.DiameterMm, filament.MaterialCategory.HasDiameter);

        /// <summary>
        /// Decided from the material, never from the converted row: UpdateFilamentAdjustmentMeasurements
        /// leaves a client-sent AmountMg in place when it can't convert, and a density of 0 converts
        /// any length or volume to 0 mg, which is a number but not a usable one.
        /// </summary>
        public bool CanConvert(FilamentAdjustment.SourceMeasurement source) => source switch
        {
            FilamentAdjustment.SourceMeasurement.Length => Density > 0 && HasDiameter && DiameterMm > 0,
            FilamentAdjustment.SourceMeasurement.Volume => Density > 0,
            // Weight, and anything the conversion itself treats as weight: AmountMg is the input.
            _ => true,
        };
    }

    /// <summary>
    /// A stored adjustment as it was before this update, to tell an untouched row from an edited one.
    /// </summary>
    private readonly record struct StoredAdjustment(
        FilamentAdjustment.SourceMeasurement Source, double? SourceValue, long? AmountMg, bool WasConvertible);

    /// <summary>The value the user entered: the field the adjustment's Source names.</summary>
    private static double? SourceValue(FilamentAdjustment adjustment) => adjustment.Source switch
    {
        FilamentAdjustment.SourceMeasurement.Length => adjustment.LengthInM,
        FilamentAdjustment.SourceMeasurement.Volume => adjustment.VolumeMl,
        _ => adjustment.AmountMg,
    };

    /// <summary>
    /// Rejects an adjustment that can't be converted to a weight, as the MCP tool does (#232).
    /// <para>
    /// An adjustment saved before this check, which already couldn't be converted, is let through
    /// when the request re-sends it unchanged (same id, source, entered value and AmountMg). The web app
    /// re-sends every adjustment on every save, so checking those would make each later edit of
    /// that spool fail, renaming it included, until the user found and deleted the row. It stays
    /// as uncounted as it was, and is converted on the save that supplies the missing density or
    /// diameter. A stored row that DID convert is checked like a new one, so clearing the diameter
    /// or switching to a category without one can't quietly stop it counting.
    /// </para>
    /// </summary>
    private static void RequireConvertibleAdjustments(
        Filament filament, IReadOnlyDictionary<Guid, StoredAdjustment>? stored = null)
    {
        var inputs = AdjustmentConversionInputs.Of(filament);
        foreach (var adjustment in filament.FilamentAdjustments ?? [])
        {
            if (inputs.CanConvert(adjustment.Source))
            {
                continue;
            }

            var untouchedLegacyRow = stored != null
                && stored.TryGetValue(adjustment.Id, out var before)
                && !before.WasConvertible
                && before.Source == adjustment.Source
                && before.SourceValue == SourceValue(adjustment)
                // AmountMg too: the conversion can't run on this row, so it keeps whatever weight
                // the request carries, and a weight the server never derived would then count.
                && before.AmountMg == adjustment.AmountMg;
            if (!untouchedLegacyRow)
            {
                throw new BadRequestException(UnconvertibleAdjustmentMessage);
            }
        }
    }

    /// <summary>
    /// Snapshots the stored adjustments before an edit, for <see cref="RequireConvertibleAdjustments"/>.
    /// </summary>
    private static Dictionary<Guid, StoredAdjustment> SnapshotAdjustments(Filament filament)
    {
        var inputs = AdjustmentConversionInputs.Of(filament);
        return (filament.FilamentAdjustments ?? []).ToDictionary(
            a => a.Id,
            a => new StoredAdjustment(a.Source, SourceValue(a), a.AmountMg, inputs.CanConvert(a.Source)));
    }

    /// <summary>
    /// Re-derives everything stored against the spool in a measure its density, diameter or
    /// category converts: every adjustment, and, when one of those inputs changed, every usage
    /// row that records the spool. Remaining weight sums AmountMg on both, so a row left at the
    /// old density would keep counting the old weight (#232 for adjustments). The web PUT and
    /// MCP update_material both call this, so the same edit gives the same remaining figure
    /// whichever client made it. Call after <see cref="RequireConvertibleAdjustments"/>; the
    /// caller saves.
    /// <para>
    /// Usage rows are loaded and converted in memory, not updated in SQL, so the conversion is
    /// the one <see cref="IPrintService.UpdateFilamentUsageWeights"/> runs on a print save
    /// (<see cref="DeriveUsageMeasurements"/>). A side recorded by weight keeps its AmountMg.
    /// The caller's InvalidateUserCache covers what reads them (summaries, analytics, the
    /// grouped feed).
    /// </para>
    /// </summary>
    private async Task RederiveFromMaterial(Filament filament, AdjustmentConversionInputs before, CancellationToken ct)
    {
        foreach (var adjustment in filament.FilamentAdjustments ?? [])
        {
            UpdateFilamentAdjustmentMeasurements(adjustment, filament);
        }

        if (AdjustmentConversionInputs.Of(filament) == before)
        {
            // Nothing a usage row's weight depends on changed, so skip the load.
            return;
        }

        var usageRows = await context.PrintFilament
            .Where(pf => pf.FilamentId == filament.Id)
            .ToListAsync(ct);
        foreach (var row in usageRows)
        {
            DeriveUsageMeasurements(row, filament);
        }
    }

    private void UpdateFilamentAdjustmentMeasurements(FilamentAdjustment adjustment, Filament filament)
    {
        // > 0, not >= 0: every conversion here divides or multiplies by the density, and 0 turns a
        // weight's volume into Infinity, which SQL Server's float column rejects. A weight keeps
        // its AmountMg; RequireConvertibleAdjustments has rejected any new Length or Volume row.
        if (filament is null || !(filament.MaterialDensityGramPerCubicCm > 0))
        {
            // Skip any filament that doesn't have the required properties to compute.
            return;
        }

        if (adjustment.Source == FilamentAdjustment.SourceMeasurement.Length)
        {
            if (filament.MaterialCategory.HasDiameter && !(filament.DiameterMm >= 0))
            {
                // A length needs the diameter this category tracks. Left as it came, which is
                // what this method has always done here; RequireConvertibleAdjustments has
                // already rejected any such row a request adds or edits (#232). Only the Length
                // branch needs a diameter for AmountMg: the Volume and Weight branches below
                // convert from the density alone and skip only the length.
                return;
            }

            if (adjustment.LengthInM.HasValue)
            {
                // The diameter test is what the Volume and Weight branches below already do.
                // Without it a material whose category tracks no diameter (resin, powder)
                // reaches DiameterMm.Value and throws. The else clears the derived fields
                // rather than leaving a stale value behind, matching those branches.
                if (filament.MaterialCategory.HasDiameter && filament.DiameterMm is { } diameterMm)
                {
                    adjustment.AmountMg = GetAmountMgFromLength(adjustment.LengthInM.Value, diameterMm, filament.MaterialDensityGramPerCubicCm);
                    adjustment.VolumeMl = GetVolumeInMlFromLengthM(adjustment.LengthInM.Value, diameterMm);
                }
                else
                {
                    adjustment.AmountMg = null;
                    adjustment.VolumeMl = null;
                }
            }
        }
        else if (adjustment.Source == FilamentAdjustment.SourceMeasurement.Volume)
        {
            if (adjustment.VolumeMl.HasValue)
            {
                adjustment.AmountMg = GetAmountMgFromVolume(adjustment.VolumeMl.Value, filament.MaterialDensityGramPerCubicCm);

                if (filament.MaterialCategory.HasDiameter && filament.DiameterMm is { } diameterMm)
                {
                    adjustment.LengthInM = GetLengthInMetersFromVolume(adjustment.VolumeMl.Value, diameterMm);
                }
                else
                {
                    adjustment.LengthInM = null;
                }
            }
        }
        else
        {

            if (adjustment.AmountMg.HasValue)
            {
                adjustment.VolumeMl = GetVolumeInMlFromAmount(adjustment.AmountMg.Value, filament.MaterialDensityGramPerCubicCm);

                if (filament.MaterialCategory.HasDiameter && filament.DiameterMm is { } diameterMm)
                {
                    adjustment.LengthInM = GetLengthInMetersFromAmount(adjustment.AmountMg.Value, diameterMm, filament.MaterialDensityGramPerCubicCm);
                }
                else
                {
                    adjustment.LengthInM = null;
                }
            }
        }
    }

    private void UpdateFilamentMeasurements(Filament filament)
    {
        // > 0 for the reason given in UpdateFilamentAdjustmentMeasurements: density 0 would derive
        // an Infinity volume from a nominal weight.
        if (filament is null || !(filament.MaterialDensityGramPerCubicCm > 0) || (filament.MaterialCategory.HasDiameter && (!filament.DiameterMm.HasValue || !(filament.DiameterMm >= 0))))
        {
            // Skip any filament that doesn't have the required properties to compute.
            return;
        }

        if (filament.Source == Filament.SourceMeasurement.Length)
        {
            if (filament.InitialNominalLengthM.HasValue)
            {
                // The diameter test is what the Volume and Weight branches below already do.
                // Without it a material whose category tracks no diameter (resin, powder)
                // reaches DiameterMm.Value and throws. The else clears the derived fields
                // rather than leaving a stale value behind, matching those branches.
                if (filament.MaterialCategory.HasDiameter && filament.DiameterMm is { } diameterMm)
                {
                    filament.InitialNominalWeightMg = GetAmountMgFromLength(filament.InitialNominalLengthM.Value, diameterMm, filament.MaterialDensityGramPerCubicCm);
                    filament.InitialNominalVolumeMl = GetVolumeInMlFromLengthM(filament.InitialNominalLengthM.Value, diameterMm);
                }
                else
                {
                    filament.InitialNominalWeightMg = null;
                    filament.InitialNominalVolumeMl = null;
                }
            }
        }
        else if (filament.Source == Filament.SourceMeasurement.Volume)
        {
            if (filament.InitialNominalVolumeMl.HasValue)
            {
                filament.InitialNominalWeightMg = GetAmountMgFromVolume(filament.InitialNominalVolumeMl.Value, filament.MaterialDensityGramPerCubicCm);

                if (filament.MaterialCategory.HasDiameter && filament.DiameterMm is { } diameterMm)
                {
                    filament.InitialNominalLengthM = GetLengthInMetersFromVolume(filament.InitialNominalVolumeMl.Value, diameterMm);
                }
                else
                {
                    filament.InitialNominalLengthM = null;
                }
            }
        }
        else
        {

            if (filament.InitialNominalWeightMg.HasValue)
            {
                filament.InitialNominalVolumeMl = GetVolumeInMlFromAmount(filament.InitialNominalWeightMg.Value, filament.MaterialDensityGramPerCubicCm);

                if (filament.MaterialCategory.HasDiameter && filament.DiameterMm is { } diameterMm)
                {
                    filament.InitialNominalLengthM = GetLengthInMetersFromAmount(filament.InitialNominalWeightMg.Value, diameterMm, filament.MaterialDensityGramPerCubicCm);
                }
                else
                {
                    filament.InitialNominalLengthM = null;
                }
            }
        }
    }

    public async Task<Filament> UpdateFilament(Guid id, FilamentDetailDto dto, long userId)
    {
        // Backward-compat: old clients send ColorHex only — normalize to Colors array
        if ((dto.Colors == null || dto.Colors.Count == 0) && !string.IsNullOrWhiteSpace(dto.ColorHex))
        {
            dto.Colors = new List<string> { dto.ColorHex };
            dto.ColorPattern = ColorPatternType.Solid;
            dto.FinishType = FilamentFinishType.Standard;
        }

        // Always keep ColorHex in sync with Colors[0]
        if (dto.Colors != null && dto.Colors.Count > 0)
        {
            dto.ColorHex = dto.Colors[0];
        }

        // Null keeps the tags (#147): clients that predate them send the whole filament without
        // the field, and must not wipe tags another client added.
        var tagUids = dto.TagUids is null ? null : NormalizeTagUids(dto.TagUids);
        ThrowIfTooManyTagReadings(dto.TagReadings);

        var existingFilament = await GetFilamentById(id);

        if (existingFilament == null)
        {
            throw new ArgumentNullException(nameof(id));
        }

        if (tagUids is not null)
        {
            // The spool's creator, not the caller: tags stay unique per creator in Phase 0, and an
            // Admin editing a Member's spool edits that Member's tags.
            await ThrowIfTagsHeldElsewhere(existingFilament.CreatedById, existingFilament.Id, tagUids);
        }

        // Taken before the map, which replaces the adjustment list with the request's when the
        // request sends one (#232); a null list keeps the stored rows (#248).
        var storedConversionInputs = AdjustmentConversionInputs.Of(existingFilament);
        var storedAdjustments = SnapshotAdjustments(existingFilament);
        var ownAdjustmentIds = ChildRows.IdsOf(existingFilament.FilamentAdjustments, a => a.Id);

        var updatedFilament = mapper.Map<FilamentDetailDto, Filament>(dto, existingFilament);

        // An adjustment id this spool does not have (another user's, or a stale one) is a new
        // adjustment of this spool, never an update of the row it names.
        ChildRows.AddUnowned(context, updatedFilament.FilamentAdjustments!, ownAdjustmentIds, a => a.Id, (a, id) =>
        {
            a.Id = id;
            a.FilamentId = updatedFilament.Id;
        });

        if (tagUids is not null)
        {
            ReplaceTags(updatedFilament, tagUids);
            ApplyTagReadings(updatedFilament, tagUids, dto.TagReadings);
        }

        var materialCategory = await context.MaterialCategories.FirstOrDefaultAsync(f => f.Nickname == updatedFilament.MaterialCategoryNickname);

        if (materialCategory == null)
        {
            // Todo, throw error?
            materialCategory = await context.MaterialCategories.FirstOrDefaultAsync(f => f.Nickname == "filament");
        }

        // Null-forgiven: the "filament" fallback lookup above can itself return null if that
        // seeded category is missing, which already threw here. The existing "Todo, throw
        // error?" comment marks the same gap; it is tracked in #57.
        updatedFilament.MaterialCategoryNickname = materialCategory!.Nickname;
        updatedFilament.MaterialCategory = materialCategory;

        UpdateFilamentMeasurements(updatedFilament);

        try
        {
            RequireConvertibleAdjustments(updatedFilament, storedAdjustments);
        }
        catch (BadRequestException)
        {
            // The map has already dirtied the tracked filament. Nothing else saves in this
            // request, but a rejected edit should leave nothing behind for one that did.
            context.ChangeTracker.Clear();
            throw;
        }

        foreach (var adjustment in updatedFilament.FilamentAdjustments!)
        {
            adjustment.CreatedById = userId;
            adjustment.UpdatedById = userId;
        }

        await RederiveFromMaterial(updatedFilament, storedConversionInputs, CancellationToken.None);

        // Set UpdatedByIds
        updatedFilament.UpdatedById = userId;

        context.Entry(updatedFilament).State = EntityState.Modified;

        try
        {
            await SaveTaggedFilamentChanges(updatedFilament, tagUids);
        }
        catch (DbUpdateConcurrencyException)
        {
            if (!FilamentExists(id))
            {
                throw new DoesNotExistException();
            }
            else
            {
                throw;
            }
        }

        cacheVersionService.InvalidateResourceCaches(userId, updatedFilament.WorkspaceId);
        if (updatedFilament.CreatedById != userId)
        {
            cacheVersionService.InvalidateUserCache(updatedFilament.CreatedById);
        }

        telemetry.TrackEvent("FilamentEdit");

        return updatedFilament;
    }

    public async Task<string[]> GetFilamentStorageLocations(long workspaceId)
    {
        return await context.Filaments
            .InWorkspace(workspaceId)
            .Where(f => f.StorageLocation != null && f.StorageLocation != "")
            .Select(f => f.StorageLocation!)
            .Distinct()
            .OrderBy(s => s)
            .ToArrayAsync();
    }

    public async Task<string[]> GetFilamentPurchaseLocations(long workspaceId)
    {
        return await context.Filaments
            .InWorkspace(workspaceId)
            .Where(f => f.PurchaseLocation != null && f.PurchaseLocation != "")
            .Select(f => f.PurchaseLocation!)
            .Distinct()
            .OrderBy(s => s)
            .ToArrayAsync();
    }

    public async Task<string[]> GetFilamentBrands(long workspaceId)
    {
        return await context.Filaments
            .InWorkspace(workspaceId)
            .Where(f => f.Brand != null && f.Brand != "")
            .Select(f => f.Brand!)
            .Distinct()
            .OrderBy(s => s)
            .ToArrayAsync();
    }

    public Task<bool> CanUseFilament(WorkspaceCaller caller, long? workspaceId, Guid filamentId) =>
        CanUseAllFilaments(caller, workspaceId, [filamentId]);

    public async Task<bool> CanUseAllFilaments(WorkspaceCaller caller, long? workspaceId, IReadOnlyCollection<Guid> filamentIds)
    {
        var ids = filamentIds.Distinct().ToList();
        if (ids.Count == 0) return true;

        // A spool links to a print or a printer only inside its own workspace (spec section 4), and
        // only for a caller whose role there may use spools.
        if (!workspaceAccess.Can(caller, workspaceId, WorkspaceAction.UseSpool))
        {
            return false;
        }

        var inWorkspace = await context.Filaments
            .CountAsync(f => ids.Contains(f.Id) && f.WorkspaceId == workspaceId);

        return inWorkspace == ids.Count;
    }

    /// <summary>
    /// Delete a Filament if that filament isn't in use by a print.
    /// </summary>
    /// <param name="filamentId"></param>
    /// <returns></returns>
    public async Task DeleteFilament(Guid filamentId)
    {
        var filament = await GetFilamentById(filamentId);
        if (filament == null)
        {
            return;
        }

        // Check if any filament is being used. A usage row on a print in another workspace does not
        // count (SpoolOwnership.UsageRowCounts): nobody who can see the spool can see or remove that
        // print, so it would keep the spool forever. It is detached instead and keeps its amount,
        // with no spool.
        if (filament.PrintFilaments!.Any(SpoolOwnership.Counts))
        {
            throw new FilamentIsInUseException();
        }

        foreach (var foreignRow in filament.PrintFilaments!)
        {
            foreignRow.FilamentId = null;
            foreignRow.Filament = null;
        }

        // Remove any adjustments
        if (filament.FilamentAdjustments!.Any())
        {
            context.FilamentAdjustments.RemoveRange(filament.FilamentAdjustments!);
        }

        // Images must go before the filament row: the FilamentImage -> File FKs are Restrict,
        // so leaving them would either block this delete or orphan every blob.
        var images = await context.FilamentImages
            .Include(fi => fi.File)
            .Include(fi => fi.ThumbnailFile)
            .Where(fi => fi.FilamentId == filamentId)
            .ToListAsync();

        var blobNames = images
            .SelectMany(fi => new[] { fi.File?.Path, fi.ThumbnailFile?.Path })
            .Where(path => path is not null)
            .Select(path => Path.GetFileName(path)!)
            .ToList();

        context.FilamentImages.RemoveRange(images);
        context.Files.RemoveRange(images
            .SelectMany(fi => new[] { fi.File, fi.ThumbnailFile })
            .Where(file => file is not null)
            .Select(file => file!));

        context.Filaments.Remove(filament);
        await context.SaveChangesAsync();

        // Blobs LAST, matching FilamentImageService.DeleteImageAsync: this ordering fails
        // toward an orphaned blob rather than a row pointing at destroyed bytes.
        foreach (var name in blobNames)
            await blobStorage.DeleteBlobAsync(BlobContainers.FilamentImages, name);

        cacheVersionService.InvalidateResourceCaches(filament.CreatedById, filament.WorkspaceId);

        telemetry.TrackEvent("FilamentDelete");

        return;
    }

    public bool FilamentExists(Guid id)
    {
        return context.Filaments.Any(f => f.Id == id);
    }

}
