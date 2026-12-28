using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.WebsiteStreams.Sites;

namespace Jellyfin.Plugin.WebsiteStreams.Channel;

/// <summary>
/// The id of a folder or video in the channel. It holds everything needed to list or play it, so it keeps working after a restart.
/// </summary>
/// <remarks>
/// Jellyfin keeps an item in one folder only. A video that is in two categories therefore gets a key for each, or it would
/// jump from the folder that was opened first to the one opened last.
/// </remarks>
/// <param name="Kind">One of the constants below.</param>
/// <param name="SiteId">The website in the settings.</param>
/// <param name="Mark">For a video: tells the same video in different folders apart, and for live streams also different titles.</param>
/// <param name="Id">The category's or video's id on the website.</param>
internal sealed record ItemKey(char Kind, string SiteId, string Mark, string Id)
{
    public const char SiteFolder = 's';
    public const char CategoryFolder = 'c';
    public const char FoundFolder = 'f';
    public const char Video = 'v';

    /// <summary>The folder with what searches found.</summary>
    public static readonly ItemKey Found = new(FoundFolder, string.Empty, string.Empty, string.Empty);

    public static ItemKey ForSite(string siteId) => new(SiteFolder, siteId, string.Empty, string.Empty);

    public static ItemKey ForCategory(string siteId, string categoryId) => new(CategoryFolder, siteId, Hash(categoryId), categoryId);

    /// <summary>Gets a video's key. Jellyfin never renames an item it knows, so a live stream with a new title gets a new key.</summary>
    public static ItemKey ForVideo(ItemKey? folder, string siteId, SiteItem item)
        => new(Video, siteId, Hash(folder + "\n" + item.Id + (item.Live ? "\n" + item.Title : string.Empty)), item.Id);

    public static ItemKey? Parse(string? text)
    {
        // The website's id comes last, because it may contain anything.
        var parts = text?.Split('|', 4);
        return parts is { Length: 4 } && parts[0].Length == 1 ? new ItemKey(parts[0][0], parts[1], parts[2], parts[3]) : null;
    }

    public override string ToString() => $"{Kind}|{SiteId}|{Mark}|{Id}";

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
}
