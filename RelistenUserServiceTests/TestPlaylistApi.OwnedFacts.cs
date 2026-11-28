using System.Data.Common;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;
using Relisten.Accounts.Contracts.Identifiers;
using Relisten.Accounts.Contracts.Library;
using Relisten.Accounts.Contracts.Playlists;
using Relisten.Identifiers;
using RelistenUserService.Persistence;
using RelistenUserService.Playlists;

namespace RelistenUserServiceTests;

public sealed partial class TestPlaylistApi
{
    [Test]
    public async Task Owned_summaries_carry_catalog_facts_for_every_playlist_the_owner_has()
    {
        var major = await SeedArtistAsync(300, 200);
        var minor = await SeedArtistAsync(100);
        // One track, like the minor artist: the artist UUID breaks the tie.
        var tied = await SeedArtistAsync(50);
        var unknownTrack = new TrackId(Guid.NewGuid()).ToString();
        var before = await ReadResponse<FavoriteLibrarySnapshot>(
            HttpMethod.Get,
            "/v1/library/snapshot"
        );

        // The minor artist's track comes first, so order by count is not entry order.
        var published = PlaylistOf(
            minor.Tracks[0],
            tied.Tracks[0],
            major.Tracks[0],
            major.Tracks[1]
        );
        var personal = PlaylistOf(major.Tracks[0]);
        var archived = PlaylistOf(minor.Tracks[0], unknownTrack);
        var missing = PlaylistOf(unknownTrack, unknownTrack);
        foreach (var request in new[] { published, personal, archived, missing })
        {
            (await Send(HttpMethod.Post, "/v1/playlists", request))
                .StatusCode.Should()
                .Be(HttpStatusCode.Created);
        }
        await Publish(published.PlaylistId);
        (
            await Send(
                HttpMethod.Put,
                $"/v1/playlists/{archived.PlaylistId}/archive-state",
                new ArchivePlaylistRequest(1, CommandId.New(), true)
            )
        )
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);

        var majorId = new ArtistId(major.Uuid).ToString();
        var minorId = new ArtistId(minor.Uuid).ToString();
        // PostgreSQL orders UUIDs by their bytes, which is their lowercase text order.
        var tiedPair = new[] { minor.Uuid, tied.Uuid }
            .OrderBy(uuid => uuid.ToString(), StringComparer.Ordinal)
            .Select(uuid => new ArtistId(uuid).ToString())
            .ToArray();
        var expected = new Dictionary<PlaylistId, (int Duration, string[] Artists)>
        {
            [published.PlaylistId] = (650, [majorId, .. tiedPair]),
            [personal.PlaylistId] = (300, [majorId]),
            [archived.PlaylistId] = (100, [minorId]),
            [missing.PlaylistId] = (0, []),
        };

        var snapshotResponse = await Send(HttpMethod.Get, "/v1/library/snapshot");
        var snapshotJson = await snapshotResponse.Content.ReadAsStringAsync();
        var snapshot = await Read<FavoriteLibrarySnapshot>(snapshotResponse);
        AssertFacts(snapshot.Playlists, expected);
        using (var document = JsonDocument.Parse(snapshotJson))
        {
            var first = document.RootElement.GetProperty("playlists")[0];
            first.TryGetProperty("duration_seconds", out _).Should().BeTrue();
            first.TryGetProperty("artist_ids", out _).Should().BeTrue();
        }

        var active = await ReadResponse<PlaylistList>(HttpMethod.Get, "/v1/playlists");
        var archivedView = await ReadResponse<PlaylistList>(
            HttpMethod.Get,
            "/v1/playlists?view=archived"
        );
        AssertFacts(active.Playlists.Concat(archivedView.Playlists).ToArray(), expected);

        // The owner's published playlist shows what the public listing shows.
        var listing = (await ListArtist(minor.Uuid)).Playlists.Single();
        var owned = snapshot.Playlists.Single(row => row.PlaylistId == published.PlaylistId);
        owned.DurationSeconds.Should().Be(listing.DurationSeconds);
        owned.ArtistIds.Should().Equal(listing.ArtistIds);

        // A client that syncs the feed from an empty library ends where the snapshot is.
        var feed = await ReadResponse<FavoriteLibraryChanges>(
            HttpMethod.Get,
            $"/v1/library/changes?after={Uri.EscapeDataString(before.NextCursor)}"
        );
        var synced = feed
            .Changes.Where(change => change.Playlist is not null)
            .GroupBy(change => change.Playlist!.PlaylistId)
            .Select(group => group.MaxBy(change => change.Revision)!.Playlist!)
            .ToArray();
        AssertFacts(synced, expected);
    }

    [Test]
    public async Task Owned_summary_facts_take_one_statement_for_any_number_of_playlists()
    {
        var artist = await SeedArtistAsync(60, 90);
        var playlists = Enumerable.Range(0, 4).Select(_ => PlaylistOf(artist.Tracks)).ToArray();
        foreach (var request in playlists)
        {
            (await Send(HttpMethod.Post, "/v1/playlists", request))
                .StatusCode.Should()
                .Be(HttpStatusCode.Created);
            await Publish(request.PlaylistId);
        }

        var one = await CountSummaryStatementsAsync([playlists[0].PlaylistId]);
        var all = await CountSummaryStatementsAsync(playlists.Select(row => row.PlaylistId));

        // Summaries, popularity and catalog facts: one statement each, whatever the count.
        // Every playlist is published so the popularity read runs in both cases. The feed
        // reads facts with the same batched PlaylistCatalogFacts.ReadAsync call.
        one.Statements.Should().Be(3);
        all.Statements.Should().Be(one.Statements);
        all.Summaries.Should().HaveCount(4).And.OnlyContain(row => row.DurationSeconds == 150);
    }

    private async Task<(int Statements, PlaylistSummary[] Summaries)> CountSummaryStatementsAsync(
        IEnumerable<PlaylistId> ids
    )
    {
        var wanted = ids.ToArray();
        var counter = new StatementCounter();
        var options = new DbContextOptionsBuilder<AccountsDbContext>();
        options.UseNpgsql(_database.ConnectionString).UseOpenIddict<Guid>();
        options.AddInterceptors(counter);
        await using var database = new AccountsDbContext(options.Options);

        var summaries = await PlaylistReadService.ReadSummariesAsync(
            database,
            database.Playlists.AsNoTracking().Where(row => wanted.Contains(row.Id)),
            default
        );
        return (counter.Count, summaries);
    }

    private static void AssertFacts(
        IReadOnlyCollection<PlaylistSummary> summaries,
        Dictionary<PlaylistId, (int Duration, string[] Artists)> expected
    )
    {
        summaries.Select(row => row.PlaylistId).Should().BeEquivalentTo(expected.Keys);
        foreach (var summary in summaries)
        {
            var (duration, artists) = expected[summary.PlaylistId];
            summary.DurationSeconds.Should().Be(duration, summary.PlaylistId.Value);
            summary.ArtistIds.Should().Equal(artists);
        }
    }

    private sealed class StatementCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
