using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>Helpers for the text and JSON that websites send.</summary>
internal static partial class Text
{
    private static readonly string[] LengthFormats = [@"h\:mm\:ss", @"hh\:mm\:ss", @"m\:ss", @"mm\:ss"];

    /// <summary>Turns text that may hold HTML into one plain line, at most <paramref name="max"/> characters.</summary>
    public static string Plain(string? text, int max)
    {
        // Decoded twice, because feeds often escape HTML that itself holds escaped characters.
        var plain = WebUtility.HtmlDecode(Tags().Replace(WebUtility.HtmlDecode(Tags().Replace(text ?? string.Empty, " ")), " "));
        plain = Spaces().Replace(plain, " ").Trim();
        if (plain.Length <= max)
        {
            return plain;
        }

        // Never cut an emoji or other character pair in half.
        var end = char.IsHighSurrogate(plain[max - 2]) ? max - 2 : max - 1;
        return plain[..end].TrimEnd() + "…";
    }

    /// <summary>Gets the words of a search, without anything a search API could take as a command.</summary>
    public static string Words(string term)
        => string.Join(' ', Word().Matches(term).Select(m => m.Value).Take(12));

    /// <summary>Reads a length such as 1:02:03, 12:34 or a number of seconds.</summary>
    public static TimeSpan? Length(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (TimeSpan.TryParseExact(text, LengthFormats, CultureInfo.InvariantCulture, out var length))
        {
            return length > TimeSpan.Zero ? length : null;
        }

        return double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 360000
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }

    public static DateTime? Date(string? text)
        => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) && date.Year > 1 ? date.UtcDateTime : null;

    public static JsonDocument Json(string text, string from)
    {
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new SiteException($"The answer from {from} couldn't be read.", ex);
        }
    }

    /// <summary>Gets a value as text: the first one if there are several, and null when it's missing.</summary>
    public static string? Get(this JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            value = value.EnumerateArray().FirstOrDefault();
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => null
        };
    }

    /// <summary>Gets the entries of a list, or nothing when it's missing.</summary>
    public static IEnumerable<JsonElement> List(this JsonElement item, params string[] path)
    {
        foreach (var name in path)
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out item))
            {
                return [];
            }
        }

        return item.ValueKind == JsonValueKind.Array ? item.EnumerateArray() : [];
    }

    [GeneratedRegex("<[^<>]{0,2000}>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+")]
    private static partial Regex Word();
}
