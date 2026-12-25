using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using RelistenApiTests.Popularity;

namespace RelistenApiTests.V4;

public sealed partial class TestV4CatalogHttp
{
    private async Task<JsonNode> SearchShows(object query)
    {
        using var response = await http.PostAsJsonAsync(McpArtistPath("/shows/search"), query);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!;
    }

    [Test]
    public async Task ShowFinderSharesOneFileAcrossTwoSongsWithoutCreditingItsTimeToEither()
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        await connection.ExecuteAsync(
            "SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014')"
        );
        var songs = new object[]
        {
            new
            {
                key = "scarlet",
                song_id = "song_00000003",
                segued_into = "song_00000004",
                position = "opener",
            },
            new
            {
                key = "fire",
                song_id = "song_00000004",
                set = new { number = 1 },
            },
        };
        var page = await SearchShows(
            new
            {
                songs,
                soundboard_only = true,
                q = "Philadelphia",
            }
        );
        var item = page["items"]!.AsArray().Should().ContainSingle().Subject!;
        item["show"]!["id"]!.GetValue<string>().Should().Be(ShowId(4));
        item["recommended"]!["source_id"]!
            .GetValue<string>()
            .Should()
            .Be(
                Relisten.Identifiers.UuidTypeId.Format(
                    "source",
                    Guid.Parse("00000000-0000-0000-0000-000000000024")
                )
            );
        var matches = item["matched_songs"]!.AsArray();
        matches.Should().HaveCount(2);
        foreach (var song in matches)
        {
            song!["longest_seconds"].Should().BeNull();
            var occurrence = song["occurrences"]!.AsArray().Should().ContainSingle().Subject!;
            occurrence["track"]!["id"]!.GetValue<string>().Should().Be(TrackId(4));
            occurrence["shared_file"]!.GetValue<bool>().Should().BeTrue();
            occurrence["selected_by_default"]!.GetValue<bool>().Should().BeTrue();
        }
        var jams = await SearchShows(new { long_jams = new { min_songs = 1, min_seconds = 500 } });
        jams["total"]!.GetValue<int>().Should().Be(0);
    }

    [Test]
    public async Task ShowFinderRanksShowAndSongPlaysByTheRequestedWindow()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        try
        {
            // Show and song rankings disagree, and both reverse between 30 days and a year.
            await ChangeNormalization(
                db,
                TwoTapes
                    + """

                    INSERT INTO show_popularity(uuid,artist_uuid,is_global,plays_30d,plays_1y,
                        hours_30d,hot_score_30d,plays_7d,hours_7d,hot_score_7d,plays_48h,hours_48h,hot_score_48h,trend_ratio,generated_at)
                    SELECT s.uuid,a.uuid,false,p.month,p.year,0,0,0,0,0,0,0,0,0,now()
                    FROM (VALUES (910004,100,200),(910010,50,500)) p(id,month,year)
                    JOIN shows s ON s.id=p.id JOIN artists a ON a.id=s.artist_id;
                    INSERT INTO song_performance_popularity(uuid,artist_uuid,song_id,plays_30d,plays_1y,
                        hours_30d,hot_score_30d,plays_7d,hours_7d,hot_score_7d,plays_48h,hours_48h,hot_score_48h,trend_ratio,generated_at)
                    SELECT s.uuid,a.uuid,'song_00000004',p.month,p.year,0,0,0,0,0,0,0,0,0,now()
                    FROM (VALUES (910004,1,90),(910010,5,10)) p(id,month,year)
                    JOIN shows s ON s.id=p.id JOIN artists a ON a.id=s.artist_id;
                    """
            );

            var songs = new[]
            {
                new { key = "scarlet", song_id = "song_00000003" },
                new { key = "fire", song_id = "song_00000004" },
            };
            async Task<string> FirstShow(object sort)
            {
                var page = await SearchShows(
                    new
                    {
                        songs,
                        sort,
                        limit = 1,
                    }
                );
                return page["items"]![0]!["show"]!["id"]!.GetValue<string>();
            }

            (await FirstShow(new { by = "plays_1y" })).Should().Be(ShowId(10));
            (await FirstShow(new { by = "plays_30d" })).Should().Be(ShowId(4));
            (await FirstShow(new { by = "song_plays_1y", key = "fire" })).Should().Be(ShowId(4));
            (
                await FirstShow(
                    new
                    {
                        by = "song_plays_1y",
                        key = "fire",
                        direction = "asc",
                    }
                )
            ).Should().Be(ShowId(10));
            (await FirstShow(new { by = "song_plays_30d", key = "fire" })).Should().Be(ShowId(10));
        }
        finally
        {
            await ChangeNormalization(
                db,
                """
                DELETE FROM show_popularity WHERE uuid IN (SELECT uuid FROM shows WHERE id IN (910004,910010)) AND NOT is_global;
                DELETE FROM song_performance_popularity WHERE uuid IN (SELECT uuid FROM shows WHERE id IN (910004,910010)) AND song_id='song_00000004';
                """ + RemoveTapes
            );
        }
    }

    [Test]
    public async Task ShowFinderKeepsYearBinsAndRejectsACursorFromAnotherSearch()
    {
        var first = await SearchShows(new { limit = 1 });
        first["total"]!.GetValue<int>().Should().Be(2);
        first["items"]![0]!["show"]!["id"]!.GetValue<string>().Should().Be(ShowId(4));
        var cursor = first["next_cursor"]!.GetValue<string>();
        var last = await SearchShows(new { cursor });
        last["items"]!.AsArray().Should().ContainSingle();
        last["items"]![0]!["show"]!["id"]!.GetValue<string>().Should().Be(ShowId(10));
        last["next_cursor"].Should().BeNull();

        var years = new { min = 1995 };
        var filtered = await SearchShows(new { years });
        filtered["total"]!.GetValue<int>().Should().Be(1);
        filtered["years"]!.AsArray().Should().HaveCount(2);
        using var invalid = await http.PostAsJsonAsync(
            McpArtistPath("/shows/search"),
            new { cursor, years }
        );
        invalid.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await invalid.Content.ReadFromJsonAsync<JsonNode>())!["code"]!
            .GetValue<string>()
            .Should()
            .Be("invalid_cursor");
    }

    [TestCase("""{"songs":[""")]
    [TestCase("{month:4}")]
    public async Task ShowFinderRejectsMalformedJson(string json)
    {
        using var body = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(McpArtistPath("/shows/search"), body);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [TestCase(
        """{"songs":[{"key":"s","song_id":"song_00000003","set":{"number":1,"encore":true}}]}"""
    )]
    [TestCase("""{"sort":{"by":"total_seconds","key":"missing"}}""")]
    [TestCase("""{"sort":{"by":"song_plays_1y"}}""")]
    [TestCase(
        """{"sort":{"by":"plays_1y","key":"tw"},"songs":[{"key":"tw","song_id":"song_00000003"}]}"""
    )]
    [TestCase("""{"has_song_rules":true}""")]
    [TestCase("""{"set_count":2}""")]
    [TestCase("""{"songs":null}""")]
    [TestCase("""{"month":4.6}""")]
    [TestCase("""{"soundboard_only":2}""")]
    [TestCase("""{"long_jams":{"min_songs":1,"min_seconds":300.1}}""")]
    [TestCase("""{"limit":1208925819614629174706176}""")]
    [TestCase("""{"$ref":"1"}""")]
    [TestCase("""{"date_from":"2021-10-25","date_to":"2021-10-24"}""")]
    public async Task ShowFinderRejectsInvalidFilters(string json)
    {
        using var response = await http.PostAsJsonAsync(
            McpArtistPath("/shows/search"),
            JsonNode.Parse(json)
        );
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Test]
    public async Task ShowFinderRequiresAnInitialBuildBeforeApplyingExclusions()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        await db.ExecuteAsync(
            "DELETE FROM norm.show_finder_artists WHERE artist_uuid='00000000-0000-0000-0000-000000000014'"
        );
        var request = new { exclude_song_ids = new[] { "song_00000003" } };
        using var pending = await http.PostAsJsonAsync(McpArtistPath("/shows/search"), request);
        await db.ExecuteAsync(
            "SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014')"
        );
        pending.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var result = await SearchShows(request);
        result["items"]!.AsArray().Should().ContainSingle().Subject!["show"]!["id"]!
            .GetValue<string>()
            .Should()
            .Be(ShowId(10));
    }

    [Test]
    public async Task ShowFinderCountsTheFileOnceWhenNoiseSeparatesTwoPartsOfTheSameSong()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        await ChangeNormalization(
            db,
            """
            UPDATE norm.track_songs SET song_id=NULL,basis='noise'
            WHERE track_uuid='00000000-0000-0000-0000-000000000044' AND part=2;
            INSERT INTO norm.track_songs (track_uuid,part,song_id,text,resolved,basis,author_type,author_ref,run_uuid)
            SELECT track_uuid,3,song_id,text,resolved,basis,author_type,author_ref,run_uuid
            FROM norm.track_songs WHERE track_uuid='00000000-0000-0000-0000-000000000044' AND part=1;
            SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014');
            """
        );
        try
        {
            var page = await SearchShows(
                new { songs = new[] { new { key = "s", song_id = "song_00000003" } } }
            );
            var match = page["items"]![0]!["matched_songs"]![0]!;
            match["occurrence_count"]!["median"]!.GetValue<double>().Should().Be(1);
            match["total_seconds"]!["median"]!.GetValue<double>().Should().Be(600);
            match["occurrences"]!.AsArray().Should().ContainSingle();
        }
        finally
        {
            await ChangeNormalization(
                db,
                """
                DELETE FROM norm.track_songs WHERE track_uuid='00000000-0000-0000-0000-000000000044' AND part=3;
                UPDATE norm.track_songs SET song_id='song_00000004',basis='song_name'
                WHERE track_uuid='00000000-0000-0000-0000-000000000044' AND part=2;
                SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014');
                """
            );
        }
    }

    [Test]
    public async Task ShowFinderPositionSkipsKnownNoiseButStopsAtAnUnidentifiedFile()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        var request = new
        {
            songs = new[]
            {
                new
                {
                    key = "s",
                    song_id = "song_00000003",
                    position = "opener",
                },
            },
        };
        // Fixture tracks 5 and 6 are identified tuning and an unidentified file.
        async Task<int> HitsWithIntro(int id)
        {
            await db.ExecuteAsync(
                """
                UPDATE source_tracks SET track_position=CASE WHEN id=@id THEN 0 ELSE id-910003 END WHERE id IN (910005,910006);
                SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014')
                """,
                new { id }
            );
            return (await SearchShows(request))["total"]!.GetValue<int>();
        }
        try
        {
            (await HitsWithIntro(910005)).Should().Be(1);
            (await HitsWithIntro(910006)).Should().Be(0);
        }
        finally
        {
            await db.ExecuteAsync(
                """
                UPDATE source_tracks SET track_position=id-910003 WHERE id IN (910005,910006);
                SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014')
                """
            );
        }
    }

    // The two recordings have Scarlet / Fire / Scarlet in Set 2. The longest
    // Scarlet is on the first tape and the longest Fire is on the second.
    private const string TwoTapes = """
        INSERT INTO sources (id,uuid,show_id,artist_id,venue_id,is_soundboard,is_remaster,has_jamcharts,upstream_identifier,display_date,updated_at)
        VALUES (910011,'00000000-0000-0000-0000-000000000121',910010,910004,910004,true,false,false,'finder','1994-07-01',now());
        INSERT INTO source_sets (id,uuid,source_id,index,name,updated_at)
        SELECT 910010+i,gen_random_uuid(),910012-i,2,'Set 2',now() FROM generate_series(1,2) i;
        INSERT INTO source_tracks (id,uuid,artist_id,source_id,source_set_id,track_position,duration,title,slug,mp3_url,updated_at)
        SELECT 920000+i,gen_random_uuid(),910004,CASE WHEN i<=3 THEN 910010 ELSE 910011 END,
            CASE WHEN i<=3 THEN 910012 ELSE 910011 END,pos,seconds,song,'finder-'||i,'https://example.invalid/'||i||'.mp3',now()
        FROM (VALUES (1,2,300,'Scarlet'),(2,3,200,'Fire'),(3,4,900,'Scarlet'),
                     (4,2,600,'Scarlet'),(5,3,1000,'Fire'),(6,4,600,'Scarlet')) tape(i,pos,seconds,song);
        INSERT INTO norm.track_songs (track_uuid,part,song_id,text,segue_after,resolved,basis,author_type,author_ref,run_uuid)
        SELECT uuid,1,CASE WHEN title='Fire' THEN 'song_00000004' ELSE 'song_00000003' END,
            title,track_position=2,true,'song_name','importer','v4-review','00000000-0000-0000-0000-000000000099'
        FROM source_tracks WHERE id BETWEEN 920001 AND 920006;
        SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014');
        """;

    private const string RemoveTapes = """
        DELETE FROM norm.track_songs WHERE track_uuid IN (SELECT uuid FROM source_tracks WHERE id BETWEEN 920001 AND 920006);
        DELETE FROM source_tracks WHERE id BETWEEN 920001 AND 920006;
        DELETE FROM source_sets WHERE id IN (910011,910012);
        DELETE FROM sources WHERE id=910011;
        SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014');
        """;

    [Test]
    public async Task ShowFinderIgnoresFillerForRequiredAndExcludedSongs()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        await ChangeNormalization(db, TwoTapes);
        try
        {
            await ChangeNormalization(
                db,
                """
                UPDATE source_sets SET name=' FILLER ' WHERE id IN (910011,910012);
                SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014');
                """
            );
            var required = await SearchShows(
                new { songs = new[] { new { key = "s", song_id = "song_00000003" } } }
            );
            var excluded = await SearchShows(new { exclude_song_ids = new[] { "song_00000003" } });
            required["items"]!.AsArray().Should().ContainSingle();
            excluded["items"]!.AsArray().Should().ContainSingle().Subject!["show"]!["id"]!
                .GetValue<string>()
                .Should()
                .Be(ShowId(10));
        }
        finally
        {
            await ChangeNormalization(db, RemoveTapes);
        }
    }

    [Test]
    public async Task ShowFinderKeepsPresenceButDoesNotTimeASplitAcrossNoise()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        await ChangeNormalization(db, TwoTapes);
        try
        {
            await ChangeNormalization(
                db,
                """
                UPDATE norm.track_songs SET song_id='song_00000003'
                WHERE track_uuid IN (SELECT uuid FROM source_tracks WHERE id IN (920002,920005));
                INSERT INTO norm.track_songs (track_uuid,part,text,resolved,basis,author_type,author_ref,run_uuid)
                SELECT uuid,2,'Jam',true,'noise','importer','v4-review','00000000-0000-0000-0000-000000000099'
                FROM source_tracks WHERE id IN (920001,920002,920004,920005);
                SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014');
                """
            );
            var page = await SearchShows(
                new
                {
                    songs = new[]
                    {
                        new
                        {
                            key = "s",
                            song_id = "song_00000003",
                            set = new { number = 2 },
                        },
                    },
                }
            );
            var song = page["items"]![0]!["matched_songs"]![0]!;
            song["occurrence_count"].Should().BeNull();
            song["longest_seconds"].Should().BeNull();
            song["total_seconds"].Should().BeNull();
        }
        finally
        {
            await ChangeNormalization(db, RemoveTapes);
        }
    }

    [Test]
    public async Task ShowFinderReturnsAreMeasuredPerTapeAndPlaylistFlagsFollowLiveAudio()
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        await ChangeNormalization(connection, TwoTapes);
        try
        {
            object Search(string measure, int seconds) =>
                new
                {
                    songs = new[]
                    {
                        new
                        {
                            key = "s",
                            song_id = "song_00000003",
                            set = new { number = 2 },
                            occurrences = new { min = 2 },
                            duration = new { measure, min_seconds = seconds },
                        },
                    },
                };
            var total = await SearchShows(Search("total", 1200));
            var song = total["items"]![0]!["matched_songs"]![0]!;
            song["longest_seconds"]!["median"]!.GetValue<double>().Should().Be(750);
            song["total_seconds"]!["median"]!.GetValue<double>().Should().Be(1200);
            song["occurrences"]!
                .AsArray()
                .Select(o => o!["selected_by_default"]!.GetValue<bool>())
                .Should()
                .Equal(true, true);
            (await SearchShows(Search("longest", 751)))["total"]!.GetValue<int>().Should().Be(0);
            var longest = Search("longest", 750);
            var result = (await SearchShows(longest))["items"]![0]!;
            var files = result["matched_songs"]![0]!["occurrences"]!.AsArray();
            files
                .Select(o => o!["selected_by_default"]!.GetValue<bool>())
                .Should()
                .Equal(false, true);
            files[1]!["is_longest"]!.GetValue<bool>().Should().BeTrue();

            await connection.ExecuteAsync("UPDATE source_tracks SET duration=700 WHERE id=920003");
            var edited = (await SearchShows(longest))["items"]![0]!["matched_songs"]![0]!;
            edited["longest_seconds"]!["median"]!.GetValue<double>().Should().Be(750);
            edited["occurrences"]![1]!["selected_by_default"]!.GetValue<bool>().Should().BeFalse();
            await connection.ExecuteAsync("UPDATE source_tracks SET mp3_url='' WHERE id=920003");
            var missing = (await SearchShows(longest))["items"]![0]!;
            missing["unavailable_reason"]!.GetValue<string>().Should().Be("no_playable_file");
            missing["recommended"].Should().BeNull();
            missing["matched_songs"]![0]!["occurrences"]!.AsArray().Should().BeEmpty();
        }
        finally
        {
            await ChangeNormalization(connection, RemoveTapes);
        }
    }

    [Test]
    public async Task ShowFinderDoesNotOfferATapeMovedToAnotherShowOnThePage()
    {
        await using var db = await MigratedTestDatabase.OpenAsync();
        await ChangeNormalization(db, TwoTapes);
        try
        {
            await db.ExecuteAsync("UPDATE sources SET show_id=910004 WHERE id=910011");
            var page = await SearchShows(
                new { songs = new[] { new { key = "s", song_id = "song_00000003" } } }
            );
            var items = page["items"]!.AsArray();
            items.Should().HaveCount(2);
            items[0]!["recommended"].Should().NotBeNull();
            var original = items[1]!;
            original["show"]!["id"]!.GetValue<string>().Should().Be(ShowId(10));
            original["recommended"].Should().BeNull();
            original["matched_songs"]![0]!["occurrences"]!.AsArray().Should().BeEmpty();
        }
        finally
        {
            await ChangeNormalization(db, RemoveTapes);
        }
    }

    [Test]
    public async Task ShowFinderWaitsForRefreshBeforeReplacingALostRecording()
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        await ChangeNormalization(connection, TwoTapes);
        try
        {
            var query = new
            {
                long_jams = new { min_songs = 2, min_seconds = 200 },
                sort = new { by = "jam_count" },
            };
            var original = (await SearchShows(query))["items"]![0]!;
            original["recommended"].Should().NotBeNull();
            // Both qualify. The soundboard wins, then disappears before another build.
            await connection.ExecuteAsync(
                "UPDATE sources SET uuid=gen_random_uuid(),is_soundboard=false WHERE id=910011"
            );
            var missing = (await SearchShows(query))["items"]![0]!;
            missing["recommended"].Should().BeNull();
            missing["unavailable_reason"]!.GetValue<string>().Should().Be("no_playable_file");
            await connection.ExecuteAsync(
                "SELECT norm.refresh_song_recording_stats('00000000-0000-0000-0000-000000000014')"
            );
            var repaired = (await SearchShows(query))["items"]![0]!;
            repaired["recommended"]!["source_id"]!
                .GetValue<string>()
                .Should()
                .NotBe(original["recommended"]!["source_id"]!.GetValue<string>());
        }
        finally
        {
            await ChangeNormalization(connection, RemoveTapes);
        }
    }

    [Test]
    public async Task ShowFinderNeverCombinesRecordingsToMeetTheBounds()
    {
        await using var connection = await MigratedTestDatabase.OpenAsync();
        await ChangeNormalization(connection, TwoTapes);
        try
        {
            var page = await SearchShows(
                new
                {
                    long_jams = new { min_songs = 2, min_seconds = 600 },
                    songs = new[]
                    {
                        new
                        {
                            key = "s",
                            song_id = "song_00000003",
                            duration = new { measure = "longest", min_seconds = 750 },
                        },
                    },
                }
            );
            var show = page["items"]!.AsArray().Should().ContainSingle().Subject!;
            show["recommended"].Should().BeNull();
            show["unavailable_reason"]!.GetValue<string>().Should().Be("no_tape_meets_all_bounds");
            var songs = show["matched_songs"]!.AsArray();
            songs
                .Select(s => s!["key"]!.GetValue<string>())
                .Should()
                .Equal("s", "jam:song_00000003", "jam:song_00000004");
            foreach (var match in songs)
            {
                match!["occurrences"]!.AsArray().Should().BeEmpty();
            }
        }
        finally
        {
            await ChangeNormalization(connection, RemoveTapes);
        }
    }
}
