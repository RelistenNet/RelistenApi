using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Songs;

public sealed record SongSpelling(string Alias, string Song);

public sealed record AliasPreview(
    string Alias,
    string Song,
    SongId SongId,
    bool AlreadyPresent,
    int OpenTracks,
    int UnmappedSetlistSongs
);

public sealed record AliasReport(
    string Artist,
    Guid? Run,
    int NewAliases,
    int Tracks,
    int SetlistSongs,
    IReadOnlyList<AliasPreview> Changes,
    int ReviewClosures = 0,
    SongCountRefreshResult? Counts = null
);

/// Resolve reviewed spellings against the destination artist, across providers.
/// Preview has no side effects. Apply adds only missing aliases and their open
/// matches. A changed destination or a held alias blocks the entire batch.
public sealed record AliasImport(string Artist, IReadOnlyList<SongSpelling> Aliases)
{
    public async Task<AliasReport> RunAsync(
        NpgsqlConnection connection,
        bool apply,
        CancellationToken cancellation = default
    )
    {
        if (string.IsNullOrWhiteSpace(Artist) || Aliases.Count == 0)
        {
            throw new InvalidDataException("Provide an artist slug and at least one spelling.");
        }

        // Apply must see holds and decisions committed while it waits for the
        // artist lock. Read a new snapshot after acquiring it.
        var isolation = apply ? IsolationLevel.ReadCommitted : IsolationLevel.RepeatableRead;
        await using var tx = await connection.BeginTransactionAsync(isolation, cancellation);
        if (!apply)
        {
            await connection.ExecuteAsync("SET TRANSACTION READ ONLY", transaction: tx);
        }

        var artist =
            await connection.QuerySingleOrDefaultAsync<Guid?>(
                "SELECT uuid FROM artists WHERE slug = @Artist",
                new { Artist },
                tx
            ) ?? throw new InvalidDataException($"Unknown artist '{Artist}'.");
        if (apply)
        {
            await connection.ExecuteAsync(
                "SELECT pg_advisory_xact_lock(hashtext('norm-catalogue'), hashtext(@artist))",
                new { artist = artist.ToString() },
                tx
            );
        }

        var state = await CatalogueState.LoadAsync(connection, tx, artist);
        var plan = Plan(state);
        var reviewItems = await connection.ExecuteScalarAsync<int>(
            """
            SELECT count(*) FROM norm.review_items
            WHERE subject = 'song' AND artist_uuid = @artist AND resolved_at IS NULL
              AND key = ANY(@keys) AND author_type NOT IN ('user', 'moderator')
            """,
            new { artist, keys = plan.Keys },
            tx
        );
        var report = plan.Report with { ReviewClosures = reviewItems };
        if (
            apply
            && (
                report.NewAliases > 0
                || report.Tracks > 0
                || report.SetlistSongs > 0
                || reviewItems > 0
            )
        )
        {
            var store = await NormStore.BeginAsync(
                connection,
                tx,
                AuthorTypes.Algorithm,
                SongVocabulary.ReviewedAliasAuthor,
                AliasRollback.Receipt(artist)
            );
            var written = await store.WriteAliasesAsync(plan.Additions, NormWriteMode.FillOnly);
            if (written != report.NewAliases)
            {
                throw new InvalidDataException(
                    "The stored names changed. Preview the batch again."
                );
            }

            var mapped = await store.WriteEvidenceAsync(plan.Evidence, NormWriteMode.FillOnly);
            var tracks = await store.FillTrackPartsAsync(plan.Parts);
            var closed = await store.CloseReviewItemsAsync(artist, plan.Keys, "placed");
            if (tracks != report.Tracks || mapped != report.SetlistSongs || closed != reviewItems)
            {
                throw new InvalidDataException(
                    "Matches changed during import. Preview the batch again."
                );
            }

            await store.FinishAsync();
            var counts = await SongCounts.RefreshArtistAsync(connection, tx, artist, cancellation);
            report = report with { Run = store.Run, Counts = counts };
        }

        await tx.CommitAsync(cancellation);
        return report;
    }

    private sealed record Batch(
        AliasReport Report,
        List<AliasRecord> Additions,
        string[] Keys,
        List<TrackPartRecord> Parts,
        IReadOnlyList<EvidenceRecord> Evidence
    );

    private Batch Plan(CatalogueState state)
    {
        var requested = new Dictionary<string, AliasPreview>();
        var additions = new List<AliasRecord>();
        var aliases = Resolve(state, requested, additions);
        // A retry can also fill open tracks imported since the first pass.
        var keys = requested.Keys.ToHashSet();
        var affected = OpenMatches(state, aliases, keys);
        var parts = MatchTracks(affected, keys, requested);

        var evidence = TrackMatcher.Evidence(affected);
        foreach (var setlist in affected.UnmappedSetlistSongs)
        {
            var item = requested[setlist.Key];
            requested[setlist.Key] = item with
            {
                UnmappedSetlistSongs = item.UnmappedSetlistSongs + 1,
            };
        }

        var report = new AliasReport(
            Artist,
            null,
            additions.Count,
            parts.Select(p => p.TrackUuid).Distinct().Count(),
            evidence.Count,
            requested.Values.ToList()
        );
        return new(report, additions, keys.ToArray(), parts, evidence);
    }

    private Dictionary<string, SongId> Resolve(
        CatalogueState state,
        Dictionary<string, AliasPreview> requested,
        List<AliasRecord> additions
    )
    {
        var existing = new HashSet<string>(
            state.Songs.Select(s => TitleNormalizer.Normalize(s.Name))
        );
        var aliases = new Dictionary<string, SongId>(state.Aliases);

        foreach (var entry in Aliases)
        {
            if (
                entry == null
                || string.IsNullOrWhiteSpace(entry.Alias)
                || string.IsNullOrWhiteSpace(entry.Song)
            )
            {
                throw new InvalidDataException(
                    "A spelling needs both an alias and a canonical song name."
                );
            }

            var key = TitleNormalizer.Normalize(entry.Alias);
            if (!state.SongNames.TryGetValue(TitleNormalizer.Normalize(entry.Song), out var target))
            {
                throw new InvalidDataException(
                    $"No unique active song named '{entry.Song}' for {Artist}."
                );
            }

            var stored = state.Aliases.TryGetValue(key, out var prior);
            if (
                key.Length == 0
                || existing.Contains(key)
                || requested.ContainsKey(key)
                || stored && prior != target
                || state.HeldKeys.Contains(key)
            )
            {
                throw new InvalidDataException(
                    $"'{entry.Alias}' is empty, duplicated, held for review or already names a different song."
                );
            }

            requested.Add(key, new(entry.Alias, entry.Song, target, stored, 0, 0));
            if (!stored)
            {
                additions.Add(new(state.ArtistUuid, entry.Alias, target, TrackMatcher.Exact));
                aliases.Add(key, target);
            }
        }

        return aliases;
    }

    private static CatalogueState OpenMatches(
        CatalogueState state,
        Dictionary<string, SongId> aliases,
        HashSet<string> keys
    ) =>
        new()
        {
            ArtistUuid = state.ArtistUuid,
            ArtistName = state.ArtistName,
            Songs = state.Songs,
            Aliases = aliases,
            Tracks = state.Tracks,
            HeldKeys = state.HeldKeys,
            UnmappedSetlistSongs = state
                .UnmappedSetlistSongs.Where(s => keys.Contains(s.Key))
                .ToList(),
        };

    private static List<TrackPartRecord> MatchTracks(
        CatalogueState affected,
        HashSet<string> keys,
        Dictionary<string, AliasPreview> requested
    )
    {
        var parts = new List<TrackPartRecord>();
        if (keys.Count == 0)
        {
            return parts;
        }

        var lookup = new SongLookup(affected.SongNames, affected.Aliases);
        foreach (var track in affected.UnresolvedTracks.Where(t => !t.Locked && t.Title.HasText))
        {
            // A ruling can expand a single part into several rows. If the
            // positions have changed, leave that track for a full rematch.
            var existing = track.Existing;
            if (existing.Count != 0 && existing.Count != track.Title.Parts.Count)
            {
                continue;
            }

            var hits = new HashSet<string>();
            var decisions = new List<(TitlePart, PartDecision?)>();
            foreach (var part in track.Title.Parts)
            {
                var prior = existing.ElementAtOrDefault(decisions.Count);
                var choice = lookup.Resolve(part, track.IsPhishArchiveRecording);
                var held = affected.HeldKeys.Contains(part.Key);
                if (
                    !held
                    && choice is { Basis: TrackBasis.Alias, MatchedKey: { } key }
                    && keys.Contains(key)
                    && (prior == null || !prior.Resolved && prior.Text == part.Text)
                )
                {
                    hits.Add(key);
                    decisions.Add((part, choice));
                }
                else
                {
                    // On a track without any rows the open parts need positions
                    // too. A known crowd break can keep its non-song role.
                    decisions.Add(
                        (part, !held && choice?.Basis == TrackBasis.Noise ? choice : null)
                    );
                }
            }

            if (hits.Count == 0)
            {
                continue;
            }

            var rows = TrackMatcher.PlaceParts(track.Uuid, decisions);
            parts.AddRange(rows.Where(r => existing.Count == 0 || r.Basis == TrackBasis.Alias));
            foreach (var key in hits)
            {
                var item = requested[key];
                requested[key] = item with { OpenTracks = item.OpenTracks + 1 };
            }
        }

        return parts;
    }
}
