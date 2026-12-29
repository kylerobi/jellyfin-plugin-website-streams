using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.WebsiteStreams.Sites;

namespace Jellyfin.Plugin.WebsiteStreams.Players;

/// <summary>Reads who is live from Twitch's official API. The streams themselves only play in Twitch's own player.</summary>
public sealed partial class TwitchClient(Fetcher fetcher)
{
    /// <summary>How many streams to ask for at a time.</summary>
    public const int PageSize = 40;

    private static readonly TimeSpan KeepStreams = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan KeepCategories = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _signIn = new(1);
    private (TwitchKey Key, string Token, DateTime Until)? _token;

    /// <summary>Gets the live streams with the most viewers, in one category or all of them.</summary>
    public Task<TwitchPage> TopAsync(TwitchKey key, string? categoryId, string? language, string? after, CancellationToken cancellationToken)
        => StreamsAsync(key, $"first={PageSize}{Part("game_id", categoryId)}{Part("language", language)}{Part("after", after)}", cancellationToken);

    /// <summary>Gets which of these channels are live.</summary>
    public async Task<TwitchPage> ChannelsAsync(TwitchKey key, IReadOnlyList<string> names, CancellationToken cancellationToken)
        => names.Count == 0
            ? TwitchPage.Empty
            : (await StreamsAsync(key, $"first=100&{string.Join('&', names.Take(100).Select(n => $"user_login={n}"))}", cancellationToken).ConfigureAwait(false)) with { Next = null };

    /// <summary>Searches the channels that are live.</summary>
    public async Task<TwitchPage> SearchAsync(TwitchKey key, string term, string? after, CancellationToken cancellationToken)
    {
        using var found = await GetAsync(key, $"search/channels?live_only=true&first={PageSize}{Part("query", term)}{Part("after", after)}", KeepStreams, cancellationToken).ConfigureAwait(false);
        var ids = Entries(found).Select(e => Value(e, "id")).Where(id => id.Length > 0 && id.All(char.IsAsciiDigit)).ToList();
        if (ids.Count == 0)
        {
            return TwitchPage.Empty;
        }

        // The search doesn't say how many people are watching and has no picture of the stream, so those are asked for here.
        var page = await StreamsAsync(key, $"first=100&{string.Join('&', ids.Select(i => $"user_id={i}"))}", cancellationToken).ConfigureAwait(false);
        return page with { Next = Next(found) };
    }

    /// <summary>Gets the categories with the most viewers, or those that match a search.</summary>
    public async Task<IReadOnlyList<TwitchCategory>> CategoriesAsync(TwitchKey key, string? term, CancellationToken cancellationToken)
    {
        var path = string.IsNullOrEmpty(term) ? $"games/top?first={PageSize}" : $"search/categories?first=20{Part("query", term)}";
        using var found = await GetAsync(key, path, KeepCategories, cancellationToken).ConfigureAwait(false);
        return Entries(found)
            .Select(e => new TwitchCategory(Value(e, "id"), Value(e, "name"), Picture(Value(e, "box_art_url"), 144, 192)))
            .Where(c => c.Id.Length > 0 && c.Name.Length > 0)
            .ToList();
    }

    /// <summary>Reads channel names from text with one per line or separated by commas. Addresses of channels work too.</summary>
    internal static IReadOnlyList<string> ParseChannels(string? text)
        => (text ?? string.Empty).Split(['\n', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(line => ChannelName().Match(line))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value.ToLowerInvariant())
            .Distinct()
            .Take(100)
            .ToList();

    [GeneratedRegex(@"^(?:(?:https?://)?(?:www\.|m\.)?twitch\.tv/|@)?([A-Za-z0-9_]{2,25})/?(?:\?.*)?$")]
    private static partial Regex ChannelName();

    private static string Part(string name, string? value) => string.IsNullOrEmpty(value) ? string.Empty : $"&{name}={Uri.EscapeDataString(value)}";

    private static IEnumerable<JsonElement> Entries(JsonDocument answer)
        => answer.RootElement.ValueKind == JsonValueKind.Object && answer.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : throw new SiteException("Twitch sent an answer this plugin doesn't understand.");

    private static string Value(JsonElement entry, string name)
        => entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;

    private static string? Next(JsonDocument answer)
        => answer.RootElement.TryGetProperty("pagination", out var page) && page.ValueKind == JsonValueKind.Object && Value(page, "cursor") is { Length: > 0 } cursor ? cursor : null;

    /// <summary>Fills in a picture's size. Only https pictures are shown.</summary>
    private static string? Picture(string address, int width, int height)
    {
        address = address
            .Replace("{width}", width.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{height}", height.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return address.StartsWith("https://", StringComparison.Ordinal) ? address : null;
    }

    private static Uri Address(string host, string path)
        => new((Environment.GetEnvironmentVariable("WEBSITESTREAMS_TEST_TWITCH") ?? $"https://{host}") + path);

    private static string? TestHost()
        => Uri.TryCreate(Environment.GetEnvironmentVariable("WEBSITESTREAMS_TEST_TWITCH"), UriKind.Absolute, out var test) ? test.Host : null;

    private async Task<TwitchPage> StreamsAsync(TwitchKey key, string query, CancellationToken cancellationToken)
    {
        using var answer = await GetAsync(key, "streams?" + query, KeepStreams, cancellationToken).ConfigureAwait(false);
        var streams = Entries(answer)
            .Select(e => new TwitchStream(
                Value(e, "user_login"),
                Value(e, "user_name") is { Length: > 0 } name ? name : Value(e, "user_login"),
                Text.Plain(Value(e, "title"), 200),
                Value(e, "game_name"),
                e.TryGetProperty("viewer_count", out var viewers) && viewers.TryGetInt32(out var count) ? count : 0,
                Picture(Value(e, "thumbnail_url"), 440, 248)))
            .Where(s => ChannelName().IsMatch(s.Login))
            .OrderByDescending(s => s.Viewers)
            .ToList();
        return new TwitchPage(streams, Next(answer));
    }

    private async Task<JsonDocument> GetAsync(TwitchKey key, string path, TimeSpan keep, CancellationToken cancellationToken)
    {
        var address = Address("api.twitch.tv", "/helix/" + path);
        for (var again = false; ; again = true)
        {
            var token = await TokenAsync(key, cancellationToken).ConfigureAwait(false);
            var headers = new Dictionary<string, string> { ["Client-Id"] = key.Id, ["Authorization"] = "Bearer " + token };
            try
            {
                return Text.Json(await fetcher.GetTextAsync(address, keep, TestHost(), cancellationToken, headers).ConfigureAwait(false), "Twitch");
            }
            catch (SiteException ex) when (ex.Status == 401 && !again)
            {
                // Twitch can end a token before its time. Ask for a new one, once.
                await ForgetAsync(token, cancellationToken).ConfigureAwait(false);
            }
            catch (SiteException ex) when (ex.Status == 429)
            {
                throw new SiteException("Twitch is getting too many requests from this server. Try again in a minute.", ex);
            }
        }
    }

    private async Task ForgetAsync(string token, CancellationToken cancellationToken)
    {
        await _signIn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Someone else may have fetched a new one already.
            if (_token?.Token == token)
            {
                _token = null;
            }
        }
        finally
        {
            _signIn.Release();
        }
    }

    private async Task<string> TokenAsync(TwitchKey key, CancellationToken cancellationToken)
    {
        await _signIn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_token is { } kept && kept.Key == key && kept.Until > DateTime.UtcNow)
            {
                return kept.Token;
            }

            string text;
            try
            {
                text = await fetcher.PostAsync(
                    Address("id.twitch.tv", "/oauth2/token"),
                    new Dictionary<string, string> { ["client_id"] = key.Id, ["client_secret"] = key.Secret, ["grant_type"] = "client_credentials" },
                    TestHost(),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (SiteException ex) when (ex.Status is 400 or 401 or 403)
            {
                throw new SiteException("Twitch didn't accept the client ID and secret.", ex);
            }

            using var answer = Text.Json(text, "Twitch");
            var token = answer.RootElement.ValueKind == JsonValueKind.Object ? Value(answer.RootElement, "access_token") : string.Empty;
            if (token.Length == 0 || !token.All(char.IsAsciiLetterOrDigit))
            {
                throw new SiteException("Twitch sent an answer this plugin doesn't understand.");
            }

            var seconds = answer.RootElement.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var s) ? s : 3600;
            _token = (key, token, DateTime.UtcNow.AddSeconds(Math.Max(60, seconds - 300)));
            return token;
        }
        finally
        {
            _signIn.Release();
        }
    }
}

/// <summary>The key of the administrator's own app on Twitch's developer site.</summary>
public sealed record TwitchKey(string Id, string Secret);

public sealed record TwitchStream(string Login, string Name, string Title, string Category, int Viewers, string? Picture);

public sealed record TwitchCategory(string Id, string Name, string? Picture);

public sealed record TwitchPage(IReadOnlyList<TwitchStream> Streams, string? Next)
{
    public static readonly TwitchPage Empty = new([], null);
}
