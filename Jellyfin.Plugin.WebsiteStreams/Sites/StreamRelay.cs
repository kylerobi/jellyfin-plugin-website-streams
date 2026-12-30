using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Controller;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>
/// Hands Jellyfin's player an address on this server instead of the stream's own, for streams that have to go through a
/// proxy or whose address holds a sign-in. The real address then stays out of playback logs and answers to viewers.
/// </summary>
/// <param name="host">Knows this server's own address.</param>
public sealed partial class StreamRelay(IServerApplicationHost host)
{
    private static readonly TimeSpan Keep = TimeSpan.FromHours(6);
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".m3u8", ".ts", ".m4s", ".mp4", ".m4v", ".m4a", ".mkv", ".mov", ".avi", ".webm", ".aac", ".mp3", ".vtt", ".cmfv", ".cmfa"
    };

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<string, Target> _targets = new(StringComparer.Ordinal);
    private long _nextTidy;

    /// <summary>Gets the address on this server that passes a stream along.</summary>
    public Uri Cover(Uri url, string? ownHost, ProxyAddress? proxy)
        => new($"{host.GetApiUrlForLocalAccess(IPAddress.Loopback, false).TrimEnd('/')}/WebsiteStreams/Relay/{Add(url, ownHost, proxy, string.Empty)}");

    /// <summary>Gets what an address made by <see cref="Cover"/> stands for.</summary>
    internal Target? Find(string name)
    {
        var id = name.Split('.')[0];
        if (!_targets.TryGetValue(id, out var target))
        {
            return null;
        }

        target.Used = Environment.TickCount64;
        return target;
    }

    /// <summary>Changes every address in a stream's playlist into one on this server.</summary>
    internal string Rewrite(string playlist, Uri from, Target target)
    {
        var extension = playlist.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal) ? ".m3u8"
            : playlist.Contains("#EXT-X-MAP", StringComparison.Ordinal) ? ".m4s" : ".ts";
        var lines = playlist.Split('\n').Select(line =>
        {
            var text = line.Trim();
            return text.Length == 0 ? text
                : text[0] == '#' ? Addresses().Replace(text, m => $"URI=\"{Replace(m.Groups[1].Value, text.StartsWith("#EXT-X-MEDIA", StringComparison.Ordinal) ? ".m3u8" : string.Empty)}\"")
                : Replace(text, extension);
        });
        return string.Join('\n', lines);

        // Names only: the player adds them to the address it got the playlist from.
        string Replace(string address, string usual)
            => Uri.TryCreate(from, address, out var url) && url.Scheme is "http" or "https" ? Add(url, target.OwnHost, target.Proxy, usual) : address;
    }

    private string Add(Uri url, string? ownHost, ProxyAddress? proxy, string usual)
    {
        var now = Environment.TickCount64;
        if (now > Interlocked.Read(ref _nextTidy))
        {
            Interlocked.Exchange(ref _nextTidy, now + (long)TimeSpan.FromMinutes(10).TotalMilliseconds);
            foreach (var old in _targets.Where(t => now - t.Value.Used > Keep.TotalMilliseconds).ToList())
            {
                _targets.TryRemove(old);
            }
        }

        // The same stream always gets the same name, because players compare a live playlist with the one before.
        var id = Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{proxy}\n{ownHost}\n{url.AbsoluteUri}")))[..32];
        _targets.GetOrAdd(id, _ => new Target(url, ownHost, proxy)).Used = now;
        var extension = Path.GetExtension(url.AbsolutePath);
        return id + (Extensions.Contains(extension) ? extension.ToLowerInvariant() : usual);
    }

    [GeneratedRegex("URI=\"([^\"]*)\"")]
    private static partial Regex Addresses();

    internal sealed class Target(Uri url, string? ownHost, ProxyAddress? proxy)
    {
        public Uri Url => url;

        public string? OwnHost => ownHost;

        public ProxyAddress? Proxy => proxy;

        public long Used { get; set; }
    }
}
