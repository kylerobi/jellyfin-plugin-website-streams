using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.WebsiteStreams.Configuration;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>An IPTV playlist (M3U): a list of channels and videos, which the playlist itself puts into groups.</summary>
public sealed partial class IptvReader(Fetcher fetcher) : ISiteReader
{
    /// <summary>The largest playlist to read.</summary>
    public const int MaxBytes = 32 * 1024 * 1024;

    /// <summary>With more groups than this, they're put into a few broad ones.</summary>
    private const int MaxGroups = 20;

    /// <summary>Marks the id of a broad group.</summary>
    private const char Combined = '*';


    // A group is what someone chose to look through, so the setting for endless websites would only hide channels here.
    private const int MaxInGroup = 500;
    private const string NoGroup = "Other";
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
    private static readonly string[] VideoFiles = [".mp4", ".mkv", ".m4v", ".mov", ".avi", ".webm"];

    // Everyone gets the same text while it's kept, so it only has to be taken apart once.
    private readonly ConditionalWeakTable<string, Playlist> _read = [];

    public string Type => "iptv";

    public string Name => "IPTV playlist";

    public IReadOnlyList<SiteCategory> Categories(SiteConfig site) => SiteConfig.ParseCategories(site.Categories);

    /// <inheritdoc/>
    /// <remarks>A playlist can hold tens of thousands of channels, too many to store when nobody has asked for them.</remarks>
    public bool ReadAhead => false;

    /// <inheritdoc/>
    /// <remarks>The channels' addresses often hold the sign-in with the provider.</remarks>
    public bool Relayed => true;

    public async Task<IReadOnlyList<SiteCategory>> GetCategoriesAsync(SiteConfig site, string? parentId, CancellationToken cancellationToken)
    {
        if (parentId is null && Categories(site) is { Count: > 0 } chosen)
        {
            return chosen;
        }

        if (parentId is not null && !parentId.StartsWith(Combined))
        {
            return [];
        }

        var groups = (await ReadAsync(site, cancellationToken).ConfigureAwait(false)).Groups;
        if (parentId is null && groups.Count <= MaxGroups)
        {
            return groups.Select(g => new SiteCategory(g, g)).ToList();
        }

        var broad = IptvGroups.Combine(groups);
        return parentId is null
            ? broad.Select(b => b.Groups.Count == 1 ? new SiteCategory(b.Groups[0], b.Groups[0]) : new SiteCategory(Combined + b.Name, b.Name)).ToList()
            : broad.FirstOrDefault(b => b.Name == parentId[1..]).Groups?.Select(g => new SiteCategory(g, g)).ToList() ?? [];
    }

    public async Task<IReadOnlyList<SiteItem>> GetItemsAsync(SiteConfig site, string categoryId, int limit, CancellationToken cancellationToken)
        => (await ReadAsync(site, cancellationToken).ConfigureAwait(false)).Entries
            .Where(e => IsIn(e, categoryId))
            .Take(Math.Max(limit, MaxInGroup))
            .Select(e => e.Item)
            .ToList();

    public async Task<IReadOnlyList<SiteItem>> SearchAsync(SiteConfig site, string term, int limit, CancellationToken cancellationToken)
    {
        var words = Text.Words(term).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return [];
        }

        // Search only finds what the administrator chose to show.
        var chosen = Categories(site).Select(c => c.Id).ToList();
        return (await ReadAsync(site, cancellationToken).ConfigureAwait(false)).Entries
            .Where(e => chosen.Count == 0 || chosen.Any(c => IsIn(e, c)))
            .Where(e => words.All(w => CultureInfo.InvariantCulture.CompareInfo.IndexOf(e.Item.Title, w, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0))
            .Take(limit)
            .Select(e => e.Item)
            .ToList();
    }

    public async Task<StreamLink> GetStreamAsync(SiteConfig site, string itemId, int maxHeight, CancellationToken cancellationToken)
        => (await ReadAsync(site, cancellationToken).ConfigureAwait(false)).Entries.FirstOrDefault(e => e.Item.Id == itemId) is { } entry
            ? new StreamLink(entry.Url, entry.Item.Live)
            : throw new SiteException("The playlist no longer has this channel.");

    /// <summary>Whether a text is a list of channels. The playlist of one single stream looks much the same, but isn't.</summary>
    internal static bool IsList(string text)
        => text.AsSpan().TrimStart().StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase) && !IsStream(text);

    internal static bool IsStream(string text)
        => text.Contains("#EXT-X-TARGETDURATION", StringComparison.Ordinal) || text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);

    [GeneratedRegex(@"([A-Za-z0-9_\-]{1,40})=""([^""]*)""")]
    private static partial Regex Attributes();

    [GeneratedRegex(@"^#EXTINF:\s*(-?\d{1,9})", RegexOptions.IgnoreCase)]
    private static partial Regex Seconds();

    private static bool IsIn(Entry entry, string category)
        => category.StartsWith(Combined)
            ? entry.Groups.Any(g => IptvGroups.BroadNameOf(g) == category[1..])
            : entry.Groups.Contains(category, StringComparer.OrdinalIgnoreCase);

    private static Playlist Parse(string text)
    {
        var entries = new List<Entry>();
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        string? info = null;
        string? group = null;
        var locked = false;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                (info, group, locked) = (trimmed.ToString(), null, false);
            }
            else if (trimmed.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase))
            {
                group = trimmed["#EXTGRP:".Length..].ToString();
            }
            else if (trimmed.StartsWith("#KODIPROP:", StringComparison.OrdinalIgnoreCase))
            {
                // Says which copy protection a channel uses. Those are left out.
                locked |= trimmed.Contains("license_", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("drm", StringComparison.OrdinalIgnoreCase);
            }
            else if (!trimmed.IsEmpty && trimmed[0] != '#')
            {
                if (info is not null && !locked && SiteConfig.ParseWeb(trimmed.ToString()) is { } url)
                {
                    entries.Add(Read(info, group, url));
                }

                (info, group, locked) = (null, null, false);
            }
        }

        return new Playlist(entries, entries.SelectMany(e => e.Groups).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        Entry Read(string line, string? ownGroup, Uri url)
        {
            var end = 0;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in Attributes().Matches(line))
            {
                values[match.Groups[1].Value] = match.Groups[2].Value;
                end = match.Index + match.Length;
            }

            // The name comes after the first comma that isn't part of a value, and may hold commas itself.
            var comma = line.IndexOf(',', end);
            var title = Text.Plain(comma < 0 ? null : line[(comma + 1)..], 200);
            title = title.Length > 0 ? title : Text.Plain(values.GetValueOrDefault("tvg-name"), 200) is { Length: > 0 } other ? other : url.Host;

            var groups = (values.GetValueOrDefault("group-title") is { Length: > 0 } named ? named : ownGroup ?? string.Empty)
                .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(g => Text.Plain(g, 100))
                .Where(g => g.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Addresses often hold a sign-in or change, so the id is made from the names. Channels with the same names are numbered.
            var id = $"{values.GetValueOrDefault("tvg-id")} {title}".Trim();
            ids[id] = ids.GetValueOrDefault(id) + 1;
            id = ids[id] > 1 ? $"{id} ##{ids[id]}" : id;

            _ = int.TryParse(Seconds().Match(line).Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds);
            var live = seconds <= 0 && !VideoFiles.Contains(Path.GetExtension(url.AbsolutePath), StringComparer.OrdinalIgnoreCase);
            return new Entry(
                new SiteItem(id, title, SiteConfig.ParseWeb(values.GetValueOrDefault("tvg-logo")), Length: seconds > 0 ? TimeSpan.FromSeconds(seconds) : null, Live: live),
                url,
                groups.Count > 0 ? groups : [NoGroup]);
        }
    }

    private async Task<Playlist> ReadAsync(SiteConfig site, CancellationToken cancellationToken)
    {
        var address = SiteConfig.ParseWeb(site.Url) ?? throw new SiteException("The playlist needs an address that starts with http:// or https://.");
        var text = await fetcher.GetTextAsync(address, Keep, address.Host, cancellationToken, maxBytes: MaxBytes, proxy: site.Proxy()).ConfigureAwait(false);
        if (!IsList(text))
        {
            throw new SiteException(IsStream(text) ? "This is the address of one stream, not of a list of channels." : $"{address.Host} didn't send a playlist.");
        }

        // An empty list would delete everything that's stored, with everyone's favourites.
        return _read.GetValue(text, Parse) is { Entries.Count: > 0 } playlist ? playlist : throw new SiteException("The playlist has no channels that can be played.");
    }

    private sealed record Playlist(IReadOnlyList<Entry> Entries, IReadOnlyList<string> Groups);

    private sealed record Entry(SiteItem Item, Uri Url, IReadOnlyList<string> Groups);
}
