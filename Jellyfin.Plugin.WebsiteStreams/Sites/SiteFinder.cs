using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.WebsiteStreams.Configuration;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>
/// Works out how to add a website from just its address: one this plugin knows, one that runs PeerTube, or one that
/// links to its own video feed. An IPTV playlist's address works too. It never looks for streams in the page itself.
/// </summary>
public sealed partial class SiteFinder(Fetcher fetcher, FeedReader feeds)
{
    /// <summary>The websites in the settings page's menu, ready to add.</summary>
    public static readonly IReadOnlyList<SiteConfig> Known =
    [
        new() { Type = "archive", Name = "Internet Archive" },
        new() { Type = "nasa", Name = "NASA" },
        new() { Type = "noaa", Name = "NOAA Ocean Today" },
        new()
        {
            Type = "peertube",
            Name = "Blender",
            Url = "https://video.blender.org",
            Categories = "Open movies | blender_open_movies\nBlender Studio | blender_studio\nBlender | blender_channel"
        }
    ];

    /// <summary>Websites whose videos may only play in their own player or app, so nobody has to wonder why they can't be added.</summary>
    private static readonly (string Host, string Reason)[] OwnPlayerOnly =
    [
        ("twitch.tv", "Twitch only plays in its own player. Use the Twitch page further down."),
        ("youtube.com", "YouTube only allows its videos in its own player."),
        ("youtu.be", "YouTube only allows its videos in its own player."),
        ("instagram.com", "Instagram doesn't offer other people's videos to other apps.")
    ];

    /// <exception cref="SiteException">The website can't be added, with the reason.</exception>
    public async Task<SiteConfig> FindAsync(string address, CancellationToken cancellationToken)
    {
        address = address.Trim();
        var website = SiteConfig.ParseWeb(address.Contains("://", StringComparison.Ordinal) ? address : "https://" + address);
        if (website is null || !website.Host.Contains('.', StringComparison.Ordinal))
        {
            throw new SiteException("That isn't a website's address. Write it like example.org.");
        }

        if (OwnPlayerOnly.FirstOrDefault(s => Is(website, s.Host)) is { Reason: { } reason })
        {
            throw new SiteException(reason);
        }

        if (KnownSite(website) is { } known)
        {
            return known;
        }

        if (await PeerTubeReader.RecognizeAsync(fetcher, website, cancellationToken).ConfigureAwait(false) is { } name)
        {
            var channel = ChannelPage().Match(website.AbsolutePath) is { Success: true } match ? Uri.UnescapeDataString(match.Groups[1].Value) : null;
            return new SiteConfig { Type = "peertube", Name = name, Url = website.GetLeftPart(UriPartial.Authority), Categories = channel is null ? string.Empty : $"{channel} | {channel}" };
        }

        return await FeedAsync(website, cancellationToken).ConfigureAwait(false);
    }

    private static SiteConfig? KnownSite(Uri website)
    {
        if (Is(website, "archive.org"))
        {
            var collection = ArchivePage().Match(website.AbsolutePath) is { Success: true } match ? match.Groups[1].Value : null;
            return Copy(0, collection is null ? null : $"{collection} | {collection}");
        }

        // Only the main pages: the agencies' other websites may have feeds of their own.
        return Is(website, "nasa.gov") && website.Host is "nasa.gov" or "www.nasa.gov" or "images.nasa.gov" ? Copy(1)
            : website.Host is "noaa.gov" or "www.noaa.gov" or "oceantoday.noaa.gov" or "oceanexplorer.noaa.gov" ? Copy(2)
            : website.Host is "studio.blender.org" || (website.Host is "video.blender.org" && !ChannelPage().IsMatch(website.AbsolutePath)) ? Copy(3)
            : null;

        static SiteConfig Copy(int index, string? categories = null)
            => new() { Type = Known[index].Type, Name = Known[index].Name, Url = Known[index].Url, Categories = categories ?? Known[index].Categories };
    }

    private static bool Is(Uri website, string host)
        => website.Host.Equals(host, StringComparison.OrdinalIgnoreCase) || website.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^/(?:c|video-channels)/([^/]+)")]
    private static partial Regex ChannelPage();

    [GeneratedRegex(@"^/details/([A-Za-z0-9_.\-]+)")]
    private static partial Regex ArchivePage();

    [GeneratedRegex(@"<link\b[^<>]{1,2000}>", RegexOptions.IgnoreCase)]
    private static partial Regex Links();

    [GeneratedRegex(@"\b(rel|type|href)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex Parts();

    [GeneratedRegex(@"<title[^<>]*>([^<]{1,300})</title>", RegexOptions.IgnoreCase)]
    private static partial Regex Title();

    /// <summary>The feeds a page names in its header, the standard way for a website to say that it has them.</summary>
    private static List<Uri> FeedLinks(string page, Uri website)
        => Links().Matches(page)
            .Select(link => Parts().Matches(link.Value)
                .GroupBy(p => p.Groups[1].Value.ToLowerInvariant())
                .ToDictionary(g => g.Key, g => WebUtility.HtmlDecode(g.First().Groups[2].Value + g.First().Groups[3].Value + g.First().Groups[4].Value)))
            .Where(p => p.GetValueOrDefault("rel")?.Contains("alternate", StringComparison.OrdinalIgnoreCase) == true
                && p.GetValueOrDefault("type")?.ToLowerInvariant() is "application/rss+xml" or "application/atom+xml")
            .Select(p => Uri.TryCreate(website, p.GetValueOrDefault("href"), out var url) ? SiteConfig.ParseWeb(url.AbsoluteUri) : null)
            .OfType<Uri>()
            .Distinct()
            .Take(5)
            .ToList();

    private async Task<SiteConfig> FeedAsync(Uri website, CancellationToken cancellationToken)
    {
        var page = await fetcher.GetTextAsync(website, TimeSpan.FromMinutes(1), website.Host, cancellationToken, maxBytes: IptvReader.MaxBytes).ConfigureAwait(false);
        if (IptvReader.IsList(page))
        {
            return new SiteConfig { Type = "iptv", Name = website.Host, Url = website.AbsoluteUri };
        }

        if (IptvReader.IsStream(page))
        {
            throw new SiteException("This is the address of one stream, not of a website or a list of channels.");
        }

        if (await VideosInAsync(website).ConfigureAwait(false))
        {
            return Feed(website);
        }

        var links = FeedLinks(page, website);
        foreach (var link in links)
        {
            // A page may not send Jellyfin to a device in the home. Once added, a feed's own host is trusted.
            if (link.Host != website.Host)
            {
                try
                {
                    await Fetcher.CheckAddressAsync(link, null, cancellationToken).ConfigureAwait(false);
                }
                catch (SiteException)
                {
                    continue;
                }
            }

            if (await VideosInAsync(link).ConfigureAwait(false))
            {
                return Feed(link);
            }
        }

        throw new SiteException(links.Count > 0
            ? $"{website.Host} has a feed, but there are no videos in it that can be played."
            : $"{website.Host} doesn't offer a video feed or another official list of its videos, so it can't be added.");

        SiteConfig Feed(Uri feed)
        {
            var title = Text.Plain(Title().Match(page).Groups[1].Value, 80);
            return new SiteConfig { Type = feeds.Type, Name = title.Length > 0 ? title : website.Host, Url = feed.AbsoluteUri };
        }

        async Task<bool> VideosInAsync(Uri feed)
        {
            try
            {
                return (await feeds.GetItemsAsync(new SiteConfig { Url = feed.AbsoluteUri }, "all", 1, cancellationToken).ConfigureAwait(false)).Count > 0;
            }
            catch (SiteException)
            {
                return false;
            }
        }
    }
}
