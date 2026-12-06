using System.Text.Json;
using System.Text.Json.Serialization;
using Relisten.Accounts.Contracts.Identifiers;

namespace Relisten.Accounts.Contracts.Playlists;

/// <summary>Distinguishes an omitted text patch from an explicit null.</summary>
[JsonConverter(typeof(OptionalTextConverter))]
public readonly record struct OptionalText(bool IsPresent, string? Value);

public sealed class OptionalTextConverter : JsonConverter<OptionalText>
{
    public override bool HandleNull => true;

    public override OptionalText Read(
        ref Utf8JsonReader reader,
        Type type,
        JsonSerializerOptions options
    ) =>
        reader.TokenType switch
        {
            JsonTokenType.Null => new(true, null),
            JsonTokenType.String => new(true, reader.GetString()),
            _ => throw new JsonException("Expected text or null."),
        };

    public override void Write(
        Utf8JsonWriter writer,
        OptionalText value,
        JsonSerializerOptions options
    ) => writer.WriteStringValue(value.Value);
}

/// <summary>Distinguishes an omitted number patch from an explicit null.</summary>
[JsonConverter(typeof(OptionalIntConverter))]
public readonly record struct OptionalInt(bool IsPresent, int? Value);

public sealed class OptionalIntConverter : JsonConverter<OptionalInt>
{
    public override bool HandleNull => true;

    public override OptionalInt Read(
        ref Utf8JsonReader reader,
        Type type,
        JsonSerializerOptions options
    ) =>
        reader.TokenType switch
        {
            JsonTokenType.Null => new(true, null),
            JsonTokenType.Number when reader.TryGetInt32(out var value) => new(true, value),
            _ => throw new JsonException("Expected an integer or null."),
        };

    public override void Write(
        Utf8JsonWriter writer,
        OptionalInt value,
        JsonSerializerOptions options
    )
    {
        if (value.Value is { } number)
        {
            writer.WriteNumberValue(number);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}

/// <summary>
/// The length of every join between entries that do not play seamlessly. Which joins
/// those are is the client's rule; the playlist stores only the length.
/// </summary>
public static class PlaylistCrossfade
{
    public const int DefaultMs = 4_000;
    public const int MaximumMs = 12_000;
}

/// <summary>
/// Requests may omit <c>crossfade_ms</c> (a new playlist gets the default); responses
/// always carry it.
/// </summary>
public sealed record PlaylistMetadata(
    string Name,
    string? Description = null,
    int? CrossfadeMs = null
);

/// <summary>
/// <c>start_ms</c> and <c>end_ms</c> are times in the track's file; null is its start or
/// end. Only track entries take a range.
/// </summary>
public sealed record PlaylistEntryInput(
    PlaylistEntryId EntryId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TrackId = null,
    string? Description = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? StartMs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? EndMs = null
);

public sealed record PlaylistSegmentInput(
    PlaylistSegmentId SegmentId,
    IReadOnlyList<PlaylistEntryInput> Entries,
    string? Description = null
);

public sealed record CreatePlaylistRequest(
    int ContractVersion,
    CommandId CommandId,
    PlaylistId PlaylistId,
    PlaylistMetadata Metadata,
    IReadOnlyList<PlaylistSegmentInput> Segments
);

public sealed record ArchivePlaylistRequest(
    int ContractVersion,
    CommandId CommandId,
    bool Archived
);

public sealed record PlaylistBatchRequest(
    int ContractVersion,
    IReadOnlyList<PlaylistOperation> Operations
)
{
    /// <summary>Requires this playlist revision before applying any new operations.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ExpectedRevision { get; init; }
}

// The discriminator and typed payload are read together; arbitrary JSON never reaches the domain.
[JsonConverter(typeof(PlaylistOperationConverter))]
public sealed record PlaylistOperation(
    PlaylistOperationId OperationId,
    long BaseRevision,
    string OperationType,
    PlaylistOperationPayload Payload
);

public abstract record PlaylistOperationPayload;

public sealed record UpdatePlaylistMetadata(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        OptionalText Name = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        OptionalText Description = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? CrossfadeMs = null
) : PlaylistOperationPayload;

public sealed record InsertPlaylistSegment(
    PlaylistSegmentId SegmentId,
    IReadOnlyList<PlaylistEntryInput> Entries,
    PlaylistSegmentId? AfterSegmentId = null,
    PlaylistSegmentId? BeforeSegmentId = null,
    string? Description = null
) : PlaylistOperationPayload;

public sealed record UpdatePlaylistSegment(
    PlaylistSegmentId SegmentId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        OptionalText Description = default
) : PlaylistOperationPayload;

public sealed record MovePlaylistSegment(
    PlaylistSegmentId SegmentId,
    PlaylistSegmentId? AfterSegmentId = null,
    PlaylistSegmentId? BeforeSegmentId = null
) : PlaylistOperationPayload;

public sealed record DeletePlaylistSegment(PlaylistSegmentId SegmentId) : PlaylistOperationPayload;

public sealed record InsertPlaylistEntries(
    PlaylistSegmentId SegmentId,
    IReadOnlyList<PlaylistEntryInput> Entries,
    PlaylistEntryId? AfterEntryId = null,
    PlaylistEntryId? BeforeEntryId = null
) : PlaylistOperationPayload;

public sealed record MovePlaylistEntry(
    PlaylistEntryId EntryId,
    PlaylistEntryDestination Destination
) : PlaylistOperationPayload;

public sealed record DeletePlaylistEntry(PlaylistEntryId EntryId) : PlaylistOperationPayload;

/// <summary>
/// Each field is a patch: present sets it, null clears it, absent leaves it alone.
/// </summary>
public sealed record UpdatePlaylistEntry(
    PlaylistEntryId EntryId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        OptionalText Description = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        OptionalInt StartMs = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        OptionalInt EndMs = default
) : PlaylistOperationPayload;

public sealed record PlaylistEntryDestination(
    PlaylistSegmentId? SegmentId = null,
    PlaylistSegmentId? NewSegmentId = null,
    PlaylistEntryId? AfterEntryId = null,
    PlaylistEntryId? BeforeEntryId = null,
    PlaylistSegmentId? AfterSegmentId = null,
    PlaylistSegmentId? BeforeSegmentId = null
);

public sealed class PlaylistOperationConverter : JsonConverter<PlaylistOperation>
{
    private sealed record Envelope(
        PlaylistOperationId OperationId,
        long BaseRevision,
        string OperationType,
        JsonElement Payload
    );

    public override PlaylistOperation Read(
        ref Utf8JsonReader reader,
        Type type,
        JsonSerializerOptions options
    )
    {
        var envelope =
            JsonSerializer.Deserialize<Envelope>(ref reader, options)
            ?? throw new JsonException("Expected an operation.");
        var payloadType = envelope.OperationType switch
        {
            "update_metadata" => typeof(UpdatePlaylistMetadata),
            "insert_segment" => typeof(InsertPlaylistSegment),
            "update_segment" => typeof(UpdatePlaylistSegment),
            "move_segment" => typeof(MovePlaylistSegment),
            "delete_segment" => typeof(DeletePlaylistSegment),
            "insert_entries" => typeof(InsertPlaylistEntries),
            "update_entry" => typeof(UpdatePlaylistEntry),
            "move_entry" => typeof(MovePlaylistEntry),
            "delete_entry" => typeof(DeletePlaylistEntry),
            _ => throw new JsonException("Unknown operation_type."),
        };
        var payload =
            (PlaylistOperationPayload?)envelope.Payload.Deserialize(payloadType, options)
            ?? throw new JsonException("Expected an operation payload.");
        return new(envelope.OperationId, envelope.BaseRevision, envelope.OperationType, payload);
    }

    public override void Write(
        Utf8JsonWriter writer,
        PlaylistOperation value,
        JsonSerializerOptions options
    )
    {
        writer.WriteStartObject();
        writer.WritePropertyName("operation_id");
        JsonSerializer.Serialize(writer, value.OperationId, options);
        writer.WriteNumber("base_revision", value.BaseRevision);
        writer.WriteString("operation_type", value.OperationType);
        writer.WritePropertyName("payload");
        JsonSerializer.Serialize(writer, value.Payload, value.Payload.GetType(), options);
        writer.WriteEndObject();
    }
}
