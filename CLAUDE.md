# Working on this repository

Jellyfin plugin (C#, `Jellyfin.Plugin.WebsiteStreams/`) that shows videos and live streams from websites with an official API or feed as a Jellyfin channel. Targets **Jellyfin 12 / .NET 10 only**. See README.md for setup and behaviour.

## Which websites

- Only websites that offer their videos openly, through an official API or feed. Before adding one, check that it exists, whether it uses copy protection, and what its terms say about showing the videos to others.
- No reader that pulls streams out of web pages, and nothing that gets around copy protection, sign-ins or other access controls.
- A website is one class: `Sites/ISiteReader`, registered in `ServiceRegistrator`. Nothing else has to change, except a hint in `configPage.html` if it needs its own settings.

- `Sites/SiteFinder` adds a website from its address: known ones, PeerTube (`/api/v1/config`), or a feed named in the page's header (`<link rel="alternate">`). It never looks for streams in the page. The menu in the settings is `SiteFinder.Known`.
- `Sites/IptvReader` reads M3U playlists. Groups come from the playlist, so categories are asynchronous (`GetCategoriesAsync`), and more than 20 are combined by `IptvGroups` (id `*Sports`, with the original groups inside). Item ids come from names, never from addresses: those often hold a sign-in, so keep them out of messages and logs too. It isn't read ahead (`ReadAhead`), or a large playlist would be stored whole. No built-in playlists.
- `Sites/StreamRelay` and `Api/RelayController` pass IPTV streams (`ISiteReader.Relayed`) to Jellyfin's player from an address on this server. It keeps sign-ins out of logs and answers to viewers, and makes a proxy per playlist possible, as ffmpeg can't be given one. Only the server itself may ask, with a random name. Playlists are rewritten; the same address must always get the same name.
- With a proxy (`ProxyAddress`), nothing may connect directly or look up the provider's name itself. A wrong address is an error.
- Checked and left out: ESA (no feed or API; its list is only a web page) and the US House (live video is on YouTube, and its terms only allow news and public affairs use).

## How it hooks into Jellyfin

- `WebsiteChannel` is an `IChannel`. Jellyfin stores the listed items and **deletes** those that a new list leaves out, with favourites and progress. So a failed read throws or returns the last good list, never an empty one, and an item someone is watching is always kept.
- An item can be in one folder only, so `ItemKey` includes the folder. Items are never renamed once stored, so a live stream's key includes its title.
- Live sources set `AnalyzeDurationMs`. Without it, Jellyfin keeps reading a stream that never ends until it gives up.
- Items have no path. Jellyfin then takes its own media source for a placeholder and only uses the one from `GetChannelItemMediaInfo`.
- Jellyfin caches lists per `DataVersion` and `GetCacheKey`. Both must never return to an earlier value (`SavedAt`, `FoundItems.Version`), or an old answer comes back for items that were deleted.
- `WebsiteSearchProvider` is an `IExternalSearchProvider`. As soon as one returns anything, Jellyfin drops its own library's results, so the provider passes those on.
- Search results have to be stored items: they go in the "Found by search" folder. New items need their `PresentationUniqueKey` right away, or search shows only one of them.
- `Fetcher` refuses local addresses, except the host of a feed the administrator entered and the server's own proxy.
- Jellyfin lets a user without access to the channel list its folders by id (titles only, not playback). That's Jellyfin's own behaviour.

## Twitch page

- `Players/TwitchClient` (official Helix API, app token), `Api/TwitchController`, `Web/twitch.html`. Twitch only allows playback in its own embedded player: https, a `parent` for every host around it, at least 400x300 and nothing on top. Never fetch the stream itself.
- The page is public but empty; it fills itself with the viewer's own Jellyfin sign-in from `localStorage`. The data follows the channel's access setting. The client secret never leaves the settings.
- Problems are sent as a normal answer with `Error`, because reverse proxies may replace error pages. Jellyfin leaves nulls out of its JSON.
- Everything Twitch sends is shown with `textContent`.

## Test builds before pull requests

The maintainer tests every change on their own server **before** a PR is opened, through the beta catalog (no zip files):
1. Commit on the working branch and push. **Don't open a PR yet.**
2. Ask the maintainer, then push the same commit to `beta`. The workflow publishes `beta-<version>` and adds it to `manifest-beta.json` (KyleRobi Beta catalog). Tell them the version and what to test.
3. Open the PR only after they confirm it works.

Test builds are numbered `<latest release>.<100 + commit count>` (`0.1.0.<n>` before the first release). Install the SDK with `apt-get update && apt-get install -y dotnet-sdk-10.0` if needed.

The workflow only runs for `main`, `beta`, pull requests and tags, and only when the plugin changed, to save GitHub Actions minutes. Keep it that way.

## Testing

- Docker: `jellyfin/jellyfin:latest` (12.x) with the DLL in `/config/plugins/WebsiteStreams_<v>/`. Jellyfin answers `/System/Info/Public` before it's ready; wait for "Startup complete" in the log.
- `WEBSITESTREAMS_TEST_ARCHIVE`, `WEBSITESTREAMS_TEST_NASA`, `WEBSITESTREAMS_TEST_NOAA` (base addresses) and `WEBSITESTREAMS_TEST_HOST` (a local host that may be played from) point the plugin at a stand-in server. `WEBSITESTREAMS_TEST_TWITCH` does the same for Twitch's sign-in and API.
- For the Twitch page, use `http://localhost`, which counts as secure, and stub `player.twitch.tv` in Playwright.
- Try browsing, search (new words, and the same words at once), playback with seeking, a live stream, a website that fails, and changing the settings and back.
- Jellyfin 12's API needs `Authorization: MediaBrowser ... Token="..."` (X-Emby-Token returns 401).

## Releases

- v0.x are betas (KyleRobi Beta catalog); v1.0.0 is the first production release.
- Releases happen after the PR is merged, from the latest `main`, with the **Publish release** button, only after asking the maintainer and getting a yes each time:
  `gh api -X POST repos/kylerobi/jellyfin-plugin-website-streams/actions/workflows/build.yml/dispatches -f ref=main -f 'inputs[release_version]=X.Y.Z' -f 'inputs[changelog]=What changed, for people updating'`
- Never delete or recreate a release after the workflow ran; never edit `manifest.json` by hand except to remove a broken entry or reword a changelog. A release's version can't be reused.
- After any beta or release, refresh the catalog: `gh api -X POST repos/kylerobi/jellyfin-plugin-repo/actions/workflows/update-catalog.yml/dispatches -f ref=main`.
- Changelogs are for users, in plain words (`Changelog:` lines in commit messages; `Changelog: none` to skip).

## Tabs and Menus notice

The settings page starts with a notice that asks for the Tabs and Menus plugin (`needsTabsAndMenus`). Every plugin of the catalog has the same block; its source is `docs/needs-tabs-and-menus.html` in jellyfin-plugin-tabs-and-menus. Change it there first, then copy it.
