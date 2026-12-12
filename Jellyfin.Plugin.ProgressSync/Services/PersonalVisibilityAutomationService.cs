using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ProgressSync.Models;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.ProgressSync.Services;

/// <summary>Persists hide automation settings and applies new personal-hide events.</summary>
public sealed class PersonalVisibilityAutomationService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly string _path;
    private readonly MediaVisibilityStore _rules;
    private readonly ILibraryManager _library;
    private readonly Func<Audio, bool> _isFile;
    private State _state;

    /// <summary>Initializes a new instance of the <see cref="PersonalVisibilityAutomationService"/> class.</summary>
    /// <param name="paths">Server paths.</param>
    /// <param name="rules">Personal visibility rules.</param>
    /// <param name="library">Jellyfin library manager.</param>
    public PersonalVisibilityAutomationService(IApplicationPaths paths, MediaVisibilityStore rules, ILibraryManager library)
        : this(Path.Combine(paths.PluginConfigurationsPath, "Jellyfin.Plugin.ProgressSync", "personal-visibility-automation.json"), rules, library)
    {
    }

    internal PersonalVisibilityAutomationService(string path, MediaVisibilityStore rules, ILibraryManager library, Func<Audio, bool>? isFile = null)
    {
        _path = path;
        _rules = rules;
        _library = library;
        _isFile = isFile ?? (song => song.IsFileProtocol);
        if (File.Exists(path))
        {
            using var stream = File.OpenRead(path);
            _state = JsonSerializer.Deserialize<State>(stream, JsonOptions)
                ?? throw new JsonException("Personal visibility automation settings are empty.");
        }
        else
        {
            _state = new State();
        }
    }

    internal async Task<(PersonalVisibilityAutomationSettings Settings, IReadOnlyList<PersonalVisibilityReviewItem> ReviewItems)> GetAsync(CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (_state.Settings, _state.ReviewItems.ToArray());
        }
        finally
        {
            _mutex.Release();
        }
    }

    internal async Task SetAsync(PersonalVisibilityAutomationSettings settings, CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Save(_state with { Settings = settings with
            {
                ReviewUserIds = settings.ReviewUserIds.Distinct().ToArray(),
                SourceUserIds = settings.SourceUserIds.Distinct().ToArray()
            } });
        }
        finally
        {
            _mutex.Release();
        }
    }

    internal async Task OnHideAsync(MediaVisibilityRule rule, CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        MediaVisibilityRule? createdSync = null;
        try
        {
            var settings = _state.Settings;
            if (settings.SyncEnabled && rule.UserId is { } sourceId
                && settings.SourceUserIds.Contains(sourceId)
                && settings.TargetUserId is { } targetId)
            {
                var proposedSync = CreateSyncedRule(rule, targetId);
                var storedSync = _rules.AddPersonal(proposedSync);
                if (storedSync.Id == proposedSync.Id)
                {
                    createdSync = storedSync;
                }
            }

            if (settings.ReviewEnabled && rule.UserId is { } userId
                && settings.ReviewUserIds.Contains(userId)
                && rule.PersonalItemType is "Audio" or "MusicAlbum")
            {
                var count = _rules.Rules
                    .Where(candidate => candidate.ItemId == rule.ItemId && candidate.PersonalItemName is not null
                        && !candidate.IsSyncedPersonalHide && candidate.UserId is { } id && settings.ReviewUserIds.Contains(id))
                    .Select(candidate => candidate.UserId)
                    .Distinct()
                    .Count();
                if (count >= settings.Threshold && !_state.ReviewItems.Any(item => item.ItemId == rule.ItemId))
                {
                    var review = new PersonalVisibilityReviewItem(rule.ItemId, rule.PersonalItemName!, rule.PersonalItemType, count);
                    Save(_state with { ReviewItems = _state.ReviewItems.Append(review).ToArray() });
                }
            }
        }
        catch
        {
            if (createdSync?.UserId is { } targetId)
            {
                _rules.RemovePersonal(createdSync.Id, targetId);
            }

            throw;
        }
        finally
        {
            _mutex.Release();
        }
    }

    internal async Task<bool> SyncExistingAsync(SyncExistingHidesRequest request, CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _state.Settings;
            if (!settings.SyncEnabled || settings.TargetUserId is not { } targetId || settings.SourceUserIds.Count == 0
                || targetId != request.TargetUserId
                || !settings.SourceUserIds.ToHashSet().SetEquals(request.SourceUserIds))
            {
                return false;
            }

            var rules = _rules.Rules
                .Where(rule => rule.UserId is { } sourceId && settings.SourceUserIds.Contains(sourceId)
                    && rule.PersonalItemName is not null && !rule.IsSyncedPersonalHide
                    && rule.PersonalItemType is "Audio" or "MusicAlbum" or "Movie" or "Series")
                .Select(rule => CreateSyncedRule(rule, targetId))
                .ToArray();
            _rules.AddPersonalRange(rules);
            return true;
        }
        finally
        {
            _mutex.Release();
        }
    }

    private static MediaVisibilityRule CreateSyncedRule(MediaVisibilityRule rule, Guid targetId)
    {
        return new MediaVisibilityRule(Guid.NewGuid(), rule.ItemId, targetId, null, null, null, null, DateTime.UtcNow)
        {
            PersonalItemName = rule.PersonalItemName,
            PersonalItemType = rule.PersonalItemType,
            IsSyncedPersonalHide = true
        };
    }

    internal async Task<MediaVisibilityRule?> OnUnhideAsync(MediaVisibilityRule rule, CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _state.Settings;
            if (rule.IsSyncedPersonalHide || rule.UserId is not { } sourceId
                || !settings.SourceUserIds.Contains(sourceId) || settings.TargetUserId is not { } targetId)
            {
                return null;
            }

            var anotherSource = _rules.Rules.Any(candidate => candidate.ItemId == rule.ItemId
                && candidate.PersonalItemName is not null && !candidate.IsSyncedPersonalHide
                && candidate.UserId is { } id && settings.SourceUserIds.Contains(id));
            if (!anotherSource)
            {
                var synced = _rules.Rules.FirstOrDefault(candidate => candidate.ItemId == rule.ItemId
                    && candidate.UserId == targetId && candidate.IsSyncedPersonalHide);
                if (synced is not null)
                {
                    return _rules.RemovePersonal(synced.Id, targetId);
                }
            }

            return null;
        }
        finally
        {
            _mutex.Release();
        }
    }

    internal async Task<bool> DismissAsync(Guid itemId, CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_state.ReviewItems.Any(item => item.ItemId == itemId))
            {
                return false;
            }

            Save(_state with { ReviewItems = _state.ReviewItems.Where(item => item.ItemId != itemId).ToArray() });
            return true;
        }
        finally
        {
            _mutex.Release();
        }
    }

    internal async Task<bool> DeleteAsync(Guid itemId, CancellationToken cancellationToken)
    {
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var review = _state.ReviewItems.FirstOrDefault(entry => entry.ItemId == itemId);
            if (review is null)
            {
                return false;
            }

            var item = _library.GetItemById<BaseItem>(itemId);
            var deletedIds = new HashSet<Guid> { itemId };
            if (item is Audio audio && review.ItemType == "Audio")
            {
                DeleteSong(audio);
            }
            else if (item is MusicAlbum album && review.ItemType == "MusicAlbum")
            {
                var songs = _library.GetItemsResult(new InternalItemsQuery
                {
                    ParentId = album.Id,
                    Recursive = true,
                    IsVirtualItem = false,
                    IncludeItemTypes = [BaseItemKind.Audio]
                }).Items.OfType<Audio>().ToArray();
                if (songs.Length == 0)
                {
                    throw new InvalidOperationException("The album has no accessible songs to delete.");
                }

                foreach (var song in songs)
                {
                    ValidateSong(song);
                }

                foreach (var song in songs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    DeleteSong(song);
                    deletedIds.Add(song.Id);
                }

                _library.DeleteItem(album, new DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false });
            }
            else
            {
                throw new InvalidOperationException("The reviewed item is missing or no longer a song or album.");
            }

            foreach (var rule in _rules.Rules.Where(rule => deletedIds.Contains(rule.ItemId)).ToArray())
            {
                _rules.Remove(rule.Id);
            }

            Save(_state with { ReviewItems = _state.ReviewItems.Where(entry => !deletedIds.Contains(entry.ItemId)).ToArray() });
            return true;
        }
        finally
        {
            _mutex.Release();
        }
    }

    private void DeleteSong(Audio song)
    {
        ValidateSong(song);
        var path = song.Path;
        _library.DeleteItem(song, new DeleteOptions { DeleteFileLocation = true, DeleteFromExternalProvider = false });
        if (File.Exists(path))
        {
            throw new IOException("Jellyfin did not remove the song file.");
        }
    }

    private void ValidateSong(Audio song)
    {
        if (string.IsNullOrWhiteSpace(song.Path) || !_isFile(song) || !File.Exists(song.Path))
        {
            throw new InvalidOperationException("Only existing local song files can be deleted.");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _mutex.Dispose();
    }

    private void Save(State state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, state, JsonOptions);
            stream.Flush(true);
        }

        File.Move(temp, _path, true);
        _state = state;
    }

    private sealed record State
    {
        public PersonalVisibilityAutomationSettings Settings { get; init; } = new();

        public IReadOnlyList<PersonalVisibilityReviewItem> ReviewItems { get; init; } = [];
    }
}
