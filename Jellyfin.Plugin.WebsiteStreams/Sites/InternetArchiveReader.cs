using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.WebsiteStreams.Configuration;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>
/// Films from the Internet Archive, through its search and metadata APIs. Only the chosen collections are shown and
/// searched, because anyone can upload to the others.
/// </summary>
public sealed partial class InternetArchiveReader(Fetcher fetcher) : ISiteReader
{
    private const string Default = """
        Prelinger Archives | prelinger
        Classic TV commercials | classic_tv_commercials
        NASA | nasa
        """;

    private static readonly string Base = Environment.GetEnvironmentVariable("WEBSITESTREAMS_TEST_ARCHIVE") ?? "https://archive.org";

    public string Type => "archive";

    public string Name => "Internet Archive";

    private static string? OwnHost => new Uri(Base).Host;

    public IReadOnlyList<SiteCategory> Categories(SiteConfig site)
        => SiteConfig.ParseCategories(site.Categories.Length > 0 ? site.Categories : Default).Where(c => Identifier().IsMatch(c.Id)).ToList();

    public Task<IReadOnlyList<SiteItem>> GetItemsAsync(SiteConfig site, string categoryId, int limit, CancellationToken cancellationToken)
        => Identifier().IsMatch(categoryId)
            ? QueryAsync($"collection:({categoryId})", limit, cancellationToken)
            : throw new SiteException($"\"{categoryId}\" isn't an Internet Archive collection.");

    public async Task<IReadOnlyList<SiteItem>> SearchAsync(SiteConfig site, string term, int limit, CancellationToken cancellationToken)
    {
        // In quotes, so words such as AND and NOT are searched for instead of obeyed.
        var words = string.Join(" AND ", Text.Words(term).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => $"title:\"{w}\""));
        var collections = string.Join(" OR ", Categories(site).Select(c => c.Id));
        return words.Length == 0 || collections.Length == 0
            ? []
            : await QueryAsync($"collection:({collections}) AND {words}", limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StreamLink> GetStreamAsync(SiteConfig site, string itemId, int maxHeight, CancellationToken cancellationToken)
    {
        if (!Identifier().IsMatch(itemId))
        {
            throw new SiteException("That isn't an Internet Archive item.");
        }

        var text = await fetcher.GetTextAsync(new Uri($"{Base}/metadata/{itemId}"), TimeSpan.FromMinutes(5), OwnHost, cancellationToken).ConfigureAwait(false);
        using var json = Text.Json(text, Name);
        var root = json.RootElement;
        if (root.Get("is_dark") == "true" || (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("metadata", out var about) && about.Get("access-restricted-item") == "true"))
        {
            throw new SiteException("The Internet Archive doesn't offer this film to everyone.");
        }

        var files = root.List("files")
            .Select(f => (Name: f.Get("name") ?? string.Empty, Height: Number(f.Get("height")), Length: Text.Length(f.Get("length")) ?? TimeSpan.Zero, Private: f.Get("private") == "true"))
            .Where(f => !f.Private && Rank(f.Name) > 0)
            .ToList();
        if (files.Count == 0)
        {
            throw new SiteException("The Internet Archive has no playable file for this item.");
        }

        // An item can hold a trailer or several reels next to the film: play the longest, in the best size wanted.
        var longest = files.Max(f => f.Length);
        var best = files
            .Where(f => f.Length >= longest * 0.95)
            .OrderBy(f => maxHeight > 0 && f.Height > maxHeight ? f.Height : 0)
            .ThenByDescending(f => Rank(f.Name))
            .ThenByDescending(f => f.Height)
            .First();
        var path = string.Join('/', best.Name.Split('/').Select(Uri.EscapeDataString));
        return new StreamLink(new Uri($"{Base}/download/{itemId}/{path}"));
    }

    private static int Number(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    /// <summary>Prefers the formats that most devices play without converting.</summary>
    private static int Rank(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" => 3,
        ".webm" or ".mkv" => 2,
        ".ogv" or ".mpg" or ".mpeg" or ".avi" or ".mov" => 1,
        _ => 0
    };

    private async Task<IReadOnlyList<SiteItem>> QueryAsync(string query, int limit, CancellationToken cancellationToken)
    {
        query += " AND mediatype:(movies) AND NOT access-restricted-item:(true)";
        var address = $"{Base}/advancedsearch.php?q={Uri.EscapeDataString(query)}&fl[]=identifier&fl[]=title&fl[]=description&fl[]=date&fl[]=runtime&sort[]=downloads+desc&rows={limit}&page=1&output=json";
        var text = await fetcher.GetTextAsync(new Uri(address), TimeSpan.FromMinutes(5), OwnHost, cancellationToken).ConfigureAwait(false);
        using var json = Text.Json(text, Name);
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("response", out var response))
        {
            throw new SiteException("The Internet Archive refused the search.");
        }

        var items = new List<SiteItem>();
        foreach (var doc in response.List("docs"))
        {
            if (doc.Get("identifier") is not { } id || !Identifier().IsMatch(id))
            {
                continue;
            }

            var title = Text.Plain(doc.Get("title"), 200);
            items.Add(new SiteItem(
                id,
                title.Length > 0 ? title : id,
                new Uri($"{Base}/services/img/{id}"),
                Text.Plain(doc.Get("description"), 1500),
                Text.Date(doc.Get("date")),
                Text.Length(doc.Get("runtime"))));
        }

        return items;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,150}\z")]
    private static partial Regex Identifier();
}
