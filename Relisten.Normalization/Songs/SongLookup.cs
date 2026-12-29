using System.Collections.Generic;
using System.Linq;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Songs;

/// One artist's names and aliases. Resolve is exact. Suggest is the catalogue
/// matcher's lower-confidence typo fallback, never evidence of a placement.
public sealed class SongLookup
{
    private readonly IReadOnlyDictionary<char, List<string>> typoIndex;
    private IReadOnlyDictionary<string, (SongId Song, string Basis)> Known { get; }

    public SongLookup(
        IReadOnlyList<CatalogueSong> songs,
        IReadOnlyDictionary<string, SongId> aliases,
        IReadOnlySet<string>? exactOnly = null
    )
        : this(UniqueNames(songs), aliases, exactOnly) { }

    internal SongLookup(
        IReadOnlyDictionary<string, SongId> names,
        IReadOnlyDictionary<string, SongId> aliases,
        IReadOnlySet<string>? exactOnly = null
    )
    {
        Known = names
            .Select(n => (n.Key, Song: n.Value, Basis: TrackBasis.SongName))
            .Concat(
                aliases
                    .Where(a => !names.ContainsKey(a.Key))
                    .Select(a => (a.Key, Song: a.Value, Basis: TrackBasis.Alias))
            )
            .ToDictionary(k => k.Key, k => (k.Song, k.Basis));
        typoIndex = Known
            .Keys.Where(k => k.Length > 0 && exactOnly?.Contains(k) != true)
            .GroupBy(k => k[0])
            .ToDictionary(g => g.Key, g => g.ToList());
    }

    internal static IReadOnlyDictionary<string, SongId> UniqueNames(
        IReadOnlyList<CatalogueSong> songs
    ) =>
        songs
            .GroupBy(s => TitleNormalizer.Normalize(s.Name))
            .Where(g => g.Key.Length > 0 && g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().Id);

    /// Interpret a single slash as a cut inside one known song ("The Other/One")
    /// only when neither side identifies a different song. Use the same reading
    /// when checking a proposed edit and when rebuilding the catalogue.
    public ParsedTitle ParseTrack(string raw, int position, bool phishArchive = false)
    {
        var parsed = TitleParser.Parse(raw, position);
        if (
            parsed.Parts is not [{ SegueAfter: false } left, var right]
            || raw.Count(c => c == '/') != 1
        )
        {
            return parsed;
        }

        var key = $"{left.Key} {right.Key}";
        if (
            !Known.TryGetValue(key, out var whole)
            || parsed.Parts.Any(p =>
                Resolve(p, phishArchive)?.Songs is [var song] && song != whole.Song
            )
        )
        {
            return parsed;
        }

        var joined = TitleParser.Parse(raw.Replace('/', ' '), position);
        return joined.Parts is [var part] && part.Key == key ? joined with { Raw = raw } : parsed;
    }

    // A leading number can belong to the song, even before a segue or a credit.
    // Check the literal words before TrackNumberFold gets a chance to drop it.
    internal bool StartsWithSong(string title)
    {
        var key = TitleNormalizer.Normalize(title);
        for (var i = key.IndexOf(' '); i >= 0; i = key.IndexOf(' ', i + 1))
        {
            if (Known.ContainsKey(key[..i]))
            {
                return true;
            }
        }

        return Known.ContainsKey(key);
    }

    public PartDecision? Resolve(TitlePart part, bool phishArchive = false) =>
        Resolve(part, phishArchive, null);

    internal PartDecision? Resolve(
        TitlePart part,
        bool phishArchive,
        IReadOnlyDictionary<string, PartDecision>? extra
    )
    {
        PartDecision? Lookup(string key, TrackQualifier? qualifier)
        {
            key = TrackNumberFold.Fold(
                key,
                k => Known.ContainsKey(k) || extra?.ContainsKey(k) == true
            );
            if (Known.TryGetValue(key, out var hit))
            {
                return new PartDecision([hit.Song], TrackMatcher.Exact, hit.Basis, qualifier)
                {
                    MatchedKey = key,
                };
            }

            return extra != null && extra.TryGetValue(key, out var given)
                ? given with
                {
                    Basis = TrackBasis.Ruling,
                    Qualifier = qualifier,
                }
                : null;
        }

        var bare = part.Bare != null ? Lookup(part.Bare, part.BareQualifier) : null;
        var decision = Lookup(part.Key, null) ?? bare;
        // An alias that is its song's name and a qualifier word ("sweet emotion jam" for
        // Sweet Emotion) is that song played that way: it keeps the word, as the bare
        // name would have. A song's own name ("Tweezer Reprise") keeps none.
        if (
            decision is { Basis: TrackBasis.Alias, Qualifier: null }
            && bare != null
            && bare.Songs.SequenceEqual(decision.Songs)
        )
        {
            decision = decision with { Qualifier = bare.Qualifier };
        }
        // A tape cut may split a word ("Fluff//head", "YE//M"). Prefer
        // the normal word boundary ("Divided//Sky"). Only rejoin letters
        // for an exact artist name or alias, never for a typo suggestion.
        if (
            decision == null
            && part.Text.Contains("//")
            && TitleNormalizer.Normalize(part.Text.Replace("//", "")) is { Length: > 0 } joined
            && Known.TryGetValue(joined, out var cut)
        )
        {
            decision = new PartDecision([cut.Song], TrackMatcher.Exact, cut.Basis)
            {
                MatchedKey = joined,
            };
        }

        if (decision == null && phishArchive)
        {
            decision =
                PhishArchiveTitles.Match(part.Key, Known)
                ?? PhishArchiveTitles.Match(part.Bare, Known, part.BareQualifier);
        }

        if (decision == null && part.Hint == PartHint.Noise)
        {
            decision = new PartDecision([], TrackMatcher.Exact, TrackBasis.Noise);
        }

        return decision;
    }

    internal PartDecision? Suggest(string key) =>
        TypoMatch(key, typoIndex) is { } near
            ? new PartDecision([Known[near].Song], TrackMatcher.Threshold, Known[near].Basis)
            : null;

    private static string? TypoMatch(string key, IReadOnlyDictionary<char, List<string>> index)
    {
        if (key.Length < 4 || !index.TryGetValue(key[0], out var candidates))
        {
            return null;
        }

        var limit = key.Length >= 10 ? 2 : 1;
        var near = candidates
            .Where(c => TitleGrouper.BoundedLevenshtein(key, c, limit) <= limit)
            .Take(2)
            .ToList();
        return near.Count == 1 ? near[0] : null; // ambiguous typos stay unresolved
    }
}
