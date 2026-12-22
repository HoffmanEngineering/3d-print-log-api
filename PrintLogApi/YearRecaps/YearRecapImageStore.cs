using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;
using PrintLogApi.Services;

namespace PrintLogApi.YearRecaps;

/// <summary>
/// Share images, rendered on first request and kept in blob storage (spec §9). The blob name
/// carries the recap's <see cref="YearRecap.Version"/> and a hash of every other input the image
/// shows (the renderer's layout version, display name, the photo used), so a featured print made
/// private, a renamed user, or a change to the drawn text gets a new image instead of the cached one. The public variant loads a photo only when the
/// print is Public.
/// </summary>
public sealed class YearRecapImageStore(
    PrintLogContext db,
    IBlobStorageService blobs,
    YearRecapService recaps,
    ILogger<YearRecapImageStore> logger)
{
    /// <summary>Holds <c>{userId}/{year}/{kind}-{Version}-{hash}[-public].{png|jpg}</c>. Emptied per user by account deletion.</summary>
    public const string Container = "year-recaps";

    public static string ContentType(RecapImageKind kind) => kind == RecapImageKind.Story ? "image/png" : "image/jpeg";

    public async Task<Stream> GetOrCreateAsync(YearRecap recap, RecapImageKind kind, bool forPublic, CancellationToken ct)
    {
        var stats = YearRecapJson.ReadStats(recap.StatsJson);
        var displayName = await db.Users.AsNoTracking().Where(u => u.Id == recap.UserId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct);
        displayName = string.IsNullOrWhiteSpace(displayName) ? PublicYearRecapService.UnnamedMaker : displayName.Trim();

        var zone = await recaps.ZoneAsync(recap.UserId, ct);
        var featured = await recaps.FeaturedAsync(recap, zone, forPublic, ct);
        var photoPath = featured?.ImageId is { } imageId ? await PhotoPathAsync(imageId, ct) : null;

        var name = BlobName(recap, kind, forPublic, $"{YearRecapImageRenderer.LayoutVersion}\n{displayName}\n{photoPath}");
        var cached = await blobs.OpenReadAsync(Container, name, seekable: false, ct);
        if (cached is not null)
        {
            return cached.Content;
        }

        var model = new RecapImageModel(
            displayName,
            recap.Year,
            recap.PersonaKey,
            PersonaRules.Title(recap.PersonaKey, stats?.TopMaterial?.Label),
            stats?.PrintCount ?? 0,
            stats?.PrintHours ?? 0,
            stats?.FilamentMeters ?? 0,
            stats?.Palette ?? [],
            photoPath is null ? null : await ReadPhotoAsync(photoPath, ct));
        var bytes = YearRecapImageRenderer.Render(model, kind);

        try
        {
            using var upload = new MemoryStream(bytes, writable: false);
            await blobs.UploadAsync(Container, name, upload);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Serving the image matters more than caching it: the next request renders again.
            logger.LogWarning(ex, "Could not cache year recap image {BlobName}", name);
        }

        return new MemoryStream(bytes, writable: false);
    }

    internal static string BlobName(YearRecap recap, RecapImageKind kind, bool forPublic, string inputs)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(inputs)))[..12];
        var ext = kind == RecapImageKind.Story ? "png" : "jpg";
        var suffix = forPublic ? "-public" : "";
        return $"{recap.UserId}/{recap.Year}/{kind.ToString().ToLowerInvariant()}-{recap.Version}-{hash}{suffix}.{ext}";
    }

    /// <summary>The image's social derivative (about 1200 px) when it has one, else the original.</summary>
    private Task<string?> PhotoPathAsync(int imageId, CancellationToken ct)
        => db.PrintImages.AsNoTracking()
            .Where(i => i.Id == imageId)
            .Select(i => i.SocialFile != null && i.SocialFile.Path != null ? i.SocialFile.Path : i.File.Path)
            .SingleOrDefaultAsync(ct);

    private async Task<byte[]?> ReadPhotoAsync(string path, CancellationToken ct)
    {
        var blobName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(blobName))
        {
            return null;
        }

        var content = await blobs.OpenReadAsync(BlobContainers.PrintImages, blobName, seekable: false, ct);
        if (content is null)
        {
            return null;
        }

        await using var stream = content.Content;
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }
}
