using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models;
using Relisten.Api.Models.Api.V4;
using Relisten.Normalization;
using Relisten.Search;
using Relisten.Services.Popularity;

namespace Relisten.Catalog;

internal sealed class FinderAppearance
{
    public Guid source_uuid { get; init; }
    public Guid track_uuid { get; init; }
    public string song_id { get; init; } = null!;
    public string? set_name { get; init; }
    public int? set_number { get; init; }
    public bool encore { get; init; }
    public bool opener { get; init; }
    public bool closer { get; init; }
    public string? segued_from { get; init; }
    public string? segued_into { get; init; }
    public int position_in_show { get; init; }
    public string title { get; init; } = null!;
    public int? duration { get; init; }
    public bool shared_file { get; init; }
    public bool ambiguous { get; init; }
    public bool playable { get; init; }

    private bool Matches(FinderSong rule) =>
        song_id == rule.SongId
        && (rule.Set == null || (rule.Set.Encore == true ? encore : set_number == rule.Set.Number))
        && (rule.Position == null || (rule.Position == "opener" ? opener : closer))
        && (rule.SeguedFrom == null || rule.SeguedFrom == segued_from)
        && (rule.SeguedInto == null || rule.SeguedInto == segued_into);

    public static FinderOccurrenceResource[] Project(
        FinderSong rule,
        IEnumerable<FinderAppearance> tracks
    )
    {
        var files = tracks.Where(t => t.Matches(rule)).ToArray();
        if (files.Length == 0 || files.Any(f => !f.playable))
        {
            return [];
        }
        var longest = files.All(f => !f.shared_file && !f.ambiguous && f.duration > 0)
            ? files.MaxBy(t => t.duration)
            : null;
        return files
            .Select(t => new FinderOccurrenceResource(
                new(t.set_name ?? "", t.set_number, t.encore),
                new(new(t.track_uuid), t.title, t.position_in_show, t.duration),
                t.shared_file,
                rule.Duration is not { Measure: "longest" } bound
                    || (
                        t.duration > 0
                        && !t.shared_file
                        && !t.ambiguous
                        && FinderMatch.Within(t.duration, bound.MinSeconds, bound.MaxSeconds)
                    ),
                t == longest
            ))
            .ToArray();
    }
}

internal sealed record FinderChoice(Guid? Source, string? Reason)
{
    public static FinderChoice Choose(FinderMatch[] matches, int jams)
    {
        bool Covers(Guid id, bool requireMp3)
        {
            bool Has(FinderMatch match) =>
                match.Eligible.Any(t => t.Source == id && (!requireMp3 || t.Playable));
            return matches.All(m => m.Discovery || Has(m))
                && matches.Count(m => m.Discovery && Has(m)) >= jams;
        }
        var ranked = matches
            .SelectMany(m => m.Eligible)
            .OrderBy(t => t.Rank)
            .Select(t => t.Source)
            .Distinct();
        var reason = "no_tape_meets_all_bounds";
        foreach (var source in ranked)
        {
            if (Covers(source, true))
            {
                return new(source, null);
            }
            if (Covers(source, false))
            {
                reason = "no_playable_file";
            }
        }
        return new(null, reason);
    }
}

public sealed class ShowFinderPage(
    CatalogShowMetadataReader metadata,
    CatalogSongMetadataReader songs
)
{
    internal async Task<FinderItemResource[]> Hydrate(
        CatalogReadSession session,
        Guid artist,
        ShowSearchQuery query,
        FinderCandidate[] page,
        CancellationToken token
    )
    {
        if (page.Length == 0)
        {
            return [];
        }
        var ids = page.Select(p => p.Position.Show).ToArray();
        var shows = await CatalogEntityReader.ReadShows(session, ids, token);
        await metadata.Apply(session, shows, token);
        var summaries = shows.ToDictionary(s => s.uuid, V4CatalogProjection.ShowSummary);
        if (!query.HasSongRules())
        {
            var sources = await ReadShowSources(session, ids, query.SoundboardOnly, token);
            return ids.Select(id =>
                    sources.TryGetValue(id, out var source)
                        ? new FinderItemResource(summaries[id], [], new(new(source)), null)
                        : new FinderItemResource(summaries[id], [], null, "no_playable_file")
                )
                .ToArray();
        }

        var pairs = page.SelectMany(p =>
                p.Matches.Select(m => (Show: p.Position.Show, Song: m.Rule.SongId))
            )
            .Distinct()
            .ToArray();
        var names = await songs.Read(
            session,
            pairs.Select(p => p.Song).Distinct().ToArray(),
            token
        );
        var popularity = await PopularityStore.ReadSelectedPerformances(
            session.Connection,
            pairs.Select(p => p.Show).ToArray(),
            pairs.Select(p => p.Song).ToArray(),
            session.Transaction,
            token
        );

        var choices = page.ToDictionary(
            p => p.Position.Show,
            p => FinderChoice.Choose(p.Matches, query.LongJams?.MinSongs ?? 0)
        );
        var files = await ReadFiles(session, artist, choices, token);

        return page.Select(candidate =>
            {
                var id = candidate.Position.Show;
                var choice = choices[id];
                return ProjectShow(
                    summaries[id],
                    candidate.Matches,
                    choice,
                    files[choice.Source ?? Guid.Empty],
                    query.LongJams?.MinSongs ?? 0,
                    names,
                    popularity
                );
            })
            .ToArray();
    }

    private static FinderItemResource ProjectShow(
        ShowSummaryResource show,
        FinderMatch[] matches,
        FinderChoice choice,
        IEnumerable<FinderAppearance> files,
        int requiredJams,
        IReadOnlyDictionary<string, CatalogSong> names,
        IReadOnlyDictionary<(Guid Show, string Song), PopularityMetrics> popularity
    )
    {
        var results = new List<MatchedSongResource>();
        var missingRequired = false;
        var playableJams = 0;
        foreach (
            var match in matches
                .OrderBy(m => m.Discovery)
                .ThenBy(m => m.Index)
                .ThenByDescending(m => m.Longest?.Median)
                .ThenBy(m => m.Rule.SongId, StringComparer.Ordinal)
        )
        {
            var rule = match.Rule;
            var occurrences =
                choice.Source is { } source
                && match.Eligible.Any(t => t.Source == source && t.Playable)
                    ? FinderAppearance.Project(rule, files)
                    : [];
            if (match.Discovery && occurrences.Length > 0)
            {
                playableJams++;
            }
            if (!match.Discovery && occurrences.Length == 0)
            {
                missingRequired = true;
            }

            results.Add(
                new(
                    rule.Key,
                    SongId.Parse(rule.SongId),
                    names.GetValueOrDefault(rule.SongId)?.name ?? rule.SongId,
                    match.Count,
                    match.Longest,
                    match.Total,
                    popularity.TryGetValue((show.Id.Value, rule.SongId), out var metrics)
                        ? V4CatalogProjection.ProjectPopularity(metrics)
                        : null,
                    occurrences
                )
            );
        }

        if (choice.Source == null)
        {
            return new(show, results.ToArray(), null, choice.Reason);
        }

        // If the chosen recording changed, never substitute another tape or offer a partial playlist.
        if (missingRequired || playableJams < requiredJams)
        {
            return new(
                show,
                results.Select(m => m with { Occurrences = [] }).ToArray(),
                null,
                "no_playable_file"
            );
        }
        return new(show, results.ToArray(), new(new(choice.Source.Value)), null);
    }

    // Without song rules the live catalog is the only evidence needed.
    private static async Task<Dictionary<Guid, Guid>> ReadShowSources(
        CatalogReadSession session,
        Guid[] ids,
        bool soundboardOnly,
        CancellationToken token
    )
    {
        var rows = await session.Connection.QueryAsync<(Guid Show, Guid Source)>(
            session.Command(
                $"""
                SELECT DISTINCT ON (sh.uuid) sh.uuid,s.uuid FROM sources s JOIN shows sh ON sh.id=s.show_id
                WHERE sh.uuid=ANY(@ids) AND (NOT @soundboardOnly OR s.is_soundboard)
                  AND EXISTS(SELECT 1 FROM source_tracks t WHERE t.source_id=s.id AND NOT t.is_orphaned AND nullif(t.mp3_url,'') IS NOT NULL)
                ORDER BY sh.uuid,{CatalogSourceRanking.OrderBy("s")}
                """,
                new { ids, soundboardOnly },
                token
            )
        );
        return rows.ToDictionary(r => r.Show, r => r.Source);
    }

    private static async Task<ILookup<Guid, FinderAppearance>> ReadFiles(
        CatalogReadSession session,
        Guid artist,
        Dictionary<Guid, FinderChoice> choices,
        CancellationToken token
    )
    {
        var selected = choices.Where(p => p.Value.Source.HasValue).ToArray();
        if (selected.Length == 0)
        {
            return Array.Empty<FinderAppearance>().ToLookup(t => t.source_uuid);
        }
        var rows = await session.Connection.QueryAsync<FinderAppearance>(
            session.Command(
                """
                SELECT * FROM norm.song_appearances(@artist,@shows,@sources)
                ORDER BY source_uuid,position_in_show,ordinal
                """,
                new
                {
                    artist,
                    shows = selected.Select(p => p.Key).ToArray(),
                    sources = selected.Select(p => p.Value.Source!.Value).ToArray(),
                },
                token
            )
        );
        return rows.ToLookup(t => t.source_uuid);
    }
}
