using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization;

public static class AuthorTypes
{
    public const string Importer = "importer";
    public const string Algorithm = "algorithm";
    public const string Llm = "llm";
    public const string User = "user";
    public const string Moderator = "moderator";

    public static bool IsHuman(string authorType) => authorType is User or Moderator;
}

public enum NormWriteMode
{
    /// Insert, or update a row when a value differs. A machine skips rows a person set.
    Upsert,

    /// Insert only; an existing row is never changed (the LLM's mode, docs/llm.md §3).
    FillOnly,
}

public sealed record SongRecord(
    SongId Id,
    Guid ArtistUuid,
    string Name,
    SongKind? Kind = null,
    string? OriginalArtist = null,
    float? Confidence = null
);

public sealed record AliasRecord(
    Guid ArtistUuid,
    string Alias,
    SongId SongId,
    float? Confidence = null
);

public sealed record EvidenceRecord(Guid SetlistSongUuid, SongId SongId, float? Confidence = null);

/// An open question for a person: about a song (a title by its normalised key, a track or a
/// song, of one artist), a venue, or an Archive performer label.
public sealed record ReviewRecord(
    Guid? ArtistUuid,
    string Title,
    string? Key = null,
    string? Note = null,
    string? Proposal = null,
    float? Confidence = null,
    int? Shows = null,
    Guid? TrackUuid = null,
    SongId? SongId = null,
    string Subject = ReviewSubjects.Song,
    VenueId? VenueId = null,
    string Question = ReviewQuestions.Title,
    System.Text.Json.Nodes.JsonObject? Refs = null
);

/// What a review item asks (norm.review_items.question). New kinds need no migration.
public static class ReviewQuestions
{
    public const string Title = "title";
    public const string Spelling = "spelling";
    public const string Namesake = "namesake";
    public const string SameTown = "same_town";
    public const string History = "history";
    public const string Label = "label";
}

public static class ReviewSubjects
{
    public const string Song = "song";
    public const string Venue = "venue";
    public const string Artist = "artist";
}

/// Whether a track row is a decision or follows from one (string-theory ddl/002_norm.sql).
public static class TrackBasis
{
    /// Derived: the part's song name is the song's name.
    public const string SongName = "song_name";

    /// Derived: the part's song name is an alias.
    public const string Alias = "alias";

    /// Derived: the parse says it isn't a song (tuning, crowd).
    public const string Noise = "noise";

    /// Derived: a part nothing places yet (resolved = false), in an open medley.
    public const string Open = "open";

    /// A decision about this track alone: the LLM on a one-off spelling, a person.
    public const string Ruling = "ruling";
}

/// One part of a track's title. A track's parts are written together.
public sealed record TrackPartRecord(
    Guid TrackUuid,
    int Part,
    SongId? SongId,
    string? Text,
    bool SegueAfter = false,
    IReadOnlyList<TrackQualifier>? Qualifiers = null,
    float? Confidence = null,
    bool Resolved = true,
    string Basis = TrackBasis.Ruling,
    IReadOnlyList<string>? Notes = null
);

/// The one writer of the norm song catalogue (string-theory ddl/002_norm.sql). A store is a run:
/// it records the run and sets the transaction's author, which the norm triggers use to log
/// every change and to refuse a machine overwriting a person. Writes are batched and change a
/// row only when a value differs, so a re-run logs nothing; a machine skips rows a person set
/// rather than tripping the trigger.
public sealed partial class NormStore
{
    private readonly NpgsqlConnection connection;
    private readonly NpgsqlTransaction tx;
    private readonly HashSet<Guid> tracksTouched = [];

    private NormStore(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid run,
        string authorType,
        string authorRef
    )
    {
        this.connection = connection;
        this.tx = tx;
        Run = run;
        AuthorType = authorType;
        AuthorRef = authorRef;
    }

    public Guid Run { get; }
    public string AuthorType { get; }
    public string AuthorRef { get; }

    private bool Human => AuthorTypes.IsHuman(AuthorType);

    public static async Task<NormStore> BeginAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        string authorType,
        string authorRef,
        string? note = null
    )
    {
        var run = Guid.CreateVersion7();
        await connection.ExecuteAsync(
            """
            INSERT INTO norm.runs (uuid, author_type, author_ref, note) VALUES (@run, @authorType, @authorRef, @note);
            SELECT set_config('norm.author_type', @authorType, true),
                   set_config('norm.author_ref', @authorRef, true),
                   set_config('norm.run_uuid', @run::text, true);
            """,
            new
            {
                run,
                authorType,
                authorRef,
                note,
            },
            tx
        );
        return new NormStore(connection, tx, run, authorType, authorRef);
    }

    /// Forgets a machine's decisions about these spellings for one artist, so they can be
    /// asked again: machine-written aliases with those keys, every track whose parts used them
    /// (a track's parts go together, so the whole track becomes unresolved), and the upstream
    /// setlist songs of those names. People's rows are kept, here and by the guard trigger.
    public async Task<(int Aliases, int Tracks)> ForgetMachineDecisionsAsync(
        Guid artistUuid,
        IReadOnlyCollection<string> spellings
    )
    {
        var normalized = spellings
            .Select(TitleNormalizer.Normalize)
            .Where(k => k.Length > 0)
            .Distinct()
            .ToArray();
        if (normalized.Length == 0)
        {
            return (0, 0);
        }

        // A numbered spelling ("03 tweezer") was decided through its song's alias, as the
        // matcher folds it: forget by the folded key too, and match parts the same way.
        var aliasKeys = (
            await connection.QueryAsync<string>(
                "SELECT normalized FROM norm.song_aliases WHERE artist_uuid = @artistUuid",
                new { artistUuid },
                tx
            )
        ).ToHashSet();
        string Fold(string key) => TrackNumberFold.Fold(key, aliasKeys.Contains);
        var keys = normalized.Concat(normalized.Select(Fold)).Distinct().ToArray();

        var aliases = await connection.ExecuteAsync(
            """
            DELETE FROM norm.song_aliases
            WHERE artist_uuid = @artistUuid AND normalized = ANY(@keys)
              AND author_type NOT IN ('user', 'moderator')
            """,
            new { artistUuid, keys },
            tx
        );

        // Track parts keep their text as titled; compare it normalised, in code, like lookups.
        var parts = await connection.QueryAsync<(Guid Track, string? Text, string AuthorType)>(
            """
            SELECT ts.track_uuid, ts.text, ts.author_type
            FROM norm.track_songs ts JOIN source_tracks t ON t.uuid = ts.track_uuid
            JOIN artists a ON a.id = t.artist_id
            WHERE a.uuid = @artistUuid
            """,
            new { artistUuid },
            tx
        );
        var keySet = keys.ToHashSet();
        var tracks = parts
            .GroupBy(p => p.Track)
            .Where(g => g.All(p => !AuthorTypes.IsHuman(p.AuthorType)))
            .Where(g =>
                g.Any(p =>
                    p.Text != null && keySet.Contains(Fold(TitleNormalizer.Normalize(p.Text)))
                )
            )
            .Select(g => g.Key)
            .ToArray();
        await connection.ExecuteAsync(
            "DELETE FROM norm.track_songs WHERE track_uuid = ANY(@tracks)",
            new { tracks },
            tx
        );

        // Upstream setlist songs mapped through those spellings were mapped by the same
        // answers: forget the machine's mappings too, so the match rebuilds them from the new
        // aliases.
        var setlist = await connection.QueryAsync<(Guid Uuid, string Name)>(
            """
            SELECT ss.uuid, ss.name FROM norm.song_evidence e
            JOIN setlist_songs ss ON ss.uuid = e.setlist_song_uuid
            JOIN artists a ON a.id = ss.artist_id
            WHERE a.uuid = @artistUuid AND e.author_type NOT IN ('user', 'moderator')
            """,
            new { artistUuid },
            tx
        );
        var evidence = setlist
            .Where(s => keySet.Contains(TitleNormalizer.Normalize(s.Name)))
            .Select(s => s.Uuid)
            .ToArray();
        await connection.ExecuteAsync(
            "DELETE FROM norm.song_evidence WHERE setlist_song_uuid = ANY(@evidence)",
            new { evidence },
            tx
        );

        return (aliases, tracks.Length);
    }

    private static readonly Dictionary<string, string[]> Keys = new()
    {
        ["songs"] = ["id"],
        ["song_aliases"] = ["artist_uuid", "normalized"],
        ["song_evidence"] = ["setlist_song_uuid"],
        ["track_songs"] = ["track_uuid", "part"],
        ["review_items"] = ["uuid"],
        ["venues"] = ["id"],
        ["venue_names"] = ["venue_id", "normalized", "valid_from"],
        ["venue_external_ids"] = ["provider", "key"],
        ["venue_evidence"] = ["legacy_venue_uuid"],
        ["show_venues"] = ["show_uuid"],
    };

    /// Undoes another run from norm.changes, newest change first: its inserts are deleted, its
    /// updates restored and its deletes re-inserted. Only a person may revert (a run can hold
    /// people's rows), and a row someone changed since is left as it is now and reported.
    public async Task<(int Reverted, int Skipped)> RevertRunAsync(Guid run)
    {
        if (!Human)
        {
            throw new InvalidOperationException("Only a person can revert a run");
        }

        var changes = await connection.QueryAsync<(
            long Id,
            string Table,
            string Key,
            string Op,
            string? Before,
            string? After
        )>(
            """
            SELECT id, table_name, row_key::text, op, before::text, after::text FROM norm.changes
            WHERE run_uuid = @run ORDER BY id DESC
            """,
            new { run },
            tx
        );

        // Restored rows keep the provenance they had (norm.guard_people would otherwise make
        // every row a person touches theirs).
        await connection.ExecuteAsync(
            "SELECT set_config('norm.restoring', 'on', true)",
            transaction: tx
        );
        var (reverted, skipped) = (0, 0);
        foreach (var change in changes)
        {
            var keys = Keys[change.Table];
            var args = new
            {
                change.Table,
                change.Key,
                change.Before,
                change.After,
            };
            var match = string.Join(" AND ", keys.Select(k => $"t.{k} = k.{k}"));
            var keyRow = $"jsonb_populate_record(NULL::norm.{change.Table}, @Key::jsonb)";

            // Untouched since: the row is still exactly what this change left (or still absent).
            // The row is locked while it's compared, so an edit committed after the check can't
            // be reverted away: the comparison waits for it and sees it.
            var untouched =
                change.Op == "delete"
                    ? await connection.ExecuteScalarAsync<bool>(
                        $"SELECT NOT EXISTS (SELECT 1 FROM norm.{change.Table} t, {keyRow} k WHERE {match})",
                        args,
                        tx
                    )
                    : await connection.ExecuteScalarAsync<bool?>(
                        $"SELECT to_jsonb(t) = @After::jsonb FROM norm.{change.Table} t, {keyRow} k WHERE {match} FOR UPDATE OF t",
                        args,
                        tx
                    ) == true;
            if (!untouched)
            {
                skipped++;
                continue;
            }

            var columns = await connection.QueryAsync<string>(
                "SELECT quote_ident(column_name) FROM information_schema.columns WHERE table_schema = 'norm' AND table_name = @Table ORDER BY ordinal_position",
                args,
                tx
            );
            var list = string.Join(", ", columns);
            // A row later work depends on (a song an alias or track now names), or whose slug
            // or key another row has taken since, can't come back: that change is skipped and
            // reported, and the rest of the revert goes ahead.
            await tx.SaveAsync("revert_change");
            try
            {
                // A song this run created takes its derived track rows with it: they aren't in
                // the change log, the next match rebuilds them, and they would otherwise block
                // the delete. Rulings and people's rows on it still do (the change is skipped).
                // Likewise a venue this run created and the shows derived onto it.
                if (change is { Op: "insert", Table: "venues" })
                {
                    await connection.ExecuteAsync(
                        """
                        DELETE FROM norm.show_venues
                        WHERE venue_id = @Key::jsonb ->> 'id'
                          AND basis = 'evidence' AND author_type NOT IN ('user', 'moderator')
                        """,
                        args,
                        tx
                    );
                }

                if (change is { Op: "insert", Table: "songs" })
                {
                    await connection.ExecuteAsync(
                        """
                        DELETE FROM norm.track_songs
                        WHERE song_id = @Key::jsonb ->> 'id'
                          AND basis IN ('song_name', 'alias') AND author_type NOT IN ('user', 'moderator')
                        """,
                        args,
                        tx
                    );
                }

                await connection.ExecuteAsync(
                    change.Op switch
                    {
                        "insert" =>
                            $"DELETE FROM norm.{change.Table} t USING {keyRow} k WHERE {match}",
                        "update" =>
                            $"UPDATE norm.{change.Table} t SET ({list}) = (SELECT {list} FROM jsonb_populate_record(NULL::norm.{change.Table}, @Before::jsonb)) FROM {keyRow} k WHERE {match}",
                        _ =>
                            $"INSERT INTO norm.{change.Table} ({list}) SELECT {list} FROM jsonb_populate_record(NULL::norm.{change.Table}, @Before::jsonb)",
                    },
                    args,
                    tx
                );
                await tx.ReleaseAsync("revert_change");
            }
            catch (PostgresException e)
                when (e.SqlState
                        is PostgresErrorCodes.ForeignKeyViolation
                            or PostgresErrorCodes.UniqueViolation
                )
            {
                await tx.RollbackAsync("revert_change");
                skipped++;
                continue;
            }

            reverted++;
        }

        await connection.ExecuteAsync(
            "SELECT set_config('norm.restoring', 'off', true)",
            transaction: tx
        );
        return (reverted, skipped);
    }

    /// How many distinct tracks this run has written or cleared so far. Derived track rows
    /// aren't in norm.changes, so the store counts them; FinishAsync records the count.
    public int TracksTouched => tracksTouched.Count;

    public Task FinishAsync() =>
        connection.ExecuteAsync(
            "UPDATE norm.runs SET finished_at = clock_timestamp(), tracks_rebuilt = @Touched WHERE uuid = @Run",
            new { Run, Touched = tracksTouched.Count },
            tx
        );

    /// Removes a machine's rows from these tracks (a track a person wrote is left alone), so
    /// they are unresolved again: the matcher's answer for them is gone.
    public async Task<int> ClearTracksAsync(IReadOnlyCollection<Guid> tracks)
    {
        if (tracks.Count == 0)
        {
            return 0;
        }

        var cleared = (
            await connection.QueryAsync<Guid>(
                """
                DELETE FROM norm.track_songs t WHERE t.track_uuid = ANY(@tracks)
                  AND NOT EXISTS (SELECT 1 FROM norm.track_songs p WHERE p.track_uuid = t.track_uuid
                                  AND p.author_type IN ('user', 'moderator'))
                RETURNING t.track_uuid
                """,
                new { tracks = tracks.ToArray() },
                tx
            )
        ).Distinct().ToList();
        tracksTouched.UnionWith(cleared);
        return cleared.Count;
    }

    // The update clause a write may apply: only a changed value, never by a machine over a
    // person's row, never in fill-only mode.
    private string UpdateWhen(NormWriteMode mode, string table, string changed) =>
        mode == NormWriteMode.FillOnly ? "false"
        : Human ? $"({changed})"
        : $"({changed}) AND {table}.author_type NOT IN ('user', 'moderator')";

    /// An expert's merge: song `from` is the same song as `into`. The old song keeps its row
    /// and points at the survivor (readers follow merged_into), as do songs merged into it
    /// before. Its name becomes an alias of the survivor unless keepNameAsAlias is false (a
    /// jam merged into its song, "Supplication Jam": the jam qualifier then applies). Aliases
    /// of the old song already resolve to the survivor; the next match moves every derived
    /// track. Only a person merges (docs/llm.md: merges are never the LLM's).
    public async Task MergeSongAsync(SongId from, SongId into, bool keepNameAsAlias = true)
    {
        if (!Human)
        {
            throw new InvalidOperationException("Only a person can merge songs");
        }

        var songs = (
            await connection.QueryAsync<(SongId Id, Guid Artist, string Name, SongId? MergedInto)>(
                // Both songs locked, in one order, before checking: two reciprocal merges can't
                // both see unmerged targets and commit a cycle.
                "SELECT id, artist_uuid, name, merged_into FROM norm.songs WHERE id = ANY(@ids) ORDER BY id FOR UPDATE",
                new { ids = new[] { from.Value, into.Value } },
                tx
            )
        ).ToDictionary(s => s.Id);
        if (
            from == into
            || !songs.TryGetValue(from, out var old)
            || !songs.TryGetValue(into, out var survivor)
        )
        {
            throw new InvalidOperationException("A merge needs two different songs");
        }

        if (old.Artist != survivor.Artist || survivor.MergedInto != null)
        {
            throw new InvalidOperationException(
                "A song merges into a song of the same artist that isn't merged itself"
            );
        }

        await connection.ExecuteAsync(
            """
            UPDATE norm.songs SET merged_into = @into, author_type = @AuthorType, author_ref = @AuthorRef,
                confidence = NULL, run_uuid = @Run, updated_at = now()
            WHERE id = @from OR merged_into = @from
            """,
            new
            {
                from,
                into,
                AuthorType,
                AuthorRef,
                Run,
            },
            tx
        );
        if (keepNameAsAlias)
        {
            await WriteAliasesAsync([new AliasRecord(old.Artist, old.Name, into)]);
        }
    }

    /// Songs, with a slug unique per artist derived from the name.
    public Task<int> WriteSongsAsync(
        IReadOnlyList<SongRecord> songs,
        NormWriteMode mode = NormWriteMode.Upsert
    ) =>
        InsertSongsAsync(
            songs,
            mode == NormWriteMode.FillOnly
                ? "ON CONFLICT (id) DO NOTHING"
                : $"""
                    ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name, slug = EXCLUDED.slug, kind = EXCLUDED.kind,
                        original_artist = EXCLUDED.original_artist, author_type = EXCLUDED.author_type,
                        author_ref = EXCLUDED.author_ref, confidence = EXCLUDED.confidence,
                        run_uuid = EXCLUDED.run_uuid, updated_at = now()
                    WHERE {UpdateWhen(
                        mode,
                        "norm.songs",
                        "(norm.songs.name, norm.songs.kind, norm.songs.original_artist) IS DISTINCT FROM (EXCLUDED.name, EXCLUDED.kind, EXCLUDED.original_artist)"
                    )}
                    """
        );

    /// Songs this run just minted ids for (NormIds). No conflict clause, as for venues
    /// (CreateVenuesAsync): a taken id fails the write and the run, and a later attempt mints
    /// fresh ids, rather than renaming the song that holds the id.
    public Task<int> CreateSongsAsync(IReadOnlyList<SongRecord> songs) =>
        InsertSongsAsync(songs, onConflict: "");

    private async Task<int> InsertSongsAsync(IReadOnlyList<SongRecord> songs, string onConflict)
    {
        if (songs.Count == 0)
        {
            return 0;
        }

        var slugs = await AssignSlugs(songs);
        return await connection.ExecuteAsync(
            $"""
            INSERT INTO norm.songs (id, artist_uuid, name, slug, kind, original_artist,
                                  author_type, author_ref, confidence, run_uuid)
            SELECT x.id, x.artist, x.name, x.slug, x.kind, x.original, @AuthorType, @AuthorRef, x.confidence, @Run
            FROM unnest(@ids, @artists, @names, @slugs, @kinds, @originals, @confidences)
                 AS x(id, artist, name, slug, kind, original, confidence)
            {onConflict}
            """,
            new
            {
                AuthorType,
                AuthorRef,
                Run,
                ids = songs.Select(s => s.Id.Value).ToArray(),
                artists = songs.Select(s => s.ArtistUuid).ToArray(),
                names = songs.Select(s => s.Name).ToArray(),
                slugs = songs.Select(s => slugs[s.Id]).ToArray(),
                kinds = songs
                    .Select(s => s.Kind is { } kind ? NormalizationEnums.Format(kind) : null)
                    .ToArray(),
                originals = songs.Select(s => s.OriginalArtist).ToArray(),
                confidences = songs.Select(s => s.Confidence).ToArray(),
            },
            tx
        );
    }

    /// A song keeps the slug it has unless its name's slug changes; collisions within an
    /// artist get -2, -3 in id order.
    private async Task<Dictionary<SongId, string>> AssignSlugs(IReadOnlyList<SongRecord> songs)
    {
        var taken = (
            await connection.QueryAsync<(Guid Artist, SongId Song, string Slug)>(
                "SELECT artist_uuid, id, slug FROM norm.songs WHERE artist_uuid = ANY(@artists)",
                new { artists = songs.Select(s => s.ArtistUuid).Distinct().ToArray() },
                tx
            )
        ).ToList();
        var mine = songs.Select(s => s.Id).ToHashSet();
        var used = taken
            .Where(t => !mine.Contains(t.Song))
            .Select(t => (t.Artist, t.Slug))
            .ToHashSet();

        var slugs = new Dictionary<SongId, string>();
        foreach (var song in songs.OrderBy(s => s.Id))
        {
            var slug = TitleNormalizer.Slug(song.Name);
            for (var n = 2; !used.Add((song.ArtistUuid, slug)); n++)
            {
                slug = $"{TitleNormalizer.Slug(song.Name)}-{n}";
            }

            slugs[song.Id] = slug;
        }

        return slugs;
    }

    public async Task<int> WriteAliasesAsync(
        IReadOnlyList<AliasRecord> aliases,
        NormWriteMode mode = NormWriteMode.Upsert
    )
    {
        var rows = aliases
            .Select(a => (a, Normalized: TitleNormalizer.Normalize(a.Alias)))
            .Where(a => a.Normalized.Length > 0)
            .DistinctBy(a => (a.a.ArtistUuid, a.Normalized))
            .ToList();
        if (rows.Count == 0)
        {
            return 0;
        }

        return await connection.ExecuteAsync(
            $"""
            INSERT INTO norm.song_aliases (artist_uuid, normalized, alias, song_id, author_type, author_ref, confidence, run_uuid)
            SELECT x.artist, x.normalized, x.alias, x.song, @AuthorType, @AuthorRef, x.confidence, @Run
            FROM unnest(@artists, @normalized, @aliases, @songs, @confidences) AS x(artist, normalized, alias, song, confidence)
            ON CONFLICT (artist_uuid, normalized) DO {(mode == NormWriteMode.FillOnly ? "NOTHING" : $"""
                UPDATE SET song_id = EXCLUDED.song_id, author_type = EXCLUDED.author_type,
                    author_ref = EXCLUDED.author_ref, confidence = EXCLUDED.confidence,
                    run_uuid = EXCLUDED.run_uuid, updated_at = now()
                WHERE {UpdateWhen(mode, "norm.song_aliases", "norm.song_aliases.song_id IS DISTINCT FROM EXCLUDED.song_id")}
                """)}
            """,
            new
            {
                AuthorType,
                AuthorRef,
                Run,
                artists = rows.Select(r => r.a.ArtistUuid).ToArray(),
                normalized = rows.Select(r => r.Normalized).ToArray(),
                aliases = rows.Select(r => r.a.Alias.Trim()).ToArray(),
                songs = rows.Select(r => r.a.SongId.Value).ToArray(),
                confidences = rows.Select(r => r.a.Confidence).ToArray(),
            },
            tx
        );
    }

    /// Opens review items. A title already open keeps its one item: what a write leaves empty
    /// stays as it was, a machine refreshes only its own item, and a person writing to an item
    /// (a note) takes it over.
    public async Task<int> WriteReviewItemsAsync(IReadOnlyList<ReviewRecord> items)
    {
        if (items.Count == 0)
        {
            return 0;
        }

        var written = 0;
        foreach (var subject in items.GroupBy(i => i.Subject))
        {
            written += await WriteReviewItemsAsync(subject.Key, subject.ToList());
        }

        return written;
    }

    // Artist labels are unique across the entire review history. A scan updates only open items.
    private async Task<int> WriteReviewItemsAsync(string subject, IReadOnlyList<ReviewRecord> items)
    {
        var rows = items.DistinctBy(i => (i.ArtistUuid, i.Key ?? i.Title)).ToList();
        var conflict = subject switch
        {
            ReviewSubjects.Artist => "(key) WHERE subject = 'artist'",
            ReviewSubjects.Song =>
                "(artist_uuid, key) WHERE subject = 'song' AND resolved_at IS NULL AND key IS NOT NULL",
            ReviewSubjects.Venue =>
                "(key) WHERE subject = 'venue' AND resolved_at IS NULL AND key IS NOT NULL",
            _ => throw new ArgumentOutOfRangeException(nameof(subject)),
        };
        var openArtist =
            subject == ReviewSubjects.Artist ? "AND norm.review_items.resolved_at IS NULL" : "";
        // A scan changes evidence without claiming authorship of the attached model proposal.
        var scanUpdatingEvidence =
            subject == ReviewSubjects.Artist
                ? "norm.review_items.proposal IS NOT NULL AND EXCLUDED.proposal IS NULL"
                : "false";
        return await connection.ExecuteAsync(
            $"""
            INSERT INTO norm.review_items (uuid, subject, artist_uuid, key, track_uuid, song_id, venue_id, title,
                                           note, proposal, shows, author_type, author_ref, confidence, run_uuid,
                                           question, refs)
            SELECT x.uuid, x.subject, x.artist, x.key, x.track, x.song, x.venue, x.title, x.note, x.proposal, x.shows,
                   @AuthorType, @AuthorRef, x.confidence, @Run, x.question, x.refs::jsonb
            FROM unnest(@uuids, @subjects, @artists, @keys, @tracks, @songs, @venues, @titles, @notes, @proposals,
                        @shows, @confidences, @questions, @refs)
                 AS x(uuid, subject, artist, key, track, song, venue, title, note, proposal, shows, confidence,
                      question, refs)
            ON CONFLICT {conflict} DO UPDATE
                SET title = EXCLUDED.title, refs = EXCLUDED.refs,
                    proposal = coalesce(EXCLUDED.proposal, norm.review_items.proposal),
                    confidence = coalesce(EXCLUDED.confidence, norm.review_items.confidence),
                    shows = coalesce(EXCLUDED.shows, norm.review_items.shows),
                    note = coalesce(EXCLUDED.note, norm.review_items.note),
                    author_type = CASE WHEN {scanUpdatingEvidence} THEN norm.review_items.author_type ELSE EXCLUDED.author_type END,
                    author_ref = CASE WHEN {scanUpdatingEvidence} THEN norm.review_items.author_ref ELSE EXCLUDED.author_ref END,
                    run_uuid = CASE WHEN {scanUpdatingEvidence} THEN norm.review_items.run_uuid ELSE EXCLUDED.run_uuid END,
                    updated_at = clock_timestamp()
                WHERE {UpdateWhen(
                    NormWriteMode.Upsert,
                    "norm.review_items",
                    "(norm.review_items.title, norm.review_items.refs, norm.review_items.proposal, norm.review_items.confidence, norm.review_items.shows, norm.review_items.note) IS DISTINCT FROM (EXCLUDED.title, EXCLUDED.refs, coalesce(EXCLUDED.proposal, norm.review_items.proposal), coalesce(EXCLUDED.confidence, norm.review_items.confidence), coalesce(EXCLUDED.shows, norm.review_items.shows), coalesce(EXCLUDED.note, norm.review_items.note))"
                )} {openArtist}
            """,
            new
            {
                AuthorType,
                AuthorRef,
                Run,
                uuids = rows.Select(_ => Guid.CreateVersion7()).ToArray(),
                subjects = rows.Select(r => r.Subject).ToArray(),
                artists = rows.Select(r => r.ArtistUuid).ToArray(),
                venues = rows.Select(r => r.VenueId?.Value).ToArray(),
                keys = rows.Select(r => r.Key).ToArray(),
                tracks = rows.Select(r => r.TrackUuid).ToArray(),
                songs = rows.Select(r => r.SongId?.Value).ToArray(),
                titles = rows.Select(r => r.Title).ToArray(),
                notes = rows.Select(r => r.Note).ToArray(),
                proposals = rows.Select(r => r.Proposal).ToArray(),
                shows = rows.Select(r => r.Shows).ToArray(),
                confidences = rows.Select(r => r.Confidence).ToArray(),
                questions = rows.Select(r => r.Question).ToArray(),
                refs = rows.Select(r =>
                        (r.Refs ?? new System.Text.Json.Nodes.JsonObject()).ToJsonString()
                    )
                    .ToArray(),
            },
            tx
        );
    }

    /// A person's answer to an open item, for code to apply ({"action": "merge", ...}): the
    /// item is resolved with it, its action as the resolution. Only a person answers.
    public async Task AnswerReviewItemAsync(Guid item, System.Text.Json.Nodes.JsonObject answer)
    {
        if (!Human)
        {
            throw new InvalidOperationException("Only a person answers a review item");
        }

        var action = (string?)answer["action"];
        if (string.IsNullOrWhiteSpace(action))
        {
            throw new ArgumentException("An answer names its action", nameof(answer));
        }

        var answered = await connection.ExecuteAsync(
            """
            UPDATE norm.review_items SET answer = @answer::jsonb, resolution = @action, resolved_at = now(),
                resolved_by = @AuthorRef, author_type = @AuthorType, author_ref = @AuthorRef, run_uuid = @Run,
                updated_at = now()
            WHERE uuid = @item AND resolved_at IS NULL
            """,
            new
            {
                item,
                answer = answer.ToJsonString(),
                action,
                AuthorType,
                AuthorRef,
                Run,
            },
            tx
        );
        if (answered == 0)
        {
            throw new InvalidOperationException($"No open review item {item}");
        }
    }

    /// Closes the open items about these titles. A machine closes only machines' items: a
    /// person's question stays until a person answers it.
    public Task<int> CloseReviewItemsAsync(
        Guid artistUuid,
        IReadOnlyCollection<string> keys,
        string resolution
    ) =>
        connection.ExecuteAsync(
            $"""
            UPDATE norm.review_items SET resolved_at = now(), resolved_by = @AuthorRef, resolution = @resolution,
                author_type = @AuthorType, author_ref = @AuthorRef, run_uuid = @Run, updated_at = now()
            WHERE subject = 'song' AND artist_uuid = @artistUuid AND resolved_at IS NULL AND key = ANY(@keys)
              {(Human ? "" : "AND author_type NOT IN ('user', 'moderator')")}
            """,
            new
            {
                artistUuid,
                keys = keys.ToArray(),
                resolution,
                AuthorType,
                AuthorRef,
                Run,
            },
            tx
        );

    /// Removes one alias. A machine can't remove a person's (the trigger refuses it), so it
    /// skips them. The tracks that rested on it are cleared by the next match.
    public Task<int> DeleteAliasAsync(Guid artistUuid, string alias) =>
        connection.ExecuteAsync(
            $"""
            DELETE FROM norm.song_aliases
            WHERE artist_uuid = @artistUuid AND normalized = @normalized
              {(Human ? "" : "AND author_type NOT IN ('user', 'moderator')")}
            """,
            new { artistUuid, normalized = TitleNormalizer.Normalize(alias) },
            tx
        );

    public async Task<int> WriteEvidenceAsync(
        IReadOnlyList<EvidenceRecord> evidence,
        NormWriteMode mode = NormWriteMode.Upsert
    )
    {
        if (evidence.Count == 0)
        {
            return 0;
        }

        return await connection.ExecuteAsync(
            $"""
            INSERT INTO norm.song_evidence (setlist_song_uuid, song_id, author_type, author_ref, confidence, run_uuid)
            SELECT x.setlist_song, x.song, @AuthorType, @AuthorRef, x.confidence, @Run
            FROM unnest(@setlistSongs, @songs, @confidences) AS x(setlist_song, song, confidence)
            ON CONFLICT (setlist_song_uuid) DO {(mode == NormWriteMode.FillOnly ? "NOTHING" : $"""
                UPDATE SET song_id = EXCLUDED.song_id, author_type = EXCLUDED.author_type,
                    author_ref = EXCLUDED.author_ref, confidence = EXCLUDED.confidence,
                    run_uuid = EXCLUDED.run_uuid, updated_at = now()
                WHERE {UpdateWhen(mode, "norm.song_evidence", "norm.song_evidence.song_id IS DISTINCT FROM EXCLUDED.song_id")}
                """)}
            """,
            new
            {
                AuthorType,
                AuthorRef,
                Run,
                setlistSongs = evidence.Select(e => e.SetlistSongUuid).ToArray(),
                songs = evidence.Select(e => e.SongId.Value).ToArray(),
                confidences = evidence.Select(e => e.Confidence).ToArray(),
            },
            tx
        );
    }

    /// Replaces each listed track's parts and returns how many tracks changed. A track a
    /// person set is left alone by machines; in fill-only mode only tracks with no parts yet
    /// (or an open medley's) are written.
    public Task<int> WriteTrackSongsAsync(
        IReadOnlyList<TrackPartRecord> parts,
        NormWriteMode mode = NormWriteMode.Upsert
    ) => WriteTrackPartsAsync(parts, mode, replaceTrack: true);

    /// A reviewed alias can fill one gap in an existing medley. Leave the
    /// other rows in place, including later songs and their original authors.
    internal async Task<int> FillTrackPartsAsync(IReadOnlyList<TrackPartRecord> parts)
    {
        if (parts.Count == 0)
        {
            return 0;
        }

        // norm.log_change skips derived rows. A one-time import must restore
        // the exact open parts it filled without rerunning a newer matcher.
        var tracks = parts.Select(p => p.TrackUuid).Distinct().ToArray();
        await connection.ExecuteAsync(
            """
            CREATE TEMP TABLE alias_prior_parts ON COMMIT DROP AS
            SELECT track_uuid, part, to_jsonb(t) AS prior
            FROM norm.track_songs t WHERE track_uuid=ANY(@tracks) FOR UPDATE
            """,
            new { tracks },
            tx
        );

        var changed = await WriteTrackPartsAsync(
            parts,
            NormWriteMode.FillOnly,
            replaceTrack: false
        );
        var logged = await connection.ExecuteAsync(
            """
            INSERT INTO norm.changes(table_name,row_key,op,before,after,author_type,author_ref,run_uuid)
            SELECT 'track_songs',jsonb_build_object('track_uuid',t.track_uuid,'part',t.part),
                   CASE WHEN p.prior IS NULL THEN 'insert' ELSE 'update' END,
                   p.prior,to_jsonb(t),t.author_type,t.author_ref,t.run_uuid
            FROM norm.track_songs t LEFT JOIN pg_temp.alias_prior_parts p USING(track_uuid,part)
            WHERE t.track_uuid=ANY(@tracks) AND t.run_uuid=@Run
              AND t.basis <> 'ruling' AND coalesce(p.prior->>'basis','open') <> 'ruling'
            """,
            new { tracks, Run },
            tx
        );
        if (logged != parts.Count)
        {
            throw new InvalidOperationException(
                "Alias fills changed during import. Retry from a fresh preview."
            );
        }
        return changed;
    }

    private async Task<int> WriteTrackPartsAsync(
        IReadOnlyList<TrackPartRecord> parts,
        NormWriteMode mode,
        bool replaceTrack
    )
    {
        if (parts.Count == 0)
        {
            return 0;
        }

        var tracks = parts.Select(p => p.TrackUuid).Distinct().ToArray();
        var locked = (
            await connection.QueryAsync<Guid>(
                mode == NormWriteMode.FillOnly
                        // A track with an unresolved part is still open: filling it in is not
                        // changing a settled fact, unless a person wrote it.
                        ? """
                        SELECT track_uuid FROM norm.track_songs WHERE track_uuid = ANY(@tracks)
                        GROUP BY track_uuid
                        HAVING bool_and(resolved) OR bool_or(author_type IN ('user', 'moderator'))
                        """
                    : Human ? "SELECT NULL::uuid WHERE false"
                    : "SELECT DISTINCT track_uuid FROM norm.track_songs WHERE track_uuid = ANY(@tracks) AND author_type IN ('user', 'moderator')",
                new { tracks },
                tx
            )
        ).ToHashSet();
        var writable = parts.Where(p => !locked.Contains(p.TrackUuid)).ToList();
        if (writable.Count == 0)
        {
            return 0;
        }

        IEnumerable<Guid> removed = [];
        if (replaceTrack)
        {
            // Parts past a track's new last part go; the rest update only where they differ.
            removed = await connection.QueryAsync<Guid>(
                """
                DELETE FROM norm.track_songs t
                USING (SELECT track, max(part) AS last FROM unnest(@tracks, @partNumbers) AS x(track, part) GROUP BY track) n
                WHERE t.track_uuid = n.track AND t.part > n.last
                RETURNING t.track_uuid
                """,
                new
                {
                    tracks = writable.Select(p => p.TrackUuid).ToArray(),
                    partNumbers = writable.Select(p => p.Part).ToArray(),
                },
                tx
            );
        }

        var written = await connection.QueryAsync<Guid>(
            """
            INSERT INTO norm.track_songs (track_uuid, part, song_id, text, segue_after, qualifiers, notes, resolved,
                                        basis, author_type, author_ref, confidence, run_uuid)
            SELECT x.track, x.part, x.song, x.text, x.segue,
                   coalesce(string_to_array(nullif(x.qualifiers, ''), ','), '{}'),
                   coalesce(string_to_array(nullif(x.notes, ''), chr(31)), '{}'), x.resolved,
                   x.basis, @AuthorType, @AuthorRef, x.confidence, @Run
            FROM unnest(@tracks, @partNumbers, @songs, @texts, @segues, @qualifiers, @notes, @resolved, @bases, @confidences)
                 AS x(track, part, song, text, segue, qualifiers, notes, resolved, basis, confidence)
            ON CONFLICT (track_uuid, part) DO UPDATE SET song_id = EXCLUDED.song_id, text = EXCLUDED.text,
                segue_after = EXCLUDED.segue_after, qualifiers = EXCLUDED.qualifiers, notes = EXCLUDED.notes,
                resolved = EXCLUDED.resolved, basis = EXCLUDED.basis,
                author_type = EXCLUDED.author_type, author_ref = EXCLUDED.author_ref,
                confidence = EXCLUDED.confidence, run_uuid = EXCLUDED.run_uuid, updated_at = now()
            WHERE (@replaceTrack OR NOT norm.track_songs.resolved)
              AND (norm.track_songs.song_id, norm.track_songs.text, norm.track_songs.segue_after, norm.track_songs.qualifiers,
                   norm.track_songs.notes, norm.track_songs.resolved, norm.track_songs.basis)
                  IS DISTINCT FROM (EXCLUDED.song_id, EXCLUDED.text, EXCLUDED.segue_after, EXCLUDED.qualifiers,
                   EXCLUDED.notes, EXCLUDED.resolved, EXCLUDED.basis)
            RETURNING track_uuid
            """,
            new
            {
                replaceTrack,
                AuthorType,
                AuthorRef,
                Run,
                tracks = writable.Select(p => p.TrackUuid).ToArray(),
                partNumbers = writable.Select(p => p.Part).ToArray(),
                songs = writable.Select(p => p.SongId?.Value).ToArray(),
                texts = writable.Select(p => p.Text).ToArray(),
                resolved = writable.Select(p => p.Resolved).ToArray(),
                segues = writable.Select(p => p.SegueAfter).ToArray(),
                // Joined: a text[][] parameter must be rectangular. Notes are free text, so
                // they join on the unit separator.
                qualifiers = writable
                    .Select(p =>
                        string.Join(',', (p.Qualifiers ?? []).Select(NormalizationEnums.Format))
                    )
                    .ToArray(),
                notes = writable.Select(p => string.Join('\u001f', p.Notes ?? [])).ToArray(),
                bases = writable.Select(p => p.Basis).ToArray(),
                confidences = writable.Select(p => p.Confidence).ToArray(),
            },
            tx
        );
        var changed = removed.Concat(written).ToHashSet();
        tracksTouched.UnionWith(changed);
        return changed.Count;
    }
}
