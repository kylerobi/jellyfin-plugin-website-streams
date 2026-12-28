using Jellyfin.Plugin.WebsiteStreams.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.WebsiteStreams;

/// <summary>
/// Shows what websites with an open catalog or feed offer as a channel in Jellyfin.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginGuid = "b7d1f0c4-5a0e-4c39-9d5e-2f6c81a3e7d4";

    /// <summary>The channel's name. Jellyfin derives the ids of the channel and everything in it from this, so it must not change.</summary>
    public const string ChannelName = "Website Streams";

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    /// <summary>Gets the current settings, or the defaults before the plugin has loaded.</summary>
    internal static PluginConfiguration Settings => Instance?.Configuration ?? new PluginConfiguration();

    public override string Name => "Website Streams";

    public override string Description => "Browse, search and play the videos and live streams of websites you choose.";

    public override Guid Id => Guid.Parse(PluginGuid);

    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        var settings = (PluginConfiguration)configuration;
        settings.Tidy();
        settings.SavedAt = DateTime.UtcNow.Ticks;
        base.UpdateConfiguration(configuration);
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = Name,
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.configPage.html",
                EnableInMainMenu = true,
                MenuIcon = "live_tv"
            }
        ];
    }
}
