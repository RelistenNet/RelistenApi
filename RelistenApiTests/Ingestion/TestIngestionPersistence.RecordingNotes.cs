using System.Security.Cryptography;
using System.Text;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Relisten.Import;
using Relisten.Normalization;
using Relisten.Normalization.Songs;
using Relisten.Normalization.Venues;

namespace RelistenApiTests.Ingestion;

public partial class TestIngestionPersistence
{
    private readonly ModelStub recordingModel = new();
    private const string RecordingId = "fixture-2000-01-01";

    private sealed class ModelStub : ICatalogueModel
    {
        public bool Unavailable;
        public string ModelId =>
            Unavailable
                ? throw new InvalidOperationException("No configured model")
                : "test-recordings";
        public int Calls;
        public bool Reject;

        public Task<ModelReply> CompleteAsync(
            string instructions,
            string data,
            string schemaName,
            string schemaJson,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref Calls);
            if (Reject)
            {
                throw new HttpRequestException(
                    "Invalid API key",
                    null,
                    System.Net.HttpStatusCode.Unauthorized
                );
            }
            return Task.FromResult(
                new ModelReply("""{"titles":[],"sections":[],"facts":[]}""", 100, 12)
            );
        }
    }

    private IConfiguration RecordingConfig => host.Services.GetRequiredService<IConfiguration>();

    private IDisposable EnableNotes(string mode = "Parser")
    {
        recordingModel.Calls = 0;
        recordingModel.Reject = false;
        recordingModel.Unavailable = false;
        var config = RecordingConfig;
        var values = new Dictionary<string, string?>
        {
            ["OpenAI:Model"] = recordingModel.ModelId,
            ["RecordingMetadata:Mode"] = mode,
            ["RecordingMetadata:PublishCredits"] = "true",
            ["RecordingMetadata:PublishTaper"] = null,
            ["RecordingMetadata:PublishRecordingType"] = "true",
            ["RecordingMetadata:PublishSoundboard"] = "true",
            ["RecordingMetadata:PublishEquipment"] = "true",
            ["RecordingMetadata:PublishVenue"] = "true",
            ["RecordingMetadata:PublishLocation"] = "true",
            ["RecordingMetadata:PublishTitles"] = "true",
            ["RecordingMetadata:PublishSets"] = "true",
        };
        var previous = values.Keys.ToDictionary(k => k, k => config[k]);
        foreach (var (key, value) in values)
        {
            config[key] = value;
        }
        return new RestoreSettings(config, previous);
    }

    private sealed class RestoreSettings(
        IConfiguration config,
        Dictionary<string, string?> previous
    ) : IDisposable
    {
        public void Dispose()
        {
            foreach (var (key, value) in previous)
            {
                config[key] = value;
            }
        }
    }

    [Test]
    public async Task RecordingNotesPublishEquipmentAndWithdrawItWithoutChangingRecordingType()
    {
        await ConfigureProvider("phish.in", 2);
        using var settings = EnableNotes();
        upstream.Respond = uri =>
            ProviderFixtures
                .Response("phish.in", uri)
                .Replace(
                    "Fixture notes",
                    "Source: Schoeps MK41 > Sound Devices 722\\nLocation: OTS"
                );

        Task<(string Type, string? Quote)> Read() =>
            db.WithWriteConnection(c =>
                c.QueryFirstAsync<(string, string?)>(
                    "SELECT recording_type,recording_details#>>'{equipment,evidence,quote}' FROM sources WHERE artist_id=@artistId",
                    new { artistId }
                )
            );

        await Import();
        var first = await Read();
        first.Type.Should().Be("AUD");
        first.Quote.Should().Contain("Schoeps MK41");
        RecordingConfig["RecordingMetadata:PublishEquipment"] = "false";
        (await QueueRecordings()).Should().BePositive();
        await RunProviderJob(null);
        (await Read()).Should().Be(("AUD", (string?)null));
    }

    [Test]
    public async Task ShowVenueVotesPreferKnownLocationsAndKeepCurrentTies()
    {
        ServeRecording();
        await Import(item: RecordingId);
        await db.WithWriteConnection(async c =>
        {
            async Task<int> Tape(string name, string location)
            {
                return await c.QuerySingleAsync<int>(
                    """
                    WITH place AS (
                        INSERT INTO venues(artist_id,name,location,upstream_identifier,slug,updated_at,uuid)
                        VALUES (@artistId,@name,@location,gen_random_uuid()::text,gen_random_uuid()::text,now(),gen_random_uuid())
                        RETURNING id
                    )
                    INSERT INTO sources (artist_id,display_date,venue_id,upstream_identifier,uuid,
                        updated_at,description,avg_rating,num_reviews,is_soundboard,is_remaster,has_jamcharts)
                    SELECT @artistId,'2000-01-01',id,gen_random_uuid()::text,gen_random_uuid(),
                        now(),'',0,0,false,false,false FROM place RETURNING venue_id
                    """,
                    new
                    {
                        artistId,
                        name,
                        location,
                    }
                );
            }

            Task<int> Pick() =>
                c.QuerySingleAsync<int>(
                    $"SELECT venue_id FROM ({ShowVenueSelection.Sql}) AS selection",
                    new { venueArtists = new[] { artistId } }
                );
            await c.ExecuteAsync(
                "UPDATE sources SET venue_id=null WHERE artist_id=@artistId",
                new { artistId }
            );
            var hall = await Tape("Palace Theatre", "Unknown Location");
            await Tape("Unknown Venue", "Albany, NY");
            (await Pick()).Should().Be(hall);
            var other = await Tape("The Egg", "Albany, NY");
            (await Pick()).Should().Be(other);
            var palace = await Tape("Palace Theatre", "Albany, NY");
            await c.ExecuteAsync(
                "UPDATE shows SET venue_id=@palace WHERE artist_id=@artistId",
                new { artistId, palace }
            );
            (await Pick()).Should().Be(palace);
            await Tape("THE EGG", "Albany, NY");
            await Tape("Newer Venue", "Albany, NY");
            (await Pick()).Should().Be(other);

            await c.ExecuteAsync(
                """
                INSERT INTO upstream_sources(id,name) VALUES (2,'phish.in') ON CONFLICT DO NOTHING;
                UPDATE sources SET venue_id=@hall WHERE artist_id=@artistId AND venue_id IS NULL;
                UPDATE links l SET upstream_source_id=u.id FROM sources s,upstream_sources u
                WHERE s.id=l.source_id AND s.artist_id=@artistId AND u.name='phish.in';
                """,
                new { artistId, hall }
            );
            (await Pick()).Should().Be(hall);
        });
    }

    [Test]
    public async Task RecordingNotesUseOrdinaryVenueCreationAndReimportRestoresCoverage()
    {
        using var settings = EnableNotes();
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE features SET per_source_venues=true WHERE artist_id=@artistId",
                new { artistId }
            )
        );
        var data = JObject.Parse(Metadata("Native song"));
        var meta = data["metadata"]!;
        meta["venue"] = "Albany, NY";
        meta["coverage"] = "Albany, NY";
        meta["description"] = "Venue: Palace Theatre\nLocation: Albany, NY";
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? data.ToString() : Listing;
        Task<(string Name, string Town)> Read() =>
            db.WithWriteConnection(c =>
                c.QuerySingleAsync<(string, string)>(
                    "SELECT v.name,v.location FROM venues v JOIN sources s ON s.venue_id=v.id WHERE s.artist_id=@artistId",
                    new { artistId }
                )
            );
        await Import(item: RecordingId);
        (await Read()).Should().Be(("Palace Theatre", "Albany, NY"));
        RecordingConfig["RecordingMetadata:PublishVenue"] = "false";
        await Import(item: RecordingId);
        (await Read()).Should().Be(("Albany, NY", "Albany, NY"));
        RecordingConfig["RecordingMetadata:PublishVenue"] = "true";
        meta["venue"] = "The Egg";
        await Import(item: RecordingId);
        (await Read()).Should().Be(("The Egg", "Albany, NY"));
    }

    [Test]
    public async Task RecordingNotesOnPhishInPreserveNativeTracksAndLaterEdits()
    {
        await ConfigureProvider("phish.in", 2);
        using var settings = EnableNotes();
        string name = "Jane Smith";
        upstream.Respond = uri =>
            ProviderFixtures
                .Response("phish.in", uri)
                .Replace("Fixture notes", $"Taped by: {name}\\nTransferred by: Bob Jones");

        await Import();
        var before = await PhishInTracksForShow(1);
        (await RecordingNotesRow()).Taper.Should().Be("Jane Smith");
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE sources SET description='Phish.net notes' WHERE artist_id=@artistId",
                new { artistId }
            )
        );
        RecordingConfig["RecordingMetadata:PublishCredits"] = "false";
        await RunProviderJob(null);
        (await RecordingNotesRow()).Transfer.Should().BeNullOrEmpty();

        (
            await db.WithWriteConnection(c =>
                c.ExecuteScalarAsync<string>(
                    "SELECT description FROM sources WHERE artist_id=@artistId LIMIT 1",
                    new { artistId }
                )
            )
        )
            .Should()
            .Be("Phish.net notes");
        name = "Pat Jones";
        RecordingConfig["RecordingMetadata:PublishCredits"] = "true";
        await Import();
        (await RecordingNotesRow()).Taper.Should().Be(name);
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE sources SET taper='Manual edit' WHERE artist_id=@artistId",
                new { artistId }
            )
        );
        RecordingConfig["RecordingMetadata:Mode"] = null;
        await RunProviderJob(null);
        await RunProviderJob(null);
        var reverted = await RecordingNotesRow();
        reverted.Taper.Should().Be("Manual edit");
        reverted.Transfer.Should().BeNullOrEmpty();
        (await PhishInTracksForShow(1)).Should().Equal(before);
    }

    private Task<(string Taper, string Transfer, string Proposal)> RecordingNotesRow() =>
        db.WithWriteConnection(c =>
            c.QueryFirstAsync<(string, string, string)>(
                """
                SELECT s.taper,s.transferrer,m.result::text FROM sources s JOIN source_recording_metadata m ON s.uuid=m.source_uuid
                WHERE s.artist_id=@artistId ORDER BY s.upstream_identifier
                """,
                new { artistId }
            )
        );

    private async Task<int> QueueRecordings()
    {
        var sql = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "queue-recordings.sql")
        );
        // Bind the runbook's psql variable through Dapper on the disposable catalog.
        return await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                sql.Replace(":'artist'", "@slug"),
                new { slug = "fixture-" + artistUuid }
            )
        );
    }

    private void ServeRecording(string title = "Good title")
    {
        var metadata = JObject.Parse(Metadata(title));
        metadata["metadata"]!["description"] = "Taped by: Jane Smith";
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? metadata.ToString() : Listing;
    }

    [Test]
    public async Task RecordingNotesBackfillAndWithdrawOnUnchangedArtistRefreshes()
    {
        using var settings = EnableNotes("Combined");
        ServeRecording();
        RecordingConfig["RecordingMetadata:Mode"] = null;
        await Import();

        RecordingConfig["RecordingMetadata:Mode"] = "Combined";
        RecordingConfig["RecordingMetadata:PublishTaper"] = "false";
        (await QueueRecordings()).Should().Be(1);
        await Import();
        var staged = await RecordingNotesRow();
        staged.Taper.Should().BeNullOrEmpty();
        staged.Proposal.Should().Contain("Jane Smith");

        RecordingConfig["RecordingMetadata:PublishTaper"] = "true";
        (await Import()).CompletedItems.Should().Be(0);
        await QueueRecordings();
        await Import();
        (await RecordingNotesRow()).Taper.Should().Be("Jane Smith");

        RecordingConfig["RecordingMetadata:PublishTaper"] = "false";
        await QueueRecordings();
        await Import();
        (await RecordingNotesRow()).Should().Be(staged);
        (await Import()).CompletedItems.Should().Be(0);
        recordingModel.Calls.Should().Be(1);
    }

    [Test]
    public async Task RecordingNotesBoundFailedRequestsAndCacheSuccessfulOnes()
    {
        using var settings = EnableNotes("Combined");
        ServeRecording();
        recordingModel.Reject = true;
        await Import(item: RecordingId);
        (await RecordingNotesRow()).Taper.Should().Be("Jane Smith");
        await Import(item: RecordingId);
        recordingModel.Calls.Should().Be(1);
        for (int attempt = 2; attempt <= 3; attempt++)
        {
            await QueueRecordings();
            await Import();
            recordingModel.Calls.Should().Be(attempt);
        }
        await Import(item: RecordingId);
        recordingModel.Calls.Should().Be(3);
        (
            await db.WithWriteConnection(c =>
                c.ExecuteScalarAsync<bool>(
                    """
                    SELECT attempts=3 AND retry_at IS NULL FROM source_recording_metadata m JOIN sources s ON s.uuid=m.source_uuid WHERE s.artist_id=@artistId
                    """,
                    new { artistId }
                )
            )
        ).Should().BeTrue();
        recordingModel.Reject = false;
        ServeRecording("Updated title");
        await Import(item: RecordingId);
        var first = await RecordingVersions();
        await Import(item: RecordingId);
        recordingModel.Calls.Should().Be(4);
        (await RecordingVersions()).Should().Be(first);
    }

    private Task<string> RecordingVersions() =>
        db.WithWriteConnection(c =>
            c.QuerySingleAsync<string>(
                """
                SELECT concat_ws('/',s.xmin::text,m.xmin::text,t.xmin::text,ss.xmin::text)
                FROM sources s JOIN source_recording_metadata m ON m.source_uuid=s.uuid
                JOIN source_tracks t ON t.source_id=s.id JOIN source_sets ss ON ss.id=t.source_set_id
                WHERE s.artist_id=@artistId AND NOT t.is_orphaned LIMIT 1
                """,
                new { artistId }
            )
        );

    [Test]
    public async Task RecordingNotesMissingMigrationDoesNotBlockDiscoveryOrImport()
    {
        using var settings = EnableNotes("Combined");
        ServeRecording();
        await db.WithWriteConnection(c =>
            c.ExecuteAsync("ALTER TABLE source_recording_metadata RENAME TO test_absent_recordings")
        );
        try
        {
            (await Import()).FailedItems.Should().Be(0);
            (await Catalog()).Should().ContainSingle();
            recordingModel.Calls.Should().Be(0);
        }
        finally
        {
            await db.WithWriteConnection(c =>
                c.ExecuteAsync(
                    "ALTER TABLE test_absent_recordings RENAME TO source_recording_metadata"
                )
            );
        }
    }

    private const string Sheet =
        "Taped by: Jane Smith\nTransferred by: Bob Jones\nSet I\n01 Bertha 02:03\n02 Cassidy 04:30\nSet II\n03 Eyes of the World 11:15\n04 Morning Dew 09:20";

    private static JObject SheetMetadata()
    {
        var metadata = JObject.Parse(Metadata("track.mp3"));
        metadata["metadata"]!["taper"] = "Native credit";
        metadata["files"] = JArray.FromObject(
            new[] { "2:03", "4:30", "11:15", "9:20" }.Select(
                (length, i) =>
                    new
                    {
                        name = $"t{i + 1:00}.mp3",
                        format = "VBR MP3",
                        length,
                        md5 = "fixture",
                    }
            )
        );
        ((JArray)metadata["files"]!).Add(
            JObject.FromObject(
                new
                {
                    name = "sheet.txt",
                    source = "original",
                    size = Sheet.Length.ToString(),
                }
            )
        );
        return metadata;
    }

    private Task<IEnumerable<(string Title, int Set)>> RecordingTracks() =>
        db.WithWriteConnection(c =>
            c.QueryAsync<(string, int)>(
                """
                SELECT t.title,ss.index FROM source_tracks t JOIN source_sets ss ON ss.id=t.source_set_id
                JOIN sources s ON s.id=t.source_id WHERE s.artist_id=@artistId AND NOT t.is_orphaned ORDER BY t.track_position
                """,
                new { artistId }
            )
        );

    [Test]
    public async Task RecordingNotesReuseVerifiedSheetsUntilTheManifestChanges()
    {
        using var settings = EnableNotes("Combined");
        var metadata = SheetMetadata();
        var file = metadata["files"]!.Last!;
        var sheet = Sheet;
        file["md5"] = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(sheet)));
        var downloads = 0;
        upstream.Respond = uri =>
        {
            if (uri.AbsolutePath.StartsWith("/download/"))
            {
                Interlocked.Increment(ref downloads);
                return sheet;
            }

            return uri.AbsolutePath.StartsWith("/metadata/") ? metadata.ToString() : Listing;
        };

        RecordingConfig["RecordingMetadata:PublishCredits"] = "false";
        await Import();
        (await RecordingNotesRow()).Transfer.Should().BeNullOrEmpty();

        RecordingConfig["RecordingMetadata:PublishCredits"] = "true";
        await QueueRecordings();
        await Import();
        (await RecordingNotesRow()).Transfer.Should().Be("Bob Jones");
        downloads.Should().Be(1);
        recordingModel.Calls.Should().Be(1);

        sheet = Sheet.Replace("Bob Jones", "Jim Smith");
        file["md5"] = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(sheet)));
        await Import(item: RecordingId);
        (await RecordingNotesRow()).Transfer.Should().Be("Jim Smith");

        file["md5"] = null;
        await Import(item: RecordingId);
        sheet = Sheet;
        await Import(item: RecordingId);
        (await RecordingNotesRow()).Transfer.Should().Be("Bob Jones");
    }

    [Test]
    public async Task RecordingNotesOnArchiveFillFilesAndSetsButKeepTagCredits()
    {
        var metadata = SheetMetadata();
        var response = "truncated";
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? metadata.ToString()
            : uri.AbsolutePath.StartsWith("/download/") ? response
            : Listing;
        var config = host.Services.GetRequiredService<IConfiguration>();
        using var settings = EnableNotes();
        (await Import(item: RecordingId)).FailedItems.Should().Be(0);
        Task<(int Id, string? Original)> FirstTrack() =>
            db.WithWriteConnection(c =>
                c.QuerySingleAsync<(int, string?)>(
                    "SELECT short_id,upstream_title FROM source_tracks WHERE artist_id=@artistId AND track_position=1 AND NOT is_orphaned",
                    new { artistId }
                )
            );
        var originalId = (await FirstTrack()).Id;
        originalId.Should().BePositive();
        var partial = await RecordingNotesRow();
        JObject.Parse(partial.Proposal)["Complete"]!.Value<bool>().Should().BeFalse();
        partial.Transfer.Should().BeNullOrEmpty();
        await QueueRecordings();
        response = Sheet;
        await Import();
        var row = await RecordingNotesRow();
        row.Taper.Should().Be("Native credit");
        row.Transfer.Should().Be("Bob Jones");
        (await FirstTrack()).Should().Be((originalId, "t01.mp3"));
        (await RecordingTracks())
            .Should()
            .Equal(("Bertha", 0), ("Cassidy", 0), ("Eyes of the World", 1), ("Morning Dew", 1));
        response = "truncated";
        await Import(item: RecordingId);
        (await RecordingTracks()).Last().Should().Be(("Morning Dew", 1));
        (await RecordingNotesRow()).Transfer.Should().Be("Bob Jones");
        response = Sheet;
        config["RecordingMetadata:Mode"] = null;
        await RunProviderJob(RecordingId);
        (await RecordingNotesRow()).Transfer.Should().BeNullOrEmpty();
        (await RecordingTracks())
            .Should()
            .Equal(("t01.mp3", 0), ("t02.mp3", 0), ("t03.mp3", 0), ("t04.mp3", 0));
        (await FirstTrack()).Should().Be((originalId, (string?)null));
    }

    private Task SeedRecordingSongs(params string[] names)
    {
        return db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                INSERT INTO norm.runs(uuid,author_type,author_ref) VALUES (@run,'importer','fixture');
                INSERT INTO norm.songs(id,artist_uuid,name,slug,kind,author_type,author_ref,run_uuid)
                SELECT song.id,@artistUuid,song.name,song.slug,'song','importer','fixture',@run
                FROM unnest(@ids::text[], @names::text[], @slugs::text[]) AS song(id,name,slug)
                """,
                new
                {
                    artistUuid,
                    run = Guid.NewGuid(),
                    names,
                    slugs = names.Select(SlugUtils.Slugify).ToArray(),
                    ids = names.Select(_ => SongId.New().Value).ToArray(),
                }
            )
        );
    }

    [Test]
    public async Task RecordingNotesCleanNumberedTagsEvenWhenTheSheetAgrees()
    {
        using var settings = EnableNotes("Combined");
        await SeedRecordingSongs("Mike's Song", "Crosseyed and Painless");
        var data = SheetMetadata();
        var files = (JArray)data["files"]!;
        files.Last!.Remove();
        string[] tags =
        [
            "01 Tuning",
            "02 Mike's Song",
            "03 Crosseyed and Painless >",
            "04 Unknown Song",
        ];
        for (var i = 0; i < tags.Length; i++)
        {
            files[i]["title"] = tags[i];
        }
        data["metadata"]!["description"] = string.Join("\n", tags);
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? data.ToString() : Listing;

        RecordingConfig["RecordingMetadata:PublishTitles"] = "false";
        await Import(item: RecordingId);
        (await RecordingTracks()).Select(t => t.Title).Should().Equal(tags);

        // A local correction already matches what the importer will propose.
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE source_tracks SET title='Mike''s Song' WHERE artist_id=@artistId AND track_position=2",
                new { artistId }
            )
        );

        RecordingConfig["RecordingMetadata:PublishTitles"] = "true";
        await QueueRecordings();
        await Import();
        (await RecordingTracks())
            .Select(t => t.Title)
            .Should()
            .Equal("Tuning", "Mike's Song", "Crosseyed and Painless >", tags[3]);
        recordingModel.Calls.Should().Be(1);

        // A change confined to the notes must not turn the existing local
        // correction into an importer-owned title on the next refresh.
        data["metadata"]!["notes"] = "Recorded from the balcony.";
        await Import(item: RecordingId);

        // A vocabulary edit invalidates the extraction cache, but the upstream
        // recording still has the same tags when we withdraw the cleanup.
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                INSERT INTO norm.songs(id,artist_uuid,name,slug,kind,author_type,author_ref,run_uuid)
                SELECT @song,artist_uuid,'Reba','reba',kind,author_type,author_ref,run_uuid
                FROM norm.songs WHERE artist_uuid=@artistUuid LIMIT 1
                """,
                new { artistUuid, song = SongId.New().Value }
            )
        );
        RecordingConfig["RecordingMetadata:PublishTitles"] = "false";
        await Import(item: RecordingId);
        (await RecordingTracks())
            .Select(t => t.Title)
            .Should()
            .Equal(tags[0], "Mike's Song", tags[2], tags[3]);
    }

    [Test]
    public async Task RecordingNotesCorrectCachedFilenamesAndKeepThemThroughAnOutage()
    {
        using var settings = EnableNotes("Combined");
        await SeedRecordingSongs("Mike's Song", "Crosseyed and Painless");
        var data = SheetMetadata();
        var files = (JArray)data["files"]!;
        files.Last!.Remove();
        string[] names =
        [
            "01 Crowd.mp3",
            "02 Mike_s Song.mp3",
            "03 Croseyed And Painless.mp3",
            "04 Shade.mp3",
        ];
        for (var i = 0; i < files.Count; i++)
        {
            files[i]["name"] = names[i];
        }
        data["metadata"]!["description"] =
            "Set 1\n01 - Crowd\n02 - Mike's Song >\n03 - Crosseyed And Painless\n04 - Shade";
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? data.ToString() : Listing;

        RecordingConfig["RecordingMetadata:PublishTitles"] = "false";
        await Import(item: RecordingId);
        (await RecordingTracks()).Select(t => t.Title).Should().Equal(names);

        RecordingConfig["RecordingMetadata:PublishTitles"] = "true";
        await QueueRecordings();
        await Import();
        string[] expected = ["Crowd", "Mike's Song >", "Crosseyed And Painless", "Shade"];
        (await RecordingTracks()).Select(t => t.Title).Should().Equal(expected);
        recordingModel.Calls.Should().Be(1);

        recordingModel.Unavailable = true;
        await Import(item: RecordingId);
        (await RecordingTracks()).Select(t => t.Title).Should().Equal(expected);

        recordingModel.Unavailable = false;
        RecordingConfig["RecordingMetadata:PublishTitles"] = "false";
        await Import(item: RecordingId);
        (await RecordingTracks()).Select(t => t.Title).Should().Equal(names);
    }

    [Test]
    public async Task RecordingNotesKeepTheLastReadingOnlyWhileProviderInputMatches()
    {
        using var settings = EnableNotes("Combined");
        var data = SheetMetadata();
        data["files"]!.Last!["md5"] = Convert.ToHexString(
            MD5.HashData(Encoding.UTF8.GetBytes(Sheet))
        );
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? data.ToString()
            : uri.AbsolutePath.StartsWith("/download/") ? Sheet
            : Listing;
        await Import(item: RecordingId);
        recordingModel.Unavailable = true;
        await Import(item: RecordingId);
        recordingModel.Unavailable = false;
        await Import(item: RecordingId);
        (await RecordingTracks()).Last().Should().Be(("Morning Dew", 1));
        (
            await db.WithWriteConnection(c =>
                c.ExecuteScalarAsync<int>(
                    "SELECT attempts FROM source_recording_metadata m JOIN sources s ON m.source_uuid=s.uuid WHERE s.artist_id=@artistId",
                    new { artistId }
                )
            )
        )
            .Should()
            .Be(1);

        recordingModel.Unavailable = true;
        data["metadata"]!["description"] = "Different recording";
        await Import(item: RecordingId);
        (await RecordingTracks()).Last().Should().Be(("t04.mp3", 0));
        recordingModel.Unavailable = false;
        await Import(item: RecordingId);
        (await RecordingTracks()).Last().Should().Be(("Morning Dew", 1));
    }

    [Test]
    public async Task RecordingNotesRecheckReplacedAudioAndRespectLaterRulings()
    {
        using var settings = EnableNotes();
        var config = RecordingConfig;
        var metadata = SheetMetadata();
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? metadata.ToString()
            : uri.AbsolutePath.StartsWith("/download/") ? Sheet
            : Listing;
        await Import(item: RecordingId);
        (await RecordingTracks()).First().Title.Should().Be("Bertha");

        metadata["metadata"]!["taper"] = null;
        metadata["files"]![0]!["title"] = "Native opening";
        metadata["files"]![0]!["md5"] = "new-audio";
        await Import(item: RecordingId);
        (await RecordingNotesRow()).Taper.Should().Be("Jane Smith");
        (await RecordingTracks()).First().Title.Should().Be("Native opening");
        (await RecordingTracks()).Last().Title.Should().Be("Morning Dew");

        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                UPDATE source_tracks SET title='Manual title' WHERE artist_id=@artistId AND track_position=4;
                INSERT INTO norm.runs(uuid,author_type,author_ref) VALUES (@run,'moderator','test');
                INSERT INTO norm.track_songs(track_uuid,part,author_type,author_ref,run_uuid)
                  SELECT uuid,1,'moderator','test',@run FROM source_tracks
                  WHERE artist_id=@artistId AND track_position=4 AND NOT is_orphaned
                """,
                new { artistId, run = Guid.NewGuid() }
            )
        );
        config["RecordingMetadata:Mode"] = null;
        await Import(item: RecordingId);
        await Import(item: RecordingId);
        (await RecordingTracks())
            .Should()
            .Equal(("Native opening", 0), ("t02.mp3", 0), ("t03.mp3", 0), ("Manual title", 0));
        config["RecordingMetadata:Mode"] = "Parser";
        await Import(item: RecordingId);
        (await RecordingTracks())
            .Should()
            .Equal(
                ("Native opening", 0),
                ("Cassidy", 0),
                ("Eyes of the World", 1),
                ("Manual title", 1)
            );

        ((JArray)metadata["files"]!).Insert(
            0,
            JObject.FromObject(
                new
                {
                    name = "t00.mp3",
                    format = "VBR MP3",
                    title = "Intro",
                    length = "0:18",
                    md5 = "intro",
                }
            )
        );
        await Import(item: RecordingId);
        (await RecordingTracks())
            .Select(r => r.Title)
            .Should()
            .HaveCount(5)
            .And.EndWith("Manual title");
    }

    [Test]
    public async Task RecordingNotesReusePaidReplyAfterParserChanges()
    {
        using var settings = EnableNotes("Combined");
        ServeRecording();
        await Import(item: RecordingId);
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "UPDATE source_recording_metadata SET fingerprint='previous-version' WHERE source_uuid IN (SELECT uuid FROM sources WHERE artist_id=@artistId)",
                new { artistId }
            )
        );
        await RunProviderJob(RecordingId);
        recordingModel.Calls.Should().Be(1);
        (await RecordingNotesRow()).Taper.Should().Be("Jane Smith");
    }

    [Test]
    public async Task RecordingNotesWriteFailureRollsBackOnlyTheEnhancement()
    {
        using var settings = EnableNotes();
        ServeRecording();
        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                "ALTER TABLE source_recording_metadata ADD CONSTRAINT test_fail CHECK(result IS NULL) NOT VALID"
            )
        );
        try
        {
            (await Import(item: RecordingId)).FailedItems.Should().Be(0);
            (await Catalog()).Should().ContainSingle();
        }
        finally
        {
            await db.WithWriteConnection(c =>
                c.ExecuteAsync("ALTER TABLE source_recording_metadata DROP CONSTRAINT test_fail")
            );
        }
        await Import(item: RecordingId);
        (await RecordingNotesRow()).Taper.Should().Be("Jane Smith");
    }
}
