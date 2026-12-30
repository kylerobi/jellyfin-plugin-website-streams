using System.Collections.Concurrent;
using Jellyfin.Plugin.WebsiteStreams.Configuration;
using Jellyfin.Plugin.WebsiteStreams.Sites;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WebsiteStreams.Channel;

/// <summary>Opens the channel's folders on the server's own behalf, which stores their items so that Jellyfin can find them.</summary>
public sealed class ChannelBrowser(SiteReaders readers, FoundItems found, IServiceProvider services, ILogger<ChannelBrowser> logger)
{
    private static readonly TimeSpan KeepSearch = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, (DateTime Until, Lazy<Task<IReadOnlyList<string>>> Keys)> _searches = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _storing = new(1);

    // Asked for when needed: Jellyfin's channel manager is still being made when the plugin's services are.
    private IChannelManager Channels => services.GetRequiredService<IChannelManager>();

    private ILibraryManager Library => services.GetRequiredService<ILibraryManager>();

    /// <summary>Reads every category of every website.</summary>
    public async Task ReadAllAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var folders = new Queue<BaseItem>((await OpenAsync(null, cancellationToken).ConfigureAwait(false)).Where(ToRead));
        var done = 0;
        while (folders.TryDequeue(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var inner in (await OpenAsync(folder, cancellationToken).ConfigureAwait(false)).Where(ToRead))
                {
                    folders.Enqueue(inner);
                }
            }
            catch (SiteException)
            {
                // Already logged. The other websites still get their turn.
            }

            done++;
            progress.Report(100.0 * done / (done + folders.Count));
        }

        bool ToRead(BaseItem item)
            => item is Folder && (ItemKey.Parse(item.ExternalId) is not { SiteId.Length: > 0 } key
                || Plugin.Settings.Site(key.SiteId) is { } site && readers.For(site)?.ReadAhead == true);
    }

    /// <summary>Asks the websites, and returns the stored items they found, best first.</summary>
    /// <remarks>If the caller stops waiting, the search still finishes, so its results are there the next time.</remarks>
    public async Task<IReadOnlyList<BaseItem>> SearchAsync(string term, CancellationToken cancellationToken)
    {
        var settings = Plugin.Settings;
        var now = DateTime.UtcNow;
        foreach (var old in _searches.Where(s => s.Value.Until < now).ToList())
        {
            _searches.TryRemove(old);
        }

        // Jellyfin's search page asks once per kind of item, all at the same time.
        var key = settings.Fingerprint() + " " + term.ToLowerInvariant();
        var search = _searches.GetOrAdd(key, _ => (now + KeepSearch, new Lazy<Task<IReadOnlyList<string>>>(() => AskAsync(settings.ActiveSites(), term))));
        var keys = await search.Keys.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        var channel = WebsiteChannel.ChannelId(Library);
        var items = keys
            .Select(k => Library.GetItemList(new InternalItemsQuery { ChannelIds = [channel], ExternalId = k, Limit = 1 }).FirstOrDefault())
            .OfType<BaseItem>()
            .ToList();
        if (items.Count < keys.Count)
        {
            // Pushed out by later searches. Search again next time.
            _searches.TryRemove(new(key, search));
        }

        return items;
    }

    private async Task<IReadOnlyList<string>> AskAsync(IReadOnlyList<SiteConfig> sites, string term)
    {
        // Lets the caller go on before the first website is asked.
        await Task.Yield();
        var answers = await Task.WhenAll(sites.Select(async site =>
        {
            try
            {
                return readers.For(site) is { } reader
                    ? (Site: site, Items: await reader.SearchAsync(site, term, 20, CancellationToken.None).ConfigureAwait(false))
                    : (site, []);
            }
            catch (SiteException ex)
            {
                logger.LogWarning("{Site} can't be searched: {Reason}", site.Name.Length > 0 ? site.Name : site.Type, ex.Message);
                return (site, []);
            }
        })).ConfigureAwait(false);
        foreach (var (site, items) in answers.Where(a => a.Items.Count > 0))
        {
            found.Add(site.Id, items);
        }

        if (answers.All(a => a.Items.Count == 0))
        {
            return [];
        }

        // One from each website in turn, so that no website pushes out the others.
        var keys = answers
            .SelectMany(a => a.Items.Select((item, place) => (place, Key: ItemKey.ForVideo(ItemKey.Found, a.Site.Id, item).ToString())))
            .OrderBy(k => k.place)
            .Select(k => k.Key)
            .ToList();
        await StoreAsync(keys).ConfigureAwait(false);
        return keys;
    }

    /// <summary>Has Jellyfin store what searches found.</summary>
    private async Task StoreAsync(IReadOnlyList<string> keys)
    {
        await _storing.WaitAsync().ConfigureAwait(false);
        try
        {
            var folderKey = ItemKey.Found.ToString();
            var channel = WebsiteChannel.ChannelId(Library);
            if (keys.All(k => Library.GetItemList(new InternalItemsQuery { ChannelIds = [channel], ExternalId = k, Limit = 1 }).Any(i => !string.IsNullOrEmpty(i.PresentationUniqueKey))))
            {
                // Stored by an earlier search, or by one that was busy while this one waited.
                return;
            }

            var folder = Library.GetItemList(new InternalItemsQuery { ChannelIds = [channel], ExternalId = folderKey, Limit = 1 }).FirstOrDefault()
                ?? (await OpenAsync(null, CancellationToken.None).ConfigureAwait(false)).FirstOrDefault(i => i.ExternalId == folderKey);
            if (folder is null)
            {
                return;
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var stored = await OpenAsync(folder, CancellationToken.None).ConfigureAwait(false);
                foreach (var item in stored.Where(i => string.IsNullOrEmpty(i.PresentationUniqueKey)))
                {
                    // Jellyfin fills this in a little later. Until then its search takes all new items for one and the same.
                    item.PresentationUniqueKey = item.CreatePresentationUniqueKey();
                    await item.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
                }

                if (!keys.Except(stored.Select(i => i.ExternalId), StringComparer.Ordinal).Any())
                {
                    return;
                }

                // Someone opened the folder with the list from just before, and Jellyfin removed what wasn't on it.
                found.Renew();
            }
        }
        finally
        {
            _storing.Release();
        }
    }

    private async Task<IReadOnlyList<BaseItem>> OpenAsync(BaseItem? folder, CancellationToken cancellationToken)
    {
        var channel = (await Channels.GetChannelsInternalAsync(new ChannelQuery()).ConfigureAwait(false)).Items.FirstOrDefault(c => c.Name == Plugin.ChannelName);
        if (channel is null)
        {
            return [];
        }

        var query = new InternalItemsQuery { Parent = folder ?? channel, ChannelIds = [channel.Id], EnableTotalRecordCount = false };
        return (await Channels.GetChannelItemsInternal(query, new Progress<double>(), cancellationToken).ConfigureAwait(false)).Items;
    }
}
