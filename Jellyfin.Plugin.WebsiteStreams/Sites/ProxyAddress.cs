using System.Net;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>A proxy the administrator entered, such as <c>http://name:password@10.0.0.5:8888</c>.</summary>
/// <param name="Address">The address without the sign-in.</param>
/// <param name="User">The sign-in, as written in the address, or empty.</param>
public sealed record ProxyAddress(Uri Address, string User)
{
    /// <summary>Reads an address, or returns null when it can't be a proxy's.</summary>
    public static ProxyAddress? Parse(string? text)
    {
        text = (text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        text = text.Contains("://", StringComparison.Ordinal) ? text : "http://" + text;

        // The way curl writes "let the proxy look up names", which is what happens here anyway.
        text = text.StartsWith("socks5h://", StringComparison.OrdinalIgnoreCase) ? "socks5" + text[7..] : text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" or "socks4" or "socks4a" or "socks5"
            && uri.Host.Length > 0 && uri.Port > 0
            ? new ProxyAddress(new UriBuilder(uri.Scheme, uri.Host, uri.Port).Uri, uri.UserInfo)
            : null;
    }

    internal WebProxy ToProxy()
    {
        var parts = User.Split(':', 2);
        return new WebProxy(Address)
        {
            Credentials = User.Length == 0 ? null : new NetworkCredential(Uri.UnescapeDataString(parts[0]), parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty)
        };
    }
}
