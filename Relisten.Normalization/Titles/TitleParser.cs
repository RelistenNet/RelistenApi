using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Recordings;
using static Relisten.Normalization.SectionNotation;

namespace Relisten.Normalization.Titles;

/// What a part of a title looks like before anyone decides which song it is.
public enum PartHint
{
    /// Text that may name a song.
    Song,

    /// Tuning, banter, crowd, set and encore breaks: very likely not a song.
    Noise,
}

/// One song-sized piece of a track title: "Scarlet Begonias >" is one part with SegueAfter.
/// Key is the normalised song name (TitleNormalizer) every lookup and grouping uses. Notes
/// are what the title said about the recording ("aud -> sbd", "John Hartford cover"), never
/// part of the name. Bare is the key without a trailing qualifier word ("plane crash" for
/// "Plane Crash reprise"), tried only when the key itself names no song, so a band whose
/// reprise is its own song ("Tweezer Reprise") keeps it.
public sealed record TitlePart(
    string Text,
    string Key,
    IReadOnlyList<TrackQualifier> Qualifiers,
    bool SegueAfter,
    PartHint Hint
)
{
    public IReadOnlyList<string> Notes { get; init; } = [];
    public string? Bare { get; init; }
    public TrackQualifier? BareQualifier { get; init; }
}

/// A parsed track title. Parts is empty when the title carries no song text at all (a bare
/// file name such as "wsp2007-07-13d2t02"); such tracks can only be labelled through other
/// sources of the same show.
public sealed record ParsedTitle(string Raw, IReadOnlyList<TitlePart> Parts)
{
    public bool HasText => Parts.Count > 0;
}

/// The deterministic first stage of title matching (string-theory docs/matching.md T1 step 1):
/// cuts a title down to song names. It strips file names, identifiers, track numbers,
/// footnote markers and durations; splits on segue markers outside brackets; lifts known
/// qualifiers out of parentheses; and moves recording notes (source changes, cover credits,
/// "sbd") into Notes. Other parentheses stay in the text, because some are part of the name
/// ("Axilla (Part II)").
///
/// Version is part of every claim's author_ref that depends on the parse.
public static partial class TitleParser
{
    public const string Version = "title-parse/4";

    private static readonly Dictionary<string, TrackQualifier> QualifierWords = new()
    {
        ["cont"] = TrackQualifier.Continued,
        ["contd"] = TrackQualifier.Continued,
        ["continued"] = TrackQualifier.Continued,
        ["reprise"] = TrackQualifier.Reprise,
        ["rep"] = TrackQualifier.Reprise,
        ["partial"] = TrackQualifier.Partial,
        ["cut"] = TrackQualifier.Partial,
        ["cut in"] = TrackQualifier.Partial,
        ["cut out"] = TrackQualifier.Partial,
        ["fade"] = TrackQualifier.Partial,
        ["fade in"] = TrackQualifier.Partial,
        ["fade out"] = TrackQualifier.Partial,
        ["fades in"] = TrackQualifier.Partial,
        ["fades out"] = TrackQualifier.Partial,
        ["incomplete"] = TrackQualifier.Partial,
        ["fragment"] = TrackQualifier.Partial,
        ["tape cut"] = TrackQualifier.Partial,
        ["tape flip"] = TrackQualifier.TapeFlip,
        ["tape change"] = TrackQualifier.TapeFlip,
        ["flip"] = TrackQualifier.TapeFlip,
        ["acoustic"] = TrackQualifier.Acoustic,
        ["instrumental"] = TrackQualifier.Instrumental,
        ["unfinished"] = TrackQualifier.Unfinished,
        ["jam"] = TrackQualifier.Jam,
        // "(Check)": played at soundcheck, the same day but not part of the show.
        ["check"] = TrackQualifier.Soundcheck,
        ["soundcheck"] = TrackQualifier.Soundcheck,
        ["sound check"] = TrackQualifier.Soundcheck,
    };

    private static readonly HashSet<string> NoiseWords =
    [
        "tuning",
        "tune",
        "tuneup",
        "banter",
        "talk",
        "stage",
        "announcement",
        "announcements",
        "crowd",
        "applause",
        "noise",
        "dead",
        "air",
        "silence",
        "filler",
        "soundcheck",
        "set",
        "break",
        "setbreak",
        "encore",
        "and",
        "with",
        "band",
        "intros",
        "introductions",
        "introduction",
        "audience",
        "untitled",
        "tape",
        "flip",
        "change",
    ];

    // Words that describe the recording, not the song: "(aud -> sbd)", "Not Fade Away SBB".
    private static readonly HashSet<string> RecordingWords =
    [
        "aud",
        "sbd",
        "sbb",
        "matrix",
        "mtx",
        "fm",
        "dat",
        "source",
        "patch",
        "patched",
        "soundboard",
        "audience",
        "cassette",
        "master",
    ];

    // A trailing word that may be a qualifier rather than part of the name.
    private static readonly Dictionary<string, TrackQualifier> TrailingQualifiers = new()
    {
        ["reprise"] = TrackQualifier.Reprise,
        ["tease"] = TrackQualifier.Tease,
        ["intro"] = TrackQualifier.Intro,
        ["outro"] = TrackQualifier.Outro,
        // A jam on the song ("Amazing Grace Jam"); a named jam that is its own song ("Mind
        // Left Body Jam") matches by its exact name first.
        ["jam"] = TrackQualifier.Jam,
    };

    private static readonly HashSet<string> SetWords =
    [
        "set",
        "encore",
        "break",
        "and",
        "with",
        "band",
        "tape",
    ];

    // Share the original separator offsets with display formatting. A slash
    // can join songs, but punctuation inside notes like "(aud -> sbd)" cannot.
    internal static IEnumerable<Match> Separators(string text)
    {
        var depth = new int[text.Length + 1];
        for (var i = 0; i < text.Length; i++)
        {
            depth[i + 1] =
                depth[i]
                + text[i] switch
                {
                    '(' or '[' => 1,
                    ')' or ']' => depth[i] > 0 ? -1 : 0,
                    _ => 0,
                };
        }

        return SegueSplit()
            .Matches(text)
            .Where(m => depth[m.Index] == 0 && depth[m.Index + m.Length] == 0);
    }

    public static ParsedTitle Parse(string raw, int? trackPosition = null)
    {
        var text = raw.Trim();
        var fromFileName = FileExtension().IsMatch(text);

        // Repair a UTF-8 apostrophe read as Windows-1252 before normalization
        // turns the trademark character into a separate "tm" word.
        text = StripFileName(text).Replace("â€™", "’", StringComparison.Ordinal);
        if (TitlePlaceholder.IsRecorderLabel(text, trackPosition, fromFileName))
        {
            return new ParsedTitle(raw, []);
        }

        text = StripIdentifier(text);
        text = StripTrackNumber(text, trackPosition, fromFileName);
        text = EncorePrefix().Replace(text, "");
        text = EncoreSuffix().Replace(text, "");
        var soundcheck = SoundcheckMarker().Match(text);
        if (soundcheck.Success)
        {
            text = text.Remove(soundcheck.Index, soundcheck.Length).Trim();
        }
        text = MedleyContents(text) ?? text;

        // Some track sheets put the cover artist after the transition,
        // e.g. "One -> <Three Dog Night> (1:33)". Its closing > is not a segue.
        var credit = TimedCredit().Match(text);
        if (credit.Success)
        {
            text = text[..credit.Index].TrimEnd();
        }

        // "(>)" is a segue marker in brackets; any other arrow in brackets is a note.
        text = BracketedSegue().Replace(text, " > ");

        var parts = ParseParts(text, fromFileName);
        if (credit.Success && parts.Count > 0)
        {
            var last = parts[^1];
            parts[^1] = last with { Notes = [.. last.Notes, credit.Groups["artist"].Value] };
        }

        // A soundcheck covers the whole track: "(Check) Jam > Leaves" is a soundcheck medley.
        if (soundcheck.Success || parts.Any(p => p.Qualifiers.Contains(TrackQualifier.Soundcheck)))
        {
            parts = parts
                .Select(p =>
                    p.Qualifiers.Contains(TrackQualifier.Soundcheck)
                        ? p
                        : p with
                        {
                            Qualifiers = [.. p.Qualifiers, TrackQualifier.Soundcheck],
                        }
                )
                .ToList();
        }

        return new ParsedTitle(raw, parts);
    }

    private static List<TitlePart> ParseParts(string text, bool fromFileName)
    {
        var pieces = new List<(string Text, bool SegueAfter)>();
        var at = 0;
        foreach (var separator in Separators(text))
        {
            pieces.Add((text[at..separator.Index], !separator.Value.Contains('/')));
            at = separator.Index + separator.Length;
        }

        pieces.Add((text[at..], false));

        var lastLabel = pieces.FindLastIndex(p => !string.IsNullOrWhiteSpace(p.Text));
        var parts = new List<TitlePart>();
        for (var i = 0; i < pieces.Count; i++)
        {
            if (parts.Count > 0 && pieces[i - 1].SegueAfter && pieces[i].Text.Length > 0)
            {
                // Check the printing before "&" can become the word "and".
                var label = pieces[i].Text.Trim();
                if (TrackNotation.IsReferenceOnly(label))
                {
                    continue;
                }

                // Tapers also print a terminal "> (nh)" or "> NH >".
                // Keep standalone NH and names inside a medley eligible.
                if (i == lastLabel && SegueNote().Match(label) is { Success: true } note)
                {
                    var previous = parts[^1];
                    parts[^1] = previous with
                    {
                        Notes = [.. previous.Notes, note.Groups["note"].Value],
                    };
                    continue;
                }
            }

            var part = ParsePart(pieces[i].Text, fromFileName);
            if (part == null)
            {
                // A trailing marker ("Stella Blue ->", "RV > *") means the last real part
                // segues on.
                if (parts.Count > 0 && i == pieces.Count - 1 && pieces[i - 1].SegueAfter)
                {
                    parts[^1] = parts[^1] with { SegueAfter = true };
                }

                continue;
            }

            parts.Add(part with { SegueAfter = pieces[i].SegueAfter || part.SegueAfter });
        }

        return parts;
    }

    // An explicit medley label names the contents of the parentheses,
    // unlike a recording note such as "(aud > sbd)" after a song.
    internal static string? MedleyContents(string label)
    {
        var match = NamedMedley().Match(label);
        return match.Success ? match.Groups["songs"].Value.Trim() : null;
    }

    [GeneratedRegex(
        @"^med(?:ley|ely)\s*\((?<songs>[^()]{1,180}>[^()]{1,180})\)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex NamedMedley();

    private static string StripFileName(string text)
    {
        if (!FileExtension().IsMatch(text))
        {
            return text;
        }

        text = FileExtension().Replace(text, "");
        var slash = text.LastIndexOf('/');
        if (slash >= 0 && !text[slash..].Contains(' '))
        {
            text = text[(slash + 1)..];
        }

        // Archive-style file names: "1979-04-23 - Venue - City (FM) - 101 Intro".
        var fields = text.Split(" - ");
        if (fields.Length >= 3 && LeadingDate().IsMatch(fields[0]))
        {
            var label = fields[^1].Trim();
            if (label.Length == 2 && label.All(char.IsDigit) && SetFileIndex().IsMatch(fields[^2]))
            {
                return "";
            }
            text = DiscTrackCode().Replace(label, "");
        }

        return text;
    }

    // Version 2 could consume a song's first word as part of a dated
    // filename, a number before a hyphen, or an initial as an encore marker.
    // Reproduce that boundary only to verify an existing single-part match.
    // Remove with LegacyPrefix once no retained catalog claims predate title-parse/3.
    internal static bool PreviouslyStrippedPrefix(string raw, string written)
    {
        var text = StripFileName(raw.Trim());
        var prefix = Identifier().Match(text);
        if (!prefix.Success)
        {
            prefix = LegacyPrefix().Match(text);
        }

        if (!prefix.Success)
        {
            return false;
        }

        var rest = text[prefix.Length..].TrimStart(' ', '-', '_', '.');
        return Parse(rest).Parts is [var part] && part.Text == written;
    }

    [GeneratedRegex(
        @"^(?:\d{1,3}-(?=\d)|e\.(?=\p{L}\.))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex LegacyPrefix();

    internal static string StripIdentifier(string text)
    {
        var code = DatedTrack().Match(text);
        if (code.Success)
        {
            var label = text[code.Length..].Replace('_', ' ');
            return CodecSuffix().IsMatch(label) ? "" : DerivativePrefix().Replace(label, "");
        }

        var stripped = Identifier().Replace(text, "");
        return stripped.Length == text.Length ? text : stripped.TrimStart(' ', '-', '_', '.');
    }

    internal static string StripTrackNumber(string text, int? trackPosition, bool fromFileName)
    {
        // A time before the name ("05:12 - Nebraska", "4:43) Nebraska") is a duration or a
        // cue; "5:15" alone is a name.
        text = DurationPrefix().Replace(text, "");
        var disc = DiscAndTrack().Match(text);
        if (disc.Success)
        {
            return text[disc.Length..];
        }

        var punctuated = PunctuatedTrackNumber().Match(text);
        if (punctuated.Success)
        {
            return text[punctuated.Length..];
        }

        var bare = BareTrackNumber().Match(text);
        // A bare number is a track number when it matches the position, or when the title is
        // a file name ("08 Sugaree.mp3"); otherwise it may be the name ("75 and Sunny").
        if (
            bare.Success
            && !TrackNumberFold.IsMultiplication(text)
            && (
                fromFileName
                || trackPosition is { } p
                    && int.TryParse(bare.Groups[1].Value, out var number)
                    && number == p
            )
        )
        {
            return text[bare.Length..];
        }

        return text;
    }

    private static TitlePart? ParsePart(string piece, bool fromFileName)
    {
        var qualifiers = new List<TrackQualifier>();
        var notes = new List<string>();
        var text = Parenthetical()
            .Replace(
                piece,
                m =>
                {
                    var raw = m.Groups["inner"].Value.Trim();
                    var inner = TitleNormalizer.Normalize(raw);
                    if (Duration().IsMatch(raw))
                    {
                        return " ";
                    }

                    if (QualifierWords.TryGetValue(inner, out var qualifier))
                    {
                        qualifiers.Add(qualifier);
                        return " ";
                    }

                    // Notes about the recording, never the name: a source change, a cover
                    // credit, a tease, a bare count ("Ol' Rickard (2)").
                    // A bracket that is the whole part is its text (below), not a note.
                    var words = inner.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (
                        m.Value != piece.Trim()
                        && (
                            raw.Contains('>')
                            || raw.Contains('→')
                            || words.Any(RecordingWords.Contains)
                            || words.Contains("cover")
                            || inner is "live debut" or "debut" or "first time played"
                            || inner is "a cappella" or "a capella" or "acapella" or "acappella"
                            || inner.StartsWith("song by ", StringComparison.Ordinal)
                            || words.Any(w => w is "tease" or "teases" or "quote")
                            || words.Length > 0 && words.All(w => w.All(char.IsDigit))
                        )
                    )
                    {
                        notes.Add(raw);
                        return " ";
                    }

                    if (inner.StartsWith("w ") || inner.StartsWith("with "))
                    {
                        notes.Add(raw);
                        qualifiers.Add(TrackQualifier.WithGuest);
                        return " ";
                    }

                    return m.Value;
                }
            )
            .Trim();

        // A part that is only a bracket ("[I didn't fuck up today]") is its own text, and may
        // end in its own segue ("(Second Cousins? >)").
        var segue = false;
        var whole = WholeBracket().Match(text);
        if (whole.Success)
        {
            // A bracket holding only a count or a qualifier ("Space > (2)", "(Fade In)")
            // names no song.
            var inner = TitleNormalizer.Normalize(whole.Groups["inner"].Value);
            if (inner.All(c => char.IsDigit(c) || c == ' ') || QualifierWords.ContainsKey(inner))
            {
                return null;
            }

            text = whole.Groups["inner"].Value;
            var trailing = TrailingSegue().Match(text);
            if (trailing.Success)
            {
                segue = true;
                text = text[..trailing.Index];
            }
        }

        text = Markers().Replace(text, "");
        text = TrailingPlus().Replace(text, "").Trim(' ', '-', '_', '.', ',', ':', ';');
        // An unbracketed "w/" can join songs ("Happy w/ Mountain Jam").
        // Capitalization alone cannot establish a guest credit.
        var recording = TrailingRecordingWords().Match(text);
        if (recording.Success && recording.Index > 0)
        {
            notes.Add(recording.Value.Trim());
            text = text[..recording.Index].Trim(' ', '-', '_', '.', ',', ':', ';');
        }

        text = SetPrefix().Replace(text, "");
        text = TrailingFileCode().Replace(text, "").Trim(' ', '-', '_', '.', ',', ':', ';');
        var key = TitleNormalizer.Normalize(text);
        if (
            key.Length == 0
            || LooksLikeFileName(text, fromFileName)
            || TitlePlaceholder.IsFileLabel(key)
        )
        {
            return null;
        }

        string? bare = null;
        TrackQualifier? bareQualifier = null;
        var lastSpace = key.LastIndexOf(' ');
        if (lastSpace > 0 && TrailingQualifiers.TryGetValue(key[(lastSpace + 1)..], out var word))
        {
            bare = key[..lastSpace];
            bareQualifier = word;
        }

        return new TitlePart(text, key, qualifiers.Distinct().ToList(), segue, HintFor(key))
        {
            Notes = notes,
            Bare = bare,
            BareQualifier = bareQualifier,
        };
    }

    private static PartHint HintFor(string key)
    {
        var tokens = key.Split(' ');
        // A title that is only "Encore" is the encore break, not a song.
        var noise =
            key
                is "encore"
                    or "call for encore"
                    or "call for an encore"
                    or "encore call"
                    or "encore break"
                    or "encore intro"
            || tokens.All(t => NoiseWords.Contains(t) || t.All(char.IsDigit))
                && tokens.Any(t => !SetWords.Contains(t) && !t.All(char.IsDigit));
        return noise ? PartHint.Noise : PartHint.Song;
    }

    /// A single token mixing letters and digits left after stripping a file name ("tuckab11"
    /// from tuckab11.mp3), or carrying a long digit run. Short ones are real names, file name
    /// or not: "NO2", "1x1", "LL3" ("08 NO2.mp3").
    private static bool LooksLikeFileName(string text, bool fromFileName) =>
        !text.Contains(' ')
        && text.Any(char.IsDigit)
        && text.Any(char.IsLetter)
        && (fromFileName && text.Length >= 5 || text.Count(char.IsDigit) >= 4);

    [GeneratedRegex(
        @"\.(mp3|flac|shn|wav|ogg|m4a|aiff?)$",
        RegexOptions.IgnoreCase,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex FileExtension();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}", RegexOptions.None, NormalizationRegex.MatchTimeoutMs)]
    private static partial Regex LeadingDate();

    [GeneratedRegex(@"^[1-9]\d{2}\s+", RegexOptions.None, NormalizationRegex.MatchTimeoutMs)]
    private static partial Regex DiscTrackCode();

    [GeneratedRegex(@"^set\s+\d+$", RegexOptions.IgnoreCase, NormalizationRegex.MatchTimeoutMs)]
    private static partial Regex SetFileIndex();

    [GeneratedRegex(
        @"^(?:(?<note>nh)|\(\s*(?<note>nh)\s*\))$",
        RegexOptions.IgnoreCase,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex SegueNote();

    [GeneratedRegex(
        @"(?<=\S\s)<(?<artist>[^<>]{1,80})>\s+\(\d{1,2}:\d{2}\)$",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex TimedCredit();

    private const string CodecLabel =
        @"(?:fixed|fix|vbr|split|flac|remaster|edit|mp3|new|patched|repaired|24bit|16bit)";

    // "new vbr" names a derivative. "New Orleans" can be the song.
    [GeneratedRegex(
        @"^" + CodecLabel + @"(?: (?:" + CodecLabel + @"|[0-9]+))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex CodecSuffix();

    [GeneratedRegex(
        @"^(?:vbr|mp3|flac)\s+(?=\S)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex DerivativePrefix();

    // Unpadded dates and underscores are common in tags copied from
    // filenames. Stop at the track code so the first word survives.
    [GeneratedRegex(
        @"^[a-z_]*(?:\d{4}|\d{2})[-.]\d{1,2}[-.]\d{1,2}[\w.]{0,40}?t\d{1,3}[ _-]+(?=\p{L}|\d{1,4}$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex DatedTrack();

    // A taper's file identifier: optional letters, a date, then disc/set/track codes, up to a
    // separator: "wsp2007-04-14set2t05-", "gd83-03-27 s2t08 ", "Abear_2023-09-28_S202".
    // A trailing -NN on a recorder stem is the file index. DatedTrack
    // handles actual numeric song titles after explicit track codes first.
    [GeneratedRegex(
        @"^[a-z_]*(?:\d{4}|\d{2})[-._]?\d{2}[-._]?\d{2}[a-z0-9._]*(?:-\d{2}(?:\s+[^\p{L}\p{N}]+)?$|\s+(?:[sd]\d+t\d+|t\d+)\b)?(?=[\s\-]|$)",
        RegexOptions.IgnoreCase,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex Identifier();

    // A bare disc number is one digit. Requiring the track and a word
    // keeps both "7-11" and "32-20 Blues" intact.
    [GeneratedRegex(
        @"^(?:(?:d|cd|disc|s|set)\s*\d{1,2}|\d)-\d{2}\s+(?=\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex DiscAndTrack();

    [GeneratedRegex(
        @"^(?:(?:d|cd|disc|s|set)\d{1,3}-(?=\d)|0[1-9]-\d{2}-(?=\p{L})|0\d-(?=\d)|(?:d|cd|disc|s|set)\s*\d{1,2}[,._ -]*t(?:rack|rk)?[._ -]*\d{1,3}\b[. _-]*|(?:d|cd|disc|s|set)?\s*\d{1,3}\s*(?:[.)\]_]|[-:](?!\d)|t\d+)\s*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex PunctuatedTrackNumber();

    [GeneratedRegex(
        @"^(?:\d{1,2}:\d{2}(?::\d{2})?\s+){2,}(?=\S)|^\d{1,2}:\d{2}(?::\d{2})?\s*[-)\]]\s*",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex DurationPrefix();

    [GeneratedRegex(@"^(\d{1,3})\s+(?=\S)", RegexOptions.None, NormalizationRegex.MatchTimeoutMs)]
    private static partial Regex BareTrackNumber();

    [GeneratedRegex(
        @"^sound[ -]?check\s*:\s*(?=\S)|\s+-\s+sound[ -]?check$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex SoundcheckMarker();

    // Segue markers: "->", "-->", ">", "→", "»", and a slash between words ("Drums/Space",
    // "crowd / tuning") but not inside a name ("AC/DC Bag", "w/ Branford").
    [GeneratedRegex(
        @"\s*(?:-+>|>+|→|»)\s*|(?<=\p{L}{3})/(?=\p{L}{3})|\s+/\s+",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex SegueSplit();

    [GeneratedRegex(
        @"[\(\[](?<inner>[^\)\]]*)[\)\]]",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex Parenthetical();

    [GeneratedRegex(
        @"[\(\[]\s*(?:-+>|>+|→)\s*[\)\]]",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex BracketedSegue();

    [GeneratedRegex(@"\s*(?:-+>|>+|→)\s*$", RegexOptions.None, NormalizationRegex.MatchTimeoutMs)]
    private static partial Regex TrailingSegue();

    [GeneratedRegex(@"\s*\++\s*$", RegexOptions.None, NormalizationRegex.MatchTimeoutMs)]
    private static partial Regex TrailingPlus();

    [GeneratedRegex(
        @"(?:\s+(?:sbd|aud|sbb|matrix|mtx|fm))+\s*$",
        RegexOptions.IgnoreCase,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex TrailingRecordingWords();

    [GeneratedRegex(
        @"^[\(\[](?<inner>[^\)\]]*)[\)\]]$",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex WholeBracket();

    [GeneratedRegex(
        @"^\d{1,2}:\d{2}(:\d{2})?$",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex Duration();

    // "Set 2- Crazy Fingers", "Set II: Bertha": the set, not the song.

    // A recorder's file code after the name: "Cassidy 080925_201809_TrMic".
    [GeneratedRegex(
        @"(?<=\p{L}.*)\s+\S*\d{4,}\S*_\S*$|(?<=\p{L}.*)\s+\S*_\S*\d{4,}\S*$",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    internal static partial Regex TrailingFileCode();

    // Footnote markers taper notes refer to: "Drive*", "Magic Carpet Ride*#", "bearsong **".
    [GeneratedRegex(
        @"(?<=\p{L})@\d{1,2}$|[\*#%\^~@†‡]+",
        RegexOptions.None,
        NormalizationRegex.MatchTimeoutMs
    )]
    private static partial Regex Markers();
}
