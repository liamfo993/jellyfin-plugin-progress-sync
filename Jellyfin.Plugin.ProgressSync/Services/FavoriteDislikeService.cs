using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.ProgressSync.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ProgressSync.Services;

/// <summary>Maps an opt-in Symfonium favorite action to a personal track or album hide.</summary>
public sealed class FavoriteDislikeService : IHostedService, IDisposable
{
    private readonly IUserDataManager _userDataManager;
    private readonly WatchHistoryMenuStore _settings;
    private readonly MediaVisibilityStore _store;
    private readonly MediaVisibilityService _visibility;
    private readonly PersonalVisibilityAutomationService? _automation;
    private readonly ILogger<FavoriteDislikeService> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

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
    }

    /// <summary>Initializes a new instance of the <see cref="FavoriteDislikeService"/> class.</summary>
    /// <param name="userDataManager">The Jellyfin user data manager.</param>
    /// <param name="settings">The dislike settings store.</param>
    /// <param name="store">The visibility rules store.</param>
    /// <param name="visibility">The visibility application service.</param>
    /// <param name="automation">The personal visibility automation service.</param>
    /// <param name="logger">The logger.</param>
    [ActivatorUtilitiesConstructor]
    public FavoriteDislikeService(
        IUserDataManager userDataManager,
        WatchHistoryMenuStore settings,
        MediaVisibilityStore store,
        MediaVisibilityService visibility,
        PersonalVisibilityAutomationService automation,
        ILogger<FavoriteDislikeService> logger)
    {
        _userDataManager = userDataManager;
        _settings = settings;
        _store = store;
        _visibility = visibility;
        _automation = automation;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved += OnUserDataSaved;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _syncLock.Dispose();
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        _ = HandleAsync(e);
    }

    internal async Task HandleAsync(UserDataSaveEventArgs e)
    {
        if (!_settings.Current.FavoriteDislikeEnabled
            || e.Item is not (Audio or MusicAlbum)
            || e.UserData is null)
        {
            return;
        }

        await _syncLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var existing = _store.Rules.FirstOrDefault(rule =>
                rule.UserId == e.UserId
                && rule.ItemId == e.Item.Id
                && rule.PersonalItemName is not null);

            if (e.UserData.IsFavorite)
            {
                if (existing is not null)
                {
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
                if (_automation is not null && rule.Id == proposed.Id)
                {
                    await _automation.OnHideAsync(rule, CancellationToken.None).ConfigureAwait(false);
                }

                await _visibility.ApplyAsync([e.Item.Id], CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (existing is { IsFavoriteDislike: true })
            {
                _store.RemovePersonal(existing.Id, e.UserId);
                await _visibility.ApplyAsync([e.Item.Id], CancellationToken.None).ConfigureAwait(false);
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
