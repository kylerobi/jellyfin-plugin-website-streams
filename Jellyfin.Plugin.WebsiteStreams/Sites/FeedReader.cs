using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Plugin.WebsiteStreams.Configuration;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>Any website that publishes its videos as a feed: RSS (including podcasts and Media RSS) or Atom.</summary>
public sealed class FeedReader(Fetcher fetcher) : ISiteReader
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Itunes = "http://www.itunes.com/dtds/podcast-1.0.dtd";
    private static readonly XNamespace Media = "http://search.yahoo.com/mrss/";

    public string Type => "feed";

    public string Name => "Video feed";

    public IReadOnlyList<SiteCategory> Categories(SiteConfig site) => [new SiteCategory("all", "All videos")];

    public async Task<IReadOnlyList<SiteItem>> GetItemsAsync(SiteConfig site, string categoryId, int limit, CancellationToken cancellationToken)
        => (await ReadAsync(site, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false)).Take(limit).Select(e => e.Item).ToList();

    public async Task<IReadOnlyList<SiteItem>> SearchAsync(SiteConfig site, string term, int limit, CancellationToken cancellationToken)
    {
        var words = Text.Words(term).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var all = await ReadAsync(site, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        return words.Length == 0
            ? []
            : all.Select(e => e.Item)
                .Where(i => words.All(w => CultureInfo.InvariantCulture.CompareInfo.IndexOf(i.Title, w, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0))
                .Take(limit)
                .ToList();
    }

    public async Task<StreamLink> GetStreamAsync(SiteConfig site, string itemId, int maxHeight, CancellationToken cancellationToken)
    {
        // Read again, because the addresses in a feed can change or expire.
        var entry = (await ReadAsync(site, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false)).FirstOrDefault(e => e.Item.Id == itemId);
        if (entry.Files is not { Count: > 0 } files)
        {
            throw new SiteException("The video is no longer in the feed.");
        }

        var best = files
            .OrderBy(f => maxHeight > 0 && f.Height > maxHeight ? f.Height : 0)
            .ThenByDescending(f => f.Height)
            .First();
        return new StreamLink(best.Url, entry.Item.Live);
    }

    private static List<(SiteItem Item, List<(Uri Url, int Height, bool Playlist)> Files)> Parse(string text, Uri address)
    {
        XDocument xml;
        try
        {
            // Without DTDs a feed can neither pull in other files nor blow itself up.
            using var reader = XmlReader.Create(new StringReader(text.TrimStart()), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            xml = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new SiteException($"{address.Host} didn't send a feed.", ex);
        }

        var entries = xml.Descendants("item").Concat(xml.Descendants(Atom + "entry")).ToList();
        if (entries.Count == 0 && xml.Root?.Name.LocalName is not ("rss" or "feed"))
        {
            throw new SiteException($"{address.Host} didn't send a feed.");
        }

        var channelImage = Web(xml.Descendants(Itunes + "image").FirstOrDefault(i => i.Parent?.Name.LocalName == "channel")?.Attribute("href")?.Value, address)
            ?? Web(xml.Root?.Element("channel")?.Element("image")?.Element("url")?.Value, address);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<(SiteItem, List<(Uri, int, bool)>)>();
        foreach (var entry in entries)
        {
            var files = entry.Elements("enclosure").Select(e => File(e.Attribute("url")?.Value, e))
                .Concat(entry.Descendants(Media + "content").Select(e => File(e.Attribute("url")?.Value, e)))
                .Concat(entry.Elements(Atom + "link").Where(l => l.Attribute("rel")?.Value == "enclosure").Select(e => File(e.Attribute("href")?.Value, e)))
                .OfType<(Uri Url, int Height, bool Playlist)>()
                .DistinctBy(f => f.Url.AbsoluteUri)
                .ToList();
            if (files.Count == 0)
            {
                continue;
            }

            var id = Value(entry.Element("guid")) ?? Value(entry.Element(Atom + "id")) ?? Value(entry.Element("link")) ?? files[0].Url.AbsoluteUri;
            if (!seen.Add(id))
            {
                continue;
            }

            var title = Text.Plain(Value(entry.Element("title")) ?? Value(entry.Element(Atom + "title")) ?? Value(entry.Descendants(Media + "title").FirstOrDefault()), 200);
            var length = Text.Length(Value(entry.Element(Itunes + "duration")))
                ?? entry.Descendants(Media + "content").Select(c => Text.Length(c.Attribute("duration")?.Value)).FirstOrDefault(l => l is not null);
            var image = Web(entry.Descendants(Media + "thumbnail").FirstOrDefault()?.Attribute("url")?.Value, address)
                ?? Web(entry.Element(Itunes + "image")?.Attribute("href")?.Value, address)
                ?? channelImage;
            var about = Value(entry.Element("description")) ?? Value(entry.Element(Atom + "summary")) ?? Value(entry.Descendants(Media + "description").FirstOrDefault());
            var date = Text.Date(Value(entry.Element("pubDate")) ?? Value(entry.Element(Atom + "published")) ?? Value(entry.Element(Atom + "updated")));
            var live = length is null && files[0].Playlist;
            list.Add((new SiteItem(id, title.Length > 0 ? title : files[0].Url.Segments[^1], image, Text.Plain(about, 1500), date, length, live), files));
        }

        return list;

        (Uri Url, int Height, bool Playlist)? File(string? link, XElement element)
        {
            if (Web(link, address) is not { } url)
            {
                return null;
            }

            var type = element.Attribute("type")?.Value.ToLowerInvariant() ?? string.Empty;
            var playlist = type.Contains("mpegurl", StringComparison.Ordinal) || HlsPlaylist.IsOne(url);
            var video = playlist || type.StartsWith("video/", StringComparison.Ordinal) || element.Attribute("medium")?.Value == "video"
                || (type.Length == 0 && Path.GetExtension(url.AbsolutePath).ToLowerInvariant() is ".mp4" or ".m4v" or ".webm" or ".mov");
            _ = int.TryParse(element.Attribute("height")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var height);
            return video ? (url, height, playlist) : null;
        }
    }

    private static string? Value(XElement? element) => string.IsNullOrWhiteSpace(element?.Value) ? null : element.Value.Trim();

    private static Uri? Web(string? link, Uri address)
        => !string.IsNullOrWhiteSpace(link) && Uri.TryCreate(address, link.Trim(), out var url) ? SiteConfig.ParseWeb(url.AbsoluteUri) : null;

    private async Task<List<(SiteItem Item, List<(Uri Url, int Height, bool Playlist)> Files)>> ReadAsync(SiteConfig site, TimeSpan keep, CancellationToken cancellationToken)
    {
        var address = SiteConfig.ParseWeb(site.Url) ?? throw new SiteException("The feed needs an address that starts with http:// or https://.");
        return Parse(await fetcher.GetTextAsync(address, keep, address.Host, cancellationToken).ConfigureAwait(false), address);
    }
}
