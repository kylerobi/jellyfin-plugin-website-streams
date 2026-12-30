using System.Collections.Concurrent;
using System.Globalization;
using Jellyfin.Plugin.WebsiteStreams.Configuration;
using Jellyfin.Plugin.WebsiteStreams.Sites;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WebsiteStreams.Channel;

/// <summary>The channel that shows the websites. Each user's access to it is set in Jellyfin, under the user's channels.</summary>
public sealed class WebsiteChannel(SiteReaders readers, StreamOpener opener, FoundItems found, IServiceProvider services, ILogger<WebsiteChannel> logger)
    : IChannel, IHasCacheKey, IRequiresMediaInfoCallback
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<SiteItem>> _lastGood = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<SiteCategory>> _lastCategories = new(StringComparer.Ordinal);

    public string Name => Plugin.ChannelName;

    public string Description => "Videos and live streams from websites.";

    public string DataVersion => Plugin.Settings.Fingerprint();

    public string HomePageUrl => string.Empty;

    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        ContentTypes = [ChannelMediaContentType.Clip],
        MediaTypes = [ChannelMediaType.Video]
    };

    public bool IsEnabledFor(string userId) => Plugin.Settings.ActiveSites().Count > 0;

    /// <summary>Jellyfin keeps a list as long as this stays the same (at most three hours).</summary>
    public string? GetCacheKey(string? userId)
        => string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow.Ticks / TimeSpan.FromMinutes(Plugin.Settings.RefreshMinutes).Ticks}-{found.Version}");

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse
        {
            HasImage = true,
            Format = MediaBrowser.Model.Drawing.ImageFormat.Png,
            Stream = GetType().Assembly.GetManifestResourceStream("Jellyfin.Plugin.WebsiteStreams.Web.channel.png")
        });

    public IEnumerable<ImageType> GetSupportedChannelImages() => [ImageType.Primary, ImageType.Thumb];

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        var settings = Plugin.Settings;
        var folder = ItemKey.Parse(query.FolderId);
        List<ChannelItemInfo> items;
        if (folder is null)
        {
            var sites = settings.ActiveSites().Where(s => readers.For(s) is not null).ToList();

            // A single website doesn't need a folder of its own.
            items = sites.Count == 1
                ? await SiteAsync(sites[0], null, cancellationToken).ConfigureAwait(false)
                : sites.Select(s => Folder(ItemKey.ForSite(s.Id), NameOf(s))).ToList();
            if (settings.UseInSearch && sites.Count > 0)
            {
                items.Add(Folder(ItemKey.Found, "Found by search"));
            }
        }
        else if (folder.Kind == ItemKey.FoundFolder)
        {
            items = found.All()
                .Where(e => settings.Site(e.SiteId) is not null)
                .Select(e => Video(folder, e.SiteId, e.Item))
                .ToList();
        }
        else if (settings.Site(folder.SiteId) is not { } site)
        {
            items = [];
        }
        else
        {
            items = folder.Kind == ItemKey.CategoryFolder
                ? await CategoryAsync(site, folder.Id, folder, cancellationToken).ConfigureAwait(false)
                : await SiteAsync(site, folder, cancellationToken).ConfigureAwait(false);
        }

        // Jellyfin deletes what's no longer listed, which would cut off anyone still watching it.
        items.AddRange(StillPlaying(folder).Where(p => items.All(i => i.Id != p.Id)).ToList());
        return new ChannelItemResult { Items = items.DistinctBy(i => i.Id).ToList(), TotalRecordCount = items.Count };
    }

    /// <summary>Called when someone presses play.</summary>
    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        var key = ItemKey.Parse(id);
        if (key?.Kind != ItemKey.Video || Plugin.Settings.Site(key.SiteId) is not { } site)
        {
            return [];
        }

        try
        {
            return [await opener.OpenAsync(site, key.Id, cancellationToken).ConfigureAwait(false)];
        }
        catch (SiteException ex)
        {
            logger.LogWarning("{Item} from {Site} can't be played: {Reason} {Detail}", key.Id, NameOf(site), ex.Message, ex.InnerException?.Message);
            throw;
        }
    }

    private static ChannelItemInfo Folder(ItemKey key, string name)
        => new() { Id = key.ToString(), Name = name, Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Container };

    private static ChannelItemInfo Video(ItemKey? folder, string siteId, SiteItem item) => new()
    {
        Id = ItemKey.ForVideo(folder, siteId, item).ToString(),
        Name = item.Title,
        Overview = item.Overview,
        ImageUrl = item.Image?.AbsoluteUri,
        PremiereDate = item.Date,
        ProductionYear = item.Date?.Year,
        RunTimeTicks = item.Length?.Ticks,
        IsLiveStream = item.Live,
        Type = ChannelItemType.Media,
        MediaType = ChannelMediaType.Video,
        ContentType = ChannelMediaContentType.Clip
    };

    private string NameOf(SiteConfig site) => site.Name.Length > 0 ? site.Name : readers.For(site)?.Name ?? site.Type;

    private async Task<List<ChannelItemInfo>> SiteAsync(SiteConfig site, ItemKey? folder, CancellationToken cancellationToken)
    {
        var categories = await CategoriesAsync(site, null, cancellationToken).ConfigureAwait(false);
        return categories.Count == 1
            ? await CategoryAsync(site, categories[0].Id, folder, cancellationToken).ConfigureAwait(false)
            : Folders(site, categories);
    }

    private async Task<List<ChannelItemInfo>> CategoryAsync(SiteConfig site, string categoryId, ItemKey? folder, CancellationToken cancellationToken)
    {
        var inner = await CategoriesAsync(site, categoryId, cancellationToken).ConfigureAwait(false);
        return inner.Count > 0 ? Folders(site, inner) : await VideosAsync(site, categoryId, folder, cancellationToken).ConfigureAwait(false);
    }

    private static List<ChannelItemInfo> Folders(SiteConfig site, IReadOnlyList<SiteCategory> categories)
        => categories.Select(c => Folder(ItemKey.ForCategory(site.Id, c.Id), c.Name)).ToList();

    private async Task<IReadOnlyList<SiteCategory>> CategoriesAsync(SiteConfig site, string? parentId, CancellationToken cancellationToken)
    {
        var name = $"{site.Id} {site.Type} {site.Url} {site.Categories}\n{parentId}";
        try
        {
            return _lastCategories[name] = readers.For(site) is { } reader ? await reader.GetCategoriesAsync(site, parentId, cancellationToken).ConfigureAwait(false) : [];
        }
        catch (SiteException ex)
        {
            // As with the videos: an empty list would delete the folders with everything in them.
            logger.LogWarning("{Site} can't be read: {Reason}", NameOf(site), ex.Message);
            if (_lastCategories.TryGetValue(name, out var categories))
            {
                return categories;
            }

            throw;
        }
    }

    private async Task<List<ChannelItemInfo>> VideosAsync(SiteConfig site, string categoryId, ItemKey? folder, CancellationToken cancellationToken)
    {
        var name = $"{site.Id} {site.Type} {site.Url} {categoryId}";
        IReadOnlyList<SiteItem> items;
        try
        {
            var reader = readers.For(site) ?? throw new SiteException("This kind of website isn't supported.");
            items = await reader.GetItemsAsync(site, categoryId, Plugin.Settings.ItemsPerCategory, cancellationToken).ConfigureAwait(false);
            _lastGood[name] = items;
        }
        catch (SiteException ex)
        {
            // Throwing leaves the stored items alone. An empty list would delete them, with everyone's favourites and progress.
            logger.LogWarning("{Site} can't be read: {Reason}", NameOf(site), ex.Message);
            if (!_lastGood.TryGetValue(name, out items!))
            {
                throw;
            }
        }

        return items.Select(i => Video(folder, site.Id, i)).ToList();
    }

    private IEnumerable<ChannelItemInfo> StillPlaying(ItemKey? folder)
    {
        var library = services.GetRequiredService<ILibraryManager>();
        foreach (var playing in services.GetRequiredService<ISessionManager>().Sessions.Select(s => s.NowPlayingItem).ToList())
        {
            if (playing is null || library.GetItemById(playing.Id) is not { } item || ItemKey.Parse(item.ExternalId) is not { Kind: ItemKey.Video } key)
            {
                continue;
            }

            // Straight in the channel, the parent is the channel itself, which has no key.
            if (item.ChannelId == ChannelId(library) && ItemKey.Parse(library.GetItemById(item.ParentId)?.ExternalId) == folder && Plugin.Settings.Site(key.SiteId) is not null)
            {
                yield return new ChannelItemInfo
                {
                    Id = item.ExternalId,
                    Name = item.Name,
                    RunTimeTicks = item.RunTimeTicks,
                    IsLiveStream = item.Tags.Contains("livestream", StringComparer.OrdinalIgnoreCase),
                    Type = ChannelItemType.Media,
                    MediaType = ChannelMediaType.Video,
                    ContentType = ChannelMediaContentType.Clip
                };
            }
        }
    }

    /// <summary>The same rule Jellyfin's channel manager uses.</summary>
    internal static Guid ChannelId(ILibraryManager library)
        => library.GetNewItemId("Channel " + Plugin.ChannelName, typeof(MediaBrowser.Controller.Channels.Channel));
}
