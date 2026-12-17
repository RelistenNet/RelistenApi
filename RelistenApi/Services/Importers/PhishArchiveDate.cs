using System;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Relisten.Import;

internal static partial class PhishArchiveDate
{
    private const string Iso = "yyyy-MM-dd";
    private static readonly string[] HeaderFormats =
    [
        Iso,
        "M/d/yyyy",
        "M/d/yy",
        "M-d-yyyy",
        "M-d-yy",
        "MMMM d yyyy",
    ];

    public static string? CorroboratedDate(
        string? displayDate,
        string identifier,
        string? description
    )
    {
        var dateInIdentifier = IdentifierDate().Match(identifier).Groups[1].Value;
        if (dateInIdentifier.Length == 0 || dateInIdentifier == displayDate || description == null)
        {
            return null;
        }

        // Dates in the source and transfer notes can describe a different show.
        // Look for a date at the start of a recording header line, before those notes.
        var prefix = description[..Math.Min(description.Length, 320)];
        var text = WebUtility.HtmlDecode(Tags().Replace(prefix, "\n"));
        var notes = NotesStart().Match(text);
        var header = notes.Success ? text[..notes.Index] : text;
        var firstDate = HeaderDate().Match(header).Groups["date"].Value;
        var cleanDate = Ordinal().Replace(firstDate.Replace(",", ""), "");
        if (
            DateOnly.TryParseExact(
                cleanDate,
                HeaderFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var parsed
            )
            && parsed.ToString(Iso, CultureInfo.InvariantCulture) == dateInIdentifier
        )
        {
            return dateInIdentifier;
        }

        return null;
    }

    [GeneratedRegex(
        @"^ph(?:ish)?[-._]?(\d{4}-\d{2}-\d{2})(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex IdentifierDate();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(
        @"^[^\S\r\n]*(?:source|lineage|transfer|master|remaster|taper)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline
    )]
    private static partial Regex NotesStart();

    [GeneratedRegex(
        """
            ^[^\S\r\n]*
            (?:phish\b[ \t,:-]*)?
            (?:(?:Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday),?[ \t]+)?
            (?<date>
                \d{4}-\d{2}-\d{2}
                | \d{1,2}[/-]\d{1,2}[/-](?:\d{4}|\d{2})
                | (?:January|February|March|April|May|June|July|August|September|October|November|December)
                  [ \t]+\d{1,2}(?:st|nd|rd|th)?,?[ \t]+\d{4}
            )\b
            """,
        RegexOptions.IgnoreCase
            | RegexOptions.CultureInvariant
            | RegexOptions.IgnorePatternWhitespace
            | RegexOptions.Multiline
    )]
    private static partial Regex HeaderDate();

    [GeneratedRegex(
        @"(?<=\d)(?:st|nd|rd|th)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Ordinal();
}
