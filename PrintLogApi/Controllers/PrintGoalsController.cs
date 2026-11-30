using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PrintLogApi.Extensions;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.YearRecaps;
using PrintLogApi.YearRecaps;

namespace PrintLogApi.Controllers;

/// <summary>
/// Yearly print goals: at most one each for prints, hours and success rate, with year-to-date
/// progress.
/// </summary>
[Route("api/PrintGoals")]
[ApiController]
[Authorize]
public class PrintGoalsController(PrintGoalService goals, TimeProvider timeProvider) : ControllerBase
{
    /// <summary>Get the current user's goals for a year, each with its year-to-date value.</summary>
    /// <param name="year">The calendar year, in the user's time zone.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The goals (possibly none).</response>
    /// <response code="401">Returned if the user is not authenticated.</response>
    [HttpGet("{year:int}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<IReadOnlyList<PrintGoalDto>>> Get(int year, CancellationToken ct)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Unauthorized();
        }

        return Ok(await goals.ProgressAsync(userId, year, timeProvider.GetUtcNow(), ct));
    }

    /// <summary>
    /// Set the goal for one metric, replacing any existing one. The year must be the current or
    /// next year. Prints and Hours: 1 to 100,000; SuccessRate: 1 to 100 (percent).
    /// </summary>
    /// <param name="year">The calendar year, in the user's time zone.</param>
    /// <param name="request">The metric and target.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">All of the user's goals for the year, with progress.</response>
    /// <response code="400">The year, metric or target is out of range.</response>
    /// <response code="401">Returned if the user is not authenticated.</response>
    [HttpPut("{year:int}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<IReadOnlyList<PrintGoalDto>>> Put(int year, [FromBody] PutPrintGoalRequest request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Unauthorized();
        }

        var now = timeProvider.GetUtcNow();
        if (await goals.ValidateAsync(userId, year, request.Metric, request.Target, now, ct) is { } error)
        {
            return BadRequest(error);
        }

        await goals.UpsertAsync(userId, year, request.Metric!.Value, decimal.Round(request.Target!.Value, 2), now, ct);
        return Ok(await goals.ProgressAsync(userId, year, now, ct));
    }

    /// <summary>Remove the goal for one metric. Removing a goal that does not exist succeeds.</summary>
    /// <param name="year">The calendar year.</param>
    /// <param name="metric">The metric: Prints (1), Hours (2) or SuccessRate (3).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">Removed.</response>
    /// <response code="401">Returned if the user is not authenticated.</response>
    [HttpDelete("{year:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Delete(int year, [FromQuery] PrintGoalMetric metric, CancellationToken ct)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Unauthorized();
        }

        await goals.DeleteAsync(userId, year, metric, ct);
        return NoContent();
    }
}
