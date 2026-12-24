using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Relisten.Import;

// A marker can credit several players in one continuous list. The same
// marker under another heading or in another document is a separate claim.
internal sealed partial class FootnoteRoster
{
    private readonly HashSet<string> betweenSongs = new();

    // A null group records disagreement so a third list cannot silently
    // reinstate a credit that the first two lists disputed.
    private readonly Dictionary<string, string[]?> groups = new();

    public string? Credit(string marker, ICollection<string> credits)
    {
        var players = groups.GetValueOrDefault(marker);
        return
            players != null
            && (players.Length > 1 || credits.Count == 0)
            && credits.All(player => players.Contains(player, StringComparer.OrdinalIgnoreCase))
            ? string.Join(" · ", players)
            : null;
    }

    public bool BetweenSongs(string marker) => betweenSongs.Contains(marker);

    public void Read(string[] lines, IReadOnlyDictionary<string, (int First, int Last)> citations)
    {
        var block = new List<(string Marker, string Player)>();
        int start = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            // A <br> followed by a newline can produce an empty line.
            if (lines[i].Length == 0)
            {
                continue;
            }

            var entry = FootnoteLines.HasMarker(lines[i]) ? Player().Match(lines[i]) : Match.Empty;
            if (entry.Success)
            {
                block.AddRange(Credits(entry));
                continue;
            }

            if (block.Count > 0)
            {
                Store(block, start, i, citations);
                block.Clear();
            }
            start = i + 1;
        }

        if (block.Count > 0)
        {
            Store(block, start, lines.Length, citations);
        }
    }

    // "Drums * #" credits both markers. "Drums $, Percussion *"
    // assigns the roles separately, in the order they were printed.
    private static IEnumerable<(string Marker, string Player)> Credits(Match entry)
    {
        var name = entry.Groups["name"].Value;
        var roles = entry.Groups["roles"].Captures;
        var markers = entry.Groups["markers"].Captures;
        for (var i = 0; i < roles.Count; i++)
        {
            foreach (var marker in markers[i].Value.Split(' '))
            {
                yield return (marker, $"{name} - {roles[i].Value}");
            }
        }
    }

    private void Store(
        List<(string Marker, string Player)> block,
        int start,
        int end,
        IReadOnlyDictionary<string, (int First, int Last)> citations
    )
    {
        foreach (var group in block.GroupBy(row => row.Marker))
        {
            // A roster can precede or follow the setlist. A credit between
            // two references could belong to just the first set.
            var marker = group.Key;
            var range = citations.GetValueOrDefault(marker);
            if (range.First > 0 && range.First <= start && range.Last > end)
            {
                betweenSongs.Add(marker);
                groups[marker] = null;
                continue;
            }

            var players = group
                .Select(row => row.Player)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (
                !groups.TryAdd(marker, players)
                && groups[marker]?.SequenceEqual(players, StringComparer.OrdinalIgnoreCase) != true
            )
            {
                groups[marker] = null;
            }
        }
    }

    // A bare role like "Eugena - Vocals ^" is a direct definition.
    // Reading a marker in the middle of a line or distributing it over
    // multiple roles requires the stricter full-name grammar below.
    [GeneratedRegex(
        @"^(?<text>[\p{L}.'’ -]{2,46} [-–:] (?:Guest )?(?:Lead |Backing |Acoustic |Electric )?(?:Vocals?|Guitars?|Bass|Saxophone|Drums|Keys|Piano|Fiddle|Mandolin|Harmonica))\s*(?<marker>[*#@^]+)$",
        RegexOptions.IgnoreCase,
        250
    )]
    public static partial Regex DirectCredit();

    private const string Name =
        @"(?<name>\p{Lu}[\p{L}.’'-]+(?: (?:\p{Lu}[\p{L}.’'-]+|de|van)){1,4}(?: \((?:aka|also known as) [^()]{1,64}\))?)";
    private const string Role =
        @"(?i:(?:(?:lead|backing|harmony|acoustic|electric|bass|baritone|alto|tenor|upright|slide|pedal steel) )?(?:vocals?|vox|singer|bass|drums?|guitars?|gtr|keys|keyboards?|piano|sax(?:ophone)?|banjo|fiddle|trumpet|trombone|harmonica|harp|mandolin|percussion|pedal steel|accordion|violin|flute|cello|congas?|organ|hammond b-?3|cow ?bell|tamb?ourine|shakers?))";

    public static bool IsRole(string text) => SingleRole().IsMatch(text);

    [GeneratedRegex("^" + Role + "$", RegexOptions.None, 250)]
    private static partial Regex SingleRole();

    private const string Roles = @"(?<roles>" + Role + @"(?: *(?:,|/|&| and ) *" + Role + @")*)";
    private const string Symbol = @"(?<symbol>[*#@^$%+])\k<symbol>*";
    private const string Markers = @"(?<markers>" + Symbol + "(?: " + Symbol + ")*)";
    private const string RoleCredit = Roles + " *" + Markers;
    private const string BeforeRoles = Markers + "(?: *[-–:] *| +)" + Roles;
    private const string AfterRoles = "[-–:] *" + RoleCredit + "(?:, *" + RoleCredit + ")*";

    [GeneratedRegex(
        "^" + Name + " *(?:" + BeforeRoles + "|" + AfterRoles + ")$",
        RegexOptions.None,
        250
    )]
    private static partial Regex Player();
}
