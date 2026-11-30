using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PrintLogApi.Models;

public enum PrintGoalMetric
{
    Prints = 1,
    Hours = 2,
    SuccessRate = 3,
}

/// <summary>A user's target for one metric in one year. At most one per metric per year.</summary>
public class PrintGoal
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    public long UserId { get; set; }
    public User User { get; set; } = null!;

    public int Year { get; set; }

    public PrintGoalMetric Metric { get; set; }

    public decimal Target { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
