using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualBasic.FileIO;

namespace Relisten.Normalization.Artists;

public sealed record ReviewedArtistLabel(
    string NormalizedLabel,
    string Label,
    string Action,
    string? ArtistSlug,
    string? NewArtistName,
    bool Promote,
    string AuthorRef,
    string Reason
);

public static class ArtistLabelDecisionCsv
{
    public const string Header =
        "normalized_label,label,action,artist_slug,new_artist_name,promote,author_ref,reason";

    public static IReadOnlyList<ReviewedArtistLabel> Read(TextReader source)
    {
        using var parser = new TextFieldParser(source)
        {
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = false,
        };
        parser.SetDelimiters(",");
        if (parser.ReadFields() is not { } header || !header.SequenceEqual(Header.Split(',')))
        {
            throw new InvalidDataException("Expected the artist label decision export header.");
        }

        var rows = new List<ReviewedArtistLabel>();
        var labels = new HashSet<string>(StringComparer.Ordinal);
        while (!parser.EndOfData)
        {
            var line = parser.LineNumber;
            var fields = parser.ReadFields()!;
            if (
                fields
                    is not [
                        var key,
                        var label,
                        var action,
                        var slug,
                        var name,
                        var flag,
                        var author,
                        var reason,
                    ]
                || ArtistLabelText.Clean(key) != key
                || (EmptyToNull(slug) != null && ArtistLabelText.Clean(slug) != slug)
                || string.IsNullOrWhiteSpace(label)
                || string.IsNullOrWhiteSpace(author)
                || !bool.TryParse(flag, out var promote)
                || !ArtistProposal.ValidAction(
                    action,
                    EmptyToNull(slug),
                    ArtistLabelText.RemoveEmail(name),
                    promote
                )
                || !labels.Add(key)
            )
            {
                throw new InvalidDataException(
                    $"Invalid or duplicate artist label decision at CSV line {line}."
                );
            }

            rows.Add(
                new ReviewedArtistLabel(
                    key,
                    ArtistLabelText.RemoveEmail(label) ?? "[redacted]",
                    action,
                    EmptyToNull(slug),
                    ArtistLabelText.RemoveEmail(name),
                    promote,
                    ArtistLabelText.RemoveEmail(author) ?? "[redacted]",
                    ArtistLabelText.RemoveEmail(reason) ?? ""
                )
            );
        }

        return rows;
    }

    private static string? EmptyToNull(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}

internal sealed record PromotionSheetLabel(bool Promote, string? DismissalReason);

internal static class ArtistPromotionSheet
{
    private static readonly Lazy<IReadOnlyDictionary<string, PromotionSheetLabel>> Sheet = new(
        Load
    );

    public static PromotionSheetLabel? Find(string key) => Sheet.Value.GetValueOrDefault(key);

    private static IReadOnlyDictionary<string, PromotionSheetLabel> Load()
    {
        using var resource = typeof(ArtistPromotionSheet).Assembly.GetManifestResourceStream(
            "ArtistPromotionSheet.md"
        )!;
        using var sheet = new StreamReader(resource);
        var labels = new Dictionary<string, PromotionSheetLabel>(StringComparer.Ordinal);
        var isIntakeSection = false;
        var promote = false;
        var dismiss = false;
        while (sheet.ReadLine() is { } line)
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                isIntakeSection = line is "## Taper's Section labels" or "## Aadam Jacobs labels";
            }
            else if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                promote =
                    line.StartsWith("### Promote (", StringComparison.Ordinal)
                    || line.StartsWith("### Check by hand (", StringComparison.Ordinal);
                dismiss = line.StartsWith("### Not a performer:", StringComparison.Ordinal);
            }
            else if (
                isIntakeSection
                && (promote || dismiss)
                && line.StartsWith("| ", StringComparison.Ordinal)
            )
            {
                var cells = line.Split('|', 4, StringSplitOptions.TrimEntries);
                if (
                    cells.Length != 4
                    || !int.TryParse(cells[2], out _)
                    || ArtistLabelText.RemoveEmail(cells[1]) is not { } label
                )
                {
                    continue;
                }

                // The two collections can name the same normalized label. An approved
                // promotion takes precedence over a suggested dismissal in the sheet.
                var key = ArtistLabel.NormalizeDisplay(label);
                if (promote)
                {
                    labels[key] = new PromotionSheetLabel(true, null);
                }
                else
                {
                    labels.TryAdd(
                        key,
                        new PromotionSheetLabel(
                            false,
                            ArtistLabelText.Clean(cells[3].TrimEnd('|'))
                                ?? "Promotion sheet dismissal"
                        )
                    );
                }
            }
        }

        return labels;
    }
}
