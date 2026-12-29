using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.WebsiteStreams.Channel;
using Jellyfin.Plugin.WebsiteStreams.Players;
using Jellyfin.Plugin.WebsiteStreams.Sites;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.WebsiteStreams.Api;

/// <summary>
/// The Twitch page. Twitch only allows its streams in its own player, so they can't be part of the channel, where
/// Jellyfin plays everything itself.
/// </summary>
/// <remarks>Problems are sent as a normal answer with an Error, because some reverse proxies replace error answers with a page of their own.</remarks>
[ApiController]
[Authorize]
[Route("WebsiteStreams/Twitch")]
[ApiExplorerSettings(IgnoreApi = true)]
[Produces("application/json")]
public class TwitchController(TwitchClient twitch, IUserManager users, ILibraryManager library) : ControllerBase
{
    private const int MaxText = 300;

    /// <summary>The page itself, which holds nothing until the person's own sign-in is used to fill it.</summary>
    [HttpGet]
    [AllowAnonymous]
    [Produces("text/html")]
    public IActionResult Page()
    {
        // Without its key there is no page. With a slash at the end, the page's relative addresses would be wrong.
        if (Plugin.Settings.TwitchKey() is null || Request.Path.Value?.EndsWith('/') == true)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(GetType().Assembly.GetManifestResourceStream("Jellyfin.Plugin.WebsiteStreams.Web.twitch.html")!, "text/html; charset=utf-8");
    }

    /// <summary>Gets the administrator's own channels that are live.</summary>
    [HttpGet("Channels")]
    public Task<IActionResult> Channels(CancellationToken cancellationToken)
        => AnswerAsync(async key =>
        {
            var names = TwitchClient.ParseChannels(Plugin.Settings.TwitchChannels);
            var page = await twitch.ChannelsAsync(key, names, cancellationToken).ConfigureAwait(false);
            return new { Any = names.Count > 0, page.Streams, page.Next };
        });

    /// <summary>Gets live streams: the most watched, those in a category, or those that match a search.</summary>
    [HttpGet("Streams")]
    public Task<IActionResult> Streams([FromQuery] string? category, [FromQuery] string? query, [FromQuery] string? after, CancellationToken cancellationToken)
        => AnswerAsync(async key => Usable(category, query, after)
            ? string.IsNullOrWhiteSpace(query)
                ? await twitch.TopAsync(key, category, Plugin.Settings.TwitchLanguage, after, cancellationToken).ConfigureAwait(false)
                : await twitch.SearchAsync(key, query.Trim(), after, cancellationToken).ConfigureAwait(false)
            : TwitchPage.Empty);

    /// <summary>Gets the most watched categories, or those that match a search.</summary>
    [HttpGet("Categories")]
    public Task<IActionResult> Categories([FromQuery] string? query, CancellationToken cancellationToken)
        => AnswerAsync(async key => new
        {
            Categories = Usable(query) ? await twitch.CategoriesAsync(key, query?.Trim(), cancellationToken).ConfigureAwait(false) : []
        });

    /// <summary>Tries a client ID and secret before they're saved.</summary>
    [HttpPost("Test")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> Test([FromBody] TwitchKey key, CancellationToken cancellationToken)
    {
        try
        {
            var page = await twitch.TopAsync(new TwitchKey(key.Id.Trim(), key.Secret.Trim()), null, null, null, cancellationToken).ConfigureAwait(false);
            return Ok(new { Ok = true, Text = page.Streams.Count > 0 ? $"It works. Most watched right now: {page.Streams[0].Name}." : "It works, but nobody is live." });
        }
        catch (SiteException ex)
        {
            return Ok(new { Ok = false, Text = ex.Message });
        }
    }

    private static bool Usable(params string?[] texts) => texts.All(t => t is null || t.Length <= MaxText);

    private async Task<IActionResult> AnswerAsync(Func<TwitchKey, Task<object>> read)
    {
        if (Plugin.Settings.TwitchKey() is not { } key)
        {
            return NotFound();
        }

        if (!MayWatch())
        {
            return Ok(new { Error = "Your account doesn't have access to Website Streams." });
        }

        try
        {
            return Ok(await read(key).ConfigureAwait(false));
        }
        catch (SiteException ex)
        {
            return Ok(new { Error = ex.Message });
        }
    }

    /// <summary>Follows the same setting as the channel, on each user's Access tab.</summary>
    private bool MayWatch()
        => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id)
            && users.GetUserById(id) is { } user
            && (user.HasPermission(PermissionKind.EnableAllChannels)
                || user.GetPreferenceValues<Guid>(PreferenceKind.EnabledChannels).Contains(WebsiteChannel.ChannelId(library)));
}
