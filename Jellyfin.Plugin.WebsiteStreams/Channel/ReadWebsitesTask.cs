using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.WebsiteStreams.Channel;

/// <summary>Reads all categories now and then, so Jellyfin's search also finds videos nobody has browsed to yet.</summary>
public sealed class ReadWebsitesTask(ChannelBrowser browser) : IScheduledTask
{
    public string Name => "Read website lists";

    public string Key => "WebsiteStreamsRead";

    public string Description => "Reads what your websites offer, so it can be browsed and found right away.";

    public string Category => "Website Streams";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => Plugin.Settings.ActiveSites().Count > 0 ? browser.ReadAllAsync(progress, cancellationToken) : Task.CompletedTask;

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks }];
}
