using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models.Api.V4;
using Relisten.Identifiers;
using Relisten.Search;

namespace Relisten.Catalog;

internal sealed class FinderShow
{
    public Guid Id { get; init; }
    public DateTime Date { get; init; }
    public string? Venue { get; init; }
    public decimal? Score { get; init; }
}

internal sealed class FinderTape
{
    public Guid Show { get; init; }
    public string Song { get; init; } = null!;
    public int Rule { get; init; }
    public Guid Source { get; init; }
    public int Rank { get; init; }
    public int? Times { get; init; }
    public int? Longest { get; init; }
    public int? Total { get; init; }
    public bool Playable { get; init; }
}

internal sealed record FinderMatch(
    int Index,
    FinderSong Rule,
    SourceStatisticsResource? Count,
    SourceStatisticsResource? Longest,
    SourceStatisticsResource? Total,
    FinderTape[] Eligible
)
{
    public bool Discovery => Index < 0;

    public static FinderMatch? Qualify(
        ShowSearchQuery query,
        int index,
        string song,
        IEnumerable<FinderTape> tapes
    )
    {
        var rule =
            index < 0
                ? new FinderSong
                {
                    Key = "jam:" + song,
                    SongId = song,
                    Duration = new("longest", query.LongJams!.MinSeconds),
                }
                : query.Songs[index];
        var count = Statistics(tapes.Select(t => t.Times));
        var longest = Statistics(tapes.Select(t => t.Longest));
        var total = Statistics(tapes.Select(t => t.Total));
        // Apply identical bounds to the distribution and to each candidate recording.
        bool Fits(double? times, double? length, double? sum) =>
            (rule.Occurrences == null || Within(times, rule.Occurrences.Min, rule.Occurrences.Max))
            && (
                rule.Duration == null
                || Within(
                    rule.Duration.Measure == "total" ? sum : length,
                    rule.Duration.MinSeconds,
                    rule.Duration.MaxSeconds
                )
            );
        if (!Fits(count?.Median, longest?.Median, total?.Median))
        {
            return null;
        }
        return new(
            index,
            rule,
            count,
            longest,
            total,
            tapes.Where(t => Fits(t.Times, t.Longest, t.Total)).ToArray()
        );
    }

    public static bool Within(double? value, int? min, int? max) =>
        value.HasValue && (min == null || value >= min) && (max == null || value <= max);

    private static SourceStatisticsResource? Statistics(IEnumerable<int?> values)
    {
        var samples = values.OfType<int>().Order().ToArray();
        if (samples.Length == 0)
        {
            return null;
        }
        var median = (samples[(samples.Length - 1) / 2] + (double)samples[samples.Length / 2]) / 2;
        return V4CatalogProjection.SourceStatistics(
            new(samples.Length, samples[0], samples[^1], samples.Average(), median)
        );
    }
}

internal sealed record FinderCandidate(FinderPosition Position, FinderMatch[] Matches);

internal static class ShowFinderMatches
{
    public static async Task<FinderCandidate[]> Find(
        CatalogReadSession session,
        Guid artistUuid,
        int artistId,
        ShowSearchQuery query,
        CancellationToken token
    )
    {
        var shows = await ReadShows(session, artistUuid, artistId, query, token);
        if (shows.Length == 0)
        {
            return [];
        }
        var matches = await ReadMatches(
            session,
            artistUuid,
            shows.Select(s => s.Id).ToArray(),
            query with
            {
                LongJams = null,
            },
            token
        );
        var candidates = new List<FinderCandidate>();
        foreach (var show in shows)
        {
            var hits = matches[show.Id].ToArray();
            if (hits.Length != query.Songs.Length)
            {
                continue;
            }
            var score = Score(show, hits, query);
            var position = new FinderPosition(
                score,
                query.Sort?.By == "venue" ? show.Venue : null,
                show.Date,
                show.Id
            );
            candidates.Add(new(position, hits));
        }
        return candidates.ToArray();
    }

    private static decimal? Score(FinderShow show, FinderMatch[] hits, ShowSearchQuery query)
    {
        if (query.Sort?.Key is not { } key || query.Sort.By is "song_plays_1y" or "song_plays_30d")
        {
            return show.Score;
        }
        var match = hits.Single(m => m.Rule.Key == key);
        var stats = query.Sort.By switch
        {
            "total_seconds" => match.Total,
            "longest_seconds" => match.Longest,
            _ => match.Count,
        };
        return (decimal?)stats?.Median;
    }

    private static async Task<FinderShow[]> ReadShows(
        CatalogReadSession session,
        Guid artistUuid,
        int artistId,
        ShowSearchQuery q,
        CancellationToken token
    )
    {
        static string ShowPopularity(string column) =>
            $"(SELECT {column} FROM show_popularity p WHERE p.uuid=sh.uuid AND NOT p.is_global AND p.artist_uuid=@artistUuid)";
        static string SongPopularity(string column) =>
            $"(SELECT {column} FROM song_performance_popularity p WHERE p.uuid=sh.uuid AND p.song_id=@song)";

        // Only pay for popularity or review lookups when they determine the order.
        var score = q.Sort?.By switch
        {
            "jam_count" => "jams.hits",
            "venue" or "occurrence_count" or "total_seconds" or "longest_seconds" => "NULL",
            "duration" => "sh.avg_duration",
            "tapes" => "info.source_count",
            "rating" => "sh.avg_rating",
            "review_count" =>
                "(SELECT coalesce(sum(rc.source_review_count),0) FROM sources s JOIN source_review_counts rc ON rc.source_id=s.id WHERE s.show_id=sh.id)",
            "plays_1y" => ShowPopularity("plays_1y"),
            "plays_30d" => ShowPopularity("plays_30d"),
            "trending" => ShowPopularity("momentum_score"),
            "song_plays_1y" => SongPopularity("plays_1y"),
            "song_plays_30d" => SongPopularity("plays_30d"),
            "random" => "hashtextextended(sh.uuid::text||@seed,0)",
            _ => "extract(epoch from sh.date)",
        };
        var rows = await session.Connection.QueryAsync<FinderShow>(
            session.Command(
                $"""
                WITH RECURSIVE {CatalogPerformances.VenueMap}, scoped AS ({CatalogPerformances.ShowScopeSql})
                SELECT sh.uuid AS Id,sh.date::timestamp AS Date,lower(sc.venue) AS Venue,({score})::numeric AS Score
                FROM scoped sc JOIN shows sh ON sh.id=sc.id
                LEFT JOIN (
                    SELECT show_uuid,count(*) AS hits FROM norm.show_song_lengths
                    WHERE artist_uuid=@artistUuid AND soundboard_only=@onlyBoards AND median_longest>=@threshold
                    GROUP BY show_uuid
                ) jams ON jams.show_uuid=sh.uuid
                LEFT JOIN show_source_information info ON info.show_id=sh.id
                LEFT JOIN norm.venues v ON v.id=sc.normalized_venue_id
                LEFT JOIN venues iv ON iv.id=sh.venue_id
                WHERE (@minSongs::int IS NULL OR jams.hits>=@minSongs)
                  AND (@start::date IS NULL OR sh.date>=@start)
                  AND (@endDate::date IS NULL OR sh.date<=@endDate)
                  AND (@month::int IS NULL OR extract(month FROM sh.date)=@month)
                  AND (NOT @soundboardOnly OR EXISTS (SELECT 1 FROM sources sb WHERE sb.show_id=sh.id AND sb.is_soundboard))
                  AND (@city::text IS NULL OR lower(v.city)=lower(@city))
                  AND (@region::text IS NULL OR lower(v.region)=lower(@region))
                  AND (@country::text IS NULL OR lower(v.country)=lower(@country))
                  AND NOT EXISTS (
                    SELECT 1 FROM unnest(@terms::text[]) term
                    WHERE strpos(lower(concat_ws(' ',sh.display_date,sh.date,sc.venue,iv.name,iv.location,iv.past_names,v.city,v.region,v.country)),term)=0
                    AND NOT EXISTS (
                      {CatalogBrowseMembership.VenueNames}
                      WHERE strpos(lower(n.name),term)>0 OR strpos(lower(alias.name),term)>0
                    )
                  )
                  AND NOT EXISTS (
                    SELECT 1 FROM norm.song_recording_stats x
                    WHERE x.artist_uuid=@artistUuid AND x.show_uuid=sh.uuid AND x.song_id=ANY(@exclude)
                  )
                """,
                new
                {
                    artistId,
                    artistUuid,
                    q.VenueId,
                    venueUuid = CatalogPerformances.ImportedVenueUuid(q.VenueId),
                    ExcludedShows = Array.Empty<Guid>(),
                    Years = (int[]?)null,
                    TourUuid = q.TourId == null ? (Guid?)null : TourId.Parse(q.TourId).Value,
                    start = ShowFinderQuery.Date(q.DateFrom),
                    endDate = ShowFinderQuery.Date(q.DateTo),
                    threshold = q.LongJams?.MinSeconds,
                    minSongs = q.LongJams?.MinSongs,
                    onlyBoards = q.SoundboardOnly,
                    q.Month,
                    soundboardOnly = q.SoundboardOnly && !q.HasSongRules(),
                    q.City,
                    q.Region,
                    q.Country,
                    terms = q.Q?.ToLowerInvariant()
                        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                        ?? [],
                    exclude = q.ExcludeSongIds,
                    q.Seed,
                    song = q.Songs.FirstOrDefault(s => s.Key == q.Sort?.Key)?.SongId,
                },
                token
            )
        );
        return rows.ToArray();
    }

    // Jam counts were enough to rank shows. Only the page needs the recordings
    // for each qualifying song, including the samples below the requested bound.
    public static async Task<FinderCandidate[]> IncludeDiscoveries(
        CatalogReadSession session,
        Guid artist,
        FinderCandidate[] page,
        ShowSearchQuery query,
        CancellationToken token
    )
    {
        if (query.LongJams == null || page.Length == 0)
        {
            return page;
        }
        var jams = await ReadMatches(
            session,
            artist,
            page.Select(p => p.Position.Show).ToArray(),
            query with
            {
                Songs = [],
            },
            token
        );
        return page.Select(p => p with { Matches = [.. p.Matches, .. jams[p.Position.Show]] })
            .ToArray();
    }

    // One row per rule, song and tape before computing any distribution.
    // A null duration poisons the tape's timing, but never its presence.
    private static async Task<ILookup<Guid, FinderMatch>> ReadMatches(
        CatalogReadSession session,
        Guid artist,
        Guid[] shows,
        ShowSearchQuery query,
        CancellationToken token
    )
    {
        if (!query.HasSongRules())
        {
            return Array.Empty<FinderMatch>().ToLookup(_ => Guid.Empty);
        }
        var rules = query.Songs.Select(
            (s, i) =>
                new
                {
                    idx = i,
                    song = s.SongId,
                    number = s.Set?.Number,
                    encore = s.Set?.Encore,
                    position = s.Position,
                    incoming = s.SeguedFrom,
                    outgoing = s.SeguedInto,
                }
        );
        var rows = await session.Connection.QueryAsync<FinderTape>(
            session.Command(
                $"""
                WITH rules AS (
                  SELECT * FROM jsonb_to_recordset(@rules::jsonb)
                    AS r(idx int,song text,number int,encore boolean,position text,incoming text,outgoing text)
                ), scoped AS (
                  SELECT r.idx,x.* FROM rules r
                  JOIN norm.song_recording_stats x ON x.song_id=r.song AND x.artist_uuid=@artist
                  -- jsonb_to_recordset hides the small song list from the planner.
                  WHERE x.song_id=ANY(@songIds)
                    AND (r.number IS NULL OR x.set_number=r.number)
                    AND (r.encore IS NULL OR x.encore)
                    AND (r.position IS NULL OR CASE WHEN r.position='opener' THEN x.opener ELSE x.closer END)
                    AND (r.incoming IS NULL OR r.incoming=x.segued_from)
                    AND (r.outgoing IS NULL OR r.outgoing=x.segued_into)
                  UNION ALL
                  SELECT -1,x.* FROM norm.show_song_lengths j
                  JOIN norm.song_recording_stats x USING (artist_uuid,show_uuid,song_id)
                  WHERE j.artist_uuid=@artist AND j.soundboard_only=@soundboardOnly
                    AND j.median_longest>=@minimum AND j.show_uuid=ANY(@shows)
                ), tapes AS (
                  SELECT x.idx,x.show_uuid,x.song_id,x.source_uuid,
                    CASE WHEN bool_and(appearances IS NOT NULL) THEN sum(appearances)::int END AS times,
                    CASE WHEN bool_and(longest IS NOT NULL) THEN max(longest) END AS longest,
                    CASE WHEN bool_and(total IS NOT NULL) THEN sum(total)::int END AS total,
                    min(source_rank) AS rank, bool_and(playable) AS playable
                  FROM scoped x
                  WHERE x.show_uuid=ANY(@shows)
                    AND (NOT @soundboardOnly OR x.soundboard)
                  GROUP BY x.idx,x.show_uuid,x.song_id,x.source_uuid
                )
                SELECT idx AS Rule,show_uuid AS Show,song_id AS Song, source_uuid AS Source,
                       times,longest,total,rank,playable FROM tapes
                """,
                new
                {
                    artist,
                    shows,
                    query.SoundboardOnly,
                    rules = JsonSerializer.Serialize(rules),
                    songIds = query.Songs.Select(s => s.SongId).ToArray(),
                    minimum = query.LongJams?.MinSeconds,
                },
                token
            )
        );
        return rows.GroupBy(t => (t.Show, t.Song, t.Rule))
            .Select(g => (g.Key.Show, Match: FinderMatch.Qualify(query, g.Key.Rule, g.Key.Song, g)))
            .Where(x => x.Match != null)
            .ToLookup(x => x.Show, x => x.Match!);
    }
}
