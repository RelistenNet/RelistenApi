using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Relisten.Normalization.Songs;

namespace RelistenApiTests.Ingestion;

public partial class TestIngestionPersistence
{
    private readonly ModelStub recordingModel = new();
    private const string RecordingId = "fixture-2000-01-01";

    private sealed class ModelStub : ICatalogueModel
    {
        public string ModelId => "test-recordings";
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
        var config = RecordingConfig;
        var values = new Dictionary<string, string?>
        {
            ["OpenAI:Model"] = recordingModel.ModelId,
            ["RecordingMetadata:Mode"] = mode,
            ["RecordingMetadata:PublishCredits"] = "true",
            ["RecordingMetadata:PublishRecordingType"] = "true",
            ["RecordingMetadata:PublishSoundboard"] = "true",
            ["RecordingMetadata:PublishEquipment"] = "true",
            ["RecordingMetadata:PublishVenue"] = "true",
            ["RecordingMetadata:PublishLocation"] = "true",
            ["RecordingMetadata:PublishTitles"] = "true",
            ["RecordingMetadata:PublishSets"] = "true",
            ["RecordingMetadata:Rollback"] = "false",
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
        await RunProviderJob(null);
        (await Read()).Should().Be(first);
        try
        {
            RecordingConfig["RecordingMetadata:RollbackEquipment"] = "true";
            await RunProviderJob(null);
            (await Read()).Should().Be(("AUD", (string?)null));
        }
        finally
        {
            RecordingConfig["RecordingMetadata:RollbackEquipment"] = null;
        }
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
        RecordingConfig["RecordingMetadata:PublishCredits"] = "false";
        await RunProviderJob(null);
        (await RecordingNotesRow()).Transfer.Should().Be("Bob Jones");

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
        RecordingConfig["RecordingMetadata:Rollback"] = "true";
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

    private Task MakeRetryDue() =>
        db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                UPDATE source_recording_metadata SET retry_at=now() WHERE source_uuid IN (SELECT uuid FROM sources WHERE artist_id=@artistId)
                """,
                new { artistId }
            )
        );

    private void ServeRecording(string title = "Good title")
    {
        var metadata = JObject.Parse(Metadata(title));
        metadata["metadata"]!["description"] = "Taped by: Jane Smith";
        upstream.Respond = uri =>
            uri.AbsolutePath.StartsWith("/metadata/") ? metadata.ToString() : Listing;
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
            await MakeRetryDue();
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
        var partial = await RecordingNotesRow();
        JObject.Parse(partial.Proposal)["Complete"]!.Value<bool>().Should().BeFalse();
        partial.Transfer.Should().BeNullOrEmpty();
        await MakeRetryDue();
        response = Sheet;
        await Import();
        var row = await RecordingNotesRow();
        row.Taper.Should().Be("Native credit");
        row.Transfer.Should().Be("Bob Jones");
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
        (await RecordingTracks()).Last().Should().Be(("Morning Dew", 1));
        config["RecordingMetadata:Rollback"] = "true";
        await Import(item: RecordingId);
        (await RecordingTracks())
            .Should()
            .Equal(("t01.mp3", 0), ("t02.mp3", 0), ("t03.mp3", 0), ("t04.mp3", 0));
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
        config["RecordingMetadata:Rollback"] = "true";
        await Import(item: RecordingId);
        await Import(item: RecordingId);
        (await RecordingTracks()).Last().Title.Should().Be("Manual title");
        config["RecordingMetadata:Rollback"] = "false";
        await Import(item: RecordingId);
        (await RecordingTracks())
            .Should()
            .Equal(("Native opening", 0), ("t02.mp3", 0), ("t03.mp3", 0), ("Manual title", 0));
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
