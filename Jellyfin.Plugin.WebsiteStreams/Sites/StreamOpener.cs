using System.Collections.Concurrent;
using System.Text.Json;
using Jellyfin.Plugin.WebsiteStreams.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>Gets a fresh link for an item, checks it, and describes it so that Jellyfin can play it.</summary>
public sealed class StreamOpener(SiteReaders readers, Fetcher fetcher, StreamRelay relay, IServiceProvider services)
{
    private static readonly TimeSpan KeepLink = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan KeepFormat = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<string, (DateTime Until, Lazy<Task<string>> Source)> _links = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTime Until, string Format)> _formats = new(StringComparer.Ordinal);

    public async Task<MediaSourceInfo> OpenAsync(SiteConfig site, string itemId, CancellationToken cancellationToken)
    {
        var proxy = site.Proxy();
        var maxHeight = Plugin.Settings.MaxHeight;
        var key = $"{site.Id} {site.Type} {site.Url} {maxHeight} {itemId}\n{proxy}";
        var now = DateTime.UtcNow;
        Forget(_links, e => e.Until < now);
        Forget(_formats, e => e.Until < now);

        // Jellyfin asks several times for one playback, so everyone within a few minutes shares the answer.
        var fresh = (now + KeepLink, new Lazy<Task<string>>(() => FindAsync(site, itemId, maxHeight, proxy, key)));
        var entry = _links.AddOrUpdate(key, fresh, (_, old) => old.Until < now || (old.Source.IsValueCreated && old.Source.Value.IsFaulted) ? fresh : old);

        // Jellyfin changes the object it gets, so each caller gets a copy.
        return Copy<MediaSourceInfo>(await entry.Source.Value.WaitAsync(cancellationToken).ConfigureAwait(false));
    }

    private static void Forget<T>(ConcurrentDictionary<string, T> kept, Func<T, bool> old)
    {
        foreach (var entry in kept.Where(e => old(e.Value)).ToList())
        {
            kept.TryRemove(entry);
        }
    }

    private static T Copy<T>(string json) => JsonSerializer.Deserialize<T>(json)!;

    private async Task<string> FindAsync(SiteConfig site, string itemId, int maxHeight, ProxyAddress? proxy, string key)
    {
        var reader = readers.For(site) ?? throw new SiteException("This kind of website isn't supported.");
        var ownHost = SiteConfig.ParseWeb(site.Url)?.Host;
        var link = await reader.GetStreamAsync(site, itemId, maxHeight, CancellationToken.None).ConfigureAwait(false);
        await Fetcher.CheckAddressAsync(link.Url, ownHost ?? TestHost(), CancellationToken.None, proxy).ConfigureAwait(false);
        if (HlsPlaylist.IsOne(link.Url))
        {
            link = await HlsPlaylist.OpenAsync(fetcher, link.Url, ownHost, maxHeight, proxy, CancellationToken.None).ConfigureAwait(false);
        }

        var source = new MediaSourceInfo
        {
            Path = (reader.Relayed || proxy is not null ? relay.Cover(link.Url, ownHost, proxy) : link.Url).AbsoluteUri,
            Protocol = MediaProtocol.Http,
            Type = MediaSourceType.Default,
            IsRemote = true,
            Name = site.Name.Length > 0 ? site.Name : reader.Name,
            IsInfiniteStream = link.Live,

            // The server fetches the stream: browsers and TVs often may not open another website's files themselves.
            SupportsDirectPlay = false,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            SupportsProbing = true,
            // A live stream never ends, so look at its first seconds only.
            AnalyzeDurationMs = link.Live ? 3000 : null,
            VideoType = VideoType.VideoFile
        };
        if (!_formats.TryGetValue(key, out var format))
        {
            var probed = await ProbeAsync(source).ConfigureAwait(false);
            format = (DateTime.UtcNow + KeepFormat, JsonSerializer.Serialize(probed));
            if (probed.Streams.Any(s => s is { Type: MediaStreamType.Video, Height: > 0, PixelFormat.Length: > 0 }))
            {
                // A connection that breaks off can leave the picture's details out. Look again the next time.
                _formats[key] = format;
            }
        }

        var known = Copy<Format>(format.Format);
        source.Container = known.Container;
        source.Bitrate = known.Bitrate;
        source.MediaStreams = known.Streams;
        source.RunTimeTicks = link.Live ? null : known.RunTimeTicks;
        source.DefaultAudioStreamIndex = known.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio) is { Index: >= 0 } sound ? sound.Index : null;
        return JsonSerializer.Serialize(source);
    }

    /// <summary>Lets tests serve a website's files from their own machine.</summary>
    private static string? TestHost() => Environment.GetEnvironmentVariable("WEBSITESTREAMS_TEST_HOST");

    private async Task<Format> ProbeAsync(MediaSourceInfo source)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        MediaInfo info;
        try
        {
            info = await services.GetRequiredService<IMediaEncoder>()
                .GetMediaInfo(new MediaInfoRequest { MediaSource = source, MediaType = DlnaProfileType.Video, ExtractChapters = false }, limit.Token)
                .WaitAsync(limit.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new SiteException("The website's file couldn't be opened as a video.", ex);
        }

        var streams = info.MediaStreams.Where(s => s.Type is MediaStreamType.Video or MediaStreamType.Audio or MediaStreamType.Subtitle or MediaStreamType.EmbeddedImage).ToList();
        if (!streams.Any(s => s.Type == MediaStreamType.Video))
        {
            throw new SiteException("The website's file has no picture.");
        }

        if (streams.Count(s => s.Type == MediaStreamType.Video) > 1)
        {
            // Several sizes in one stream: -1 leaves the choice to ffmpeg, which takes the best picture and sound.
            streams = new[]
                {
                    streams.Where(s => s.Type == MediaStreamType.Video).MaxBy(s => s.Height ?? 0),
                    streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio)
                }
                .OfType<MediaStream>()
                .ToList();
            streams.ForEach(s => s.Index = -1);
        }

        return new Format { Container = info.Container, Bitrate = info.Bitrate, RunTimeTicks = info.RunTimeTicks, Streams = streams };
    }

    private sealed class Format
    {
        public string? Container { get; set; }

        public int? Bitrate { get; set; }

        public long? RunTimeTicks { get; set; }

        public List<MediaStream> Streams { get; set; } = [];
    }
}
