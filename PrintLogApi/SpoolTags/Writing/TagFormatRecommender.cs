using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace PrintLogApi.SpoolTags.Writing;

/// <summary>The tag format to preselect for a user: Anycubic ACE for an ACE owner, OpenSpool for everyone else.</summary>
public sealed partial class TagFormatRecommender(PrintLogContext db)
{
    /// <summary>Printer catalog models that work with an ACE or ACE Pro.</summary>
    private static readonly HashSet<string> AceModels =
    [
        "anycubic-kobra-3", "anycubic-kobra-3-v2", "anycubic-kobra-3-v2-ace-pro", "anycubic-kobra-3-max",
        "anycubic-kobra-3-max-v2", "anycubic-kobra-s1", "anycubic-kobra-s1-max",
    ];

    [GeneratedRegex(@"kobra\s*-?\s*(3|s1)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AceModelName();

    public async Task<string> RecommendAsync(long userId, CancellationToken ct)
    {
        var printers = await db.Printers
            .AsNoTracking()
            .Where(p => p.UserId == userId && p.IsActive)
            .Select(p => new { p.CatalogModelId, p.Make, p.Model })
            .ToListAsync(ct);

        return printers.Any(p => IsAce(p.CatalogModelId, p.Make, p.Model))
            ? AnycubicAceEncoder.FormatName
            : OpenSpoolEncoder.FormatName;
    }

    /// <summary>The catalog model decides when there is one; otherwise the typed make and model.</summary>
    public static bool IsAce(string? catalogModelId, string? make, string? model)
    {
        if (!string.IsNullOrEmpty(catalogModelId))
        {
            return AceModels.Contains(catalogModelId);
        }

        return make?.Contains("anycubic", StringComparison.OrdinalIgnoreCase) == true
            && model is not null
            && AceModelName().IsMatch(model);
    }
}
