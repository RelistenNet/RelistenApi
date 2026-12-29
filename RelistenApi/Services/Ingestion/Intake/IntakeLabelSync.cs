using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging;
using Relisten.Api.Models;
using Relisten.Data;
using Relisten.Normalization.Artists;
using Relisten.Services.Indexing;
using Relisten.Vendor.ArchiveOrg;

namespace Relisten.Ingestion.Intake;

public sealed record IntakeSyncResult(int ArtistsCreated, int LabelsAdded, int LabelsRemoved);

/// <summary>Materializes moderator decisions for the ordinary Archive refresh.</summary>
public sealed partial class IntakeLabelSync(
    DbService db,
    CatalogImportTransaction transactions,
    ArtistService artists,
    ILogger<IntakeLabelSync> log
)
{
    private const string Collection = ArchiveItemScrapeClient.TapersSection;

    public Task<IntakeSyncResult> RunAsync(
        DateTimeOffset deadline,
        CancellationToken token,
        IReadOnlyDictionary<string, string[]>? observedCreators = null
    ) =>
        transactions.RunCollectionPageAsync(
            deadline,
            token,
            () => ReconcileAsync(token, observedCreators)
        );

    private async Task<IntakeSyncResult> ReconcileAsync(
        CancellationToken token,
        IReadOnlyDictionary<string, string[]>? observedCreators
    )
    {
        // Discovery and sync take the same transaction lock before reading the slug set.
        var state = await LoadStateAsync(token);
        var created = 0;
        var added = 0;
        var retained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var decision in state.Decisions)
        {
            token.ThrowIfCancellationRequested();
            if (ExistingMappingMatchesDecision(decision, state))
            {
                retained.Add(decision.Label);
                continue;
            }

            var (artist, newArtist) = await ResolveArtistAsync(decision, state);
            if (artist == null)
            {
                continue;
            }

            created += newArtist ? 1 : 0;
            await EnsureMappingAsync(artist, token);
            var creators = decision
                .Creators.Union(
                    observedCreators?.GetValueOrDefault(decision.Label) ?? [],
                    StringComparer.Ordinal
                )
                .ToArray();
            if (await SaveLabelAsync(decision, artist.Id, creators, token) == 1)
            {
                retained.Add(decision.Label);
                added++;
            }
        }

        var removed = await RemoveLabelsAsync(
            state.Labels.Keys.Where(label => !retained.Contains(label)).ToArray(),
            token
        );
        return new(created, added, removed);
    }

    // Once materialized, the same decision owns the same intake mapping. Finding a separate
    // artist with its own collection does not revoke that decision on a later sync.
    private static bool ExistingMappingMatchesDecision(Decision decision, SyncState state) =>
        state.Labels.TryGetValue(decision.Label, out var current)
        && current.Decision == decision.Uuid
        && state.ArtistsById.TryGetValue(current.ArtistId, out var artist)
        && artist.Mapping == Collection
        && (decision.ArtistUuid == null || decision.ArtistUuid == artist.Uuid);

    private async Task<(ArtistTarget? Artist, bool Created)> ResolveArtistAsync(
        Decision decision,
        SyncState state
    )
    {
        if (decision.ArtistUuid is { } uuid)
        {
            if (!state.Artists.TryGetValue(uuid, out var artist) || artist.HasNativeMapping)
            {
                log.LogWarning(
                    "Archive intake decision {Decision} targets a missing artist or an artist with its own collection",
                    decision.Uuid
                );
                return (null, false);
            }
            return (artist, false);
        }

        var name = decision.NewArtistName!;
        var key = ArtistLabel.Normalize([name]);
        if (state.NativeArtistNames.Contains(key))
        {
            // A native artist may have appeared after the moderator approved the name.
            log.LogWarning(
                "Archive intake decision {Decision} names an artist with its own collection",
                decision.Uuid
            );
            return (null, false);
        }

        if (state.CreatedArtists.TryGetValue(key, out var previous))
        {
            return (previous, false);
        }

        var slug =
            ArchiveOrgArtistIndexer.AllocateSlug(name, state.Slugs)
            ?? ArchiveOrgArtistIndexer.AllocateSlug(
                SlugForNameWithoutAvailableAsciiSlug(key),
                state.Slugs
            );
        if (slug == null)
        {
            log.LogWarning(
                "Archive intake decision {Decision} could not allocate an artist slug",
                decision.Uuid
            );
            return (null, false);
        }

        var created = await artists.Save(
            new SlimArtistWithFeatures
            {
                name = name,
                slug = slug,
                musicbrainz_id = string.Empty,
                featured = (int)ArtistFeaturedFlags.AutoCreated,
                features = ArchiveOrgArtistDefaults.ArchiveOrgDefaultFeatures(),
            }
        );
        var target = new ArtistTarget(
            created.id,
            created.uuid,
            created.slug,
            null,
            false,
            created.name,
            true
        );
        state.Slugs.Add(slug);
        state.CreatedArtists.Add(key, target);
        return (target, true);
    }

    private Task EnsureMappingAsync(ArtistTarget artist, CancellationToken token) =>
        db.WithWriteConnection(connection =>
            connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO artists_upstream_sources (artist_id, upstream_source_id, upstream_identifier)
                    VALUES (@id, 1, @Collection)
                    ON CONFLICT (upstream_source_id, artist_id) DO NOTHING;

                    -- Existing artists keep their provider settings, but clients need the
                    -- source picker once Archive can supply another recording of a show.
                    UPDATE features SET multiple_sources = true
                    WHERE artist_id = @id AND NOT multiple_sources
                    """,
                    new { artist.Id, Collection },
                    cancellationToken: token
                )
            )
        );

    // Keep the ordinary discovery slug when it is available. Some performer names
    // contain only characters its ASCII slugifier removes, so give those a stable base.
    private static string SlugForNameWithoutAvailableAsciiSlug(string key) =>
        "archive-artist-"
        + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 8));

    private Task<int> SaveLabelAsync(
        Decision decision,
        int artistId,
        string[] creators,
        CancellationToken token
    ) =>
        db.WithWriteConnection(connection =>
            connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO intake_labels (normalized_label, artist_id, decision_uuid, creators)
                    SELECT @Label, @artistId, @Uuid, @Creators
                    WHERE EXISTS (
                        SELECT 1 FROM artists_upstream_sources
                        WHERE artist_id = @artistId AND upstream_source_id = 1 AND upstream_identifier = @Collection
                    )
                    ON CONFLICT (normalized_label) DO UPDATE
                        SET artist_id = EXCLUDED.artist_id, decision_uuid = EXCLUDED.decision_uuid,
                            creators = ARRAY(SELECT DISTINCT creator
                                FROM unnest(intake_labels.creators || EXCLUDED.creators) AS t(creator) ORDER BY creator)
                    """,
                    new
                    {
                        decision.Label,
                        artistId,
                        decision.Uuid,
                        creators,
                        Collection,
                    },
                    cancellationToken: token
                )
            )
        );

    private Task<int> RemoveLabelsAsync(string[] labels, CancellationToken token) =>
        db.WithWriteConnection(connection =>
            connection.ExecuteAsync(
                new CommandDefinition(
                    "DELETE FROM intake_labels WHERE normalized_label = ANY(@labels)",
                    new { labels },
                    cancellationToken: token
                )
            )
        );

    private Task<SyncState> LoadStateAsync(CancellationToken token) =>
        db.WithWriteConnection(async connection =>
        {
            using var rows = await connection.QueryMultipleAsync(
                new CommandDefinition(
                    """
                    SELECT a.id, a.uuid, a.slug, m.upstream_identifier AS mapping,
                           m.artist_id IS NOT NULL AND m.upstream_identifier IS DISTINCT FROM @Collection AS hasNativeMapping,
                           a.name, NOT a.predates_long_tail AS canReuseByName
                    FROM artists a
                    LEFT JOIN artists_upstream_sources m ON m.artist_id = a.id AND m.upstream_source_id = 1
                    ORDER BY a.id;

                    SELECT d.uuid, d.normalized_label AS label, d.artist_uuid AS artistUuid,
                           d.new_artist_name AS newArtistName,
                           ARRAY(SELECT jsonb_array_elements_text(
                               CASE WHEN jsonb_typeof(r.refs->'creators') = 'array' THEN r.refs->'creators' ELSE '[]'::jsonb END
                           )) AS creators
                    FROM norm.artist_label_decisions d JOIN norm.review_items r ON r.uuid = d.review_item_uuid
                    WHERE d.ended_at IS NULL AND d.action IN ('artist', 'new_artist')
                    ORDER BY d.created_at, d.normalized_label;

                    SELECT l.normalized_label AS label, l.artist_id AS artistId, l.decision_uuid AS decision,
                           d.new_artist_name AS newArtistName
                    FROM intake_labels l LEFT JOIN norm.artist_label_decisions d ON d.uuid = l.decision_uuid
                    ORDER BY d.created_at, l.normalized_label;
                    """,
                    new { Collection },
                    cancellationToken: token
                )
            );

            var artistRows = (await rows.ReadAsync<ArtistTarget>()).ToArray();
            var decisions = (await rows.ReadAsync<Decision>()).ToArray();
            var labels = (await rows.ReadAsync<CurrentLabel>()).ToDictionary(
                row => row.Label,
                StringComparer.Ordinal
            );
            var byId = artistRows.ToDictionary(artist => artist.Id);
            var created = new Dictionary<string, ArtistTarget>(StringComparer.Ordinal);
            foreach (var label in labels.Values)
            {
                if (
                    label.NewArtistName != null
                    && byId.TryGetValue(label.ArtistId, out var artist)
                    && !artist.HasNativeMapping
                )
                {
                    created.TryAdd(ArtistLabel.Normalize([label.NewArtistName]), artist);
                }
            }

            // Ending the last label leaves the artist and its intake mapping available
            // if a moderator later approves the same artist name again. Admin may
            // have changed featured since creation. Only consider post-launch
            // artists with the intake mapping, regardless of directory placement.
            foreach (
                var artist in artistRows.Where(artist =>
                    artist.Mapping == Collection && artist.CanReuseByName
                )
            )
            {
                created.TryAdd(ArtistLabel.Normalize([artist.Name]), artist);
            }

            return new SyncState(
                artistRows.ToDictionary(artist => artist.Uuid),
                byId,
                artistRows
                    .Select(artist => artist.Slug)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                artistRows
                    .Where(artist => artist.HasNativeMapping)
                    .Select(artist => ArtistLabel.Normalize([artist.Name]))
                    .ToHashSet(StringComparer.Ordinal),
                decisions,
                labels,
                created
            );
        });

    private sealed record ArtistTarget(
        int Id,
        Guid Uuid,
        string Slug,
        string? Mapping,
        bool HasNativeMapping,
        string Name,
        bool CanReuseByName
    );

    private sealed class Decision
    {
        public Guid Uuid { get; init; }
        public string Label { get; init; } = null!;
        public Guid? ArtistUuid { get; init; }
        public string? NewArtistName { get; init; }
        public string[] Creators { get; init; } = [];
    }

    private sealed record CurrentLabel(
        string Label,
        int ArtistId,
        Guid Decision,
        string? NewArtistName
    );

    private sealed record SyncState(
        Dictionary<Guid, ArtistTarget> Artists,
        Dictionary<int, ArtistTarget> ArtistsById,
        HashSet<string> Slugs,
        HashSet<string> NativeArtistNames,
        Decision[] Decisions,
        Dictionary<string, CurrentLabel> Labels,
        Dictionary<string, ArtistTarget> CreatedArtists
    );
}
