using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.WebsiteStreams.Configuration;

/// <summary>The plugin's settings.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the websites to show.</summary>
    public SiteConfig[] Sites { get; set; } = [];

    /// <summary>Gets or sets how many minutes a website's lists are kept before they are read again.</summary>
    public int RefreshMinutes { get; set; } = 60;

    /// <summary>Gets or sets how many videos to show in each category.</summary>
    public int ItemsPerCategory { get; set; } = 50;

    /// <summary>Gets or sets the tallest picture to play when a video comes in several sizes. 0 means the best there is.</summary>
    public int MaxHeight { get; set; }

    /// <summary>Gets or sets a value indicating whether Jellyfin's own search also asks the websites.</summary>
    public bool UseInSearch { get; set; } = true;

    /// <summary>Gets or sets how many seconds Jellyfin's search waits for the websites.</summary>
    public int SearchSeconds { get; set; } = 4;

    /// <summary>Gets or sets the proxy for playlists that use one but don't name their own.</summary>
    public string ProxyAddress { get; set; } = string.Empty;

    /// <summary>Gets or sets the client ID of the administrator's app on Twitch's developer site. Without one there is no Twitch page.</summary>
    public string TwitchClientId { get; set; } = string.Empty;

    public string TwitchClientSecret { get; set; } = string.Empty;

    /// <summary>Gets or sets the Twitch channels to show first, one per line.</summary>
    public string TwitchChannels { get; set; } = string.Empty;

    /// <summary>Gets or sets the two-letter language of the streams to list, or empty for all.</summary>
    public string TwitchLanguage { get; set; } = string.Empty;

    /// <summary>Gets or sets when the settings were last saved, set by the server.</summary>
    /// <remarks>
    /// Part of the fingerprint. Without it, changing something and changing it back would bring back Jellyfin's stored
    /// answer from before, while the items that belong to it were deleted in between.
    /// </remarks>
    public long SavedAt { get; set; }

    internal Players.TwitchKey? TwitchKey()
        => TwitchClientId is { Length: > 0 } id && TwitchClientSecret is { Length: > 0 } secret ? new(id, secret) : null;

    internal IReadOnlyList<SiteConfig> ActiveSites() => (Sites ?? []).Where(s => s is { Enabled: true }).ToList();

    internal SiteConfig? Site(string id) => ActiveSites().FirstOrDefault(s => s.Id == id);

    /// <summary>Gets a short text that changes whenever the settings do.</summary>
    internal string Fingerprint()
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this))))[..16];

    /// <summary>Puts values that came from the settings page or an edited file back in range.</summary>
    internal void Tidy()
    {
        RefreshMinutes = Math.Clamp(RefreshMinutes, 1, 1440);
        ItemsPerCategory = Math.Clamp(ItemsPerCategory, 10, 200);
        SearchSeconds = Math.Clamp(SearchSeconds, 1, 15);
        MaxHeight = Math.Clamp(MaxHeight, 0, 4320);
        ProxyAddress = (ProxyAddress ?? string.Empty).Trim();
        TwitchClientId = (TwitchClientId ?? string.Empty).Trim();
        TwitchClientSecret = (TwitchClientSecret ?? string.Empty).Trim();
        TwitchChannels = string.Join('\n', Players.TwitchClient.ParseChannels(TwitchChannels));
        TwitchLanguage = (TwitchLanguage ?? string.Empty).Trim().ToLowerInvariant();
        TwitchLanguage = TwitchLanguage.Length == 2 && TwitchLanguage.All(char.IsAsciiLetterLower) ? TwitchLanguage : string.Empty;
        Sites = (Sites ?? []).Where(s => s is not null).ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var site in Sites)
        {
            site.Tidy();

            // Ids are part of every item's key, so they are kept to plain letters and digits, and never shared.
            if (site.Id.Length is 0 or > 32 || !site.Id.All(char.IsAsciiLetterOrDigit) || !ids.Add(site.Id))
            {
                site.Id = Guid.NewGuid().ToString("N")[..12];
                ids.Add(site.Id);
            }
        }
    }
}

/// <summary>One website.</summary>
public class SiteConfig
{
    public string Id { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets which <see cref="Sites.ISiteReader"/> reads it.</summary>
    public string Type { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the feed's address. Only for feeds.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the categories, one per line: <c>Name | what to show</c>. Empty uses the reader's own.</summary>
    public string Categories { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the playlist and its streams go through <see cref="ProxyAddress"/>. Only for IPTV playlists.</summary>
    public bool UseProxy { get; set; }

    /// <summary>Gets or sets the proxy, such as <c>http://10.0.0.5:8888</c>. It may hold a sign-in. Empty uses the plugin's.</summary>
    public string ProxyAddress { get; set; } = string.Empty;

    /// <summary>Gets the proxy to use, or null to connect directly.</summary>
    /// <exception cref="Sites.SiteException">There should be one, but its address isn't right. Connecting without it would be a surprise.</exception>
    internal Sites.ProxyAddress? Proxy()
        => !UseProxy ? null : Sites.ProxyAddress.Parse(ProxyAddress.Length > 0 ? ProxyAddress : Plugin.Settings.ProxyAddress) ?? throw new Sites.SiteException("The proxy's address isn't right. Write it like http://10.0.0.5:8888.");

    /// <summary>Gets an http or https address, or null for anything else.</summary>
    internal static Uri? ParseWeb(string? text)
        => Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0 ? uri : null;

    /// <summary>Reads the categories: the text after a line's last divider is what to show, so a name may contain one.</summary>
    internal static IReadOnlyList<Sites.SiteCategory> ParseCategories(string text)
        => text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(line =>
            {
                var cut = line.LastIndexOf('|');
                var id = line[(cut + 1)..].Trim();
                var name = cut < 0 ? string.Empty : line[..cut].Trim();
                return new Sites.SiteCategory(id, name.Length > 0 ? name : id);
            })
            .Where(c => c.Id.Length > 0)
            .DistinctBy(c => c.Id)
            .ToList();

    internal void Tidy()
    {
        Id = (Id ?? string.Empty).Trim();
        Type = (Type ?? string.Empty).Trim();
        Name = (Name ?? string.Empty).Trim();
        Url = (Url ?? string.Empty).Trim();
        Categories = (Categories ?? string.Empty).Trim();
        ProxyAddress = (ProxyAddress ?? string.Empty).Trim();
        UseProxy = UseProxy && Type == "iptv";
    }
}
