using System.Net;
using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Relisten.Accounts.Contracts.Identifiers;
using Relisten.Accounts.Contracts.Playlists;

namespace RelistenUserServiceTests;

public sealed partial class TestPlaylistApi
{
    [Test]
    public async Task A_ranged_playlist_round_trips_through_snapshot_changes_and_a_copy()
    {
        var artist = await SeedArtistAsync(600, 300, 100);
        // A jam from the middle, the tail of a track, and an end past the file's end.
        var jam = new PlaylistEntryInput(
            PlaylistEntryId.New(),
            artist.Tracks[0],
            StartMs: 30_000,
            EndMs: 90_000
        );
        var tail = new PlaylistEntryInput(
            PlaylistEntryId.New(),
            artist.Tracks[1],
            StartMs: 290_000
        );
        var clamped = new PlaylistEntryInput(
            PlaylistEntryId.New(),
            artist.Tracks[2],
            EndMs: 500_000
        );
        var text = new PlaylistEntryInput(PlaylistEntryId.New(), Description: "Between clips");
        var create = PlaylistOf() with
        {
            Metadata = new("Clips", CrossfadeMs: 2_500),
            Segments = [new(PlaylistSegmentId.New(), [jam, tail, text, clamped])],
        };
        await ReadResponse<PlaylistCreated>(HttpMethod.Post, "/v1/playlists", create);
        var id = create.PlaylistId;

        var created = await Snapshot(id);
        created.Metadata.CrossfadeMs.Should().Be(2_500);
        created
            .Segments.Single()
            .Entries.Select(entry => (entry.StartMs, entry.EndMs))
            .Should()
            .Equal((30_000, 90_000), (290_000, null), (null, null), (null, 500_000));
        using (var wire = JsonDocument.Parse(await RawSnapshot(id)))
        {
            // Unset ends are sent as null, not left out.
            var textEntry = wire.RootElement.GetProperty("segments")[0].GetProperty("entries")[2];
            textEntry.GetProperty("start_ms").ValueKind.Should().Be(JsonValueKind.Null);
            textEntry.GetProperty("end_ms").ValueKind.Should().Be(JsonValueKind.Null);
        }
        // 60 s of the jam, the last 10 s of the second track, all 100 s of the third.
        (await OwnedDuration(id))
            .Should()
            .Be(170);

        var setStart = Op(
            "update_entry",
            new UpdatePlaylistEntry(jam.EntryId, StartMs: new(true, 60_000))
        );
        var edits = new PlaylistBatchRequest(
            1,
            [
                setStart,
                Op("update_entry", new UpdatePlaylistEntry(tail.EntryId, StartMs: new(true, null))),
                Op("update_entry", new UpdatePlaylistEntry(jam.EntryId, new(true, "The jam"))),
                Op("update_metadata", new UpdatePlaylistMetadata(CrossfadeMs: 0)),
            ]
        );
        var applied = await Apply(id, edits);
        applied.Results.Should().OnlyContain(result => result.Status == "applied");
        applied.HeadRevision.Should().Be(5);

        var edited = await Snapshot(id);
        edited.Metadata.CrossfadeMs.Should().Be(0);
        var entries = edited.Segments.Single().Entries;
        // Setting one end keeps the stored other end; a description edit leaves the range.
        entries[0]
            .Should()
            .BeEquivalentTo(
                new
                {
                    StartMs = 60_000,
                    EndMs = 90_000,
                    Description = "The jam",
                }
            );
        entries[1].Should().BeEquivalentTo(new { StartMs = (int?)null, EndMs = (int?)null });
        (await OwnedDuration(id)).Should().Be(30 + 300 + 100);

        var changes = await Changes(id, 1);
        ReplayStructure(created, changes)
            .Should()
            .BeEquivalentTo(edited.Segments, options => options.WithStrictOrdering());
        changes.Revisions[^1].Changes.Should().Equal(new PlaylistMetadataUpdated("Clips", null, 0));

        // A retry of the same operation ID with another range is a different edit.
        await Problem(
            await Send(
                HttpMethod.Post,
                $"/v1/playlists/{id}/operations:batch",
                new PlaylistBatchRequest(
                    1,
                    [
                        setStart with
                        {
                            Payload = new UpdatePlaylistEntry(
                                jam.EntryId,
                                StartMs: new(true, 61_000)
                            ),
                        },
                    ]
                )
            ),
            409,
            "idempotency_conflict"
        );

        var publication = await Publish(id);
        var publicSnapshot = await Read<PublicPlaylistSnapshot>(
            await _client.GetAsync($"/v1/public-playlists/{publication.PublicCode}")
        );
        publicSnapshot.Metadata.CrossfadeMs.Should().Be(0);
        publicSnapshot.Segments.Should().BeEquivalentTo(edited.Segments);

        var copy = await CopyAsListener(publication);
        copy.Metadata.CrossfadeMs.Should().Be(0);
        copy.Segments.Single()
            .Entries.Select(entry => (entry.TrackId, entry.StartMs, entry.EndMs))
            .Should()
            .Equal(
                entries.Select(entry => (entry.TrackId, entry.StartMs, entry.EndMs)),
                "a copy plays what the source plays"
            );
    }

    [Test]
    public async Task Refused_ranges_leave_the_playlist_unchanged()
    {
        var track = new PlaylistEntryInput(PlaylistEntryId.New(), Track, EndMs: 90_000);
        var text = new PlaylistEntryInput(PlaylistEntryId.New(), Description: "Words");
        var create = NewPlaylist() with
        {
            Segments = [new(PlaylistSegmentId.New(), [track, text])],
        };
        await ReadResponse<PlaylistCreated>(HttpMethod.Post, "/v1/playlists", create);
        var id = create.PlaylistId;

        PlaylistOperationPayload[] refused =
        [
            // Measured against the stored end_ms: 3 s is shorter than the 5 s minimum.
            new UpdatePlaylistEntry(track.EntryId, StartMs: new(true, 87_000)),
            new UpdatePlaylistEntry(track.EntryId, StartMs: new(true, -1)),
            new UpdatePlaylistEntry(text.EntryId, StartMs: new(true, 0)),
            new InsertPlaylistEntries(
                create.Segments[0].SegmentId,
                [new(PlaylistEntryId.New(), Track, StartMs: 10_000, EndMs: 12_000)]
            ),
            new InsertPlaylistEntries(
                create.Segments[0].SegmentId,
                [new(PlaylistEntryId.New(), Description: "Ranged words", EndMs: 60_000)]
            ),
            new UpdatePlaylistMetadata(CrossfadeMs: 12_001),
        ];
        foreach (var payload in refused)
        {
            var type = payload switch
            {
                UpdatePlaylistEntry => "update_entry",
                InsertPlaylistEntries => "insert_entries",
                _ => "update_metadata",
            };
            await Problem(
                await Send(
                    HttpMethod.Post,
                    $"/v1/playlists/{id}/operations:batch",
                    new PlaylistBatchRequest(1, [Op(type, payload)])
                ),
                422,
                "invalid_playlist_operation"
            );
        }
        (await Snapshot(id)).Revision.Should().Be(1);

        await Problem(
            await Send(
                HttpMethod.Post,
                "/v1/playlists",
                NewPlaylist(1) with
                {
                    Metadata = new("Too long a fade", CrossfadeMs: 13_000),
                }
            ),
            422,
            "invalid_playlist_operation"
        );

        // Clearing the end that a short start would have collided with is accepted.
        var cleared = await Apply(
            id,
            new(
                1,
                [
                    Op(
                        "update_entry",
                        new UpdatePlaylistEntry(
                            track.EntryId,
                            StartMs: new(true, 87_000),
                            EndMs: new(true, null)
                        )
                    ),
                ]
            )
        );
        cleared.Results.Single().Status.Should().Be("applied");
        (await Snapshot(id))
            .Segments.Single()
            .Entries[0]
            .Should()
            .BeEquivalentTo(new { StartMs = 87_000, EndMs = (int?)null });
    }

    private async Task<string> RawSnapshot(PlaylistId id)
    {
        using var response = await Send(HttpMethod.Get, $"/v1/playlists/{id}/snapshot");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<int> OwnedDuration(PlaylistId id) =>
        (await ReadResponse<PlaylistList>(HttpMethod.Get, "/v1/playlists"))
            .Playlists.Single(row => row.PlaylistId == id)
            .DurationSeconds;

    private async Task<PlaylistSnapshot> CopyAsListener(PlaylistPublication publication)
    {
        var listener = await NewSharingListener();
        var copy = await Read<PlaylistCreated>(
            await Send(
                HttpMethod.Post,
                $"/v1/public-playlists/{publication.PublicCode}/copy",
                new CopyPublicPlaylistRequest(1, CommandId.New()),
                actor: listener
            )
        );
        return await Read<PlaylistSnapshot>(
            await Send(HttpMethod.Get, $"/v1/playlists/{copy.PlaylistId}/snapshot", actor: listener)
        );
    }
}
