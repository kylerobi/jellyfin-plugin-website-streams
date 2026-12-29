using Jellyfin.Plugin.WebsiteStreams.Configuration;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>
/// The part that knows one website, through its official API or feed. Supporting another website means adding a reader;
/// browsing, search and playback stay the same.
/// </summary>
public interface ISiteReader
{
    /// <summary>Gets the value of <see cref="SiteConfig.Type"/> that this reader is for.</summary>
    string Type { get; }

    /// <summary>Gets the website's name.</summary>
    string Name { get; }

    /// <summary>Gets the categories to show. A single one is shown without a folder of its own.</summary>
    IReadOnlyList<SiteCategory> Categories(SiteConfig site);

    /// <summary>Gets the categories to show, for a website that has to be asked which ones there are.</summary>
    /// <param name="site">The website.</param>
    /// <param name="parentId">The category to look in, or null for the website itself.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The categories. None inside a category means that it holds videos.</returns>
    Task<IReadOnlyList<SiteCategory>> GetCategoriesAsync(SiteConfig site, string? parentId, CancellationToken cancellationToken)
        => Task.FromResult(parentId is null ? Categories(site) : []);

    /// <summary>Gets a value indicating whether to read all categories now and then. Not needed when a search finds everything anyway.</summary>
    bool ReadAhead => true;

    /// <summary>Gets a value indicating whether streams are passed along by <see cref="StreamRelay"/>, so nobody sees their addresses.</summary>
    bool Relayed => false;

    /// <summary>Gets what a category holds, most interesting first.</summary>
    Task<IReadOnlyList<SiteItem>> GetItemsAsync(SiteConfig site, string categoryId, int limit, CancellationToken cancellationToken);

    /// <summary>Searches the website.</summary>
    Task<IReadOnlyList<SiteItem>> SearchAsync(SiteConfig site, string term, int limit, CancellationToken cancellationToken);

    /// <summary>Gets a fresh address to play an item from.</summary>
    /// <param name="maxHeight">The tallest picture wanted, or 0 for the best.</param>
    /// <exception cref="SiteException">It can't be played, with the reason.</exception>
    Task<StreamLink> GetStreamAsync(SiteConfig site, string itemId, int maxHeight, CancellationToken cancellationToken);
}

public sealed record SiteCategory(string Id, string Name);

/// <summary>A video or live stream on a website.</summary>
public sealed record SiteItem(
    string Id,
    string Title,
    Uri? Image = null,
    string? Overview = null,
    DateTime? Date = null,
    TimeSpan? Length = null,
    bool Live = false);

/// <summary>Where to play an item from.</summary>
public sealed record StreamLink(Uri Url, bool Live = false);

/// <summary>A problem with a website, worded for the administrator.</summary>
public sealed class SiteException(string message, Exception? inner = null, int status = 0) : Exception(message, inner)
{
    /// <summary>Gets the HTTP status the website answered with, or 0 when the problem was something else.</summary>
    public int Status { get; } = status;
}

/// <summary>Finds the reader for a website.</summary>
public sealed class SiteReaders(IEnumerable<ISiteReader> readers)
{
    public IReadOnlyList<ISiteReader> All { get; } = readers.ToList();

    public ISiteReader? For(SiteConfig site) => All.FirstOrDefault(r => r.Type == site.Type);
}
