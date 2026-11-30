using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PrintLogApi.Models;

/// <summary>Community totals and percentile breakpoints for one year, computed from the stored <see cref="YearRecap"/> rows.</summary>
public class YearRecapCommunity
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Year { get; set; }

    /// <summary>Serialized <c>YearRecapCommunityStats</c>.</summary>
    public string StatsJson { get; set; } = null!;

    public int EligibleUsers { get; set; }

    public DateTimeOffset ComputedAt { get; set; }

    /// <summary>True once every zone's year has ended (Jan 1 12:00 UTC of the next year).</summary>
    public bool IsFinal { get; set; }
}
