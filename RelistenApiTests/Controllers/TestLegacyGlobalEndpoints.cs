using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;

namespace RelistenApiTests.Controllers;

[TestFixture, NonParallelizable, Category("LocalIngestion")]
public sealed class TestLegacyGlobalEndpoints : LegacyCatalogHttp
{
    private const string LegacySlug = "legacy-artist";
    private const string NewSlug = "new-artist";
    private Guid legacyArtist;
    private Guid newArtist;
    private Guid legacyShow;
    private Guid legacyTrack;

    [OneTimeSetUp]
    public async Task SeedCatalog()
    {
        var cache = Redis.connection.GetServer(Redis.connection.GetEndPoints().Single());
        var keys = cache
            .Keys(Redis.db.Database, "*popularity:*")
            .Concat(cache.Keys(Redis.db.Database, "live:summary:*"))
            .ToArray();
        if (keys.Length > 0)
        {
            await Redis.db.KeyDeleteAsync(keys);
        }

        await Database.ExecuteAsync(
            """
            INSERT INTO artists (name, slug, updated_at, uuid, featured, predates_long_tail)
            VALUES ('02-13 Legacy', 'legacy-artist', now(), gen_random_uuid(), 2, true),
                   ('02-13 New', 'new-artist', now(), gen_random_uuid(), 2, false);

            INSERT INTO features (artist_id) SELECT id FROM artists;
            INSERT INTO years (artist_id, year, updated_at, uuid)
            SELECT id, '2000', now(), gen_random_uuid() FROM artists;

            INSERT INTO venues (artist_id, name, slug, updated_at, uuid)
            SELECT a.id, CASE WHEN a.predates_long_tail THEN '02-13 Z Venue ' ELSE '02-13 A Venue ' END || n,
                   'venue-' || n, now(), gen_random_uuid()
            FROM artists a CROSS JOIN LATERAL generate_series(1, CASE WHEN a.predates_long_tail THEN 1 ELSE 20 END) n;

            INSERT INTO tours (artist_id, name, slug, upstream_identifier, start_date, updated_at, uuid)
            SELECT v.artist_id, v.name, v.slug, v.slug,
                   make_date(CASE WHEN a.predates_long_tail THEN 2000 ELSE 2020 END, 2, 13),
                   now(), gen_random_uuid()
            FROM venues v JOIN artists a ON a.id = v.artist_id;

            INSERT INTO shows (artist_id, year_id, venue_id, tour_id, date, display_date, created_at, updated_at, uuid)
            SELECT a.id, y.id, v.id, t.id, dates.date, dates.date::text,
                   now() - CASE WHEN a.predates_long_tail THEN interval '1 day' ELSE interval '0' END,
                   now() - CASE WHEN a.predates_long_tail THEN interval '1 day' ELSE interval '0' END,
                   gen_random_uuid()
            FROM artists a JOIN years y ON y.artist_id = a.id
            JOIN venues v ON v.artist_id = a.id
            JOIN tours t ON t.artist_id = a.id AND t.slug = v.slug
            CROSS JOIN LATERAL (
                SELECT make_date(CASE WHEN a.predates_long_tail THEN 2000 ELSE 2000 + split_part(v.slug, '-', 2)::int END, 2, 13) AS date
            ) dates;

            INSERT INTO show_source_information (show_id, artist_id, source_count, max_created_at, max_updated_at, has_soundboard_source, has_flac)
            SELECT s.id, s.artist_id, CASE WHEN a.predates_long_tail THEN 1 ELSE 2 END,
                   s.created_at, s.updated_at, false, false
            FROM shows s JOIN artists a ON a.id = s.artist_id;

            INSERT INTO sources (artist_id, show_id, venue_id, upstream_identifier, display_date, updated_at,
                                 is_soundboard, is_remaster, has_jamcharts, avg_rating_weighted, uuid)
            SELECT s.artist_id, s.id, s.venue_id, '02-13 Source ' || s.id, s.display_date,
                   now(), false, false, false, CASE WHEN a.predates_long_tail THEN 1 ELSE 5 END, gen_random_uuid()
            FROM shows s JOIN artists a ON a.id = s.artist_id;

            INSERT INTO source_tracks (artist_id, source_id, title, slug, track_position, duration, mp3_url, updated_at, uuid)
            SELECT artist_id, id, 'Track', 'track', 1, 120, 'https://example.test/audio/' || id, now(), gen_random_uuid()
            FROM sources;

            INSERT INTO setlist_shows (artist_id, venue_id, upstream_identifier, date, updated_at, uuid)
            SELECT artist_id, venue_id, id::text, date, now(), gen_random_uuid() FROM shows;
            INSERT INTO setlist_songs (artist_id, name, slug, upstream_identifier, updated_at, uuid)
            SELECT sh.artist_id,
                   CASE WHEN a.predates_long_tail THEN '02-13 Z' ELSE '02-13 A ' || sh.id END,
                   'song-' || sh.id, sh.id::text, now(), gen_random_uuid()
            FROM setlist_shows sh JOIN artists a ON a.id = sh.artist_id;
            INSERT INTO setlist_songs_plays (played_setlist_song_id, played_setlist_show_id)
            SELECT song.id, sh.id FROM setlist_songs song JOIN setlist_shows sh
                ON sh.artist_id = song.artist_id AND sh.upstream_identifier = song.upstream_identifier;
            """
        );

        legacyArtist = await Database.ExecuteScalarAsync<Guid>(
            "SELECT uuid FROM artists WHERE predates_long_tail"
        );
        newArtist = await Database.ExecuteScalarAsync<Guid>(
            "SELECT uuid FROM artists WHERE NOT predates_long_tail"
        );
        legacyShow = await Database.ExecuteScalarAsync<Guid>(
            "SELECT s.uuid FROM shows s JOIN artists a ON a.id = s.artist_id WHERE a.predates_long_tail"
        );
        legacyTrack = await Database.ExecuteScalarAsync<Guid>(
            "SELECT t.uuid FROM source_tracks t JOIN artists a ON a.id = t.artist_id WHERE a.predates_long_tail"
        );

        // The latest 25 events all belong to the search-only artist. Use completed minute buckets.
        await Database.ExecuteAsync(
            """
            INSERT INTO source_track_plays (source_track_uuid, created_at, app_type)
            SELECT @legacyTrack, date_trunc('minute', now()) - interval '3 minutes', 1
            FROM generate_series(1, 2);
            INSERT INTO source_track_plays (source_track_uuid, created_at, app_type)
            SELECT (SELECT t.uuid FROM source_tracks t JOIN artists a ON a.id = t.artist_id
                    WHERE NOT a.predates_long_tail ORDER BY t.id DESC LIMIT 1),
                   date_trunc('minute', now()) - interval '2 minutes', 1
            FROM generate_series(1, 25);
            """,
            new { legacyTrack }
        );
        await SeedPopularity();
    }

    [Test]
    public async Task DateRoutesLeaveOutNonLegacyArtists()
    {
        foreach (var route in new[] { "today", "on-date" })
        {
            var shows = await GetJson($"/api/v2/shows/{route}?month=2&day=13");
            Dates(shows).Should().Equal(new[] { "2000-02-13" }, route);
        }
    }

    [Test]
    public async Task RecentRoutesLeaveOutNonLegacyArtists()
    {
        foreach (
            var route in new[]
            {
                "artists/shows/recently-added?limit=1",
                "shows/recently-added?limit=1",
                "shows/recently-performed?shows=1",
                "shows/recently-updated?shows=1",
            }
        )
        {
            var shows = await GetJson($"/api/v2/{route}");
            Dates(shows).Should().Equal(new[] { "2000-02-13" }, route);
        }
    }

    [Test]
    public async Task RecentlyPlayedFiltersBeforeItsLimit()
    {
        var plays = await GetJson("/api/v2/live/history?limit=1");
        plays
            .AsArray()
            .Select(play => (Guid)play!["source_track_uuid"]!)
            .Should()
            .Equal(legacyTrack);
    }

    [Test]
    public async Task LiveSummaryIgnoresNonLegacyActivity()
    {
        var summary = await GetJson(
            "/api/v3/live/summary?minutes=15&shows_limit=1&artists_limit=1&sort=plays"
        );
        ((int)summary["total_plays"]!).Should().Be(2);
        ((int)summary["listened_seconds"]!).Should().Be(240);
        ((int)summary["artist_count"]!).Should().Be(1);
        summary["shows"]!
            .AsArray()
            .Select(show => (Guid)show!["show_uuid"]!)
            .Should()
            .Equal(legacyShow);
        ArtistIds(summary["artists"]!).Should().Equal(legacyArtist);
    }

    [Test]
    public async Task SearchLeavesOutNonLegacyResultsOfEveryKind()
    {
        foreach (var version in new[] { "v2", "v3" })
        {
            var results = (await GetJson($"/api/{version}/search?q=02-13")).AsObject();
            results.Count.Should().Be(6);
            foreach (var (kind, rows) in results)
            {
                rows!
                    .AsArray()
                    .Select(hit =>
                        (string?)(kind == "Artists" ? hit!["slug"] : hit!["slim_artist"]!["slug"])
                    )
                    .Should()
                    .Equal(new[] { LegacySlug }, kind);
            }
        }
    }

    [Test]
    public async Task PopularityListsLeaveOutNonLegacyArtists()
    {
        foreach (var group in new[] { "popular", "trending" })
        {
            foreach (var kind in new[] { "artists", "shows", "years" })
            {
                var path = $"/api/v3/{group}/{kind}?limit=1";
                ArtistIds(await GetJson(path)).Should().Equal(new[] { legacyArtist }, path);
                ArtistIds(await GetJson(path)).Should().Equal(new[] { legacyArtist }, path);
            }
        }

        var filter = $"?limit=1&artistUuids={newArtist}&artistUuids={legacyArtist}";
        var momentum = await GetJson("/api/v3/shows/momentum" + filter);
        ArtistIds(momentum).Should().Equal(legacyArtist);
        var grouped = await GetJson("/api/v3/shows/popular-trending" + filter);
        ArtistIds(grouped["artists"]!).Should().Equal(legacyArtist);
        ArtistIds(grouped["artists"]![0]!["popular_shows"]!).Should().Equal(legacyArtist);
        ArtistIds(await GetJson("/api/v3/shows/momentum")).Should().BeEmpty();
        ArtistIds((await GetJson("/api/v3/shows/popular-trending"))["artists"]!).Should().BeEmpty();
    }

    [Test]
    public async Task ArtistScopedRoutesStillServeNonLegacyArtists()
    {
        var shows = await GetJson($"/api/v2/artists/{NewSlug}/shows/today?month=2&day=13");
        Dates(shows).Should().HaveCount(20);

        foreach (var route in new[] { "recently-performed", "recently-updated" })
        {
            var recent = await GetJson($"/api/v2/artists/{NewSlug}/shows/{route}?shows=1");
            ArtistIds(recent).Should().Equal(newArtist);
        }

        var search = await GetJson($"/api/v3/search?q=02-13&artist_uuid={newArtist}");
        search["Shows"]!.AsArray().Should().HaveCount(20);
    }

    private async Task SeedPopularity()
    {
        await Database.ExecuteAsync(
            """
            INSERT INTO source_track_plays (source_track_uuid, created_at, app_type)
            SELECT track.uuid, date_trunc('day', now()) - interval '23 hours', 1
            FROM (SELECT DISTINCT ON (a.id) a.predates_long_tail, t.uuid
                  FROM source_tracks t JOIN artists a ON a.id = t.artist_id
                  ORDER BY a.id, t.id DESC) track
            CROSS JOIN LATERAL generate_series(1, CASE WHEN track.predates_long_tail THEN 2000 ELSE 5000 END);
            """
        );
        await Database.ExecuteAsync(
            """
            CALL refresh_continuous_aggregate('source_track_plays_hourly',
                date_trunc('day', now()) - interval '1 day', date_trunc('day', now()))
            """
        );
        await Database.ExecuteAsync(
            """
            CALL refresh_continuous_aggregate('source_track_plays_daily',
                date_trunc('day', now()) - interval '1 day', date_trunc('day', now()))
            """
        );
    }

    private static IEnumerable<string?> Dates(JsonNode shows) =>
        shows.AsArray().Select(show => (string?)show!["display_date"]);

    private static IEnumerable<Guid> ArtistIds(JsonNode rows) =>
        rows.AsArray().Select(row => (Guid)row!["artist_uuid"]!);
}
