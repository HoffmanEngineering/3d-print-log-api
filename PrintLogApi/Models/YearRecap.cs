using System.ComponentModel.DataAnnotations;

namespace PrintLogApi.Models;

/// <summary>
/// One user's year recap ("Sliced") snapshot for one calendar year (their local year, measured on
/// <c>Print.StartDate</c>). Written by <c>YearRecapJob</c> nightly and, for a first visit, on
/// request; everything that shows a recap (page, images, email) reads this row and never computes
/// across users at request time.
/// </summary>
public class YearRecap
{
    public long UserId { get; set; }
    public User User { get; set; } = null!;

    public int Year { get; set; }

    /// <summary>Serialized <c>YearRecapStats</c>, which carries its own <c>SchemaVersion</c>.</summary>
    public string StatsJson { get; set; } = null!;

    [MaxLength(40)]
    public string PersonaKey { get; set; } = null!;

    /// <summary>The user's pick for "print of the year"; null means the default (longest successful print with an image).</summary>
    public long? FeaturedPrintId { get; set; }

    /// <summary>Random and URL-safe, generated on first publish and kept when the recap is made private again.</summary>
    [MaxLength(16)]
    public string? PublicSlug { get; set; }

    public bool IsPublic { get; set; }

    /// <summary>Set three days after the user's local year has ended; the job never rewrites the stats after that.</summary>
    public bool IsFinal { get; set; }

    /// <summary>
    /// The user no longer has a recap (every print of the year deleted), but the row was published,
    /// so it is kept to hold <see cref="PublicSlug"/> and the user's choices. Hidden everywhere
    /// (page, public link, email, community totals) until a later computation finds prints again.
    /// </summary>
    public bool IsWithdrawn { get; set; }

    public DateTimeOffset ComputedAt { get; set; }

    /// <summary>Bumped on every stats, persona or featured-print change. The share images' <c>?v=</c>.</summary>
    public int Version { get; set; }
}
