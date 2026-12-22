using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Jellyfin.Plugin.ProgressSync.Services;

/// <summary>Stores a bounded in-memory log of actions performed by this plugin.</summary>
public sealed class PluginLogStore
{
    private const int Capacity = 500;
    private readonly Lock _lock = new();
    private readonly LinkedList<PluginLogEntry> _entries = [];

    /// <summary>Gets the newest entries first.</summary>
    public IReadOnlyList<PluginLogEntry> Entries
    {
        get
        {
            lock (_lock)
            {
                return _entries.ToArray();
            }
        }
    }

    /// <summary>Adds a plugin log entry.</summary>
    /// <param name="category">The plugin subsystem.</param>
    /// <param name="message">The action or result.</param>
    public void Add(string category, string message)
    {
        lock (_lock)
        {
            _entries.AddFirst(new PluginLogEntry(DateTime.UtcNow, category, message));
            while (_entries.Count > Capacity)
            {
                _entries.RemoveLast();
            }
        }
    }

    /// <summary>Clears the plugin log.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
        }
    }
}
