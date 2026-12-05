using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Relisten.Accounts.Contracts.Playlists;

namespace RelistenUserService.Playlists;

/// <summary>The versioned playlist JSON format, also used for durable revision envelopes.</summary>
public static class PlaylistJson
{
    public static JsonSerializerOptions Options { get; } =
        new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = true,
            // PostgreSQL jsonb does not preserve the discriminator's position in an object.
            AllowOutOfOrderMetadataProperties = true,
        };

    // During a rolling deploy, the old server still reads these durable envelopes
    // with strict deserialization. Writes that use no guide, sharing or range features keep the old shape.
    internal static JsonSerializerOptions StoredOptions { get; } =
        new(Options)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers = { OmitRedundantFields },
            },
        };

    private static void OmitRedundantFields(JsonTypeInfo type)
    {
        if (type.Type == typeof(PlaylistSummary))
        {
            // Online counters have no content revision and do not belong in the change feed.
            // Catalog facts are written after the summary is serialized, so the feed reads
            // them live (LibraryReadService) rather than storing a value older servers reject.
            foreach (
                var metric in new[]
                {
                    "follower_count",
                    "popularity",
                    "popularity_as_of",
                    "duration_seconds",
                    "artist_ids",
                }
            )
            {
                type.Properties.Single(property => property.Name == metric).ShouldSerialize = (
                    _,
                    _
                ) => false;
            }
            type.Properties.Single(property => property.Name == "track_count").ShouldSerialize = (
                value,
                _
            ) => value is PlaylistSummary summary && summary.TrackCount != summary.EntryCount;
            type.Properties.Single(property => property.Name == "public_code").ShouldSerialize = (
                _,
                code
            ) => code is not null;
            type.Properties.Single(property => property.Name == "published").ShouldSerialize = (
                _,
                published
            ) => published is true;
            type.Properties.Single(property => property.Name == "taken_down").ShouldSerialize = (
                _,
                takenDown
            ) => takenDown is true;
            type.Properties.Single(property => property.Name == "description").ShouldSerialize = (
                _,
                description
            ) => description is not null;
        }
        else if (
            type.Type == typeof(PlaylistSegmentUpserted)
            || type.Type == typeof(PlaylistEntryUpserted)
        )
        {
            type.Properties.Single(property => property.Name == "description").ShouldSerialize = (
                _,
                description
            ) => description is not null;
            if (type.Type == typeof(PlaylistEntryUpserted))
            {
                foreach (var end in new[] { "start_ms", "end_ms" })
                {
                    type.Properties.Single(property => property.Name == end).ShouldSerialize = (
                        _,
                        value
                    ) => value is not null;
                }
            }
        }
        else if (type.Type == typeof(PlaylistMetadataUpdated))
        {
            // A missing crossfade reads back as the default, which every revision stored
            // before ranges had.
            type.Properties.Single(property => property.Name == "crossfade_ms").ShouldSerialize = (
                _,
                crossfade
            ) => crossfade is not PlaylistCrossfade.DefaultMs;
        }
    }
}
