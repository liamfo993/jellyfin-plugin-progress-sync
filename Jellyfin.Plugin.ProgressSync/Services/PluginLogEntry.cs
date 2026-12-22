using System;

namespace Jellyfin.Plugin.ProgressSync.Services;

/// <summary>A plugin log entry.</summary>
/// <param name="TimestampUtc">The UTC timestamp.</param>
/// <param name="Category">The plugin subsystem.</param>
/// <param name="Message">The action or result.</param>
public sealed record PluginLogEntry(DateTime TimestampUtc, string Category, string Message);
