using System.Text.Json;
using Jellyfin.Plugin.WebsiteStreams.Sites;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WebsiteStreams.Channel;

/// <summary>
/// What searches found lately. Jellyfin can only show items it has stored, so these are kept in a folder of the channel.
/// </summary>
public sealed class FoundItems
{
    private const int Max = 300;
    private static readonly TimeSpan Keep = TimeSpan.FromDays(7);

    private readonly object _lock = new();
    private readonly string _file;
    private readonly ILogger<FoundItems> _logger;
    private List<Entry> _entries;

    // Starts at the time, so that a number from before a restart never comes back.
    private long _version = DateTime.UtcNow.Ticks;

    public FoundItems(IApplicationPaths paths, ILogger<FoundItems> logger)
    {
        _logger = logger;
        _file = Path.Combine(paths.PluginConfigurationsPath, "WebsiteStreams", "found.json");
        _entries = Load();
    }

    /// <summary>Gets a number that changes whenever something is added.</summary>
    public long Version
    {
        get
        {
            lock (_lock)
            {
                return _version;
            }
        }
    }

    public IReadOnlyList<Entry> All()
    {
        lock (_lock)
        {
            return _entries.Where(e => e.Seen > DateTime.UtcNow - Keep).ToList();
        }
    }

    public void Add(string siteId, IReadOnlyList<SiteItem> items)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var ids = items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            var before = _entries.Where(e => e.SiteId == siteId && ids.Contains(e.Item.Id)).ToDictionary(e => e.Item.Id, e => e.Item);
            var isNew = items.Any(i => !before.TryGetValue(i.Id, out var old) || old.Title != i.Title);
            _entries = items.Select(i => new Entry(siteId, i, now))
                .Concat(_entries.Where(e => !(e.SiteId == siteId && ids.Contains(e.Item.Id)) && e.Seen > now - Keep))
                .Take(Max)
                .ToList();
            if (isNew)
            {
                _version++;
                Save();
            }
        }
    }

    /// <summary>Makes Jellyfin read the list again, even though nothing was added.</summary>
    public void Renew()
    {
        lock (_lock)
        {
            _version++;
        }
    }

    private List<Entry> Load()
    {
        try
        {
            return File.Exists(_file)
                ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_file))?.Where(e => e is { SiteId: not null, Item: { Id: not null, Title: not null } }).ToList() ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The list of found videos couldn't be read, so it starts empty");
            return [];
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temporary = _file + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_entries));
            File.Move(temporary, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The list of found videos couldn't be saved");
        }
    }

    public sealed record Entry(string SiteId, SiteItem Item, DateTime Seen);
}
