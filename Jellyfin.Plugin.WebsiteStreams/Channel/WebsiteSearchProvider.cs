using System.Runtime.CompilerServices;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WebsiteStreams.Channel;

/// <summary>Adds what the websites find to Jellyfin's own search.</summary>
public sealed class WebsiteSearchProvider(ChannelBrowser browser, IServiceProvider services, ILogger<WebsiteSearchProvider> logger) : IExternalSearchProvider
{
    public string Name => Plugin.ChannelName;

    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    public int Priority => 100;

    public bool CanSearch(SearchProviderQuery query)
    {
        var settings = Plugin.Settings;
        return settings.UseInSearch
            && query.SearchTerm.Trim().Length >= 3
            && (query.ParentId is not { } parent || parent == Guid.Empty || parent == WebsiteChannel.ChannelId(services.GetRequiredService<ILibraryManager>()))
            && (query.IncludeItemTypes.Length > 0 ? query.IncludeItemTypes.Contains(BaseItemKind.Video) : !query.ExcludeItemTypes.Contains(BaseItemKind.Video))
            && (query.MediaTypes.Length == 0 || query.MediaTypes.Contains(MediaType.Video))
            && settings.ActiveSites().Count > 0;
    }

    async Task<IReadOnlyList<SearchResult>> ISearchProvider.SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
        => await SearchAsync(query, cancellationToken).ToListAsync(cancellationToken).ConfigureAwait(false);

    public async IAsyncEnumerable<SearchResult> SearchAsync(SearchProviderQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Jellyfin drops the results from its own library as soon as another provider has any, so they're passed on here.
        var library = services.GetRequiredService<ILibraryManager>();
        var ownSearch = services.GetRequiredService<ISearchManager>().GetProviders().OfType<IInternalSearchProvider>().ToList();
        var asking = AskWebsitesAsync(query.SearchTerm.Trim(), cancellationToken);
        var own = (await Task.WhenAll(ownSearch.Where(p => p.CanSearch(query)).Select(p => ((ISearchProvider)p).SearchAsync(query, cancellationToken))).ConfigureAwait(false))
            .SelectMany(r => r)
            .ToList();
        var fromWebsites = await asking.ConfigureAwait(false);

        // The same video can be stored in several folders of the channel. Show it once.
        var seen = new HashSet<(string, string)>();
        foreach (var item in fromWebsites)
        {
            if (seen.Add(Identity(item)))
            {
                yield return new SearchResult(item.Id, 40);
            }
        }

        var stored = own.Count == 0
            ? []
            : library.GetItemList(new InternalItemsQuery { ItemIds = own.Select(r => r.ItemId).ToArray(), ChannelIds = [WebsiteChannel.ChannelId(library)] }).ToDictionary(i => i.Id);
        foreach (var result in own)
        {
            if (!stored.TryGetValue(result.ItemId, out var item) || item is Folder || seen.Add(Identity(item)))
            {
                yield return result;
            }
        }
    }

    private static (string Site, string Id) Identity(BaseItem item)
        => ItemKey.Parse(item.ExternalId) is { } key ? (key.SiteId, key.Id) : (string.Empty, item.Id.ToString());

    private async Task<IReadOnlyList<BaseItem>> AskWebsitesAsync(string term, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(Plugin.Settings.SearchSeconds));
            return await browser.SearchAsync(term, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("The websites took too long to answer a search. Their results will be there when it's repeated.");
            return [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever goes wrong with a website, Jellyfin's own results still have to show.
            logger.LogError(ex, "The websites couldn't be searched");
            return [];
        }
    }
}
