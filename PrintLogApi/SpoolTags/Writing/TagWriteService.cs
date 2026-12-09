using Microsoft.EntityFrameworkCore;
using PrintLogApi.Exceptions;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.SpoolTags;
using PrintLogApi.Services;
using PrintLogApi.SpoolTags.Decoding;

namespace PrintLogApi.SpoolTags.Writing;

/// <summary>Thrown when a tag write is refused. <see cref="Code"/> is a <see cref="TagWriteRefusal"/> code.</summary>
public sealed class TagWriteRefusedException(string code)
    : Exception(TagWriteRefusal.Message(code))
{
    public string Code { get; } = code;
}

/// <summary>
/// Writing a spool's tag in three steps: the formats it can be written in, the pages for the tag
/// under the phone, and linking that tag to the spool once it reads back as written. The caller
/// has already checked that the user owns the spool.
/// </summary>
public sealed class TagWriteService(
    PrintLogContext db,
    IEnumerable<ITagEncoder> encoders,
    TagWriteGuard guard,
    TagDecoderRegistry registry,
    TagFormatRecommender recommender,
    ICacheVersionService cacheVersionService)
{
    private readonly ITagEncoder[] _encoders = encoders.ToArray();

    public async Task<TagWriteOptionsDto> OptionsAsync(long userId, Guid filamentId, CancellationToken ct)
    {
        var spool = await LoadAsync(filamentId, ct);
        var built = TagWriteInputBuilder.Build(spool, spool.CatalogEntry);

        return new TagWriteOptionsDto
        {
            RecommendedFormat = await recommender.RecommendAsync(userId, ct),
            Formats = _encoders.Select(e => built.Input is { } input
                    ? new TagWriteFormatDto
                    {
                        Format = e.Format,
                        Label = e.Label,
                        Reading = e.Preview(input),
                        Defaulted = [.. input.Defaulted],
                        Notes = [.. e.Notes],
                    }
                    : new TagWriteFormatDto
                    {
                        Format = e.Format,
                        Label = e.Label,
                        Notes = [.. e.Notes],
                        Refusal = built.Refusal,
                        RefusalMessage = TagWriteRefusal.Message(built.Refusal!),
                    })
                .ToList(),
        };
    }

    /// <exception cref="BadRequestException">The UID or memory is malformed.</exception>
    /// <exception cref="TagWriteRefusedException">The tag must not, or cannot, be written.</exception>
    /// <exception cref="TagUidConflictException">
    /// Another of the user's spools holds the tag. Checked before writing, so the tag never
    /// carries one spool's details while it is linked to another.
    /// </exception>
    public async Task<TagWritePlanDto> PrepareAsync(long userId, Guid filamentId, TagWriteRequest request, CancellationToken ct)
    {
        var encoder = Encoder(request.Format);
        var uid = TagUid.Normalize(request.Uid) ?? throw new BadRequestException("The tag UID must be hex bytes.");
        var memory = TagMemory.Parse(request.Memory);

        if (guard.Check(uid, memory, request.OverwriteUnknown) is { } refusal)
        {
            throw new TagWriteRefusedException(refusal);
        }

        await ThrowIfHeldElsewhereAsync(userId, filamentId, uid, ct);

        var spool = await LoadAsync(filamentId, ct);
        var built = TagWriteInputBuilder.Build(spool, spool.CatalogEntry);
        if (built.Input is not { } input)
        {
            throw new TagWriteRefusedException(built.Refusal!);
        }

        // The guard has seen Type 2 memory, so memory is not null here.
        var result = encoder.Encode(input, memory!);
        if (result.Pages is not { } pages)
        {
            throw new TagWriteRefusedException(result.Refusal!);
        }

        return new TagWritePlanDto
        {
            Format = encoder.Format,
            Uid = uid,
            Pages = pages.Select(p => new TagPageDto { Page = p.Page, Data = Convert.ToHexString(p.Data) }).ToList(),
        };
    }

    private async Task ThrowIfHeldElsewhereAsync(long userId, Guid filamentId, string uid, CancellationToken ct)
    {
        var holder = await db.FilamentTags
            .Where(t => t.UserId == userId && t.Uid == uid && t.FilamentId != filamentId)
            .Select(t => new { t.FilamentId, t.Filament.DisplayName })
            .FirstOrDefaultAsync(ct);
        if (holder is not null)
        {
            throw new TagUidConflictException(uid, holder.FilamentId, holder.DisplayName);
        }
    }

    /// <summary>Links the written tag to the spool once its read-back decodes as the format written.</summary>
    /// <exception cref="BadRequestException">The UID or memory is malformed, or the spool is at its tag cap.</exception>
    /// <exception cref="TagWriteRefusedException">The read-back is not the format written (<see cref="TagWriteRefusal.VerifyFailed"/>).</exception>
    /// <exception cref="TagUidConflictException">Another of the user's spools holds the tag.</exception>
    public async Task<FilamentTagDetailDto> ConfirmAsync(long userId, Guid filamentId, TagWriteConfirmRequest request, CancellationToken ct)
    {
        var encoder = Encoder(request.Format);
        var uid = TagUid.Normalize(request.Uid) ?? throw new BadRequestException("The tag UID must be hex bytes.");
        var memory = TagMemory.Parse(request.Memory) ?? throw new BadRequestException("The tag memory read back after writing is required.");

        var result = registry.Decode(uid, memory);
        if (result is not { Outcome: TagDecodeOutcome.Decoded, Reading: { } reading } || result.DetectedFormat != encoder.Format)
        {
            throw new TagWriteRefusedException(TagWriteRefusal.VerifyFailed);
        }

        await ThrowIfHeldElsewhereAsync(userId, filamentId, uid, ct);

        var spool = await LoadAsync(filamentId, ct);
        var tag = spool.Tags.FirstOrDefault(t => t.Uid == uid);
        if (tag is null)
        {
            if (spool.Tags.Count >= TagUid.MaxPerFilament)
            {
                throw new BadRequestException($"A spool can carry at most {TagUid.MaxPerFilament} tags.");
            }

            tag = new FilamentTag { Uid = uid, UserId = spool.CreatedById, CreatedDate = DateTime.UtcNow };
            spool.Tags.Add(tag);
        }

        tag.Format = encoder.Format;
        tag.DecoderVersion = reading.DecoderVersion;
        tag.LastReadAt = DateTime.UtcNow;

        // Over the size cap: keep what the tag had rather than store a cut reading.
        if (TagReadingJson.Serialize(reading) is { } json)
        {
            tag.DecodedJson = json;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
        {
            // Lost a race on the (UserId, Uid) index: report the spool that won it.
            var winner = await db.FilamentTags
                .AsNoTracking()
                .Where(t => t.UserId == userId && t.Uid == uid && t.FilamentId != filamentId)
                .Select(t => new { t.FilamentId, t.Filament.DisplayName })
                .FirstOrDefaultAsync(ct);
            if (winner is not null)
            {
                throw new TagUidConflictException(uid, winner.FilamentId, winner.DisplayName, ex);
            }

            throw;
        }

        cacheVersionService.InvalidateUserCache(userId);

        return new FilamentTagDetailDto { Uid = uid, Format = tag.Format, Reading = reading, LastReadAt = tag.LastReadAt };
    }

    private ITagEncoder Encoder(string? format)
    {
        return _encoders.FirstOrDefault(e => string.Equals(e.Format, format?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new TagWriteRefusedException(TagWriteRefusal.UnknownFormat);
    }

    private async Task<Filament> LoadAsync(Guid filamentId, CancellationToken ct)
    {
        return await db.Filaments
            .Include(f => f.CatalogEntry)
            .Include(f => f.Tags)
            .SingleOrDefaultAsync(f => f.Id == filamentId, ct)
            ?? throw new DoesNotExistException();
    }
}
