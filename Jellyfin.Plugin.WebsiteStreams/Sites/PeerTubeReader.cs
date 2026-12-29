using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.WebsiteStreams.Configuration;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>Any website that runs PeerTube, through the open API that comes with it. Blender publishes its films this way.</summary>
public sealed partial class PeerTubeReader(Fetcher fetcher) : ISiteReader
{
    private const int MostPerPage = 100;

    private const string Default = """
        New | new
        Popular | popular
        Live now | live
        """;

    public string Type => "peertube";

    public string Name => "PeerTube website";

    public IReadOnlyList<SiteCategory> Categories(SiteConfig site)
        => SiteConfig.ParseCategories(site.Categories.Length > 0 ? site.Categories : Default);

    public Task<IReadOnlyList<SiteItem>> GetItemsAsync(SiteConfig site, string categoryId, int limit, CancellationToken cancellationToken)
        => categoryId switch
        {
            "new" => ListAsync(site, "videos?isLocal=true&sort=-publishedAt", limit, cancellationToken),
            "popular" => ListAsync(site, "videos?isLocal=true&sort=-views", limit, cancellationToken),
            "live" => ListAsync(site, "videos?isLocal=true&isLive=true&sort=-publishedAt", limit, cancellationToken),
            _ when Channel().IsMatch(categoryId) => ListAsync(site, $"video-channels/{Uri.EscapeDataString(categoryId)}/videos?sort=-publishedAt", limit, cancellationToken),
            _ => throw new SiteException($"\"{categoryId}\" isn't a channel's name.")
        };

    public async Task<IReadOnlyList<SiteItem>> SearchAsync(SiteConfig site, string term, int limit, CancellationToken cancellationToken)
    {
        var words = Text.Words(term);
        return words.Length == 0
            ? []
            : await ListAsync(site, $"search/videos?searchTarget=local&isLocal=true&search={Uri.EscapeDataString(words)}", limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StreamLink> GetStreamAsync(SiteConfig site, string itemId, int maxHeight, CancellationToken cancellationToken)
    {
        using var video = await GetAsync(site, $"videos/{Uri.EscapeDataString(itemId)}", TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        var root = video.RootElement;
        var live = root.Get("isLive") == "true";
        var playlist = Playlists(root).Select(p => Address(site, p.Get("playlistUrl"))).FirstOrDefault(u => u is not null);
        if (live)
        {
            return playlist is not null ? new StreamLink(playlist, Live: true) : throw new SiteException("This live stream isn't on right now.");
        }

        // A file of its own is best for skipping around. Files with only the picture or only the sound need the playlist.
        var file = root.List("files")
            .Concat(Playlists(root).SelectMany(p => p.List("files")))
            .Where(f => f.Get("hasAudio") != "false" && f.Get("hasVideo") != "false")
            .Select(f => (Url: Address(site, f.Get("fileUrl")), Height: Height(f)))
            .Where(f => f.Url is not null && f.Height > 0)
            .OrderBy(f => maxHeight > 0 && f.Height > maxHeight ? f.Height : 0)
            .ThenByDescending(f => f.Height)
            .FirstOrDefault();
        return (file.Url ?? playlist) is { } url ? new StreamLink(url) : throw new SiteException("The website has no playable file for this video.");
    }

    /// <summary>Whether a website runs PeerTube, and what it calls itself.</summary>
    internal static async Task<string?> RecognizeAsync(Fetcher fetcher, Uri website, CancellationToken cancellationToken)
    {
        try
        {
            var text = await fetcher.GetTextAsync(new Uri(website, "/api/v1/config"), TimeSpan.FromMinutes(5), website.Host, cancellationToken).ConfigureAwait(false);
            using var json = Text.Json(text, website.Host);
            return json.RootElement.Get("serverVersion") is not null && json.RootElement.TryGetProperty("instance", out var instance)
                ? instance.Get("name") is { Length: > 0 } name ? Text.Plain(name, 80) : website.Host
                : null;
        }
        catch (SiteException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^[\p{L}\p{N}_.\-]{1,120}(@[A-Za-z0-9.\-]+(:\d+)?)?$")]
    private static partial Regex Channel();

    private static IEnumerable<JsonElement> Playlists(JsonElement video) => video.List("streamingPlaylists");

    private static int Height(JsonElement file)
        => file.ValueKind == JsonValueKind.Object && file.TryGetProperty("resolution", out var resolution)
            && int.TryParse(resolution.Get("id"), NumberStyles.None, CultureInfo.InvariantCulture, out var height) ? height : 0;

    private static Uri Website(SiteConfig site)
        => SiteConfig.ParseWeb(site.Url) ?? throw new SiteException("The website needs an address that starts with http:// or https://.");

    private static Uri? Address(SiteConfig site, string? link)
        => !string.IsNullOrEmpty(link) && Uri.TryCreate(Website(site), link, out var url) ? SiteConfig.ParseWeb(url.AbsoluteUri) : null;

    private async Task<JsonDocument> GetAsync(SiteConfig site, string path, TimeSpan keep, CancellationToken cancellationToken)
    {
        var website = Website(site);
        var text = await fetcher.GetTextAsync(new Uri(website, "/api/v1/" + path), keep, website.Host, cancellationToken).ConfigureAwait(false);
        return Text.Json(text, website.Host);
    }

    private async Task<IReadOnlyList<SiteItem>> ListAsync(SiteConfig site, string path, int limit, CancellationToken cancellationToken)
    {
        var items = new List<SiteItem>();
        for (var start = 0; start < limit; start += MostPerPage)
        {
            var count = Math.Min(MostPerPage, limit - start);
            using var page = await GetAsync(site, $"{path}&nsfw=false&start={start}&count={count}", TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
            if (page.RootElement.ValueKind != JsonValueKind.Object || !page.RootElement.TryGetProperty("data", out _))
            {
                throw new SiteException($"{Website(site).Host} doesn't answer like a PeerTube website.");
            }

            var data = page.RootElement.List("data").ToList();
            items.AddRange(data.Where(v => v.Get("uuid") is { Length: > 0 }).Select(v => Item(site, v)));
            if (data.Count < count)
            {
                break;
            }
        }

        // Something published while the pages were read moves the rest along, so an entry can come twice.
        return items.DistinctBy(i => i.Id).ToList();
    }

    private static SiteItem Item(SiteConfig site, JsonElement video)
    {
        var live = video.Get("isLive") == "true";
        var title = Text.Plain(video.Get("name"), 200);
        var picture = video.List("thumbnails")
            .OrderByDescending(t => int.TryParse(t.Get("width"), NumberStyles.None, CultureInfo.InvariantCulture, out var width) ? width : 0)
            .FirstOrDefault().Get("fileUrl");
        return new SiteItem(
            video.Get("uuid")!,
            title.Length > 0 ? title : video.Get("uuid")!,
            Address(site, picture ?? video.Get("previewPath") ?? video.Get("thumbnailPath")),
            Text.Plain(video.Get("description") ?? video.Get("truncatedDescription"), 1500),
            Text.Date(video.Get("originallyPublishedAt") ?? video.Get("publishedAt")),
            live ? null : Text.Length(video.Get("duration")),
            live);
    }
}
