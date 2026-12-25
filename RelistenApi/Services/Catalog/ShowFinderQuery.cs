using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;
using Relisten.Identifiers;
using Relisten.Search;

namespace Relisten.Catalog;

internal sealed class FinderInputException(string message, string code = "invalid_query")
    : Exception(message)
{
    public string Code { get; } = code;
}

internal static class ShowFinderQuery
{
    public static void Validate(ShowSearchQuery q)
    {
        if (
            q.Songs is null
            || q.ExcludeSongIds is null
            || q.Songs.Length > 8
            || q.ExcludeSongIds.Length > 16
            || q.Limit is < 1 or > 50
            || q.Month is < 1 or > 12
            || !ValidRange(q.Years)
            || q.Q?.Length > 128
            || q.Seed?.Length > 100
            || q.LongJams is { MinSongs: <= 0 } or { MinSeconds: <= 0 }
            || q.ExcludeSongIds.Any(string.IsNullOrWhiteSpace)
        )
        {
            throw new FinderInputException(
                "Check the number of rules, exclusions, year range, month, page size and jam thresholds."
            );
        }

        var start = Date(q.DateFrom);
        var end = Date(q.DateTo);
        if (start > end || q.TourId != null && !UuidTypeId.TryParse(q.TourId, TourId.Prefix, out _))
        {
            throw new FinderInputException("Check the show dates and tour ID.");
        }
        var keys = new HashSet<string>();
        foreach (var rule in q.Songs)
        {
            if (
                rule == null
                || string.IsNullOrWhiteSpace(rule.Key)
                || rule.Key.StartsWith("jam:", StringComparison.Ordinal)
                || !keys.Add(rule.Key)
                || string.IsNullOrWhiteSpace(rule.SongId)
                || rule.Position is not (null or "opener" or "closer")
                || rule.Set
                    is not (null or { Number: > 0, Encore: null } or { Number: null, Encore: true })
                || !ValidRange(rule.Occurrences)
            )
            {
                throw new FinderInputException(
                    "Give each rule a unique key, a song ID and a valid scope."
                );
            }
            if (
                rule.Duration is { } d
                && (
                    d.Measure is not ("total" or "longest")
                    || d.MinSeconds == null && d.MaxSeconds == null
                    || d.MinSeconds < 0
                    || d.MaxSeconds < 0
                    || d.MinSeconds > d.MaxSeconds
                )
            )
            {
                throw new FinderInputException(
                    "Use longest or total with an inclusive range in seconds."
                );
            }
        }
        if (q.Sort is not { } sort)
        {
            return;
        }
        bool valid = sort.By switch
        {
            "occurrence_count"
            or "longest_seconds"
            or "total_seconds"
            or "song_plays_1y"
            or "song_plays_30d" => sort.Key != null && keys.Contains(sort.Key),
            "jam_count" => q.LongJams != null && sort.Key == null,
            "random" => !string.IsNullOrWhiteSpace(q.Seed) && sort.Key == null,
            "date"
            or "venue"
            or "duration"
            or "tapes"
            or "rating"
            or "review_count"
            or "plays_1y"
            or "plays_30d"
            or "trending" => sort.Key == null,
            _ => false,
        };
        if (!valid || sort.Direction is not (null or "asc" or "desc"))
        {
            throw new FinderInputException(
                "Check the sort field, direction, song rule key or shuffle seed."
            );
        }
    }

    private static bool ValidRange(FinderRange? r) =>
        r == null
        || ((r.Min != null || r.Max != null) && !(r.Min < 1 || r.Max < 1 || r.Min > r.Max));

    public static DateTime? Date(string? value)
    {
        if (value == null)
        {
            return null;
        }
        if (
            DateTime.TryParseExact(
                value,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date
            )
        )
        {
            return date;
        }
        throw new FinderInputException("Use calendar dates in YYYY-MM-DD format.");
    }

    public static async Task<ShowSearchQuery> Canonicalize(
        CatalogReadSession session,
        CatalogSongMetadataReader songs,
        Guid artist,
        ShowSearchQuery query,
        CancellationToken token
    )
    {
        var ids = query
            .Songs.SelectMany(s => new[] { s.SongId, s.SeguedFrom, s.SeguedInto })
            .OfType<string>()
            .Concat(query.ExcludeSongIds)
            .Distinct()
            .ToArray();
        var map = await songs.Read(session, ids, token);
        if (ids.Any(id => !map.TryGetValue(id, out var song) || song.artist_uuid != artist))
        {
            throw new FinderInputException("Use song IDs belonging to this artist.");
        }
        return query with
        {
            Songs = query
                .Songs.Select(s =>
                    s with
                    {
                        SongId = map[s.SongId].id,
                        SeguedFrom = s.SeguedFrom == null ? null : map[s.SeguedFrom].id,
                        SeguedInto = s.SeguedInto == null ? null : map[s.SeguedInto].id,
                    }
                )
                .ToArray(),
            ExcludeSongIds = query.ExcludeSongIds.Select(id => map[id].id).ToArray(),
        };
    }
}

// The cursor describes a position, not a snapshot. A refresh can move a show
// across the boundary but never invalidates a traversal.
internal sealed record FinderPosition(decimal? Value, string? Venue, DateTime Date, Guid Show)
{
    public static int Compare(FinderPosition a, FinderPosition b, bool ascending)
    {
        if (a.Value.HasValue != b.Value.HasValue)
        {
            return a.Value.HasValue ? -1 : 1;
        }
        if ((a.Venue == null) != (b.Venue == null))
        {
            return a.Venue == null ? 1 : -1;
        }
        var order = Nullable.Compare(a.Value, b.Value);
        if (order == 0)
        {
            order = string.CompareOrdinal(a.Venue, b.Venue);
        }
        if (order != 0)
        {
            return ascending ? order : -order;
        }
        var date = b.Date.CompareTo(a.Date);
        return date != 0 ? date : b.Show.CompareTo(a.Show);
    }
}

internal sealed record FinderCursor(string Query, FinderPosition Position)
{
    public string Encode() =>
        WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(this));

    public static string Fingerprint(Guid artist, ShowSearchQuery q) =>
        Convert.ToHexString(
            SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(
                    new { artist, query = q with { Cursor = null, Limit = null } }
                )
            )
        );

    public static FinderPosition? Decode(string? cursor, string query)
    {
        if (cursor == null)
        {
            return null;
        }
        try
        {
            var decoded = JsonSerializer.Deserialize<FinderCursor>(
                WebEncoders.Base64UrlDecode(cursor)
            );
            if (
                decoded?.Query == query
                && decoded.Position != null
                && decoded.Position.Show != Guid.Empty
            )
            {
                return decoded.Position;
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            // Return the same public error for malformed and mismatched cursors.
        }
        throw new FinderInputException("Restart this search without a cursor.", "invalid_cursor");
    }
}
