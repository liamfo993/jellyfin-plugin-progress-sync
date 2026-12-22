using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Jellyfin.Plugin.ProgressSync.Models;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ProgressSync.Services;

/// <summary>
/// Persists and publishes per-user and global media visibility rules.
/// </summary>
public sealed class MediaVisibilityStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly Lock _writeLock = new();
    private readonly string _path;
    private readonly ILogger<MediaVisibilityStore> _logger;
    private readonly HashSet<(Guid UserId, Guid ItemId)> _favoriteUnhides;
    private volatile IReadOnlyList<MediaVisibilityRule> _rules;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediaVisibilityStore"/> class.
    /// </summary>
    /// <param name="applicationPaths">The server application paths.</param>
    /// <param name="logger">The logger.</param>
    public MediaVisibilityStore(IApplicationPaths applicationPaths, ILogger<MediaVisibilityStore> logger)
        : this(Path.Combine(applicationPaths.PluginConfigurationsPath, "Jellyfin.Plugin.ProgressSync", "media-visibility.json"), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MediaVisibilityStore"/> class with an explicit path.
    /// </summary>
    /// <param name="path">The settings file path.</param>
    /// <param name="logger">The logger.</param>
    internal MediaVisibilityStore(string path, ILogger<MediaVisibilityStore> logger)
    {
        _path = path;
        _logger = logger;
        _rules = Load();
        _favoriteUnhides = LoadFavoriteUnhides();
    }

    /// <summary>Gets the current immutable rules snapshot.</summary>
    public IReadOnlyList<MediaVisibilityRule> Rules => _rules;

    /// <summary>Records that a user explicitly unhid a favorite-created hide.</summary>
    /// <param name="userId">The user identifier.</param>
    /// <param name="itemId">The media item identifier.</param>
    public void SuppressFavoriteHide(Guid userId, Guid itemId)
    {
        lock (_writeLock)
        {
            if (_favoriteUnhides.Add((userId, itemId)))
            {
                SaveFavoriteUnhides();
            }
        }
    }

    /// <summary>Clears an explicit favorite-hide unhide tombstone.</summary>
    /// <param name="userId">The user identifier.</param>
    /// <param name="itemId">The media item identifier.</param>
    public void AllowFavoriteHide(Guid userId, Guid itemId)
    {
        lock (_writeLock)
        {
            if (_favoriteUnhides.Remove((userId, itemId)))
            {
                SaveFavoriteUnhides();
            }
        }
    }

    /// <summary>Returns whether reconciliation must not recreate this favorite hide.</summary>
    /// <param name="userId">The user identifier.</param>
    /// <param name="itemId">The media item identifier.</param>
    /// <returns><see langword="true"/> when the explicit unhide is active.</returns>
    public bool IsFavoriteHideSuppressed(Guid userId, Guid itemId)
    {
        lock (_writeLock)
        {
            return _favoriteUnhides.Contains((userId, itemId));
        }
    }

    /// <summary>Adds and persists a rule.</summary>
    /// <param name="rule">The rule to add.</param>
    public void Add(MediaVisibilityRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        lock (_writeLock)
        {
            Save(_rules.Append(rule).ToArray());
        }
    }

    /// <summary>Adds a personal rule unless the user already has one for the item.</summary>
    /// <param name="rule">The personal rule to add.</param>
    /// <returns>The existing or new rule.</returns>
    public MediaVisibilityRule AddPersonal(MediaVisibilityRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        lock (_writeLock)
        {
            var existing = _rules.FirstOrDefault(candidate => candidate.PersonalItemName is not null
                && candidate.UserId == rule.UserId && candidate.ItemId == rule.ItemId);
            if (existing is not null)
            {
                return existing;
            }

            Save(_rules.Append(rule).ToArray());
            return rule;
        }
    }

    internal void AddPersonalRange(IEnumerable<MediaVisibilityRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        lock (_writeLock)
        {
            var existing = _rules.Where(rule => rule.PersonalItemName is not null)
                .Select(rule => (rule.UserId, rule.ItemId)).ToHashSet();
            var additions = rules.Where(rule => existing.Add((rule.UserId, rule.ItemId))).ToArray();
            if (additions.Length > 0)
            {
                Save(_rules.Concat(additions).ToArray());
            }
        }
    }

    /// <summary>Removes a personal rule owned by the specified user.</summary>
    /// <param name="ruleId">The rule id.</param>
    /// <param name="userId">The owner id.</param>
    /// <returns>The removed rule, or null when it is not owned by the user.</returns>
    public MediaVisibilityRule? RemovePersonal(Guid ruleId, Guid userId)
    {
        lock (_writeLock)
        {
            var rule = _rules.FirstOrDefault(candidate => candidate.Id == ruleId
                && candidate.UserId == userId && candidate.PersonalItemName is not null);
            if (rule is null)
            {
                return null;
            }

            Save(_rules.Where(candidate => candidate.Id != ruleId).ToArray());
            return rule;
        }
    }

    /// <summary>Adds and persists several rules together.</summary>
    /// <param name="rules">The rules to add.</param>
    public void AddRange(IEnumerable<MediaVisibilityRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var newRules = rules.ToArray();
        if (newRules.Length == 0)
        {
            return;
        }

        lock (_writeLock)
        {
            Save(_rules.Concat(newRules).ToArray());
        }
    }

    /// <summary>Removes and persists a rule.</summary>
    /// <param name="ruleId">The rule id.</param>
    /// <returns>The removed rule, or <see langword="null"/> when it did not exist.</returns>
    public MediaVisibilityRule? Remove(Guid ruleId)
    {
        lock (_writeLock)
        {
            var rule = _rules.FirstOrDefault(candidate => candidate.Id == ruleId);
            if (rule is null)
            {
                return null;
            }

            Save(_rules.Where(candidate => candidate.Id != ruleId).ToArray());
            return rule;
        }
    }

    private void Save(IReadOnlyList<MediaVisibilityRule> rules)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tempPath = _path + ".tmp";
        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, rules, JsonOptions);
            stream.Flush(true);
        }

        if (File.Exists(_path))
        {
            File.Replace(tempPath, _path, null);
        }
        else
        {
            File.Move(tempPath, _path);
        }

        _rules = rules.ToArray();
    }

    private IReadOnlyList<MediaVisibilityRule> Load()
    {
        if (!File.Exists(_path))
        {
            return [];
        }

        try
        {
            using var stream = File.OpenRead(_path);
            return JsonSerializer.Deserialize<MediaVisibilityRule[]>(stream, JsonOptions)
                ?? throw new JsonException("Media visibility rules must be a JSON array.");
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Progress Sync: could not read media visibility rules from {Path}", _path);
            return [];
        }
    }

    private HashSet<(Guid UserId, Guid ItemId)> LoadFavoriteUnhides()
    {
        var path = _path + ".favorite-unhides.json";
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            using var stream = File.OpenRead(path);
            var entries = JsonSerializer.Deserialize<string[]>(stream, JsonOptions) ?? [];
            var result = new HashSet<(Guid UserId, Guid ItemId)>();
            foreach (var entry in entries)
            {
                var separator = entry.LastIndexOf(':');
                if (separator > 0
                    && Guid.TryParse(entry[..separator], out var userId)
                    && Guid.TryParse(entry[(separator + 1)..], out var itemId))
                {
                    result.Add((userId, itemId));
                }
            }

            return result;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Progress Sync: could not read favorite unhide state from {Path}", path);
            return [];
        }
    }

    private void SaveFavoriteUnhides()
    {
        var path = _path + ".favorite-unhides.json";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tempPath = path + ".tmp";
        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(
                stream,
                _favoriteUnhides
                    .Select(entry => entry.UserId.ToString("D") + ":" + entry.ItemId.ToString("D"))
                    .ToArray(),
                JsonOptions);
            stream.Flush(true);
        }

        if (File.Exists(path))
        {
            File.Replace(tempPath, path, null);
        }
        else
        {
            File.Move(tempPath, path);
        }
    }
}
