using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.ProgressSync.Models;
using Jellyfin.Plugin.ProgressSync.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ProgressSync.Api;

/// <summary>Personal music and video visibility rules for the authenticated user.</summary>
[ApiController]
[Route("ProgressSync/PersonalMusicVisibility")]
[Authorize]
public sealed class PersonalMusicVisibilityController : ControllerBase
{
    private readonly IUserManager _users;
    private readonly ILibraryManager _library;
    private readonly MediaVisibilityStore _store;
    private readonly MediaVisibilityService _service;
    private readonly PersonalVisibilityAutomationService? _automation;
    private readonly IUserDataManager? _userDataManager;
    private readonly IPlaylistManager? _playlistManager;
    private readonly WatchHistoryMenuStore? _watchHistorySettings;
    private readonly PluginLogStore? _log;

    /// <summary>Initializes a new instance of the <see cref="PersonalMusicVisibilityController"/> class.</summary>
    /// <param name="users">The user manager.</param>
    /// <param name="library">The library manager.</param>
    /// <param name="store">The visibility store.</param>
    /// <param name="service">The visibility service.</param>
    public PersonalMusicVisibilityController(IUserManager users, ILibraryManager library, MediaVisibilityStore store, MediaVisibilityService service)
    {
        _users = users;
        _library = library;
        _store = store;
        _service = service;
    }

    /// <summary>Initializes a new instance of the <see cref="PersonalMusicVisibilityController"/> class with automation.</summary>
    /// <param name="users">The user manager.</param>
    /// <param name="library">The library manager.</param>
    /// <param name="store">The visibility store.</param>
    /// <param name="service">The visibility service.</param>
    /// <param name="automation">The personal visibility automation service.</param>
    /// <param name="userDataManager">The optional user data manager.</param>
    /// <param name="playlistManager">The optional Jellyfin playlist manager.</param>
    /// <param name="watchHistorySettings">The optional Watch History menu settings.</param>
    /// <param name="log">The optional plugin diagnostic log.</param>
    [ActivatorUtilitiesConstructor]
    public PersonalMusicVisibilityController(
        IUserManager users,
        ILibraryManager library,
        MediaVisibilityStore store,
        MediaVisibilityService service,
        PersonalVisibilityAutomationService automation,
        IUserDataManager? userDataManager = null,
        IPlaylistManager? playlistManager = null,
        WatchHistoryMenuStore? watchHistorySettings = null,
        PluginLogStore? log = null)
        : this(users, library, store, service)
    {
        _automation = automation;
        _userDataManager = userDataManager;
        _playlistManager = playlistManager;
        _watchHistorySettings = watchHistorySettings;
        _log = log;
    }

    /// <summary>Lists the caller's personal music hides.</summary>
    /// <returns>The caller's rules.</returns>
    [HttpGet]
    public ActionResult<IReadOnlyList<MediaVisibilityRuleDto>> Get()
    {
        var user = CurrentUser();
        if (user is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        return _store.Rules.Where(rule => rule.UserId == user.Id && rule.PersonalItemName is not null
                && rule.PersonalItemType is "Audio" or "MusicAlbum")
            .OrderByDescending(rule => rule.CreatedUtc)
            .ThenBy(rule => rule.PersonalItemName, StringComparer.OrdinalIgnoreCase)
            .Select(rule => ToDto(rule, user)).ToList();
    }

    /// <summary>Lists the caller's personal movie and series hides.</summary>
    /// <returns>The caller's rules.</returns>
    [HttpGet("~/ProgressSync/PersonalVideoVisibility")]
    [ProducesResponseType(typeof(IReadOnlyList<MediaVisibilityRuleDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult<IReadOnlyList<MediaVisibilityRuleDto>> GetVideos()
    {
        var user = CurrentUser();
        if (user is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        return _store.Rules.Where(rule => rule.UserId == user.Id && rule.PersonalItemName is not null
                && rule.PersonalItemType is "Movie" or "Series")
            .OrderBy(rule => rule.PersonalItemName, StringComparer.OrdinalIgnoreCase)
            .Select(rule => ToDto(rule, user)).ToList();
    }

    /// <summary>Lists accessible personal hides belonging to a user whose history is visible.</summary>
    /// <param name="userId">The history owner's user id.</param>
    /// <param name="visibility">The watch history visibility settings.</param>
    /// <returns>The visible personal rules.</returns>
    [HttpGet("~/ProgressSync/PersonalVisibility/Users/{userId}")]
    public ActionResult<IReadOnlyList<MediaVisibilityRuleDto>> GetUserHides(
        Guid userId,
        [FromServices] WatchHistoryVisibilityStore visibility)
    {
        var caller = CurrentUser();
        if (caller is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var owner = _users.GetUserById(userId);
        if (owner is null || owner.HasPermission(PermissionKind.IsDisabled) || !visibility.CanView(caller.Id, owner.Id))
        {
            return NotFound();
        }

        var rules = _store.Rules;
        var callerHides = rules.Where(rule => rule.UserId == caller.Id && rule.PersonalItemName is not null)
            .GroupBy(rule => rule.ItemId)
            .ToDictionary(group => group.Key, group => group.First());
        var visible = new List<MediaVisibilityRuleDto>();
        foreach (var rule in rules.Where(rule => rule.UserId == owner.Id && rule.PersonalItemName is not null
            && rule.PersonalItemType is "Audio" or "MusicAlbum" or "Movie" or "Series"))
        {
            callerHides.TryGetValue(rule.ItemId, out var callerHide);
            if (caller.Id != owner.Id && callerHide is null && _library.GetItemById<BaseItem>(rule.ItemId, caller) is null)
            {
                continue;
            }

            var displayRule = caller.Id != owner.Id && callerHide is not null
                ? rule with { PersonalItemName = callerHide.PersonalItemName, PersonalItemType = callerHide.PersonalItemType }
                : rule;
            visible.Add(ToDto(displayRule, caller) with
            {
                IsHiddenForViewer = caller.Id != owner.Id && callerHide is not null,
                CanUnhide = caller.Id == owner.Id || caller.HasPermission(PermissionKind.IsAdministrator)
            });
        }

        return visible.OrderBy(rule => rule.ItemName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Hides an accessible song or album for the caller.</summary>
    /// <param name="itemId">The item to hide.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The personal visibility rule.</returns>
    [HttpPost("{itemId}")]
    public async Task<ActionResult<MediaVisibilityRuleDto>> Hide(Guid itemId, CancellationToken cancellationToken)
    {
        return await HideCore(itemId, false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Hides an accessible movie or series for the caller.</summary>
    /// <param name="itemId">The item to hide.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The personal visibility rule.</returns>
    [HttpPost("~/ProgressSync/PersonalVideoVisibility/{itemId}")]
    [ProducesResponseType(typeof(MediaVisibilityRuleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MediaVisibilityRuleDto>> HideVideo(Guid itemId, CancellationToken cancellationToken)
    {
        return await HideCore(itemId, true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ActionResult<MediaVisibilityRuleDto>> HideCore(Guid itemId, bool video, CancellationToken cancellationToken)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var existing = _store.Rules.FirstOrDefault(rule => rule.UserId == user.Id
            && rule.ItemId == itemId && rule.PersonalItemName is not null
            && (video ? rule.PersonalItemType is "Movie" or "Series" : rule.PersonalItemType is "Audio" or "MusicAlbum"));
        if (existing is not null)
        {
            await _service.ApplyAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            return ToDto(existing, user);
        }

        var item = itemId == Guid.Empty ? null : _library.GetItemById<BaseItem>(itemId, user);
        if (video ? item is not Movie and not Series : item is not Audio and not MusicAlbum)
        {
            return NotFound();
        }

        var proposedRule = new MediaVisibilityRule(
            Guid.NewGuid(), item.Id, user.Id, null, null, null, null, DateTime.UtcNow)
        {
            PersonalItemName = item.Name,
            PersonalItemType = item switch
            {
                Audio => "Audio",
                MusicAlbum => "MusicAlbum",
                Movie => "Movie",
                Series => "Series",
                _ => throw new InvalidOperationException("Unsupported personal visibility item.")
            }
        };
        var rule = _store.AddPersonal(proposedRule);
        if (_automation is not null && rule.Id == proposedRule.Id)
        {
            try
            {
                await _automation.OnHideAsync(rule, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _store.RemovePersonal(rule.Id, user.Id);
                throw;
            }
        }

        await _service.ApplyAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return ToDto(rule, user);
    }

    /// <summary>Unhides one of the caller's personal rules.</summary>
    /// <param name="ruleId">The personal rule id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>No content.</returns>
    [HttpDelete("{ruleId}")]
    [HttpDelete("~/ProgressSync/PersonalVideoVisibility/{ruleId}")]
    public async Task<ActionResult> Unhide(Guid ruleId, CancellationToken cancellationToken)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var rule = _store.RemovePersonal(ruleId, user.Id);
        if (rule is null)
        {
            return NotFound();
        }

        MediaVisibilityRule? removedSync = null;
        var favoriteCleared = false;
        var hidePlaylistRemoved = false;
        try
        {
            if (rule.IsFavoriteDislike)
            {
                _store.SuppressFavoriteHide(user.Id, rule.ItemId);
            }

            favoriteCleared = await ClearFavoriteHideSourceAsync(rule, user, cancellationToken).ConfigureAwait(false);
            hidePlaylistRemoved = await RemoveHidePlaylistSourceAsync(rule, user, cancellationToken).ConfigureAwait(false);
            if (_automation is not null)
            {
                removedSync = await _automation.OnUnhideAsync(rule, cancellationToken).ConfigureAwait(false);
            }

            await _service.ApplyAsync([rule.ItemId], cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _store.AddPersonal(rule);
            if (rule.IsFavoriteDislike)
            {
                _store.AllowFavoriteHide(user.Id, rule.ItemId);
            }

            if (favoriteCleared)
            {
                await RestoreFavoriteHideSourceAsync(rule, user, cancellationToken).ConfigureAwait(false);
            }

            if (hidePlaylistRemoved)
            {
                await RestoreHidePlaylistSourceAsync(rule, user, cancellationToken).ConfigureAwait(false);
            }

            if (removedSync is not null)
            {
                _store.AddPersonal(removedSync);
            }

            throw;
        }

        if (favoriteCleared)
        {
            _log?.Add("favorites", $"Watch History unhide cleared Jellyfin favorite: user={user.Id}, item={rule.ItemId}, rule={rule.Id}, source=favorite-dislike.");
        }
        else
        {
            _log?.Add("favorites", $"Watch History unhide removed hide: user={user.Id}, item={rule.ItemId}, rule={rule.Id}, source={(rule.IsFavoriteDislike ? "favorite-dislike (favorite already cleared)" : "manual")}.");
        }

        return NoContent();
    }

    private Task<bool> ClearFavoriteHideSourceAsync(MediaVisibilityRule rule, User user, CancellationToken cancellationToken)
    {
        if (!rule.IsFavoriteDislike || _userDataManager is null)
        {
            return Task.FromResult(false);
        }

        var item = _library.GetItemById<BaseItem>(rule.ItemId, user);
        if (item is null)
        {
            return Task.FromResult(false);
        }

        var current = _userDataManager.GetUserDataBatch([item], user).GetValueOrDefault(item.Id);
        if (current?.IsFavorite != true)
        {
            return Task.FromResult(false);
        }

        var updated = CopyUserData(current, isFavorite: false);
        _userDataManager.SaveUserData(
            user,
            item,
            updated,
            UserDataSaveReason.UpdateUserRating,
            cancellationToken);
        return Task.FromResult(true);
    }

    private async Task<bool> RemoveHidePlaylistSourceAsync(MediaVisibilityRule rule, User user, CancellationToken cancellationToken)
    {
        if (!rule.IsFavoriteDislike
            || _playlistManager is null
            || _watchHistorySettings?.Current.PlaylistDislikeEnabled != true)
        {
            return false;
        }

        var playlist = _playlistManager.GetPlaylists(user.Id)
            .FirstOrDefault(candidate => string.Equals(candidate.Name, "Hide for me", StringComparison.OrdinalIgnoreCase));
        if (playlist is null)
        {
            return false;
        }

        var containsItem = GetPlaylistItemIds(playlist, user).Contains(rule.ItemId);
        if (!containsItem)
        {
            return false;
        }

        await _playlistManager.RemoveItemFromPlaylistAsync(
            playlist.Id.ToString("N"),
            [rule.ItemId.ToString("N")]).ConfigureAwait(false);
        return true;
    }

    private async Task RestoreHidePlaylistSourceAsync(MediaVisibilityRule rule, User user, CancellationToken cancellationToken)
    {
        if (!rule.IsFavoriteDislike
            || _playlistManager is null
            || _watchHistorySettings?.Current.PlaylistDislikeEnabled != true)
        {
            return;
        }

        var playlist = _playlistManager.GetPlaylists(user.Id)
            .FirstOrDefault(candidate => string.Equals(candidate.Name, "Hide for me", StringComparison.OrdinalIgnoreCase));
        if (playlist is null)
        {
            return;
        }

        await _playlistManager.AddItemToPlaylistAsync(
            playlist.Id,
            [rule.ItemId],
            null,
            user.Id).ConfigureAwait(false);
    }

    private static HashSet<Guid> GetPlaylistItemIds(Playlist playlist, User user)
    {
        return playlist.GetLinkedChildren(user)
            .Select(item => item.Id)
            .Where(itemId => itemId != Guid.Empty)
            .ToHashSet();
    }

    private Task RestoreFavoriteHideSourceAsync(MediaVisibilityRule rule, User user, CancellationToken cancellationToken)
    {
        if (!rule.IsFavoriteDislike || _userDataManager is null)
        {
            return Task.CompletedTask;
        }

        var item = _library.GetItemById<BaseItem>(rule.ItemId, user);
        if (item is null)
        {
            return Task.CompletedTask;
        }

        var current = _userDataManager.GetUserDataBatch([item], user).GetValueOrDefault(item.Id);
        if (current is null)
        {
            return Task.CompletedTask;
        }

        _userDataManager.SaveUserData(
            user,
            item,
            CopyUserData(current, isFavorite: true),
            UserDataSaveReason.UpdateUserRating,
            cancellationToken);
        return Task.CompletedTask;
    }

    private static UserItemData CopyUserData(UserItemData source, bool isFavorite)
    {
        return new UserItemData
        {
            Key = source.Key,
            Rating = source.Rating,
            IsFavorite = isFavorite,
            PlaybackPositionTicks = source.PlaybackPositionTicks,
            Played = source.Played,
            PlayCount = source.PlayCount,
            LastPlayedDate = source.LastPlayedDate,
            AudioStreamIndex = source.AudioStreamIndex,
            SubtitleStreamIndex = source.SubtitleStreamIndex
        };
    }

    /// <summary>Allows an administrator to unhide a personal rule belonging to another user.</summary>
    /// <param name="userId">The owner of the personal rule.</param>
    /// <param name="ruleId">The personal rule id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>No content.</returns>
    [HttpDelete("~/ProgressSync/PersonalVisibility/Users/{userId}/{ruleId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> AdminUnhide(Guid userId, Guid ruleId, CancellationToken cancellationToken)
    {
        var owner = _users.GetUserById(userId);
        if (owner is null || owner.HasPermission(PermissionKind.IsDisabled))
        {
            return NotFound();
        }

        var rule = _store.RemovePersonal(ruleId, userId);
        if (rule is null)
        {
            return NotFound();
        }

        MediaVisibilityRule? removedSync = null;
        var favoriteCleared = false;
        var hidePlaylistRemoved = false;
        try
        {
            if (rule.IsFavoriteDislike)
            {
                _store.SuppressFavoriteHide(owner.Id, rule.ItemId);
            }

            favoriteCleared = await ClearFavoriteHideSourceAsync(rule, owner, cancellationToken).ConfigureAwait(false);
            hidePlaylistRemoved = await RemoveHidePlaylistSourceAsync(rule, owner, cancellationToken).ConfigureAwait(false);
            if (_automation is not null)
            {
                removedSync = await _automation.OnUnhideAsync(rule, cancellationToken).ConfigureAwait(false);
            }

            await _service.ApplyAsync([rule.ItemId], cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _store.AddPersonal(rule);
            if (rule.IsFavoriteDislike)
            {
                _store.AllowFavoriteHide(owner.Id, rule.ItemId);
            }

            if (favoriteCleared)
            {
                await RestoreFavoriteHideSourceAsync(rule, owner, cancellationToken).ConfigureAwait(false);
            }

            if (hidePlaylistRemoved)
            {
                await RestoreHidePlaylistSourceAsync(rule, owner, cancellationToken).ConfigureAwait(false);
            }

            if (removedSync is not null)
            {
                _store.AddPersonal(removedSync);
            }

            throw;
        }

        if (favoriteCleared)
        {
            _log?.Add("favorites", $"Admin unhide cleared Jellyfin favorite: user={owner.Id}, item={rule.ItemId}, rule={rule.Id}, source=favorite-dislike.");
        }
        else
        {
            _log?.Add("favorites", $"Admin unhide removed hide: user={owner.Id}, item={rule.ItemId}, rule={rule.Id}, source=manual.");
        }

        return NoContent();
    }

    private User? CurrentUser()
    {
        var claim = User.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(claim, out var id) || id == Guid.Empty)
        {
            return null;
        }

        var user = _users.GetUserById(id);
        return user is null || user.HasPermission(PermissionKind.IsDisabled) ? null : user;
    }

    private MediaVisibilityRuleDto ToDto(MediaVisibilityRule rule, User user)
    {
        return new MediaVisibilityRuleDto(
            rule.Id,
            rule.ItemId,
            rule.PersonalItemName!,
            rule.PersonalItemType!,
            rule.UserId,
            null,
            null,
            null,
            null,
            null,
            rule.CreatedUtc)
        {
            ArtworkItemId = GetAccessibleAlbumId(rule, user)
        };
    }

    private Guid? GetAccessibleAlbumId(MediaVisibilityRule rule, User user)
    {
        if (rule.PersonalItemType != "Audio")
        {
            return null;
        }

        var item = _library.GetItemById<BaseItem>(rule.ItemId);
        var parentId = item?.ParentId ?? Guid.Empty;
        var visited = new HashSet<Guid>();
        while (parentId != Guid.Empty && visited.Add(parentId))
        {
            var parent = _library.GetItemById<BaseItem>(parentId, user);
            if (parent is null)
            {
                return null;
            }

            if (parent is MusicAlbum)
            {
                return parent.Id;
            }

            parentId = parent.ParentId;
        }

        return null;
    }
}
