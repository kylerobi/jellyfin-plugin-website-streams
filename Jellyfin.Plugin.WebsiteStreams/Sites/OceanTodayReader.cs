using System.Xml;
using System.Xml.Linq;
using Jellyfin.Plugin.WebsiteStreams.Configuration;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>Videos about the ocean from the U.S. agency NOAA, through the video list that its Ocean Today website publishes.</summary>
public sealed class OceanTodayReader(Fetcher fetcher) : ISiteReader
{
    private const string Everything = "all";

    private const string Default = """
        Newest | all
        Deep Dive | Deep Dive
        Coral | Coral
        Whales | Whale
        Hurricanes | Hurricane
        Full Moon | Full Moon
        Lunchbox lessons | Lunchbox lessons
        Teek and Tom | Teek and Tom
        Beach safety | Blue IQ Video Collection
        """;

    private static readonly XNamespace Video = "http://www.google.com/schemas/sitemap-video/1.1";
    private static readonly Uri Website = new(Environment.GetEnvironmentVariable("WEBSITESTREAMS_TEST_NOAA") ?? "https://oceantoday.noaa.gov");

    public string Type => "noaa";

    public string Name => "NOAA Ocean Today";

    public IReadOnlyList<SiteCategory> Categories(SiteConfig site)
        => SiteConfig.ParseCategories(site.Categories.Length > 0 ? site.Categories : Default);

    public async Task<IReadOnlyList<SiteItem>> GetItemsAsync(SiteConfig site, string categoryId, int limit, CancellationToken cancellationToken)
        => (await ReadAsync(cancellationToken).ConfigureAwait(false))
            .Where(v => categoryId == Everything || v.Tags.Contains(categoryId, StringComparer.OrdinalIgnoreCase))
            .Select(v => v.Item)
            .Take(limit)
            .ToList();

    public async Task<IReadOnlyList<SiteItem>> SearchAsync(SiteConfig site, string term, int limit, CancellationToken cancellationToken)
    {
        var words = Text.Words(term).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0
            ? []
            : (await ReadAsync(cancellationToken).ConfigureAwait(false))
                .Where(v => words.All(w => $"{v.Item.Title} {string.Join(' ', v.Tags)}".Contains(w, StringComparison.OrdinalIgnoreCase)))
                .Select(v => v.Item)
                .Take(limit)
                .ToList();
    }

    public async Task<StreamLink> GetStreamAsync(SiteConfig site, string itemId, int maxHeight, CancellationToken cancellationToken)
        => (await ReadAsync(cancellationToken).ConfigureAwait(false)).Any(v => v.Item.Id == itemId)
            ? new StreamLink(new Uri(Website, itemId))
            : throw new SiteException("NOAA no longer lists this video.");

    /// <summary>Gets a file's path on the website. The list has some typing mistakes in its addresses, which are put right here.</summary>
    private static string? FilePath(string? address)
    {
        address = (address ?? string.Empty).Trim().Trim('"');
        const string Mistake = "view-source:";
        address = address.StartsWith(Mistake, StringComparison.Ordinal) ? address[Mistake.Length..] : address;
        return Uri.TryCreate(Website, address, out var url) && url.Host == Website.Host && url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            ? url.AbsolutePath
            : null;
    }

    private async Task<IReadOnlyList<(SiteItem Item, IReadOnlyList<string> Tags)>> ReadAsync(CancellationToken cancellationToken)
    {
        // It's one large list that rarely changes, and the website asks for few visits.
        var text = await fetcher.GetTextAsync(new Uri(Website, "/videositemap.xml"), TimeSpan.FromHours(6), Website.Host, cancellationToken).ConfigureAwait(false);
        XDocument xml;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text.TrimStart()), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            xml = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new SiteException("NOAA's list of videos couldn't be read.", ex);
        }

        return xml.Descendants(Video + "video")
            .Where(v => !string.Equals(Value(v, "requires_subscription"), "yes", StringComparison.OrdinalIgnoreCase))
            .Select(v => (Video: v, Path: FilePath(Value(v, "content_loc"))))
            .Where(v => v.Path is not null)
            .DistinctBy(v => v.Path)
            .Select(v => (
                Item: new SiteItem(
                    v.Path!,
                    Text.Plain(Value(v.Video, "title"), 200) is { Length: > 0 } title ? title : Path.GetFileNameWithoutExtension(v.Path!),
                    SiteConfig.ParseWeb(Value(v.Video, "thumbnail_loc")),
                    Text.Plain(Value(v.Video, "description"), 1500),
                    Text.Date(Value(v.Video, "publication_date")),
                    Text.Length(Value(v.Video, "duration"))),
                Tags: (IReadOnlyList<string>)v.Video.Elements(Video + "tag").Select(t => t.Value.Trim()).ToList()))
            .OrderByDescending(v => v.Item.Date ?? DateTime.MinValue)
            .ToList();
    }

    private static string? Value(XElement video, string name) => video.Element(Video + name)?.Value.Trim();
}
