using AutoMapper;
using AutoMapper.QueryableExtensions;
using Microsoft.ApplicationInsights;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Authentication.Devices;
using PrintLogApi.Extensions;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.UserSetting;

namespace PrintLogApi.Controllers;

/// <summary>
/// Manage the currently authenticated user's list of settings. User Settings are used throughout the application to
/// store preferences, last selected printers, etc.
/// </summary>
[Route("api/Users/me/user-settings")]
[ApiController]
[Authorize]
public class UserSettingsController(
    PrintLogContext context,
    IMapper mapper,
    Services.ICacheVersionService cacheVersionService,
    TelemetryClient telemetry) : ControllerBase
{
    /// <summary>
    /// Returns the list of the current user's UserSettings.
    /// </summary>
    /// <returns></returns>
    [DeviceAccess]
    [HttpGet]
    public async Task<ActionResult<IEnumerable<UserSettingDto>>> GetCurrentUsersSettings()
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var settings = await context.UserSettings
            .Where(u => u.UserId == userId)
            .AsNoTracking()
            .ProjectTo<UserSettingDto>(mapper.ConfigurationProvider)
            .ToListAsync();

        return settings;
    }

    /// <summary>
    /// Update an existing user setting.
    /// </summary>
    /// <param name="updateSettingDto">The details of the user setting to update.</param>
    /// <returns></returns>
    [HttpPut]
    public async Task<ActionResult<UserSettingDto>> UpdateUserSetting([FromBody] UpdateUserSettingDto updateSettingDto)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var existingSetting = await context.UserSettings
            .Where(setting => setting.Id == updateSettingDto.Id && setting.UserId == userId)
            .SingleOrDefaultAsync();

        if (existingSetting == null)
        {
            return NotFound();
        }

        existingSetting = mapper.Map(updateSettingDto, existingSetting);

        context.Entry(existingSetting).State = EntityState.Modified;

        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            if (!UserSettingExists(updateSettingDto.Id))
            {
                return NotFound();
            }
            else
            {
                throw;
            }
        }

        // Analytics costs are derived from settings (currency, default material price,
        // electricity rate and wattage), so a settings change makes any cached aggregate
        // wrong. Without this the user edits their kWh rate and the cost tile keeps the
        // old figure for up to the cache TTL.
        InvalidateCachedFigures(userId.Value, existingSetting);
        TrackSettingChanged(existingSetting);

        return mapper.Map<UserSettingDto>(existingSetting);
    }

    /// <summary>
    /// Save a new user setting.
    /// </summary>
    /// <param name="newSettingDto"></param>
    /// <returns></returns>
    [HttpPost]
    public async Task<ActionResult<UserSettingDto>> CreateUserSetting([FromBody] AddUserSettingDto newSettingDto)
    {
        var userId = User.GetUserId();
        if (!userId.HasValue)
        {
            return Unauthorized();
        }

        var existingSetting = await context.UserSettings
            .Where(setting => setting.UserSettingTypeId == newSettingDto.UserSettingTypeId && setting.UserId == userId)
            .SingleOrDefaultAsync();

        if (existingSetting != null)
        {
            return BadRequest("UserSetting for this SettingTypeId already exists.");
        }

        var newSetting = mapper.Map<UserSetting>(newSettingDto);

        newSetting.UserId = userId.Value;
        newSetting.CreatedById = userId.Value;
        newSetting.UpdatedById = userId.Value;


        context.UserSettings.Add(newSetting);

        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Lost an insert race with a concurrent request for the same
            // (UserId, UserSettingTypeId). Before IX_UserSettings_UserId_UserSettingTypeId
            // both writes simply succeeded and left a duplicate; now the second violates the
            // unique index, so without this it surfaces as an unhandled 500. Report it as the
            // same conflict the pre-check above returns, so the outcome does not depend on
            // which side of the race the caller landed on.
            context.ChangeTracker.Clear();
            return BadRequest("UserSetting for this SettingTypeId already exists.");
        }

        // As with the update path: a newly-set price or rate changes every cached cost.
        InvalidateCachedFigures(userId.Value, newSetting);
        TrackSettingChanged(newSetting);

        return mapper.Map<UserSettingDto>(newSetting);
    }

    /// <summary>
    /// Settings that nothing cached reads: what a form starts with, notification and email
    /// choices, and what the user has already seen. The web app saves several of these by itself
    /// (the last printer picked, with every new print), and each save used to throw away every
    /// cached summary and make a polling integration fetch a new snapshot.
    /// <para>
    /// A setting that is not listed clears the cache, so a new one is safe until someone checks it.
    /// List it only if no <c>HybridCache</c> entry keyed by the user's version depends on it.
    /// </para>
    /// </summary>
    private static readonly HashSet<int> NotReadByAnythingCached =
    [
        1, // Prints_DefaultPrintViewStatus
        2, // Prints_LastSelectedPrinterId
        3, // Prints_LastSelectedAllowComments
        4, // Prints_LastSelectedFilamentMeasureType
        9, // Prints_LastSelectedResinMeasureType
        10, // Prints_LastSelectedPowderMeasureType
        11, // Prints_LastSelectedWireMeasureType
        15, // Push_PrintCompleted
        16, // Push_PrintFailed
        18, // Achievements_Celebrations
        21, // Push_Achievement
        22, // Email_All
        23, // Email_Onboarding
        24, // Email_MonthlyRecap
        25, // Email_PrinterSilent
        26, // Email_NoticeSeenAt
        27, // ReleaseNotes_LastShownVersion
        28, // ReleaseNotes_LastViewedVersion
        29, // Onboarding_WelcomeFinishedAt
        30, // Onboarding_ChecklistDismissedAt
    ];

    private void InvalidateCachedFigures(long userId, UserSetting setting)
    {
        if (!NotReadByAnythingCached.Contains(setting.UserSettingTypeId))
        {
            cacheVersionService.InvalidateUserCache(userId);
        }
    }

    /// <summary>
    /// One event for create and update alike: the dashboard question is "which settings do
    /// people touch", and a first-time set and a later change answer it the same way.
    /// </summary>
    private void TrackSettingChanged(UserSetting setting)
    {
        telemetry.TrackEvent("UserSettingsChanged", new Dictionary<string, string>
        {
            ["settingTypeId"] = setting.UserSettingTypeId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
    }

    private bool UserSettingExists(long id)
    {
        return context.UserSettings.Any(e => e.Id == id);
    }
}
