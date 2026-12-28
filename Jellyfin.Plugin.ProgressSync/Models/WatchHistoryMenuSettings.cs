namespace Jellyfin.Plugin.ProgressSync.Models;

/// <summary>
/// Watch History display settings.
/// </summary>
/// <param name="Enabled">Whether the user-menu link is enabled.</param>
/// <param name="RatingsEnabled">Whether to show Ratings plugin averages on history covers.</param>
/// <param name="DislikeButtonsEnabled">Whether personal dislike/hide buttons are shown.</param>
/// <param name="FavoriteDislikeEnabled">Whether adding a Symfonium favorite also hides the track or album.</param>
/// <param name="PlaylistDislikeEnabled">Whether per-user Liked songs and Hide for me playlists are maintained.</param>
public sealed record WatchHistoryMenuSettings(
    bool Enabled = false,
    bool RatingsEnabled = false,
    bool DislikeButtonsEnabled = false,
    bool FavoriteDislikeEnabled = false,
    bool PlaylistDislikeEnabled = false);
