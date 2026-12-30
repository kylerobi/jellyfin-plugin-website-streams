using System.Collections.Frozen;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.WebsiteStreams.Sites;

/// <summary>Puts a playlist's groups into a few broad ones, for playlists that have too many to look through.</summary>
internal static partial class IptvGroups
{
    private const string Rest = "Other";

    // The first that fits is taken, so what must not end up elsewhere comes first.
    private static readonly (string Name, FrozenSet<string> Words)[] Broad =
    [
        ("Adults", Set("adult adults xxx porn erotic")),
        ("Kids", Set("kids kid children cartoon cartoons animation animated junior family enfants kinder infantil bambini")),
        ("Sports", Set("sport sports football soccer nfl nba nhl mlb ncaa ufc boxing wrestling wwe golf tennis cricket rugby racing motorsport f1 fifa olympics ppv deportes deporte esportes calcio")),
        ("News", Set("news weather business legislative politics parliament noticias nachrichten notizie")),
        ("Movies", Set("movie movies film films cinema vod peliculas filme filmes kino")),
        ("Series", Set("series serie shows show episodes sitcom drama dramas novelas telenovelas")),
        ("Documentaries", Set("documentary documentaries docs science nature history education educational learning wildlife documentales")),
        ("Music", Set("music radio musica musique musik concert concerts")),
        ("Religious", Set("religious religion christian islamic catholic church gospel faith")),
        ("Lifestyle", Set("lifestyle food cooking travel outdoor outdoors home garden auto shop shopping fashion health relax")),
        ("Entertainment", Set("entertainment general comedy classic culture variety reality entretenimiento"))
    ];

    private static readonly FrozenSet<string> Countries = CultureInfo.GetCultures(CultureTypes.SpecificCultures)
        .Where(c => c.Name.Length > 0)
        .Select(c => new RegionInfo(c.Name).EnglishName)
        .Concat(["USA", "UK", "US", "United States", "United Kingdom", "Turkey", "Czech Republic"])
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the broad groups that <paramref name="groups"/> belong to, in a fixed order, each with its groups in the playlist's order.</summary>
    public static IReadOnlyList<(string Name, IReadOnlyList<string> Groups)> Combine(IEnumerable<string> groups)
    {
        var order = Broad.Select(b => b.Name).Where(n => n != "Adults").Append("Countries").Append(Rest).Append("Adults").ToList();
        return groups
            .GroupBy(BroadNameOf)
            .OrderBy(g => order.IndexOf(g.Key))
            .Select(g => (g.Key, (IReadOnlyList<string>)g.ToList()))
            .ToList();
    }

    public static string BroadNameOf(string group)
    {
        if (group.Contains("18+", StringComparison.Ordinal))
        {
            return Broad[0].Name;
        }

        var words = Words().Matches(group).Select(m => m.Value).ToList();
        return Broad.FirstOrDefault(b => words.Any(b.Words.Contains)).Name
            ?? (Countries.Contains(group) ? "Countries" : Rest);
    }

    private static FrozenSet<string> Set(string words) => words.Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+")]
    private static partial Regex Words();
}
