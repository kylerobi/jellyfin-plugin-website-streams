using Jellyfin.Plugin.WebsiteStreams.Configuration;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>Videos from the NASA Image and Video Library, through its API.</summary>
public sealed class NasaReader(Fetcher fetcher) : ISiteReader
{
    private const string Default = """
        Artemis | artemis
        Space station | space station
        Rocket launches | launch
        Mars | mars
        Earth | earth
        Webb telescope | webb telescope
        """;

    private static readonly string Base = Environment.GetEnvironmentVariable("WEBSITESTREAMS_TEST_NASA") ?? "https://images-api.nasa.gov";

    public string Type => "nasa";

    public string Name => "NASA";

    private static string? OwnHost => new Uri(Base).Host;

    public IReadOnlyList<SiteCategory> Categories(SiteConfig site)
        => SiteConfig.ParseCategories(site.Categories.Length > 0 ? site.Categories : Default);

    public Task<IReadOnlyList<SiteItem>> GetItemsAsync(SiteConfig site, string categoryId, int limit, CancellationToken cancellationToken)
        => QueryAsync(categoryId, limit, cancellationToken);

    public Task<IReadOnlyList<SiteItem>> SearchAsync(SiteConfig site, string term, int limit, CancellationToken cancellationToken)
        => QueryAsync(term, limit, cancellationToken);

    public async Task<StreamLink> GetStreamAsync(SiteConfig site, string itemId, int maxHeight, CancellationToken cancellationToken)
    {
        var address = new Uri($"{Base}/asset/{Uri.EscapeDataString(itemId)}");
        var text = await fetcher.GetTextAsync(address, TimeSpan.FromMinutes(5), OwnHost, cancellationToken).ConfigureAwait(false);
        using var json = Text.Json(text, Name);
        var files = json.RootElement.List("collection", "items")
            .Select(i => i.Get("href") ?? string.Empty)
            .Where(h => h.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // The size is only told by the end of the name. "orig" can be many gigabytes, so it's not the first choice.
        string[] sizes = maxHeight switch
        {
            > 0 and < 720 => ["small", "mobile", "medium", "large", "orig"],
            > 0 and < 1080 => ["medium", "small", "large", "mobile", "orig"],
            _ => ["large", "orig", "medium", "small", "mobile"]
        };
        var best = sizes.Select(s => files.FirstOrDefault(f => f.EndsWith($"~{s}.mp4", StringComparison.OrdinalIgnoreCase))).FirstOrDefault(f => f is not null)
            ?? files.FirstOrDefault(f => !f.EndsWith("~preview.mp4", StringComparison.OrdinalIgnoreCase));
        return SiteConfig.ParseWeb(best) is { } url
            ? new StreamLink(Secure(url))
            : throw new SiteException("NASA has no playable file for this video.");
    }

    /// <summary>NASA still writes http:, but serves the same over https:.</summary>
    private static Uri Secure(Uri url)
        => url.Scheme == "http" && url.Host.EndsWith(".nasa.gov", StringComparison.OrdinalIgnoreCase) ? new UriBuilder(url) { Scheme = "https", Port = -1 }.Uri : url;

    private async Task<IReadOnlyList<SiteItem>> QueryAsync(string term, int limit, CancellationToken cancellationToken)
    {
        var words = Text.Words(term);
        if (words.Length == 0)
        {
            return [];
        }

        var address = new Uri($"{Base}/search?q={Uri.EscapeDataString(words)}&media_type=video&page=1&page_size={Math.Min(limit, 100)}");
        var text = await fetcher.GetTextAsync(address, TimeSpan.FromMinutes(5), OwnHost, cancellationToken).ConfigureAwait(false);
        using var json = Text.Json(text, Name);
        var items = new List<SiteItem>();
        foreach (var entry in json.RootElement.List("collection", "items"))
        {
            var data = entry.List("data").FirstOrDefault();
            if (data.Get("nasa_id") is not { Length: > 0 } id)
            {
                continue;
            }

            var title = Text.Plain(data.Get("title"), 200);
            var image = SiteConfig.ParseWeb(entry.List("links").FirstOrDefault(l => l.Get("render") == "image").Get("href"));
            items.Add(new SiteItem(
                id,
                title.Length > 0 ? title : id,
                image is null ? null : Secure(image),
                Text.Plain(data.Get("description"), 1500),
                Text.Date(data.Get("date_created"))));
        }

        return items;
    }
}
