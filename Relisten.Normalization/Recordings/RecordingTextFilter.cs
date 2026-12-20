using System.Text.RegularExpressions;

namespace Relisten.Normalization.Recordings;

/// Remove contact details before extracting credits, caching model replies or displaying evidence.
public static partial class RecordingTextFilter
{
    public static string? Filter(string text)
    {
        var normalized = text.ReplaceLineEndings("\n").Replace('\u00a0', ' ');
        return UploadHeaders().IsMatch(normalized)
            ? null
            : Contact().Replace(normalized, "[removed]");
    }

    // Archive sometimes labels real setlists "Metadata". Check the actual
    // upload headers as well as the filename, including renamed attachments.
    [GeneratedRegex(
        @"(?:^|\n)[\s\uFEFF]*(?:authorization|proxy-authorization|set-cookie|cookie|x-archive-[\w-]+|x-amz-[\w-]+)[ \t]*:",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex UploadHeaders();

    // A credit can contain a deliberately disguised address. Require an address
    // separator and a domain or known provider so “recorded at the venue” survives.
    private const string Provider = @"(?:gmail|hotmail|comcast|yahoo|aol|outlook|msn|sbcglobal)";
    private const string AtSign = @"[ \t]*(?:@|_at_|<at>|<\.>|\[at\]|\(at\)|[ \t]at[ \t])[ \t]*";
    private const string Domain =
        @"(?:[\w.-]+|g[ \t]+mail)(?:\.|[ \t()\[\]]+dot[ \t()\[\]]*)(?:[a-z]{2,}|c0m)"
        + @"|[\w.-]+dot(?:com|org|net|edu|info|biz|io|us|ca|uk|de|fr)";

    [GeneratedRegex(
        @"\b[\w.+-]+at"
            + Provider
            + @"(?:\.|dot)[a-z]{2,}\b"
            + @"|\b[\w.+-]+"
            + AtSign
            + "(?:"
            + Domain
            + "|"
            + Provider
            + @")\b"
            + @"|https?://\S+|(?:[a-z]:\\|/Users/|/home/)[^\r\n""]*"
            + @"|(?:\(\d{3}\)[ \t]*|\b\d{3}[ .-])\d{3}[ .-]\d{4}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Contact();
}
