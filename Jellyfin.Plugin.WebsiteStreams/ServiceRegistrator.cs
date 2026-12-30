using Jellyfin.Plugin.WebsiteStreams.Channel;
using Jellyfin.Plugin.WebsiteStreams.Players;
using Jellyfin.Plugin.WebsiteStreams.Sites;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.WebsiteStreams;

/// <summary>
/// Registers the plugin's services. Jellyfin finds the search provider and the scheduled task by itself.
/// </summary>
public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<Fetcher>();

        // To support another website, write an ISiteReader for its official API or feed and add it here.
        serviceCollection.AddSingleton<ISiteReader, InternetArchiveReader>();
        serviceCollection.AddSingleton<ISiteReader, NasaReader>();
        serviceCollection.AddSingleton<ISiteReader, OceanTodayReader>();
        serviceCollection.AddSingleton<ISiteReader, PeerTubeReader>();
        serviceCollection.AddSingleton<ISiteReader, IptvReader>();
        serviceCollection.AddSingleton<StreamRelay>();
        serviceCollection.AddSingleton<FeedReader>();
        serviceCollection.AddSingleton<ISiteReader>(services => services.GetRequiredService<FeedReader>());
        serviceCollection.AddSingleton<SiteReaders>();
        serviceCollection.AddSingleton<SiteFinder>();

        serviceCollection.AddSingleton<TwitchClient>();
        serviceCollection.AddSingleton<StreamOpener>();
        serviceCollection.AddSingleton<FoundItems>();
        serviceCollection.AddSingleton<ChannelBrowser>();
        serviceCollection.AddSingleton<IChannel, WebsiteChannel>();
    }
}
