# Architecture

Progress Sync is a Jellyfin server plugin (`net10.0`, Jellyfin 12.1+) plus a small script that runs
in the web client. Copying and syncing happen on the server; the script only adds the button and
dialog.

```
jellyfin-web                                   Jellyfin server
 index.html ◄── File Transformation ◄────────── IndexTransformer (adds <script>)
 progressSync.js ─── GET  /ProgressSync/ClientScript
   button + dialog ─ REST /ProgressSync/* ────► ProgressSyncController
                                                  ├─ ProgressCopier   copy logic
                                                  └─ LinkStore        links.json
                                                LinkSyncService ◄── IUserDataManager.UserDataSaved
```

## Copying progress

`ProgressCopier` copies four fields of `UserItemData`: `PlaybackPositionTicks`, `Played`,
`PlayCount` and `LastPlayedDate`. Everything else (favorite, rating, stream choices) is kept from
the target. `Likes` is never assigned, because its setter overwrites `Rating`.

- **Scope.** Movie or episode: the item and all its versions. Season or series: its episodes from
  `Season/Series.GetEpisodes(user, …)`, enumerated as the target user. Missing episodes are skipped.
- **Audio.** A music track is copied as a single playable item.
- **Access.** Every item is re-resolved with `ILibraryManager.GetItemById(id, user)` for both users,
  which applies library access and parental rules (`BaseItem.IsVisible` only checks parental
  rules). Items the source can't see are skipped, not reset.
- **Cache coherence.** User data is read with `GetUserDataBatch` (cache first), cloned before it is
  changed, and saved through the cached item instance, so later playback reports don't overwrite a
  copy with stale data.

## Links

A link is `{ Id, CreatorUserId, PartnerUserId, RootItemId, Mode, CreatedUtc }`. Title-page links use
the series for episodes, seasons and series, and the primary version for movies. The admin Progress
sync tab can also create a link rooted at an individual episode.

| Mode    | Flow                | Visible to / removable by |
|---------|---------------------|---------------------------|
| Follow  | partner → creator   | creator                   |
| Mirror  | both ways           | creator and partner       |

Creating a link first copies the partner's progress for the whole root to the creator.

`LinkSyncService` subscribes to `IUserDataManager.UserDataSaved`. For an episode, movie, or audio save it
looks up links on the item's root and, for episodes, on the episode itself, and copies the saved
data to every user reachable from the saving user. The server raises the event synchronously on the saving thread, so the plugin's own writes
re-enter the handler on the same thread. A `[ThreadStatic]` set of users already written stops
loops and lets changes pass along chains of links, writing each user at most once. Saves with
reason `UpdateUserRating` or `Import` (NFO imports on temporary items) are ignored, and the original
save reason is kept so the server still throttles client notifications for playback progress.

## Storage

Links live in `<plugin configurations>/Jellyfin.Plugin.ProgressSync/links.json`, outside the
plugin's own folder so upgrades keep them. Reads use an immutable snapshot indexed by root item;
writes take a lock, write a temp file and swap it in with `File.Replace`, keeping `links.json.bak`.
A corrupt file falls back to the backup. A file that exists but can't be read puts the store in
read-only mode, so it is never overwritten. Links of deleted users are dropped on the next write.

## Web client

Server plugins have no supported way to extend jellyfin-web, so the plugin uses the File
Transformation plugin:

- `WebInjectionService` finds File Transformation through `AssemblyLoadContext` at startup and
  registers `IndexTransformer` for `index.html`. The payload is built through File Transformation's
  own `JObject` type, so the plugin doesn't ship Newtonsoft.Json.
- File Transformation also matches that key as a regex against other paths (for example
  `itemDetails-index-html.<hash>.chunk.js`). `IndexTransformer` therefore only modifies documents
  that start with `<!DOCTYPE html` or `<html`, and returns everything else unchanged.
- The script URL is relative (`../ProgressSync/ClientScript?v=<module version id>`), so it works
  with any base URL, and the version changes with every build.

`progressSync.js` listens for jellyfin-web's `viewshow` event on `#itemDetailPage`. It adds the sync
button and, on movie and episode pages, the watch-status button next to the other actions.
It also loads `seerrMusicSearch.js`, which adds a separate music-results section to Jellyfin's
`#searchPage` when SeerrNG is configured. The section only requests albums through SeerrNG, uses the
authenticated Jellyfin user's linked SeerrNG account for attribution, and deliberately avoids
Jellyfin Enhanced's Seerr section classes and movie/TV result path.
`WatchHistory.html` and `WatchHistory.js` provide a dashboard registered in the main menu, with
per-user expandable histories. Expanding a user loads up to 25 accessible completed movies and
episodes plus up to 25 partially watched movies and episodes. User and item names are inserted as
text. The four history tabs appear before the API requests complete, and completed and in-progress
history load independently. The page reloads after a sync change because the details page only
refreshes part of itself when user data changes.

`ConcurrentStreamLimitService` listens for playback-start and playback-progress events and compares
sessions with a playing item against each user's persisted limit. It serializes decisions, requests
a stop for the per-user configured newest or oldest session or sessions with Jellyfin's playstate
command, and retries an unconfirmed stop no more than once every 30 seconds. A zero or missing limit
means unlimited.

`PushoverNotificationService` listens for movie/episode additions and removals, watched-state saves,
and playback starts/stops. It sends enabled events to the Pushover messages API using credentials
stored in the plugin configuration directory. The Notifications tab never reads credentials back
to the browser; it reports only whether both are configured. Users can save event preferences,
replace or clear credentials, and send a test message.

`SeerrMusicSettingsStore` stores the SeerrNG base URL and API key in the plugin configuration
directory. The Seerr music settings tab never returns the saved key to the browser. Search and
artist lookups are proxied through authenticated plugin routes; album requests resolve the current
Jellyfin user's linked SeerrNG account and submit the request on its behalf. SeerrNG handles
approval and Lidarr delivery, so Lidarr credentials remain configured in SeerrNG. Regular Seerr
does not provide this music API.

`MediaVisibilityService` applies per-user and global rules by adding rule-specific item tags and
adding those tags to the targeted users' Jellyfin blocked-tag policies. It tags the selected item
and its descendants (for example, tracks under an album). Optional annual visible windows are
evaluated using the server's local date; rules are reconciled on startup, after admin changes, and
once per minute. This uses Jellyfin's server-side parental visibility checks rather than hiding
items only in jellyfin-web, so clients that use Jellyfin's normal item-access APIs receive the same
restrictions. Rule data is stored in `media-visibility.json`; only the plugin's own generated tags
are managed, and unrelated item tags and user policy settings are preserved.

Personal song and album hides use the same enforcement service, with a recorded name and type to
distinguish them from administrator-created rules. User endpoints only expose and remove the
caller's own personal rules; item names are snapshots from when the caller could access the item.
The Web injection adds hide controls and requests a next-track action for a hidden current song.
The user's Watch History menu lists personal hides and allows them to be removed; other overlapping
visibility rules continue to apply. Favorites use Jellyfin's existing controls and do not change
shuffle behavior. The full Now Playing page uses its own playback controls, including for remote
players. For hidden songs, the personal rules response includes an album artwork id only when the
caller can access the album. The menu falls back to a music icon if artwork cannot be loaded.
Movies and series use separate personal-hide endpoints and a separate Watch History tab, keeping
the existing music endpoints compatible. Series rules also apply to descendants. Artwork uses
Jellyfin's normal image endpoint and falls back to a type icon when unavailable.

Watch history, playback limits, notifications, media visibility, and progress sync are separate
tabs in the plugin page navigation. The Progress sync tab groups one-time copies, continuous links,
and global profiles into separate guided sections.

## REST API

All routes start with `/ProgressSync`. User routes act on the caller only; no route accepts a
target user. The elevated admin routes provide an explicit source/target workflow on the plugin
Progress sync tab and verify that both users can access the selected item before copying or linking it.

| Route | Access | Purpose |
|---|---|---|
| `POST /Items/{itemId}/CopyFrom/{sourceUserId}` | user | Copy progress to the caller |
| `GET /Items/{itemId}/WatchStatus` | user | Enabled users' accessible movie or episode watch status |
| `GET /RecentlyWatched/Users` | user | Enabled users for the watch history dashboard |
| `GET /RecentlyWatched/Users/{userId}` | user | Up to 25 recent completed, accessible movies and 25 episodes for a user |
| `GET /InProgress/Users/{userId}` | user | Up to 25 recent accessible in-progress movies and 25 episodes, with percentage when runtime is known |
| `GET /Items/{itemId}/Links` | user | Links on the item's root visible to the caller |
| `POST /Items/{itemId}/Links` | user | Create or update a link, then copy the partner's progress |
| `DELETE /Links/{linkId}` | user | Remove a link the caller may remove (404 otherwise) |
| `GET /ClientScript` | anonymous | The web client script |
| `GET /Admin/Overview` | admin | Integration status and all links, for the Progress sync tab |
| `GET /Admin/Items` | admin | Search movies, series, and audio for sync setup |
| `POST /Admin/Sync` | admin | Copy once or create a one-way/two-way continuous link |
| `DELETE /Admin/Links/{linkId}` | admin | Deactivate any continuous link |
| `GET /Admin/GlobalSettings` | admin | Current global settings and enabled user options |
| `POST /Admin/GlobalProfiles` | admin | Add a global one-way or two-way user-pair profile |
| `DELETE /Admin/GlobalProfiles/{profileId}` | admin | Deactivate one global sync profile |
| `POST /Admin/GlobalSettings` | admin | Replace all global sync profiles |
| `GET /Admin/StreamLimits` | admin | Enabled users and current per-user stream limits |
| `POST /Admin/StreamLimits` | admin | Replace per-user stream limits and stop-newest/oldest policy (0 means unlimited; maximum is 100) |
| `GET /Admin/Visibility` | admin | Enabled users and configured media visibility rules |
| `GET /Admin/Visibility/Items?search=...` | admin | Search movies, shows, seasons, episodes, albums, and tracks |
| `POST /Admin/Visibility` | admin | Add an always-hidden or annually scheduled rule for one user or all users |
| `DELETE /Admin/Visibility/{ruleId}` | admin | Remove a visibility rule |
| `GET /PersonalMusicVisibility` | user | List the caller's personal song and album hides |
| `POST /PersonalMusicVisibility/{itemId}` | user | Hide an accessible song or album for the caller |
| `DELETE /PersonalMusicVisibility/{ruleId}` | user | Remove the caller's personal hide |
| `GET /Admin/PersonalVisibilityAutomation` | admin | Read hide automation settings and the music deletion review queue |
| `PUT /Admin/PersonalVisibilityAutomation` | admin | Save selected users, review threshold and hide-sync settings |
| `POST /Admin/PersonalVisibilityAutomation/SyncExisting` | admin | Copy existing personal hides from selected sources to the shared target |
| `POST /Admin/PersonalVisibilityAutomation/Review/{itemId}/Dismiss` | admin | Dismiss a music review entry |
| `POST /Admin/PersonalVisibilityAutomation/Review/{itemId}/Delete` | admin | Approve permanent deletion of a reviewed song or album's tracks |
| `GET /PersonalVideoVisibility` | user | List the caller's personal movie and series hides |
| `POST /PersonalVideoVisibility/{itemId}` | user | Hide an accessible movie or series for the caller |
| `DELETE /PersonalVideoVisibility/{ruleId}` | user | Remove the caller's personal hide |
| `GET /Admin/Pushover` | admin | Pushover event preferences and configured-credential status |
| `POST /Admin/Pushover` | admin | Save Pushover event preferences and optionally replace or clear credentials |
| `POST /Admin/Pushover/Test` | admin | Send a test Pushover message |
| `GET /Admin/SeerrMusic` | admin | SeerrNG URL and configured-credential status |
| `POST /Admin/SeerrMusic` | admin | Save or clear the SeerrNG URL and API key |
| `POST /Admin/SeerrMusic/Test` | admin | Verify the SeerrNG API key |
| `GET /SeerrMusic/Status` | user | Whether SeerrNG music search is configured |
| `GET /SeerrMusic/Search?query=...` | user | Search SeerrNG music catalogs for artists, albums, and tracks |
| `GET /SeerrMusic/Artist/{musicBrainzId}` | user | List an artist's releases |
| `POST /SeerrMusic/Request` | user | Request an album as the user's linked SeerrNG account |
| `GET /SeerrMusicSearchScript` | anonymous | The music search module |

Requests without a user (such as API keys) get 403 on user routes.
