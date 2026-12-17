using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Relisten.Normalization.Artists;

namespace Relisten.Ingestion.Intake;

public sealed record AssignmentResult(
    int DecisionsChanged,
    int NotImported,
    int AlreadyImported,
    string[] RequiresMove
);

public sealed partial class IntakeLabelSync
{
    /// <summary>Resolve reviewed credits under the same artist creation lock as label sync.
    /// The catalog and the decision history commit together. Existing recordings stay put.</summary>
    public Task<AssignmentResult> AssignAsync(
        IReadOnlyList<ReviewedArtistLabel> rows,
        string moderator,
        CancellationToken token
    )
    {
        if (
            rows.Count == 0
            || string.IsNullOrWhiteSpace(moderator)
            || ArtistLabelText.RemoveEmail(moderator) != moderator
        )
        {
            throw new InvalidImportRequest("Expected reviewed items and a moderator name.");
        }
        return transactions.RunCollectionPageAsync(
            DateTimeOffset.UtcNow.AddMinutes(5),
            token,
            async () =>
            {
                var credits = await ResolveCreditsAsync(rows, token);
                return await SaveCreditsAsync(credits, moderator, token);
            }
        );
    }

    private async Task<List<ItemCredit>> ResolveCreditsAsync(
        IReadOnlyList<ReviewedArtistLabel> rows,
        CancellationToken token
    )
    {
        var state = await LoadStateAsync(token);
        var bySlug = state.Artists.Values.ToLookup(a => a.Slug, StringComparer.Ordinal);
        var credits = new List<ItemCredit>(rows.Count);

        // The first identifier for each performer determines slug allocation order.
        var ordered = rows.OrderBy(r => r.ArchiveIdentifier, StringComparer.Ordinal);
        foreach (var performer in ordered.GroupBy(PerformerKey))
        {
            token.ThrowIfCancellationRequested();
            var artist = await ResolveCreditAsync(performer.First(), state, bySlug);
            if (artist.Mapping == null)
            {
                await EnsureMappingAsync(artist, token);
            }

            foreach (var row in performer)
            {
                credits.Add(
                    new ItemCredit(
                        row.ArchiveIdentifier!,
                        artist.Uuid,
                        row.NewArtistName,
                        row.AuthorRef,
                        ArtistLabelText.RemoveEmail(row.Reason) ?? ""
                    )
                );
            }
        }

        return credits;
    }

    private static (string? Slug, string? Name) PerformerKey(ReviewedArtistLabel row)
    {
        var id = row.ArchiveIdentifier;
        if (
            string.IsNullOrWhiteSpace(id)
            || id.Any(char.IsWhiteSpace)
            || ArtistLabelText.RemoveEmail(id) != id
            || string.IsNullOrWhiteSpace(row.AuthorRef)
            || ArtistLabelText.RemoveEmail(row.AuthorRef) != row.AuthorRef
            || (row.ArtistSlug == null) == (row.NewArtistName == null)
        )
        {
            throw new InvalidImportRequest(
                "Specify one Archive identifier and either --artist or --new-artist."
            );
        }

        if (row.NewArtistName is not { } name)
        {
            return (row.ArtistSlug, null);
        }
        if (ArtistLabelText.RemoveEmail(name) != name)
        {
            throw new InvalidImportRequest("Invalid performer name.");
        }

        return (null, ArtistLabel.Normalize([name]));
    }

    private async Task<ArtistTarget> ResolveCreditAsync(
        ReviewedArtistLabel row,
        SyncState state,
        ILookup<string, ArtistTarget> bySlug
    )
    {
        var id = row.ArchiveIdentifier;
        ArtistTarget? artist;
        if (row.ArtistSlug is { } slug)
        {
            var matches = bySlug[slug].ToArray();
            if (matches.Length != 1)
            {
                throw new InvalidImportRequest(
                    $"Expected one artist with slug {slug} for {id}, found {matches.Length}."
                );
            }
            artist = matches[0];
        }
        else
        {
            (artist, _) = await ResolveArtistAsync(
                new Decision { NewArtistName = row.NewArtistName },
                state
            );
        }

        if (artist == null)
        {
            throw new InvalidImportRequest(
                $"Unresolved artist for {id}. Use an existing artist slug for a native Archive artist."
            );
        }

        return artist;
    }

    private sealed record ItemCredit(
        string Identifier,
        Guid Artist,
        string? Name,
        string Reviewer,
        string Reason
    );

    private Task<AssignmentResult> SaveCreditsAsync(
        List<ItemCredit> credits,
        string moderator,
        CancellationToken token
    ) =>
        db.WithWriteConnection(async connection =>
        {
            var run = Guid.CreateVersion7();
            var ids = credits.Select(c => c.Identifier).ToArray();
            // Lock before taking the decision snapshot. Import activities lock one ID at a time.
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    SELECT pg_advisory_xact_lock(hashtextextended(id,4821)) FROM unnest(@ids) id ORDER BY id;
                    INSERT INTO norm.runs(uuid,author_type,author_ref,note)
                    VALUES (@run,'moderator',@moderator,'Review Archive recording credits');
                    SELECT set_config('norm.author_type','moderator',true),
                           set_config('norm.author_ref',@moderator,true),
                           set_config('norm.run_uuid',@run::text,true);
                    """,
                    new
                    {
                        ids,
                        moderator,
                        run,
                    },
                    cancellationToken: token
                )
            );
            var owners = await ReadOwnersAsync(connection, ids, token);
            var changed = await connection.QuerySingleAsync<int>(
                new CommandDefinition(
                    """
                    WITH incoming AS (
                        SELECT * FROM unnest(@ids,@artists,@names,@reviewers,@reasons) AS t(identifier,artist,name,reviewer,reason)
                    ), changed AS (
                        SELECT i.* FROM incoming i LEFT JOIN norm.archive_item_decisions d
                        ON d.archive_identifier=i.identifier AND d.ended_at IS NULL
                        WHERE (d.artist_uuid,d.new_artist_name,d.reviewer_ref,d.reason)
                           IS DISTINCT FROM (i.artist,i.name,i.reviewer,i.reason)
                    ), ended AS (
                        UPDATE norm.archive_item_decisions SET ended_at=now()
                        WHERE ended_at IS NULL AND archive_identifier IN (SELECT identifier FROM changed)
                        RETURNING uuid
                    ), added AS (
                        INSERT INTO norm.archive_item_decisions
                            (uuid,archive_identifier,artist_uuid,new_artist_name,reviewer_ref,reason,author_type,author_ref,run_uuid)
                        SELECT gen_random_uuid(),identifier,artist,name,reviewer,reason,'moderator',@moderator,@run
                        FROM changed CROSS JOIN (SELECT count(*) FROM ended) previous
                        RETURNING uuid
                    )
                    SELECT count(*)::int FROM added
                    """,
                    new
                    {
                        ids,
                        run,
                        moderator,
                        artists = credits.Select(c => c.Artist).ToArray(),
                        names = credits.Select(c => c.Name).ToArray(),
                        reviewers = credits.Select(c => c.Reviewer).ToArray(),
                        reasons = credits.Select(c => c.Reason).ToArray(),
                    },
                    cancellationToken: token
                )
            );
            await connection.ExecuteAsync(
                "UPDATE norm.runs SET finished_at=clock_timestamp() WHERE uuid=@run",
                new { run }
            );

            var absent = credits.Count(c => !owners.Contains(c.Identifier));
            var moves = credits
                .Where(c =>
                    owners.Contains(c.Identifier) && !owners[c.Identifier].Contains(c.Artist)
                )
                .Select(c => c.Identifier)
                .Order(StringComparer.Ordinal)
                .ToArray();
            return new AssignmentResult(
                changed,
                absent,
                credits.Count - absent - moves.Length,
                moves
            );
        });

    private static async Task<ILookup<string, Guid>> ReadOwnersAsync(
        IDbConnection connection,
        string[] ids,
        CancellationToken token
    )
    {
        // A reviewed credit can precede a separate catalog move. Report the
        // actual owners even on a retry where no decision changes.
        return (
            await connection.QueryAsync<(string Identifier, Guid Artist)>(
                new CommandDefinition(
                    """
                    SELECT s.upstream_identifier, a.uuid FROM sources s
                    JOIN artists a ON a.id = s.artist_id
                    WHERE s.upstream_identifier = ANY(@ids)
                    """,
                    new { ids },
                    cancellationToken: token
                )
            )
        ).ToLookup(row => row.Identifier, row => row.Artist);
    }
}
