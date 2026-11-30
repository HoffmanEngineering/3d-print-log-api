namespace PrintLogApi.Models.DTOs.YearRecaps;

/// <summary>
/// One goal with its year-to-date value. <see cref="Current"/> is a print count, hours, or a
/// success rate in percent, matching <see cref="Metric"/>.
/// </summary>
public sealed record PrintGoalDto(PrintGoalMetric Metric, decimal Target, double Current);

public class PutPrintGoalRequest
{
    public PrintGoalMetric? Metric { get; set; }

    /// <summary>Prints and Hours: 1 to 100,000. SuccessRate: 1 to 100 (percent).</summary>
    public decimal? Target { get; set; }
}
