using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using PrintLogApi.Extensions;
using PrintLogApi.Models.DTOs.Seo;
using PrintLogApi.Models.DTOs.YearRecaps;
using PrintLogApi.YearRecaps;

namespace PrintLogApi.Controllers;

/// <summary>
/// The year recap ("Sliced"): the signed-in user's yearly recap, its print of the year and its public toggle,
/// and (anonymously) the recaps their owners made public.
/// </summary>
[Route("api/YearRecaps")]
[ApiController]
[Authorize]
public class YearRecapsController(
    YearRecapService recaps,
    PublicYearRecapService publicRecaps,
    YearRecapImageStore images,
    TimeProvider timeProvider,
    IConfiguration configuration) : ControllerBase
{
    /// <summary>How long a shared cache may keep a public recap or its metadata: the bound on how long one made private stays visible there.</summary>
    public static readonly TimeSpan PublicMaxAge = TimeSpan.FromMinutes(5);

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

    /// <summary>
    /// Get a recap its owner made public. Shows no cost, notes, printer names or private prints.
    /// </summary>
    /// <param name="slug">The public link's slug.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The public recap.</response>
    /// <response code="404">No public recap has that slug (missing and private look the same).</response>
    [HttpGet("public/{slug}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PublicYearRecapDto>> GetPublic(string slug, CancellationToken ct)
        => PublicResponse(await publicRecaps.GetAsync(slug, ct));

    /// <summary>
    /// Get search and link-preview metadata for a public recap, in the shape of the other
    /// <c>/seo</c> endpoints (type <c>recap</c>).
    /// </summary>
    /// <param name="slug">The public link's slug.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The page metadata.</response>
    /// <response code="404">No public recap has that slug (missing and private look the same).</response>
    [HttpGet("public/{slug}/seo")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SeoMetadataDto>> GetPublicSeo(string slug, CancellationToken ct)
        => PublicResponse(await publicRecaps.SeoAsync(slug, ApiBaseUrl(), ct));

    /// <summary>
    /// Get the current user's 1080×1920 story image (PNG): persona, headline stats, palette and the
    /// print of the year whatever its visibility. Rendered on first request, then cached.
    /// </summary>
    /// <param name="year">The calendar year, in the user's time zone.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The PNG.</response>
    /// <response code="401">Returned if the user is not authenticated.</response>
    /// <response code="404">The user has no recap for that year.</response>
    [HttpGet("{year:int}/story-image")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [MediaEndpoint]
    public async Task<IActionResult> GetStoryImage(int year, CancellationToken ct)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Unauthorized();
        }

        if (await recaps.LoadOrComputeAsync(userId, year, timeProvider.GetUtcNow(), ct) is not { } recap)
        {
            return NotFound();
        }

        var image = await images.GetOrCreateAsync(recap, RecapImageKind.Story, forPublic: false, ct);
        Response.GetTypedHeaders().CacheControl = new CacheControlHeaderValue { Private = true, MaxAge = PublicMaxAge };
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(image, YearRecapImageStore.ContentType(RecapImageKind.Story), $"{year}-in-prints.png");
    }

    /// <summary>
    /// Get the 1200×630 link-preview image (JPEG) of a public recap. Shows the print of the year
    /// only when that print is Public. The <c>?v=</c> from <c>/seo</c> busts preview caches and is
    /// otherwise ignored.
    /// </summary>
    /// <param name="slug">The public link's slug.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The JPEG.</response>
    /// <response code="404">No public recap has that slug (missing and private look the same).</response>
    [HttpGet("public/{slug}/social-image")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [MediaEndpoint]
    public async Task<IActionResult> GetSocialImage(string slug, CancellationToken ct)
    {
        if (await publicRecaps.FindAsync(slug, ct) is not { } recap)
        {
            return NotFound();
        }

        var image = await images.GetOrCreateAsync(recap.Row, RecapImageKind.Social, forPublic: true, ct);
        // The hour bounds how long a recap made private stays in shared caches, as for print images.
        Response.GetTypedHeaders().CacheControl = new CacheControlHeaderValue { Public = true, MaxAge = ImageFileResult.SharedMaxAge };
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(image, YearRecapImageStore.ContentType(RecapImageKind.Social));
    }

    private ActionResult<T> PublicResponse<T>(T? body)
        where T : class
    {
        if (body is null)
        {
            return NotFound();
        }

        // Public data only, identical for every caller, so a shared cache may keep it.
        Response.GetTypedHeaders().CacheControl = new CacheControlHeaderValue { Public = true, MaxAge = PublicMaxAge };
        return body;
    }

    /// <summary><c>Seo:ApiBaseUrl</c>, else the request's origin, as <c>SeoController</c> does.</summary>
    private string ApiBaseUrl()
    {
        var configured = configuration["Seo:ApiBaseUrl"];
        return string.IsNullOrWhiteSpace(configured)
            ? $"{Request.Scheme}://{Request.Host}"
            : configured.TrimEnd('/');
    }
}
