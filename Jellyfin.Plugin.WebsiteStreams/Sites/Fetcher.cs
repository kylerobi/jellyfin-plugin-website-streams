using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>Downloads API answers, feeds and playlists: few at a time, never too large, and shared between everyone asking.</summary>
public sealed class Fetcher : IDisposable
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxKept = 300;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly HttpRequestOptionsKey<string?> OwnHost = new("OwnHost");

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _perHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime Asked, Task<string> Text)> _kept = [];

    public Fetcher()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxAutomaticRedirections = 5,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = ConnectAsync
        })
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("JellyfinWebsiteStreams/1.0");
    }

    /// <summary>Gets a text. Everyone asking for the same address within <paramref name="keep"/> shares one download.</summary>
    /// <param name="address">The address.</param>
    /// <param name="keep">How long the answer may be reused. Failures are never kept.</param>
    /// <param name="ownHost">The host the administrator entered, which may be on the local network; others may not.</param>
    /// <param name="cancellationToken">Stops waiting. The download itself goes on for the others.</param>
    /// <param name="headers">Extra request headers. They don't count as part of the address.</param>
    /// <param name="maxBytes">The largest answer to accept.</param>
    public async Task<string> GetTextAsync(Uri address, TimeSpan keep, string? ownHost, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? headers = null, int maxBytes = MaxBytes)
    {
        var key = ownHost + " " + address.AbsoluteUri;
        Task<string> task;
        lock (_kept)
        {
            var now = DateTime.UtcNow;
            if (!_kept.TryGetValue(key, out var entry) || now - entry.Asked >= keep || entry.Text.IsFaulted || entry.Text.IsCanceled)
            {
                if (_kept.Count >= MaxKept)
                {
                    foreach (var old in _kept.OrderBy(e => e.Value.Asked).Take(MaxKept / 3).Select(e => e.Key).ToList())
                    {
                        _kept.Remove(old);
                    }
                }

                entry = (now, Task.Run(() => DownloadAsync(address, ownHost, headers, null, maxBytes), CancellationToken.None));
                _kept[key] = entry;
            }

            task = entry.Text;
        }

        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a form and gets the answer, which is never kept.</summary>
    public Task<string> PostAsync(Uri address, IReadOnlyDictionary<string, string> form, string? ownHost, CancellationToken cancellationToken)
        => DownloadAsync(address, ownHost, null, form, MaxBytes).WaitAsync(cancellationToken);

    /// <summary>Refuses addresses on the local network, so a website can't point Jellyfin at devices in the home.</summary>
    public static async Task CheckAddressAsync(Uri address, string? ownHost, CancellationToken cancellationToken)
    {
        if (address.Scheme is not ("http" or "https"))
        {
            throw new SiteException($"The address starts with {address.Scheme}:, which can't be played.");
        }

        try
        {
            await ResolveAsync(address.DnsSafeHost, ownHost, cancellationToken).ConfigureAwait(false);
        }
        catch (SiteException ex) when (ex.InnerException is SocketException && HttpClient.DefaultProxy.GetProxy(address) is not null)
        {
            // Behind a proxy a server often can't look up names itself. The proxy does that when the video is played.
        }
    }

    public void Dispose() => _http.Dispose();

    private static async Task<IPAddress[]> ResolveAsync(string host, string? ownHost, CancellationToken cancellationToken)
    {
        IPAddress[] found;
        try
        {
            found = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            throw new SiteException($"{host} can't be found.", ex);
        }

        if (string.Equals(host, ownHost, StringComparison.OrdinalIgnoreCase))
        {
            return found;
        }

        var open = found.Where(a => !IsLocal(a)).ToArray();
        return open.Length > 0 ? open : throw new SiteException($"{host} is on the local network, so it isn't opened.");
    }

    private static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast;
        }

        var b = address.GetAddressBytes();
        return b[0] is 0 or 10 or >= 224
            || (b[0] == 100 && b[1] is >= 64 and < 128)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] is >= 16 and < 32)
            || (b[0] == 192 && b[1] == 168);
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var target = context.DnsEndPoint;
        context.InitialRequestMessage.Options.TryGetValue(OwnHost, out var ownHost);

        // A proxy from the server's own settings may be on the local network. It does the looking up itself.
        if (IsProxy(target, "http://example.com") || IsProxy(target, "https://example.com"))
        {
            ownHost = target.Host;
        }

        var addresses = await ResolveAsync(target.Host, ownHost, cancellationToken).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, target.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsProxy(DnsEndPoint target, string address)
        => HttpClient.DefaultProxy.GetProxy(new Uri(address)) is { } proxy
            && proxy.Port == target.Port
            && string.Equals(proxy.IdnHost, target.Host, StringComparison.OrdinalIgnoreCase);

    private async Task<string> DownloadAsync(Uri address, string? ownHost, IReadOnlyDictionary<string, string>? headers, IReadOnlyDictionary<string, string>? form, int maxBytes)
    {
        var gate = _perHost.GetOrAdd(address.Host, _ => new SemaphoreSlim(2));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var limit = new CancellationTokenSource(maxBytes > MaxBytes ? Timeout * 3 : Timeout);
            using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, address);
            request.Content = form is null ? null : new FormUrlEncodedContent(form);
            foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            request.Options.Set(OwnHost, ownHost);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new SiteException($"{address.Host} answered {(int)response.StatusCode} {response.ReasonPhrase}.", status: (int)response.StatusCode);
            }

            await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            using var copy = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0)
            {
                if (copy.Length + read > maxBytes)
                {
                    throw new SiteException($"The answer from {address.Host} is too large.");
                }

                copy.Write(buffer, 0, read);
            }

            copy.Position = 0;
            using var reader = new StreamReader(copy, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new SiteException($"{address.Host} took too long to answer.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw ex.InnerException as SiteException ?? new SiteException($"{address.Host} can't be reached: {ex.Message}", ex);
        }
        catch (IOException ex)
        {
            throw new SiteException($"The connection to {address.Host} broke off.", ex);
        }
        finally
        {
            gate.Release();
        }
    }
}
