using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.ProgressSync.Models;
using Jellyfin.Plugin.ProgressSync.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ProgressSync.Api;

/// <summary>Administrator settings and review for personal visibility automation.</summary>
[ApiController]
[Route("ProgressSync/Admin/PersonalVisibilityAutomation")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class PersonalVisibilityAutomationController : ControllerBase
{
    private readonly IUserManager _users;
    private readonly PersonalVisibilityAutomationService _automation;
    private readonly MediaVisibilityService _visibility;

    /// <summary>Initializes a new instance of the <see cref="PersonalVisibilityAutomationController"/> class.</summary>
    /// <param name="users">The Jellyfin users.</param>
    /// <param name="automation">The automation service.</param>
    /// <param name="visibility">The visibility service.</param>
    public PersonalVisibilityAutomationController(IUserManager users, PersonalVisibilityAutomationService automation, MediaVisibilityService visibility)
    {
        _users = users;
        _automation = automation;
        _visibility = visibility;
    }

    /// <summary>Gets automation settings, users and the music review queue.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Current settings and review queue.</returns>
    [HttpGet]
    public async Task<ActionResult<PersonalVisibilityAutomationResponse>> Get(CancellationToken cancellationToken)
    {
        var users = _users.GetUsers().Where(user => !user.HasPermission(PermissionKind.IsDisabled))
            .Select(user => new AdminUserDto(user.Id, user.Username))
            .OrderBy(user => user.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var state = await _automation.GetAsync(cancellationToken).ConfigureAwait(false);
        return new PersonalVisibilityAutomationResponse(users, state.Settings, state.ReviewItems);
    }

    /// <summary>Saves settings without applying them to existing hides.</summary>
    /// <param name="settings">The settings to save.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>No content.</returns>
    [HttpPut]
    public async Task<ActionResult> Put([FromBody] PersonalVisibilityAutomationSettings? settings, CancellationToken cancellationToken)
    {
        if (settings?.ReviewUserIds is null || settings.SourceUserIds is null)
        {
            return BadRequest("User selections are required.");
        }

        var users = _users.GetUsers().Where(user => !user.HasPermission(PermissionKind.IsDisabled))
            .Select(user => user.Id).ToHashSet();
        var reviewUsers = settings.ReviewUserIds.Distinct().ToArray();
        var sources = settings.SourceUserIds.Distinct().ToArray();
        if (reviewUsers.Any(id => !users.Contains(id)) || sources.Any(id => !users.Contains(id))
            || (settings.TargetUserId is { } target && !users.Contains(target))
            || (settings.ReviewEnabled && (settings.Threshold < 2 || settings.Threshold > reviewUsers.Length))
            || (settings.SyncEnabled && (sources.Length == 0 || settings.TargetUserId is null || sources.Contains(settings.TargetUserId.Value))))
        {
            return BadRequest("Choose valid users, a threshold of at least two, and a shared user distinct from the sources.");
        }

        await _automation.SetAsync(settings, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Copies existing source users' personal hides to the configured target.</summary>
    /// <param name="request">The expected saved source and target users.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>No content after applying the hides, or a conflict if synchronization is disabled.</returns>
    [HttpPost("SyncExisting")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> SyncExisting([FromBody] SyncExistingHidesRequest? request, CancellationToken cancellationToken)
    {
        if (request?.SourceUserIds is null || request.SourceUserIds.Count == 0 || request.TargetUserId == Guid.Empty)
        {
            return BadRequest("Select valid source and target users.");
        }

        if (!await _automation.SyncExistingAsync(request, cancellationToken).ConfigureAwait(false))
        {
            return Conflict("Hide sync is disabled or its saved users changed. Reload the settings and try again.");
        }

        await _visibility.ApplyAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Dismisses a music item from the review queue.</summary>
    /// <param name="itemId">The reviewed item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>No content when dismissed.</returns>
    [HttpPost("Review/{itemId}/Dismiss")]
    public async Task<ActionResult> Dismiss(Guid itemId, CancellationToken cancellationToken)
    {
        return await _automation.DismissAsync(itemId, cancellationToken).ConfigureAwait(false) ? NoContent() : NotFound();
    }

    /// <summary>Deletes an approved song or an album's song files through Jellyfin.</summary>
    /// <param name="itemId">The reviewed item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>No content when deleted.</returns>
    [HttpPost("Review/{itemId}/Delete")]
    public async Task<ActionResult> Delete(Guid itemId, CancellationToken cancellationToken)
    {
        if (!await _automation.DeleteAsync(itemId, cancellationToken).ConfigureAwait(false))
        {
            return NotFound();
        }

        await _visibility.ApplyAsync([itemId], cancellationToken).ConfigureAwait(false);
        return NoContent();
    }
}
