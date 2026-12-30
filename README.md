# Website Streams

Adds a channel to Jellyfin with videos and live streams from websites that offer them through an official API or feed. People browse it, search it and play from it in the Jellyfin app they already use.

- **Internet Archive:** films from the collections you choose. The Prelinger Archives, classic TV commercials and NASA are set up to begin with.
- **NASA:** videos from the NASA Image and Video Library, in categories you choose.
- **NOAA Ocean Today:** short films about the ocean from the U.S. agency NOAA, in the public domain unless noted.
- **Blender:** the Blender Studio's animated films, and Blender's other videos.
- **PeerTube:** any website that runs PeerTube, including its live streams. You choose the channels.
- **Video feeds:** any website that publishes its videos as an RSS or Atom feed, including video podcasts. Live streams in a feed (HLS) work too.
- **IPTV playlists:** the channels and videos in an M3U playlist, sorted into the playlist's own groups. When it has more than 20, they're combined into broad ones like Sports, News and Movies, with the original groups inside.
- **In Jellyfin's search:** searching in Jellyfin also asks the websites, and shows what they find under Videos. You can turn this off.
- **Fresh links:** the plugin asks the website for the video's address when someone presses play, so links that expire keep working.
- **Per person:** the channel follows Jellyfin's own channel access, on each user's **Access** tab.

## What it doesn't do

- It doesn't play copy-protected streams, or get around a website's sign-in, payment or viewing limits.
- It doesn't pull streams out of ordinary web pages. A website needs an official API or a feed.

You're responsible for having the right to show a website's videos to the people who use your server.

## Install

1. In Jellyfin, open **Dashboard → Plugins → Repositories**, click **+** and add:
   - Name: `KyleRobi Beta`
   - URL: `https://raw.githubusercontent.com/kylerobi/jellyfin-plugin-repo/main/manifest-beta.json`
2. Open the plugin **Catalog**, install **Website Streams** and restart Jellyfin.

Requires Jellyfin 12 or newer.

**Tabs and Menus:** Website Streams is meant to run together with [Tabs and Menus](https://github.com/kylerobi/jellyfin-plugin-tabs-and-menus). If that plugin is missing, the settings page offers to install it; if you still have Custom Tabs, it offers to replace it and keeps your tabs and settings. Website Streams works without it too.

## Set it up

1. Open **Dashboard → Website Streams**. Choose a website from the menu and press **Add**, or type a website's address and press **Find and add**. That works for the websites in the menu, for PeerTube websites, for websites that link to their own video feed, and for the address of an IPTV playlist.
2. Change the categories if you like, and press **Test** to see whether each one works.
3. Press **Save**. The channel appears on the home screen after a reload.

The **Read website lists** task (**Dashboard → Scheduled Tasks**) reads every category every six hours, so videos can be found before anyone has opened their category.

## IPTV playlists

- Only add playlists you have the right to use and to show to the people on your server.
- To choose the groups, write them in the website's categories, one per line. A line like `My sports | US Sports` gives a group a name of your own, and `Sports | *Sports` takes everything in the broad Sports group.
- Each group shows its first 500 channels. Searching finds the others too.
- Channels that say they're copy protected are left out, and so are ones that aren't on `http://` or `https://`.
- There's no TV guide. For a guide and recordings, add the playlist to Jellyfin's own Live TV instead.
- A playlist's address may hold your sign-in with the provider. Only administrators can see it, in the settings. The channels' own addresses stay inside the plugin: viewers and Jellyfin's playback logs get an address on your server instead.

### Use a proxy

Tick **Use a proxy** on a playlist to read it and play its streams through an HTTP or SOCKS proxy, for example one from a VPN container.

- Enter the address with its port, like `http://10.0.0.5:8888` or `socks5://10.0.0.5:1080`. For a proxy with a sign-in, write `http://name:password@10.0.0.5:8888`, with special characters percent-encoded (`@` is `%40`).
- To use one proxy for several playlists, enter it once under **Options** and leave the playlists' own boxes empty.
- **Test proxy** asks for the playlist through the proxy, and says whether the proxy or the provider is the problem.
- When the proxy doesn't work, the playlist's streams don't play. They never fall back to a direct connection.
- Channel logos are still fetched directly, by Jellyfin.

## Twitch page

An optional page where people browse and search live Twitch channels and watch them in Twitch's own player. Twitch doesn't allow its streams in other players, so this is a page of its own and not part of the channel.

1. Register a free application on [Twitch's developer site](https://dev.twitch.tv/console/apps), with `http://localhost` as the OAuth redirect URL.
2. Enter its client ID and secret under **Dashboard → Website Streams → Twitch page**, press **Test**, then **Save**.
3. Add the address shown there, which ends in `/WebsiteStreams/Twitch`, to Jellyfin's menu, for example with [Custom Menu Links](https://github.com/kylerobi/jellyfin-plugin-custom-menu-links).

- It works where Jellyfin is opened in a browser with an `https://` address, on a screen at least 400 pixels wide. On a phone, that means sideways. TV apps can't show it.
- People need to be signed in to Jellyfin in that browser, and to have access to the Website Streams channel.
- The player and the pictures come straight from Twitch, so Twitch sees each viewer's address and shows its ads. Searches go through your server.

## Good to know

- Streams pass through your server, which repackages them for each device and converts them when a device needs it. That uses your internet connection, and sometimes the processor.
- The latest 300 videos found by searches are kept for up to seven days in a **Found by search** folder that everyone with access to the channel can open. It doesn't say who searched.
- When a website can't be reached, the videos that were already listed stay.
- Links to devices on your local network are refused, unless they're on the same host as the feed or playlist you entered.

## Build

`./build.sh` builds `dist/Jellyfin.Plugin.WebsiteStreams.dll` with the official .NET SDK image.
