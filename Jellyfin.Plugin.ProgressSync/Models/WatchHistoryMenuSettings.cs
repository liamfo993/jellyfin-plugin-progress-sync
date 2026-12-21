namespace Jellyfin.Plugin.ProgressSync.Models;

/// <summary>
/// Watch History display settings.
/// </summary>
/// <param name="Enabled">Whether the user-menu link is enabled.</param>
/// <param name="RatingsEnabled">Whether to show Ratings plugin averages on history covers.</param>
/// <param name="DislikeButtonsEnabled">Whether personal dislike/hide buttons are shown.</param>
/// <param name="SymfoniumShareDislikeEnabled">Whether a Symfonium share action can register a dislike.</param>
public sealed record WatchHistoryMenuSettings(
    bool Enabled = false,
    bool RatingsEnabled = false,
    bool DislikeButtonsEnabled = false,
    bool SymfoniumShareDislikeEnabled = false);
