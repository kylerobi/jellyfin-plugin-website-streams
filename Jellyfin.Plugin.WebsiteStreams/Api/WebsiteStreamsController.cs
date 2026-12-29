using System.Diagnostics;
using Jellyfin.Plugin.WebsiteStreams.Configuration;
using Jellyfin.Plugin.WebsiteStreams.Sites;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.WebsiteStreams.Api;

/// <summary>For the settings page.</summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("WebsiteStreams")]
[ApiExplorerSettings(IgnoreApi = true)]
[Produces("application/json")]
public class WebsiteStreamsController(SiteReaders readers, SiteFinder finder, StreamOpener opener, Fetcher fetcher) : ControllerBase
{
    /// <summary>The kinds of website that can be added, with their usual categories.</summary>
    [HttpGet("Types")]
    public IActionResult Types()
        => Ok(readers.All.Select(r => new
        {
            r.Type,
            r.Name,
            Categories = string.Join('\n', r.Categories(new SiteConfig { Type = r.Type }).Select(c => $"{c.Name} | {c.Id}"))
        }));

    /// <summary>The websites to choose from, ready to add.</summary>
    [HttpGet("Known")]
    public IActionResult Known() => Ok(SiteFinder.Known);

    /// <summary>Works out how to add a website from its address.</summary>
    [HttpPost("Find")]
    public async Task<IActionResult> Find([FromBody] FindRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(new { Site = await finder.FindAsync(request.Address ?? string.Empty, cancellationToken).ConfigureAwait(false) });
        }
        catch (SiteException ex)
        {
            return Ok(new { Error = ex.Message });
        }
    }

    /// <summary>Tries a playlist's proxy before it's saved, by asking for the playlist through it.</summary>
    [HttpPost("TestProxy")]
    public async Task<IActionResult> TestProxy([FromBody] SiteConfig site, CancellationToken cancellationToken)
    {
        if (ProxyAddress.Parse(site.ProxyAddress) is not { } proxy)
        {
            return Answer(false, "Enter the proxy's address, like http://10.0.0.5:8888.");
        }

        if (SiteConfig.ParseWeb(site.Url) is not { } address)
        {
            return Answer(false, "Enter the playlist's address first. The test asks for it through the proxy.");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var answer = await fetcher.OpenAsync(address, address.Host, proxy, null, limit.Token).ConfigureAwait(false);
            var time = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return answer.IsSuccessStatusCode
                ? Answer(true, $"The proxy works. {address.Host} answered through it in {time} ms.")
                : Answer(false, $"The proxy was reached, but the answer for {address.Host} was {(int)answer.StatusCode} {answer.ReasonPhrase}. That can come from the proxy or from the provider.");
        }
        catch (SiteException ex)
        {
            return Answer(false, ex.Message);
        }
        catch (HttpRequestException)
        {
            return Answer(false, $"The proxy didn't give a usable answer. Check the kind of proxy: http:// or socks5://.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Answer(false, "No answer through the proxy within 20 seconds.");
        }

        IActionResult Answer(bool ok, string text) => Ok(new { Ok = ok, Text = text });
    }

    /// <summary>Tries a website before it's saved: reads each category and opens the first video.</summary>
    [HttpPost("Test")]
    public async Task<IActionResult> Test([FromBody] SiteConfig site, CancellationToken cancellationToken)
    {
        site.Tidy();
        var lines = new List<object>();
        if (readers.For(site) is not { } reader)
        {
            return BadRequest();
        }

        IReadOnlyList<SiteCategory> categories;
        try
        {
            categories = await reader.GetCategoriesAsync(site, null, cancellationToken).ConfigureAwait(false);
        }
        catch (SiteException ex)
        {
            Add(false, ex.Message);
            return Ok(lines);
        }

        if (categories.Count == 0)
        {
            Add(false, "No usable categories. Write one per line, as Name | id.");
        }

        SiteItem? first = null;
        foreach (var category in categories.Take(20))
        {
            try
            {
                var items = await reader.GetItemsAsync(site, category.Id, 10, cancellationToken).ConfigureAwait(false);
                first ??= items.Count > 0 ? items[0] : null;
                Add(items.Count > 0, items.Count > 0 ? $"{category.Name}: works, for example \"{items[0].Title}\"" : $"{category.Name}: nothing found");
            }
            catch (SiteException ex)
            {
                Add(false, $"{category.Name}: {ex.Message}");
            }
        }

        if (categories.Count > 20)
        {
            Add(true, $"And {categories.Count - 20} more categories.");
        }

        if (first is not null)
        {
            try
            {
                var source = await opener.OpenAsync(site, first.Id, cancellationToken).ConfigureAwait(false);
                Add(true, $"\"{first.Title}\" plays ({(source.IsInfiniteStream ? "live, " : string.Empty)}{source.VideoStream?.Height}p)");
            }
            catch (SiteException ex)
            {
                Add(false, $"\"{first.Title}\" doesn't play: {ex.Message}");
            }
        }

        return Ok(lines);

        void Add(bool ok, string text) => lines.Add(new { Ok = ok, Text = text });
    }
}

/// <summary>A website's address, as the administrator typed it.</summary>
public sealed record FindRequest(string? Address);
