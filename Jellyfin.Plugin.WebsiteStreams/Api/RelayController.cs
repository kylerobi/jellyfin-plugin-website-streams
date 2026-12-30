using System.Net;
using System.Text;
using Jellyfin.Plugin.WebsiteStreams.Sites;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.WebsiteStreams.Api;

/// <summary>Passes streams along to Jellyfin's own player. See <see cref="StreamRelay"/>.</summary>
/// <remarks>The player can't sign in, so only this server itself may ask, and only for names it was given.</remarks>
[ApiController]
[AllowAnonymous]
[Route("WebsiteStreams/Relay")]
[ApiExplorerSettings(IgnoreApi = true)]
public class RelayController(StreamRelay relay, Fetcher fetcher) : ControllerBase
{
    private const int MaxPlaylist = 8 * 1024 * 1024;
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

    [HttpGet("{name}")]
    [HttpHead("{name}")]
    public async Task Get([FromRoute] string name)
    {
        var caller = HttpContext.Connection.RemoteIpAddress?.MapToIPv6();
        if (caller is null || !(IPAddress.IsLoopback(caller) || caller.Equals(HttpContext.Connection.LocalIpAddress?.MapToIPv6())) || relay.Find(name) is not { } target)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        stop.CancelAfter(Silence);
        try
        {
            using var answer = await fetcher.OpenAsync(target.Url, target.OwnHost, target.Proxy, Request.Headers.Range, stop.Token).ConfigureAwait(false);
            await PassAsync(answer, target, stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SiteException or HttpRequestException or IOException or OperationCanceledException)
        {
            if (HttpContext.RequestAborted.IsCancellationRequested)
            {
                return;
            }

            if (Response.HasStarted)
            {
                // Ending normally would make a broken file look complete.
                HttpContext.Abort();
                return;
            }

            Response.StatusCode = StatusCodes.Status502BadGateway;
        }
    }

    private async Task PassAsync(HttpResponseMessage answer, StreamRelay.Target target, CancellationTokenSource stop)
    {
        await using var body = await answer.Content.ReadAsStreamAsync(stop.Token).ConfigureAwait(false);
        var buffer = new byte[81920];
        var read = 0;

        // A few bytes tell a playlist from a video. Servers often send the wrong type, and addresses don't always end in .m3u8.
        while (answer.IsSuccessStatusCode && read < 10)
        {
            var more = await body.ReadAsync(buffer.AsMemory(read), stop.Token).ConfigureAwait(false);
            if (more == 0)
            {
                break;
            }

            read += more;
        }

        if (Encoding.UTF8.GetString(buffer, 0, Math.Min(read, 10)).TrimStart('\uFEFF').StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            await PlaylistAsync(answer, body, buffer.AsMemory(0, read), target, stop.Token).ConfigureAwait(false);
            return;
        }

        Response.StatusCode = (int)answer.StatusCode;
        Response.ContentType = answer.Content.Headers.ContentType?.ToString();
        Response.ContentLength = answer.Content.Headers.ContentLength;
        if (answer.Content.Headers.ContentRange is { } range)
        {
            Response.Headers.ContentRange = range.ToString();
        }

        if (answer.Headers.AcceptRanges.Count > 0)
        {
            Response.Headers.AcceptRanges = answer.Headers.AcceptRanges.ToString();
        }

        if (HttpMethods.IsHead(Request.Method))
        {
            return;
        }

        do
        {
            await Response.Body.WriteAsync(buffer.AsMemory(0, read), HttpContext.RequestAborted).ConfigureAwait(false);

            // A paused player stops reading, which is fine for as long as it likes. Only the website may not go silent.
            stop.CancelAfter(Silence);
            read = await body.ReadAsync(buffer, stop.Token).ConfigureAwait(false);
            stop.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        while (read > 0);
    }

    private async Task PlaylistAsync(HttpResponseMessage answer, Stream body, ReadOnlyMemory<byte> start, StreamRelay.Target target, CancellationToken cancellationToken)
    {
        using var all = new MemoryStream();
        all.Write(start.Span);
        var buffer = new byte[16384];
        int read;
        while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (all.Length + read > MaxPlaylist)
            {
                throw new SiteException("The stream's playlist is too large.");
            }

            all.Write(buffer, 0, read);
        }

        var text = Encoding.UTF8.GetString(all.ToArray()).TrimStart('\uFEFF');
        if (HlsPlaylist.IsProtected(text))
        {
            throw new SiteException("The stream is copy protected.");
        }

        var bytes = Encoding.UTF8.GetBytes(relay.Rewrite(text, answer.RequestMessage?.RequestUri ?? target.Url, target));
        Response.ContentType = "application/vnd.apple.mpegurl";
        Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(Request.Method))
        {
            await Response.Body.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
    }
}
