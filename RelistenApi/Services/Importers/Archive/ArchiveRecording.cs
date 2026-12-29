using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Newtonsoft.Json.Linq;
using ReasonableRTF;
using ReasonableRTF.Enums;
using Relisten.Normalization.Recordings;
using Relisten.Vendor.ArchiveOrg.Metadata;

namespace Relisten.Import.Archive;

/// A text attachment listed by archive.org. Validate both fresh downloads
/// and saved copies against the digest, or the listed length when it is absent.
public sealed record ArchiveTextFile(string Name, string? Md5, long? Size = null)
{
    public const int MaxBytes = 256 * 1024;

    public string Decode(byte[] bytes)
    {
        if (bytes.Length > MaxBytes)
        {
            throw new InvalidDataException("File exceeds the text attachment limit.");
        }

        if (
            bytes.Length == 0
            || (string.IsNullOrEmpty(Md5) && Size is { } size && bytes.Length != size)
        )
        {
            throw new InvalidDataException("Empty or incomplete text attachment.");
        }

        if (
            !string.IsNullOrEmpty(Md5)
            && !Convert
                .ToHexString(MD5.HashData(bytes))
                .Equals(Md5, StringComparison.OrdinalIgnoreCase)
        )
        {
            throw new InvalidDataException("Download does not match the metadata checksum.");
        }

        if (Name.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
        {
            return ReadWordDocument(bytes);
        }

        if (bytes.AsSpan().StartsWith(@"{\rtf"u8))
        {
            var result = ConvertRtf.ToText(bytes);
            // Some verified originals lack only the final group terminator.
            // Retry that one case at EOF. Never repair a truncated download.
            if (
                !string.IsNullOrEmpty(Md5)
                && result.Error == RtfError.UnmatchedBrace
                && result.BytePositionOfError == bytes.Length
            )
            {
                result = ConvertRtf.ToText(bytes.Append((byte)'}').ToArray());
            }
            if (result.Error != RtfError.OK)
            {
                throw new InvalidDataException("Invalid RTF document.");
            }

            return result.Text;
        }

        // Some Windows trading tools appended UTF-16 checksums to an
        // otherwise single-byte file without writing a byte order mark.
        var zero = Array.IndexOf(bytes, (byte)0);
        if (
            zero >= 1
            && (bytes.Length - zero) % 2 == 1
            && !bytes.AsSpan().StartsWith(Encoding.Unicode.Preamble)
            && IsWideAscii(bytes, zero)
        )
        {
            var start = zero - 1;
            return PlainText(bytes[..start])
                + Encoding.Unicode.GetString(bytes.AsSpan(start)).TrimEnd('\0');
        }

        var text = PlainText(bytes);
        if (!text.Contains('\0'))
        {
            return text;
        }

        if (!string.IsNullOrEmpty(Md5) && RecoverPaddedText(bytes) is { } recovered)
        {
            return recovered;
        }

        throw new InvalidDataException("Binary attachment.");
    }

    // Some transfers have a one-byte line ending inside a UTF-16 list,
    // or a fingerprint in another encoding. Only recover verified originals
    // made entirely of printable ASCII, whitespace and NUL padding.
    private static string? RecoverPaddedText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.Unicode.Preamble))
        {
            bytes = bytes[Encoding.Unicode.Preamble.Length..];
        }

        if (
            bytes.Length < 32
            || !bytes.ContainsAny((byte)'\n', (byte)'\r')
            || bytes.Count((byte)0) > bytes.Length - 16
        )
        {
            return null;
        }

        var text = new StringBuilder(bytes.Length);
        for (var i = 0; i < bytes.Length; i++)
        {
            var c = (char)bytes[i];
            if (c == '\0')
            {
                // Preserve a separator between words when it isn't an
                // alternating high byte. Joining digits can change a track number.
                if (
                    i >= 2
                    && i + 2 < bytes.Length
                    && bytes[i - 2] != 0
                    && bytes[i + 2] != 0
                    && char.IsAsciiLetterOrDigit((char)bytes[i - 1])
                    && char.IsAsciiLetterOrDigit((char)bytes[i + 1])
                )
                {
                    text.Append(' ');
                }
                continue;
            }

            if (c is not ('\r' or '\n' or '\t' or >= ' ' and <= '~'))
            {
                return null;
            }

            text.Append(c);
        }

        return text.ToString();
    }

    private static bool IsWideAscii(byte[] bytes, int first)
    {
        if (bytes.Length - first < 16)
        {
            return false;
        }

        for (var i = first; i < bytes.Length; i += 2)
        {
            if (bytes[i] != 0 || bytes[i - 1] == 0)
            {
                return false;
            }
        }

        return true;
    }

    private static string PlainText(byte[] bytes)
    {
        try
        {
            using var reader = new StreamReader(
                new MemoryStream(bytes),
                new UTF8Encoding(false, true),
                true
            );
            return reader.ReadToEnd().TrimEnd('\0');
        }
        catch (DecoderFallbackException)
        {
            return CodePagesEncodingProvider
                .Instance.GetEncoding(1252)!
                .GetString(bytes)
                .TrimEnd('\0');
        }
    }

    // Read only literal body text. Never follow relationships or load
    // embedded objects. Cap expanded content as well as the download.
    private static string ReadWordDocument(byte[] bytes)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var body = archive.GetEntry("word/document.xml");
            if (body == null || body.Length > MaxBytes * 4)
            {
                throw new InvalidDataException("Missing or oversized document body.");
            }

            using var stream = body.Open();
            using var reader = XmlReader.Create(
                stream,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaxBytes * 4,
                }
            );
            return WordText(reader);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException("Invalid document body.", ex);
        }
    }

    // A nested paragraph (for example a text box) cannot be interleaved
    // into sheet rows without changing their meaning.
    private static string WordText(XmlReader reader)
    {
        const string word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var result = new StringBuilder();
        var inParagraph = false;
        var inText = false;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && inText)
            {
                throw new InvalidDataException("Unexpected element in a text run.");
            }

            if (reader.NamespaceURI == word)
            {
                switch (reader.NodeType, reader.LocalName)
                {
                    case (XmlNodeType.Element, "p"):
                        if (inParagraph)
                        {
                            throw new InvalidDataException("Nested document paragraph.");
                        }

                        inParagraph = !reader.IsEmptyElement;
                        break;
                    case (XmlNodeType.EndElement, "p"):
                        inParagraph = false;
                        result.Append('\n');
                        break;
                    case (XmlNodeType.Element, "t") when inParagraph:
                        inText = !reader.IsEmptyElement;
                        break;
                    case (XmlNodeType.EndElement, "t"):
                        inText = false;
                        break;
                    case (XmlNodeType.Element, "br") when inParagraph:
                        result.Append('\n');
                        break;
                    case (XmlNodeType.Element, "tab") when inParagraph:
                        result.Append('\t');
                        break;
                }
            }
            else if (
                inText
                && reader.NodeType
                    is XmlNodeType.Text
                        or XmlNodeType.Whitespace
                        or XmlNodeType.SignificantWhitespace
                        or XmlNodeType.CDATA
            )
            {
                result.Append(reader.Value);
            }

            if (result.Length > MaxBytes)
            {
                throw new InvalidDataException("Document text exceeds the attachment limit.");
            }
        }

        return result.ToString().TrimEnd('\n');
    }
}

/// Selects the same playable tracks as ingestion. Deliberately excludes reviews,
/// account details and uploader contact information from the extraction request.
public sealed partial class ArchiveRecording
{
    private readonly RootObject item;
    private readonly RecordingFile[] tracks;

    internal static ArchiveTextFile[] TextFiles(RootObject item) =>
        (item.files ?? [])
            .Where(f =>
                f?.source == "original"
                && !string.IsNullOrWhiteSpace(f.name)
                // Some early uploads include a *_meta.txt HTTP header
                // dump per audio file. These are never recording notes.
                && !f.name.EndsWith("_meta.txt", StringComparison.OrdinalIgnoreCase)
                && TextExtension().IsMatch(f.name)
                && !Checksum().IsMatch(f.name)
            )
            .Select(f => new ArchiveTextFile(
                f.name,
                f.md5,
                long.TryParse(f.size, out var size) ? size : null
            ))
            .Where(f => f.Size is null or > 0 and <= ArchiveTextFile.MaxBytes)
            .DistinctBy(f => f.Name)
            .ToArray();

    public IReadOnlyList<ArchiveTextFile> Attachments { get; }
    public string[]? Collections => item.metadata.CollectionNames();

    public ArchiveRecording(string identifier, string metadataJson)
    {
        item = RootObject.Read(metadataJson);
        if (
            item.is_dark == true
            || !string.IsNullOrEmpty(item.error)
            || item.errcode.HasValue
            || item.metadata?.identifier != identifier
            || item.files == null
        )
        {
            throw new InvalidDataException(
                "Missing, unavailable or mismatched archive.org recording."
            );
        }

        // A metadata response becomes a cache entry only after it
        // describes a playable tape. A later fetch can repair a bad item.
        tracks = ArchivePlayback
            .InOrder(item.files.Where(f => f?.name != null))
            .Select(FileFor)
            .ToArray();
        if (tracks.Length == 0)
        {
            throw new InvalidDataException("archive.org item has no playable VBR MP3 files.");
        }

        Attachments = TextFiles(item);
    }

    internal static RecordingFile FileFor(ArchivePlayback track) =>
        new(
            track.Position,
            Clean(track.Mp3.name),
            track.Seconds,
            Clean(track.Title),
            ArchiveOrgImporterUtils.DateInFileName(track.Mp3.name),
            ReadTrackNumber(track.Mp3.track),
            track.Mp3.md5,
            OriginalAudioFor(track)
        );

    private static OriginalAudio? OriginalAudioFor(ArchivePlayback track)
    {
        if (
            track.Flac is not { } original
            || string.IsNullOrWhiteSpace(original.title)
            || ArchivePlayback.Duration(original.length) is not int seconds
            || seconds == 0
        )
        {
            return null;
        }

        return new(Clean(original.name), Clean(original.title), seconds);
    }

    private static int? ReadTrackNumber(string? tag)
    {
        // A track tag may be "03" or "03/14". It is evidence for the
        // sheet alignment and never a sort key for playback.
        return int.TryParse(tag?.Split('/')[0], out var n) && n is > 0 and < 1000 ? n : null;
    }

    public RecordingInput Read(IReadOnlyDictionary<string, string> attachments) =>
        Read(attachments, out _);

    internal RecordingInput Read(
        IReadOnlyDictionary<string, string> attachments,
        out CachedSheet[] sheets
    )
    {
        var metadata = item.metadata;
        var texts = new List<RecordingText>();
        void Add(string name, string? body)
        {
            if (!string.IsNullOrWhiteSpace(body) && RecordingTextFilter.Filter(body) is { } text)
            {
                texts.Add(new(Clean(name), text));
            }
        }

        Add("metadata.description", PlainText(metadata.description));
        Add("metadata.notes", PlainText(metadata.notes));
        var originals = new Dictionary<int, CachedSheet>();
        foreach (var file in Attachments)
        {
            if (attachments.TryGetValue(file.Name, out var text))
            {
                if (text.Contains('\0'))
                {
                    throw new InvalidDataException("Unexpected binary data in a text attachment.");
                }

                var index = texts.Count;
                Add(file.Name, text);
                if (texts.Count > index)
                {
                    originals.Add(index, new CachedSheet(file.Name, text, file.Md5));
                }
            }
        }

        var date = ArchiveOrgImporterUtils.FixDisplayDate(metadata);
        CheckDocumentDates(texts, tracks, date);
        sheets = originals
            .Where(pair => texts[pair.Key].ExcludedReason == null)
            .Select(pair => pair.Value)
            .ToArray();

        // A mistyped identifier alone is common. Only flag a different
        // performance when the item title gives the same alternative date.
        var other = ArchiveOrgImporterUtils.DateInFileName(metadata.identifier);
        var conflict =
            date != null
            && other != null
            && other != date
            && ArchiveOrgImporterUtils.DateInFileName(metadata.title ?? "") == other
            && ReviewedArchiveDates.For(metadata.identifier, metadata.date) == null;

        var creators =
            metadata.creator is JArray names
                ? string.Join(", ", names.Where(v => v.Type == JTokenType.String))
            : metadata.creator?.Type == JTokenType.String ? metadata.creator.ToString()
            : null;
        var place = new ArchivePlace(metadata.venue, metadata.coverage);
        return new RecordingInput(
            metadata.identifier,
            Field(creators),
            date,
            place.MissingName ? null : Field(metadata.venue),
            Field(metadata.coverage),
            Field(metadata.source),
            Field(metadata.lineage),
            Field(metadata.taper),
            Field(metadata.transferer),
            tracks,
            texts,
            Field(metadata.title),
            conflict ? other : null
        );
    }

    // A trading folder can include the sheet for the previous night's show.
    // Require agreement between the metadata date, identifier and another
    // sheet. Undated files are common. Keep all sheets if the audio
    // filenames themselves suggest more than one show.
    private void CheckDocumentDates(
        List<RecordingText> documents,
        RecordingFile[] tracks,
        string? date
    )
    {
        if (
            date == null
            || ArchiveOrgImporterUtils.DateInFileName(item.metadata.identifier) != date
            || !documents.Any(d => ArchiveOrgImporterUtils.DateInFileName(d.Name) == date)
            || tracks.Any(t => t.FilenameDate is { } day && day != date)
        )
        {
            return;
        }

        for (var i = 0; i < documents.Count; i++)
        {
            var doc = documents[i];
            if (ArchiveOrgImporterUtils.DateInFileName(doc.Name) is { } other && other != date)
            {
                documents[i] = doc with
                {
                    ExcludedReason =
                        $"The filename says {other}. The metadata, identifier and another sheet agree on {date}.",
                };
            }
        }
    }

    private static string? Field(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : Clean(PlainText(value)).Trim();

    internal static string PlainText(string? text) =>
        WebUtility.HtmlDecode(InlineHtml().Replace(BlockHtml().Replace(text ?? "", "\n"), ""));

    /// Remove common contact details from material sent to the model or shown in review.
    public static string Clean(string text) => RecordingTextFilter.Filter(text) ?? "[removed]";

    [GeneratedRegex(
        @"\.(?:txt|text|nfo|rtf|cue|m3u8?|docx|txt\.log)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250
    )]
    private static partial Regex TextExtension();

    [GeneratedRegex(
        @"md5|checksums?|fingerprint|\.ffp|sha1|sha256|\.st5\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250
    )]
    private static partial Regex Checksum();

    [GeneratedRegex(
        @"</?(?:br|div|p|tr|li|hr|h[1-6]|pre)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250
    )]
    private static partial Regex BlockHtml();

    [GeneratedRegex(
        @"</?(?:span|b|i|a|em|strong|font|u|td|ul|ol|table|body|html|center)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250
    )]
    private static partial Regex InlineHtml();
}
