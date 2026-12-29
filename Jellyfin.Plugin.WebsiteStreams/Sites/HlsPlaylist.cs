using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>What a stream's .m3u8 playlist says about it.</summary>
internal static partial class HlsPlaylist
{
    public static bool IsOne(Uri url) => url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Checks the playlist, and picks the best size when it offers several.
    /// </summary>
    /// <returns>The playlist to play and whether it's live.</returns>
    /// <exception cref="SiteException">The stream is copy protected or isn't a playlist.</exception>
    public static async Task<StreamLink> OpenAsync(Fetcher fetcher, Uri url, string? ownHost, int maxHeight, ProxyAddress? proxy, CancellationToken cancellationToken)
    {
        var text = await GetAsync(fetcher, url, ownHost, proxy, cancellationToken).ConfigureAwait(false);
        var play = url;
        if (text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
        {
            var variants = Variants(text, url);
            if (variants.Count == 0)
            {
                throw new SiteException("The stream's playlist is empty.");
            }

            var best = variants
                .OrderBy(v => maxHeight > 0 && v.Height > maxHeight ? v.Height : 0)
                .ThenByDescending(v => v.Height)
                .ThenByDescending(v => v.Bandwidth)
                .First();
            await Fetcher.CheckAddressAsync(best.Url, ownHost, cancellationToken, proxy).ConfigureAwait(false);
            text = await GetAsync(fetcher, best.Url, ownHost, proxy, cancellationToken).ConfigureAwait(false);

            // When the sound is in a playlist of its own, only the main one leads to both.
            play = SeparateSound().IsMatch(await GetAsync(fetcher, url, ownHost, proxy, cancellationToken).ConfigureAwait(false)) ? url : best.Url;
        }

        var ended = text.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal) || text.Contains("#EXT-X-PLAYLIST-TYPE:VOD", StringComparison.Ordinal);
        return new StreamLink(play, !ended);
    }

    /// <summary>Whether a playlist asks for a copy protection system. Those are never opened.</summary>
    internal static bool IsProtected(string text)
        => Keys().Matches(text).Any(m =>
            m.Value.Contains("METHOD=SAMPLE-AES", StringComparison.OrdinalIgnoreCase)
            || (KeyFormat().Match(m.Value) is { Success: true } format && !format.Groups[1].Value.Equals("identity", StringComparison.OrdinalIgnoreCase)));

    internal static List<(Uri Url, int Height, long Bandwidth)> Variants(string text, Uri playlist)
    {
        var list = new List<(Uri, int, long)>();
        string? info = null;
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                info = line;
            }
            else if (info is not null && line[0] != '#')
            {
                if (Uri.TryCreate(playlist, line, out var url))
                {
                    _ = int.TryParse(Height().Match(info).Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var height);
                    _ = long.TryParse(Bandwidth().Match(info).Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var bandwidth);
                    list.Add((url, height, bandwidth));
                }

                info = null;
            }
        }

        return list;
    }

    private static async Task<string> GetAsync(Fetcher fetcher, Uri url, string? ownHost, ProxyAddress? proxy, CancellationToken cancellationToken)
    {
        var text = await fetcher.GetTextAsync(url, TimeSpan.FromSeconds(5), ownHost, cancellationToken, proxy: proxy).ConfigureAwait(false);
        if (!text.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            throw new SiteException("The stream's address doesn't lead to a playlist.");
        }

        return IsProtected(text) ? throw new SiteException("The stream is copy protected, so it can't be played in Jellyfin.") : text;
    }

    [GeneratedRegex("^#EXT-X-(?:SESSION-)?KEY:.*$", RegexOptions.Multiline)]
    private static partial Regex Keys();

    [GeneratedRegex("KEYFORMAT=\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex KeyFormat();

    [GeneratedRegex("^#EXT-X-MEDIA:(?=.*TYPE=AUDIO)(?=.*URI=)", RegexOptions.Multiline)]
    private static partial Regex SeparateSound();

    [GeneratedRegex(@"RESOLUTION=\d+x(\d+)")]
    private static partial Regex Height();

    [GeneratedRegex(@"[:,]BANDWIDTH=(\d+)")]
    private static partial Regex Bandwidth();
}
