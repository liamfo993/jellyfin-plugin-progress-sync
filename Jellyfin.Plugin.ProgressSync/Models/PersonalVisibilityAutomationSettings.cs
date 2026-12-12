using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.ProgressSync.Models;

/// <summary>Administrator settings for personal-hide automation.</summary>
public sealed record PersonalVisibilityAutomationSettings
{
    /// <summary>Gets a value indicating whether music hides are added to the review queue.</summary>
    public bool ReviewEnabled { get; init; }

    /// <summary>Gets the users whose personal hides count towards review.</summary>
    public IReadOnlyList<Guid> ReviewUserIds { get; init; } = [];

    /// <summary>Gets the number of users required for review.</summary>
    public int Threshold { get; init; } = 2;

    /// <summary>Gets a value indicating whether new hides are copied to the shared user.</summary>
    public bool SyncEnabled { get; init; }

    /// <summary>Gets the users whose new hides are copied.</summary>
    public IReadOnlyList<Guid> SourceUserIds { get; init; } = [];

    /// <summary>Gets the shared user receiving copied hides.</summary>
    public Guid? TargetUserId { get; init; }
}
