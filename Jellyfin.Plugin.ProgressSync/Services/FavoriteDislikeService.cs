using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.ProgressSync.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ProgressSync.Services;

/// <summary>Maps an opt-in Symfonium favorite action to a personal track or album hide.</summary>
public sealed class FavoriteDislikeService : IHostedService, IDisposable
{
    private const int UnfavoriteVerificationSamples = 3;
    private static readonly TimeSpan UnfavoriteVerificationDelay = TimeSpan.FromSeconds(1);
    private readonly IUserDataManager _userDataManager;
    private readonly WatchHistoryMenuStore _settings;
    private readonly MediaVisibilityStore _store;
    private readonly MediaVisibilityService _visibility;
    private readonly PersonalVisibilityAutomationService? _automation;
    private readonly ILogger<FavoriteDislikeService> _logger;
    private readonly PluginLogStore _log;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly IUserManager? _userManager;
    private readonly ILibraryManager? _libraryManager;
    private readonly IPlaylistManager? _playlistManager;
    private CancellationTokenSource? _stopping;
    private Task? _runTask;

    /// <summary>Initializes a new instance of the <see cref="FavoriteDislikeService"/> class.</summary>
    /// <param name="userDataManager">The Jellyfin user data manager.</param>
    /// <param name="settings">The dislike settings store.</param>
    /// <param name="store">The visibility rules store.</param>
    /// <param name="visibility">The visibility application service.</param>
    /// <param name="logger">The logger.</param>
    public FavoriteDislikeService(
        IUserDataManager userDataManager,
        WatchHistoryMenuStore settings,
        MediaVisibilityStore store,
        MediaVisibilityService visibility,
        ILogger<FavoriteDislikeService> logger)
    {
        _userDataManager = userDataManager;
        _settings = settings;
        _store = store;
        _visibility = visibility;
        _automation = null;
        _logger = logger;
        _log = new PluginLogStore();
        _userManager = null;
        _libraryManager = null;
        _playlistManager = null;
    }

    /// <summary>Initializes a new instance of the <see cref="FavoriteDislikeService"/> class for reconciliation.</summary>
    /// <param name="userDataManager">The Jellyfin user data manager.</param>
    /// <param name="settings">The dislike settings store.</param>
    /// <param name="store">The visibility rules store.</param>
    /// <param name="visibility">The visibility application service.</param>
    /// <param name="userManager">The Jellyfin user manager.</param>
    /// <param name="libraryManager">The Jellyfin library manager.</param>
    /// <param name="logger">The logger.</param>
    public FavoriteDislikeService(
        IUserDataManager userDataManager,
        WatchHistoryMenuStore settings,
        MediaVisibilityStore store,
        MediaVisibilityService visibility,
        IUserManager userManager,
        ILibraryManager libraryManager,
        ILogger<FavoriteDislikeService> logger)
    {
        _userDataManager = userDataManager;
        _settings = settings;
        _store = store;
        _visibility = visibility;
        _automation = null;
        _logger = logger;
        _log = new PluginLogStore();
        _userManager = userManager;
        _libraryManager = libraryManager;
        _playlistManager = null;
    }

    /// <summary>Initializes a new instance of the <see cref="FavoriteDislikeService"/> class.</summary>
    /// <param name="userDataManager">The Jellyfin user data manager.</param>
    /// <param name="settings">The dislike settings store.</param>
    /// <param name="store">The visibility rules store.</param>
    /// <param name="visibility">The visibility application service.</param>
    /// <param name="automation">The personal visibility automation service.</param>
    /// <param name="userManager">The Jellyfin user manager.</param>
    /// <param name="libraryManager">The Jellyfin library manager.</param>
    /// <param name="playlistManager">The Jellyfin playlist manager.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="log">The plugin diagnostic log.</param>
    [ActivatorUtilitiesConstructor]
    public FavoriteDislikeService(
        IUserDataManager userDataManager,
        WatchHistoryMenuStore settings,
        MediaVisibilityStore store,
        MediaVisibilityService visibility,
        PersonalVisibilityAutomationService automation,
        IUserManager userManager,
        ILibraryManager libraryManager,
        IPlaylistManager playlistManager,
        ILogger<FavoriteDislikeService> logger,
        PluginLogStore log)
    {
        _userDataManager = userDataManager;
        _settings = settings;
        _store = store;
        _visibility = visibility;
        _automation = automation;
        _logger = logger;
        _log = log;
        _userManager = userManager;
        _libraryManager = libraryManager;
        _playlistManager = playlistManager;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved += OnUserDataSaved;
        _stopping = new CancellationTokenSource();
        _runTask = RunAsync(_stopping.Token);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        if (_stopping is not null)
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
        }

        if (_runTask is not null)
        {
            await _runTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _syncLock.Dispose();
        _stopping?.Dispose();
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        _ = HandleAsync(e);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Progress Sync: could not reconcile favorite hides");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        if (_userManager is null || _libraryManager is null)
        {
            return;
        }

        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var changedIds = new System.Collections.Generic.HashSet<Guid>();
        try
        {
            if (_settings.Current.PlaylistDislikeEnabled)
            {
                await ReconcilePlaylistsAsync(changedIds, cancellationToken).ConfigureAwait(false);
                if (changedIds.Count > 0)
                {
                    await _visibility.ApplyAsync(changedIds, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if (!_settings.Current.FavoriteDislikeEnabled)
            {
                var disabledRules = _store.Rules
                    .Where(rule => rule.IsFavoriteDislike)
                    .ToArray();
                if (disabledRules.Length > 0)
                {
                    foreach (var rule in disabledRules)
                    {
                        if (rule.UserId is Guid userId)
                        {
                            _store.RemovePersonal(rule.Id, userId);
                            changedIds.Add(rule.ItemId);
                        }
                    }

                    _log.Add("favorites", $"Favorite hide integration is disabled; removed {disabledRules.Length} favorite hide rule(s).");
                }

                if (changedIds.Count > 0)
                {
                    await _visibility.ApplyAsync(changedIds, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            foreach (var user in _userManager.GetUsers())
            {
                var favorites = new System.Collections.Generic.Dictionary<Guid, BaseItem>();
                var startIndex = 0;
                var scannedItems = 0;
                var userDataMissing = 0;
                var eligibleItems = 0;
                while (true)
                {
                    var result = _libraryManager.GetItemsResult(new InternalItemsQuery(user)
                    {
                        Recursive = true,
                        StartIndex = startIndex,
                        Limit = 500,
                        IncludeItemTypes = [BaseItemKind.Audio, BaseItemKind.MusicAlbum],
                        EnableTotalRecordCount = false
                    });
                    if (result.Items.Count == 0)
                    {
                        break;
                    }

                    var items = result.Items.Where(item => item is Audio or MusicAlbum).ToList();
                    eligibleItems += items.Count;
                    scannedItems += result.Items.Count;
                    if (items.Count > 0)
                    {
                        var data = _userDataManager.GetUserDataBatch(items, user);
                        foreach (var item in items)
                        {
                            var itemData = data.GetValueOrDefault(item.Id);
                            if (itemData is null)
                            {
                                userDataMissing++;
                                continue;
                            }

                            if (itemData.IsFavorite == true)
                            {
                                favorites[item.Id] = item;
                            }
                        }
                    }

                    startIndex += result.Items.Count;
                    if (result.Items.Count < 500)
                    {
                        break;
                    }
                }

                _log.Add(
                    "favorites",
                    $"Reconcile snapshot: user={user.Id}, libraryItems={scannedItems}, eligibleMusicItems={eligibleItems}, favorites={favorites.Count}, userDataMissing={userDataMissing}.");

                foreach (var (itemId, item) in favorites)
                {
                    if (_store.IsFavoriteHideSuppressed(user.Id, itemId))
                    {
                        _log.Add(
                            "favorites",
                            $"Reconcile skipped favorite hide: user={user.Id}, item={itemId} ({item.Name}), reason=explicit Watch History unhide tombstone.");
                        continue;
                    }

                    var existing = _store.Rules.FirstOrDefault(rule =>
                        rule.UserId == user.Id
                        && rule.ItemId == itemId
                        && rule.PersonalItemName is not null);
                    if (existing is not null)
                    {
                        _log.Add(
                            "favorites",
                            $"Reconcile kept existing hide: user={user.Id}, item={itemId} ({item.Name}), source={(existing.IsFavoriteDislike ? "favorite" : "manual")}, favorite=true.");
                        continue;
                    }

                    var proposed = new MediaVisibilityRule(
                        Guid.NewGuid(),
                        itemId,
                        user.Id,
                        null,
                        null,
                        null,
                        null,
                        DateTime.UtcNow)
                    {
                        PersonalItemName = item.Name,
                        PersonalItemType = item is MusicAlbum ? "MusicAlbum" : "Audio",
                        IsFavoriteDislike = true
                    };
                    var rule = _store.AddPersonal(proposed);
                    if (rule.Id == proposed.Id)
                    {
                        changedIds.Add(itemId);
                        _log.Add("favorites", $"Reconcile added favorite hide: user={user.Id}, item={itemId} ({item.Name}).");
                        if (_automation is not null)
                        {
                            await _automation.OnHideAsync(rule, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }

            if (changedIds.Count > 0)
            {
                await _visibility.ApplyAsync(changedIds, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Progress Sync: could not reconcile favorite hides");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task ReconcilePlaylistsAsync(
        HashSet<Guid> changedIds,
        CancellationToken cancellationToken)
    {
        if (_userManager is null || _libraryManager is null || _playlistManager is null)
        {
            _log.Add("favorites", "Playlist reconciliation skipped: Jellyfin playlist, user, or library dependencies were unavailable.");
            return;
        }

        foreach (var user in _userManager.GetUsers())
        {
            var hidePlaylist = await EnsureMusicPlaylistAsync(user.Id, "Hide for me", cancellationToken).ConfigureAwait(false);
            var likedPlaylist = await EnsureMusicPlaylistAsync(user.Id, "Liked songs", cancellationToken).ConfigureAwait(false);
            if (hidePlaylist is null || likedPlaylist is null)
            {
                _log.Add("favorites", $"Playlist reconciliation skipped user={user.Id}: one or both music playlists could not be found or created.");
                continue;
            }

            var hideIds = GetPlaylistItemIds(hidePlaylist, user);
            foreach (var itemId in hideIds)
            {
                if (_store.IsFavoriteHideSuppressed(user.Id, itemId))
                {
                    await _playlistManager.RemoveItemFromPlaylistAsync(
                        hidePlaylist.Id.ToString("N"),
                        [itemId.ToString("N")]).ConfigureAwait(false);
                    changedIds.Add(itemId);

                    var suppressedRule = _store.Rules.FirstOrDefault(rule =>
                        rule.UserId == user.Id
                        && rule.ItemId == itemId
                        && rule.PersonalItemName is not null
                        && rule.IsFavoriteDislike);
                    if (suppressedRule is not null)
                    {
                        _store.RemovePersonal(suppressedRule.Id, user.Id);
                    }

                    continue;
                }

                var existing = _store.Rules.FirstOrDefault(rule =>
                    rule.UserId == user.Id
                    && rule.ItemId == itemId
                    && rule.PersonalItemName is not null);
                if (existing is not null)
                {
                    continue;
                }

                var item = _libraryManager.GetItemById<BaseItem>(itemId, user);
                if (item is not (Audio or MusicAlbum))
                {
                    continue;
                }

                var rule = _store.AddPersonal(new MediaVisibilityRule(
                    Guid.NewGuid(),
                    itemId,
                    user.Id,
                    null,
                    null,
                    null,
                    null,
                    DateTime.UtcNow)
                {
                    PersonalItemName = item.Name,
                    PersonalItemType = item is MusicAlbum ? "MusicAlbum" : "Audio",
                    IsFavoriteDislike = true
                });
                if (rule.Id != Guid.Empty)
                {
                    changedIds.Add(itemId);
                }
            }

            foreach (var rule in _store.Rules
                .Where(rule => rule.UserId == user.Id
                    && rule.IsFavoriteDislike
                    && !hideIds.Contains(rule.ItemId))
                .ToArray())
            {
                _store.RemovePersonal(rule.Id, user.Id);
                changedIds.Add(rule.ItemId);
            }

            var likedIds = GetPlaylistItemIds(likedPlaylist, user);
            var favoriteIds = new HashSet<Guid>();
            foreach (var item in _libraryManager.GetItemsResult(new InternalItemsQuery(user)
            {
                Recursive = true,
                IncludeItemTypes = [BaseItemKind.Audio, BaseItemKind.MusicAlbum],
                EnableTotalRecordCount = false
            }).Items.Where(item => item is Audio or MusicAlbum))
            {
                var data = _userDataManager.GetUserDataBatch([item], user).GetValueOrDefault(item.Id);
                if (data?.IsFavorite == true)
                {
                    favoriteIds.Add(item.Id);
                }
            }

            foreach (var likedId in likedIds)
            {
                var item = _libraryManager.GetItemById<BaseItem>(likedId, user);
                if (item is not (Audio or MusicAlbum))
                {
                    continue;
                }

                favoriteIds.Add(likedId);
                var data = _userDataManager.GetUserDataBatch([item], user).GetValueOrDefault(item.Id);
                if (data?.IsFavorite != true)
                {
                    var updated = data ?? new MediaBrowser.Controller.Entities.UserItemData
                    {
                        Key = item.Id.ToString("N")
                    };
                    updated.IsFavorite = true;
                    _userDataManager.SaveUserData(
                        user,
                        item,
                        updated,
                        UserDataSaveReason.UpdateUserRating,
                        cancellationToken);
                }
            }

            var missingLikedIds = favoriteIds
                .Where(itemId => !likedIds.Contains(itemId))
                .ToArray();
            if (missingLikedIds.Length > 0)
            {
                await _playlistManager.AddItemToPlaylistAsync(
                    likedPlaylist.Id,
                    missingLikedIds,
                    null,
                    user.Id).ConfigureAwait(false);
            }
        }
    }

    private async Task<Playlist?> EnsureMusicPlaylistAsync(
        Guid userId,
        string name,
        CancellationToken cancellationToken)
    {
        if (_playlistManager is null)
        {
            return null;
        }

        var existing = _playlistManager.GetPlaylists(userId)
            .FirstOrDefault(playlist => string.Equals(playlist.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var result = await _playlistManager.CreatePlaylist(new PlaylistCreationRequest
            {
                Name = name,
                ItemIdList = [],
                MediaType = Jellyfin.Data.Enums.MediaType.Audio,
                UserId = userId,
                Public = false
            }).ConfigureAwait(false);

            if (Guid.TryParse(result.Id, out var playlistId))
            {
                var created = _playlistManager.GetPlaylistForUser(userId, playlistId);
                if (created is not null)
                {
                    _log.Add("favorites", $"Created playlist: user={userId}, name={name}, playlist={playlistId}.");
                    return created;
                }
            }

            var found = _playlistManager.GetPlaylists(userId)
                .FirstOrDefault(playlist => string.Equals(playlist.Name, name, StringComparison.OrdinalIgnoreCase));
            if (found is not null)
            {
                _log.Add("favorites", $"Created playlist: user={userId}, name={name}, playlist={found.Id}.");
                return found;
            }

            _log.Add("favorites", $"Playlist creation returned no resolvable playlist: user={userId}, name={name}, result={result.Id}.");
        }
        catch (Exception ex)
        {
            _log.Add("favorites", $"Could not create playlist: user={userId}, name={name}, error={ex.Message}");
            _logger.LogError(ex, "Progress Sync: could not create {PlaylistName} playlist for user {UserId}", name, userId);
        }

        return null;
    }

    private static HashSet<Guid> GetPlaylistItemIds(Playlist playlist, User user)
    {
        return playlist.GetLinkedChildren(user)
            .Select(item => item.Id)
            .Where(itemId => itemId != Guid.Empty)
            .ToHashSet();
    }

    private async Task<bool> IsFavoriteFalseConfirmedAsync(
        BaseItem item,
        User user,
        string source,
        Guid? ruleId,
        CancellationToken cancellationToken)
    {
        for (var sample = 0; sample < UnfavoriteVerificationSamples; sample++)
        {
            if (sample > 0)
            {
                await Task.Delay(UnfavoriteVerificationDelay, cancellationToken).ConfigureAwait(false);
            }

            var data = _userDataManager.GetUserDataBatch([item], user).GetValueOrDefault(item.Id);
            var state = data?.IsFavorite switch
            {
                true => "true",
                false => "false",
                null => "missing"
            };
            _log.Add(
                "favorites",
                $"Unfavorite verification: source={source}, user={user.Id}, item={item.Id}, rule={ruleId?.ToString() ?? "none"}, sample={sample + 1}/{UnfavoriteVerificationSamples}, IsFavorite={state}.");
            if (data?.IsFavorite != false)
            {
                return false;
            }
        }

        return true;
    }

    private async Task MirrorFavoriteToLikedPlaylistAsync(UserDataSaveEventArgs e)
    {
        if (_playlistManager is null || _userManager is null)
        {
            _log.Add("favorites", $"Liked playlist mirror skipped: user={e.UserId}, item={e.Item?.Id}, reason=playlist or user dependency unavailable.");
            return;
        }

        var user = _userManager.GetUserById(e.UserId);
        if (user is null)
        {
            _log.Add("favorites", $"Liked playlist mirror skipped: user={e.UserId}, item={e.Item?.Id}, reason=user not found.");
            return;
        }

        var likedPlaylist = await EnsureMusicPlaylistAsync(user.Id, "Liked songs", CancellationToken.None).ConfigureAwait(false);
        if (likedPlaylist is null)
        {
            _log.Add("favorites", $"Liked playlist mirror failed: user={user.Id}, item={e.Item?.Id}, reason=Liked songs playlist unavailable.");
            return;
        }

        var current = _userDataManager.GetUserDataBatch([e.Item], user).GetValueOrDefault(e.Item.Id);
        var isFavorite = current?.IsFavorite ?? e.UserData.IsFavorite;
        var likedIds = GetPlaylistItemIds(likedPlaylist, user);
        if (isFavorite == true)
        {
            if (!likedIds.Contains(e.Item.Id))
            {
                await _playlistManager.AddItemToPlaylistAsync(
                    likedPlaylist.Id,
                    [e.Item.Id],
                    null,
                    user.Id).ConfigureAwait(false);
                _log.Add("favorites", $"Liked playlist added favorite: user={user.Id}, item={e.Item.Id} ({e.Item.Name}).");
            }
        }
        else
        {
            if (likedIds.Contains(e.Item.Id))
            {
                await _playlistManager.RemoveItemFromPlaylistAsync(
                    likedPlaylist.Id.ToString("N"),
                    [e.Item.Id.ToString("N")]).ConfigureAwait(false);
                _log.Add("favorites", $"Liked playlist removed unfavorite: user={user.Id}, item={e.Item.Id} ({e.Item.Name}).");
            }
        }
    }

    internal async Task HandleAsync(UserDataSaveEventArgs e)
    {
        if (e.UserData is null)
        {
            _log.Add("favorites", $"Favorite event ignored: user={e.UserId}, item={e.Item?.Id}, reason=UserData was null.");
            return;
        }

        if (e.Item is not (Audio or MusicAlbum))
        {
            _log.Add("favorites", $"Favorite event ignored: user={e.UserId}, item={e.Item?.Id}, name={e.Item?.Name}, reason=item type is neither Audio nor MusicAlbum.");
            return;
        }

        var eventIsFavorite = e.UserData.IsFavorite;
        if (_settings.Current.PlaylistDislikeEnabled
            && e.SaveReason == UserDataSaveReason.UpdateUserRating)
        {
            await MirrorFavoriteToLikedPlaylistAsync(e).ConfigureAwait(false);
        }

        if (_settings.Current.PlaylistDislikeEnabled)
        {
            return;
        }

        if (!_settings.Current.FavoriteDislikeEnabled)
        {
            _log.Add("favorites", $"Ignored favorite event while disabled: user={e.UserId}, item={e.Item.Id} ({e.Item.Name}).");
            return;
        }

        if (e.SaveReason != UserDataSaveReason.UpdateUserRating)
        {
            _log.Add(
                "favorites",
                $"Ignored non-rating favorite event: user={e.UserId}, item={e.Item.Id} ({e.Item.Name}), reason={e.SaveReason}, eventIsFavorite={eventIsFavorite}. Playback and progress saves cannot change Symphonium favorite hides.");
            return;
        }

        await _syncLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var isFavorite = eventIsFavorite;
            var currentState = "event-only";
            if (_userManager is not null)
            {
                var user = _userManager.GetUserById(e.UserId);
                if (user is not null)
                {
                    var current = _userDataManager.GetUserDataBatch([e.Item], user).GetValueOrDefault(e.Item.Id);
                    if (current is not null)
                    {
                        isFavorite = current.IsFavorite;
                        currentState = isFavorite ? "true" : "false";
                        if (eventIsFavorite
                            && e.SaveReason == UserDataSaveReason.UpdateUserRating)
                        {
                            isFavorite = true;
                            currentState = "true (favorite event trusted)";
                        }
                    }
                    else
                    {
                        currentState = "missing";
                    }
                }
            }

            var existing = _store.Rules.FirstOrDefault(rule =>
                rule.UserId == e.UserId
                && rule.ItemId == e.Item.Id
                && rule.PersonalItemName is not null);
            _log.Add(
                "favorites",
                $"Favorite event received: user={e.UserId}, item={e.Item.Id} ({e.Item.Name}), reason={e.SaveReason}, eventIsFavorite={eventIsFavorite}, currentIsFavorite={currentState}, existingHide={(existing is null ? "none" : existing.IsFavoriteDislike ? "favorite" : "manual")}.");

            if (isFavorite)
            {
                if (e.SaveReason == UserDataSaveReason.UpdateUserRating)
                {
                    _store.AllowFavoriteHide(e.UserId, e.Item.Id);
                }

                if (existing is not null)
                {
                    _log.Add(
                        "favorites",
                        $"Favorite event kept existing hide: user={e.UserId}, item={e.Item.Id}, source={(existing.IsFavoriteDislike ? "favorite" : "manual")}, reason=AddPersonal would not duplicate the personal rule.");
                    return;
                }

                var proposed = new MediaVisibilityRule(
                    Guid.NewGuid(),
                    e.Item.Id,
                    e.UserId,
                    null,
                    null,
                    null,
                    null,
                    DateTime.UtcNow)
                {
                    PersonalItemName = e.Item.Name,
                    PersonalItemType = e.Item is MusicAlbum ? "MusicAlbum" : "Audio",
                    IsFavoriteDislike = true
                };

                var rule = _store.AddPersonal(proposed);
                _log.Add("favorites", $"Favorite event added hide: user={e.UserId}, item={e.Item.Id} ({e.Item.Name}).");
                if (_automation is not null && rule.Id == proposed.Id)
                {
                    await _automation.OnHideAsync(rule, CancellationToken.None).ConfigureAwait(false);
                }

                await _visibility.ApplyAsync([e.Item.Id], CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var favoriteFalseConfirmed = false;
            if (_userManager is not null)
            {
                var user = _userManager.GetUserById(e.UserId);
                if (user is not null)
                {
                    favoriteFalseConfirmed = await IsFavoriteFalseConfirmedAsync(
                        e.Item,
                        user,
                        "favorite-event",
                        existing?.Id,
                        CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(
                        UnfavoriteVerificationDelay * UnfavoriteVerificationSamples,
                        CancellationToken.None).ConfigureAwait(false);
                    favoriteFalseConfirmed = true;
                }
            }
            else
            {
                await Task.Delay(
                    UnfavoriteVerificationDelay * UnfavoriteVerificationSamples,
                    CancellationToken.None).ConfigureAwait(false);
                favoriteFalseConfirmed = true;
                _log.Add(
                    "favorites",
                    $"Unfavorite verification fallback: source=favorite-event, user={e.UserId}, item={e.Item.Id}, reason=user snapshot unavailable, waited={UnfavoriteVerificationDelay * UnfavoriteVerificationSamples}.");
            }

            if (!favoriteFalseConfirmed)
            {
                _log.Add(
                    "favorites",
                    $"Favorite event did not remove hide: user={e.UserId}, item={e.Item.Id}, reason=verification found IsFavorite=true or missing state.");
                return;
            }

            if (existing is { IsFavoriteDislike: true })
            {
                _store.RemovePersonal(existing.Id, e.UserId);
                _log.Add("favorites", $"Favorite event removed hide: user={e.UserId}, item={e.Item.Id} ({e.Item.Name}).");
                await _visibility.ApplyAsync([e.Item.Id], CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                _log.Add(
                    "favorites",
                    $"Favorite event confirmed unfavorite: user={e.UserId}, item={e.Item.Id}, reason=no favorite-dislike rule existed, existingHide={(existing is null ? "none" : "manual")}.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Progress Sync: could not apply favorite dislike for item {ItemId}", e.Item.Id);
        }
        finally
        {
            _syncLock.Release();
        }
    }
}
