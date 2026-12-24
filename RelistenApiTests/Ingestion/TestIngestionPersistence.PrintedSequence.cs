using System.Text.Json;
using Dapper;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Relisten.Import;
using Relisten.Normalization.Recordings;

namespace RelistenApiTests.Ingestion;

public partial class TestIngestionPersistence
{
    [Test]
    public async Task RecordingNotesRealignOnlyThePrintedSongsAndRememberTheirFiles()
    {
        using var settings = EnableNotes("Combined");
        const string second = "fixture-2000-01-01-second";
        const string third = "fixture-2000-01-01-third";
        string[] songs = ["Carini", "Mr. Completely", "Tweezer Reprise", "Grind", "Bathtub Gin"];
        int[] durations = [125, 296, 309, 191, 245, 118, 835];
        string[] reference = ["Intro", .. songs[..3], "Crowd", .. songs[3..]];
        var listed = RecordingId;
        upstream.Respond = uri =>
        {
            if (!uri.AbsolutePath.StartsWith("/metadata/"))
            {
                return Listing.Replace(RecordingId, listed);
            }
            var item = uri.Segments.Last();
            var data = JObject.Parse(Metadata("t01.mp3"));
            data["metadata"]!["identifier"] = item;
            data["files"] = JArray.FromObject(
                durations.Select(
                    (d, i) =>
                        new
                        {
                            name = $"t{i + 1:00}.mp3",
                            format = "VBR MP3",
                            length = (d + (item == third ? 1 : 0)).ToString(),
                            title = item == RecordingId ? null : reference[i],
                            md5 = "fixture",
                        }
                )
            );
            return data.ToString();
        };

        await Refresh(RecordingId);
        await SeedPartialList(songs, durations);
        await Refresh(RecordingId);
        await Refresh(second);
        await Refresh(RecordingId);
        (await TargetTitles())
            .Should()
            .Equal(
                "Carini > Mr. Completely",
                "Tweezer Reprise",
                "Grind",
                "t04.mp3",
                "t05.mp3",
                "t06.mp3",
                "Bathtub Gin"
            );

        await Refresh(third);
        await Refresh(RecordingId);
        string[] expected = ["t01.mp3", "Carini >", songs[1], songs[2], "t05.mp3", .. songs[3..]];
        Task<int> Encore() =>
            db.WithWriteConnection(c =>
                c.QuerySingleAsync<int>(
                    """
                    SELECT min(t.track_position) FROM source_tracks t
                    JOIN source_sets ss ON ss.id=t.source_set_id JOIN sources s ON s.id=t.source_id
                    WHERE s.artist_id=@artistId AND s.upstream_identifier=@RecordingId AND ss.is_encore AND NOT t.is_orphaned
                    """,
                    new { artistId, RecordingId }
                )
            );
        (await Encore()).Should().Be(5);
        (await TargetTitles()).Should().Equal(expected);

        await db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                UPDATE sources SET show_id=NULL WHERE artist_id=@artistId AND upstream_identifier=@third
                """,
                new { third, artistId }
            )
        );
        await Refresh(RecordingId);
        (await TargetTitles()).Should().Equal(expected);

        RecordingConfig["RecordingMetadata:PublishTitles"] = "false";
        await Refresh(RecordingId);
        (await TargetTitles())
            .Should()
            .Equal(Enumerable.Range(1, durations.Length).Select(n => $"t{n:00}.mp3"));

        (await Encore()).Should().Be(5);
        RecordingConfig["RecordingMetadata:PublishTitles"] = "true";
        await Refresh(RecordingId);
        (await TargetTitles()).Should().Equal(expected);

        // Same input, stronger new placements. The old receipt no longer wins.
        var proposal = JsonSerializer.Deserialize<RecordingProposal>(
            (await RecordingNotesRow()).Proposal
        )!;
        var exact = proposal with
        {
            Titles = proposal
                .Titles.Select(t =>
                    t with
                    {
                        Support = t.Support! with { Confidence = Confidence.Exact },
                    }
                )
                .ToArray(),
        };
        await SaveTestProposal(exact);
        await Refresh(RecordingId);
        (await TargetTitles()).First().Should().Be("Carini > Mr. Completely");

        async Task Refresh(string item)
        {
            listed = item;
            (await Import(item: item)).FailedItems.Should().Be(0);
        }
    }

    private async Task SeedPartialList(string[] songs, int[] durations)
    {
        var cached = JsonSerializer.Deserialize<RecordingProposal>(
            (await RecordingNotesRow()).Proposal
        )!;
        var printed = songs
            .Select(
                (s, i) =>
                    new PrintedSong(
                        s,
                        i + 1,
                        i < 3 ? "Set 2" : "Encore",
                        new Evidence("sheet.txt", i + 1, i == 0 ? s + " >" : s)
                    )
            )
            .ToArray();
        // The cached reading merged the first two songs and put Grind on the end of set two.
        string[] guesses = ["Carini > Mr. Completely", songs[2], songs[3], songs[4]];
        int[] positions = [1, 2, 3, durations.Length];
        var fills = guesses
            .Select(
                (s, i) =>
                {
                    var position = positions[i];
                    var file = $"t{position:00}.mp3";
                    return new PlayableTrack(
                        position,
                        file,
                        durations[position - 1],
                        s,
                        file,
                        TitleAction.FillGap,
                        [],
                        new Support(
                            Confidence.Likely,
                            "partial list",
                            printed[i == 0 ? 0 : i + 1].Evidence
                        )
                    );
                }
            )
            .ToArray();
        var proposal = cached with
        {
            Setlist = printed,
            Titles = fills,
            Review = [],
            Sets =
            [
                new("Set 2", 1, null),
                new(
                    "Encore",
                    3,
                    new Support(Confidence.Likely, "model", new Evidence("sheet.txt", 9, "Encore")),
                    HeadingMatch.Model
                ),
            ],
        };
        await SaveTestProposal(proposal);
    }

    private Task SaveTestProposal(RecordingProposal proposal) =>
        db.WithWriteConnection(c =>
            c.ExecuteAsync(
                """
                UPDATE source_recording_metadata m SET result=@result::jsonb
                FROM sources s WHERE m.source_uuid=s.uuid AND s.artist_id=@artistId AND s.upstream_identifier=@RecordingId
                """,
                new
                {
                    artistId,
                    RecordingId,
                    result = JsonSerializer.Serialize(proposal),
                }
            )
        );

    private Task<IEnumerable<string>> TargetTitles() =>
        db.WithWriteConnection(c =>
            c.QueryAsync<string>(
                """
                SELECT t.title FROM source_tracks t JOIN sources s ON s.id=t.source_id
                WHERE s.artist_id=@artistId AND s.upstream_identifier=@RecordingId
                AND NOT t.is_orphaned ORDER BY t.track_position
                """,
                new { artistId, RecordingId }
            )
        );
}
