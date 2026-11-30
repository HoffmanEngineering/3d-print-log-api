using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PrintLogApi.Extensions;
using PrintLogApi.Models.DTOs.YearRecaps;
using PrintLogApi.YearRecaps;

namespace PrintLogApi.Controllers;

/// <summary>
/// Year in Prints: the signed-in user's yearly recap, its print of the year and its public toggle.
/// </summary>
[Route("api/YearRecaps")]
[ApiController]
[Authorize]
public class YearRecapsController(YearRecapService recaps) : ControllerBase
{
    /// <summary>
    /// Get the current user's recap for a year. Computed on the first visit if the nightly
    /// snapshot has not reached the user yet; percentiles appear after the next nightly run.
    /// </summary>
    /// <param name="year">The calendar year, in the user's time zone.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The recap.</response>
    /// <response code="401">Returned if the user is not authenticated.</response>
    /// <response code="404">The user logged no print in that year.</response>
    [HttpGet("{year:int}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<YearRecapDto>> Get(int year, CancellationToken ct)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Unauthorized();
        }

        return await recaps.GetAsync(userId, year, ct) is { } recap ? Ok(recap) : NotFound();
    }

    /// <summary>
    /// Choose the print of the year, or send null to go back to the default (the longest
    /// successful print with a photo).
    /// </summary>
    /// <param name="year">The calendar year, in the user's time zone.</param>
    /// <param name="request">The print id, or null.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">Saved.</response>
    /// <response code="400">The print is not one of the user's prints from that year.</response>
    /// <response code="401">Returned if the user is not authenticated.</response>
    /// <response code="404">The user has no recap for that year.</response>
    [HttpPut("{year:int}/featured-print")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetFeaturedPrint(int year, [FromBody] SetFeaturedPrintRequest request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Unauthorized();
        }

        return await recaps.SetFeaturedPrintAsync(userId, year, request.PrintId, ct) switch
        {
            FeaturedPrintResult.Updated => NoContent(),
            FeaturedPrintResult.Invalid => BadRequest("The print must be one of your prints from that year."),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Make the recap public or private. The link is created on first publish and kept, so
    /// publishing again restores the same link.
    /// </summary>
    /// <param name="year">The calendar year, in the user's time zone.</param>
    /// <param name="request">Whether the recap is public.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The public URL while public, else null.</response>
    /// <response code="401">Returned if the user is not authenticated.</response>
    /// <response code="404">The user has no recap for that year.</response>
    [HttpPut("{year:int}/visibility")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RecapVisibilityDto>> SetVisibility(int year, [FromBody] SetRecapVisibilityRequest request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Unauthorized();
        }

        return await recaps.SetVisibilityAsync(userId, year, request.IsPublic, ct) is { } result ? Ok(result) : NotFound();
    }
}
