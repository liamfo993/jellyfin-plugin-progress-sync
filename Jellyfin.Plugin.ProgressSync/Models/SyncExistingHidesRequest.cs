using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.ProgressSync.Models;

/// <summary>Identifies the saved source and target users for an existing-hide sync.</summary>
public sealed record SyncExistingHidesRequest
{
    /// <summary>Gets the selected source users.</summary>
    public IReadOnlyList<Guid> SourceUserIds { get; init; } = [];

    /// <summary>Gets the selected target user.</summary>
    public Guid TargetUserId { get; init; }
}
