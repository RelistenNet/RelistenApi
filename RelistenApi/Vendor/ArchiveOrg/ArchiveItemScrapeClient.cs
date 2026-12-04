using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Relisten.Import;

namespace Relisten.Vendor.ArchiveOrg;

public sealed record IntakeItem(
    string Collection,
    string Identifier,
    IReadOnlyList<string> Creators,
    DateOnly? Date,
    string? Title,
    string? Venue,
    string? Coverage
);

public sealed record ArchiveItemPage(IReadOnlyList<IntakeItem> Items, string? Cursor, int Total);

public sealed partial class ArchiveItemScrapeClient(HttpClient http)
{
    public const string TapersSection = "taperssection";
    public const string AadamJacobs = "aadamjacobs";
    public const string Fields = "identifier,creator,date,title,venue,coverage";

    public async Task<ArchiveItemPage> ListAsync(
        string collection,
        string? cursor,
        CancellationToken cancellationToken
    )
    {
        if (collection is not (TapersSection or AadamJacobs))
        {
            throw new ArgumentOutOfRangeException(nameof(collection));
        }

        var url =
            "https://archive.org/services/search/v1/scrape"
            + $"?q=collection:{collection}&fields={Fields}&count=10000";
        if (!string.IsNullOrEmpty(cursor))
        {
            url += "&cursor=" + Uri.EscapeDataString(cursor);
        }

        using var response = await http.GetAsync(
            url,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(
            content,
            cancellationToken: cancellationToken
        );
        var root = json.RootElement;
        if (
            !root.TryGetProperty("total", out var totalValue)
            || !totalValue.TryGetInt32(out var total)
            || total < 0
            || !root.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array
        )
        {
            throw new InvalidDataException("Archive returned an invalid intake listing.");
        }

        return new(
            items.EnumerateArray().Select(item => ReadItem(item, collection)).ToArray(),
            Text(root, "cursor"),
            total
        );
    }

    /// <summary>Completes a collection before its listing can replace evidence in the queue.</summary>
    public async Task<IReadOnlyList<IntakeItem>> ListCollectionAsync(
        string collection,
        CancellationToken cancellationToken
    )
    {
        var items = new List<IntakeItem>();
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var expected = 0;

        do
        {
            var page = await ListAsync(collection, cursor, cancellationToken);
            expected = Math.Max(expected, page.Total);
            foreach (var item in page.Items)
            {
                if (!identifiers.Add(item.Identifier))
                {
                    throw new InvalidDataException(
                        "Archive returned a repeated intake identifier."
                    );
                }
                items.Add(item);
            }

            if (items.Count == expected)
            {
                return items;
            }

            cursor = page.Cursor;
            if (
                items.Count > expected
                || page.Items.Count == 0
                || string.IsNullOrWhiteSpace(cursor)
                || !cursors.Add(cursor)
            )
            {
                throw new InvalidDataException(
                    $"Archive intake listing for {collection} was incomplete or inconsistent: fetched {items.Count} of {expected} items."
                );
            }
        } while (true);
    }

    private static IntakeItem ReadItem(JsonElement item, string collection)
    {
        var identifier = Text(item, "identifier");
        if (string.IsNullOrWhiteSpace(identifier) || EmailPattern().IsMatch(identifier))
        {
            throw new InvalidDataException("Archive returned an invalid intake identifier.");
        }

        var date = ArchiveOrgImporterUtils.FixDisplayDate(EvidenceText(item, "date"), identifier);
        return new(
            collection,
            identifier,
            item.TryGetProperty("creator", out var creator) ? Creators(creator) : [],
            DateOnly.TryParseExact(
                date,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var day
            )
                ? day
                : null,
            EvidenceText(item, "title"),
            EvidenceText(item, "venue"),
            EvidenceText(item, "coverage")
        );
    }

    private static string[] Creators(JsonElement value)
    {
        var strings =
            value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value];
        return strings.Select(Text).Select(RemoveEmail).OfType<string>().ToArray();
    }

    private static string? EvidenceText(JsonElement item, string key) =>
        RemoveEmail(Text(item, key));

    private static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) ? Text(value) : null;

    private static string? Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static string? RemoveEmail(string? text)
    {
        if (text == null)
        {
            return null;
        }

        // Allowed evidence fields are free text, so they can still contain emails.
        var cleaned = EmailPattern().Replace(text, "");
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    [GeneratedRegex(
        @"[^\s<>""(),;:@]+@[^\s<>""(),;:@]+\.[^\s<>""(),;:@]+",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex EmailPattern();
}
