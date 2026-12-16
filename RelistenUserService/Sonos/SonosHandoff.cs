using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Relisten.Identifiers;
using RelistenUserService.Identity.Entities;
using RelistenUserService.Persistence;
using RelistenUserService.Playlists;

namespace RelistenUserService.Sonos;

public sealed record SonosHandoffRequest(
    Guid RequestId,
    string GroupId,
    string[]? TrackIds,
    int StartIndex,
    int PositionMillis,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        SonosOccurrenceInput[]? Occurrences = null
)
{
    internal SonosOccurrenceInput[]? QueueEntries()
    {
        if (TrackIds is null)
        {
            return Occurrences;
        }

        if (Occurrences is not null || TrackIds.Length > SonosHandoff.MaximumQueueOccurrences)
        {
            return null;
        }

        return TrackIds.Select(SonosOccurrenceInput.FromTrackId).ToArray();
    }
}

public sealed record SonosOccurrenceInput(
    string OccurrenceId,
    string TrackId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? PlaylistId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? PlaylistEntryId = null,
    // Omitted fields must not change the hash of a previous whole-track request.
    [property:
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
        JsonNumberHandling(JsonNumberHandling.Strict)
    ] int? StartMs = null,
    [property:
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
        JsonNumberHandling(JsonNumberHandling.Strict)
    ]
        int? EndMs = null
)
{
    // Legacy track_ids requests use the server-generated item ID for both identities.
    internal string? LegacyItemId { get; private init; }

    internal static SonosOccurrenceInput FromTrackId(string trackId)
    {
        var id = Guid.CreateVersion7().ToString();
        return new(id, trackId) { LegacyItemId = id };
    }

    internal bool IsClip => StartMs.HasValue || EndMs.HasValue;

    internal bool Matches(QueueTrack item)
    {
        if (TrackId != item.CatalogTrackId)
        {
            return false;
        }

        return item.Clip is { } clip
            ? IsClip && clip == Normalize(clip.RecordingDurationMs)
            : !IsClip;
    }

    // Keep the original duration so reordering an open-ended cut never needs a catalog read.
    internal SonosClip Normalize(int durationMs) =>
        new(StartMs ?? 0, Math.Min(EndMs ?? durationMs, durationMs), durationMs);
}

internal sealed record SonosClip(int StartMs, int EndMs, int RecordingDurationMs)
{
    internal bool Valid =>
        StartMs >= 0 && EndMs - (long)StartMs >= PlaylistValidation.MinimumRangeMs;

    // Match relisten-sonos/src/smapi/clip.ts. Full recordings can use other providers.
    internal static bool Supports(string? url)
    {
        if (
            !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http")
            || !uri.IsDefaultPort
            || uri.Query.Length != 0
            || uri.Fragment.Length != 0
            || url.Contains("%2e", StringComparison.OrdinalIgnoreCase)
        )
        {
            return false;
        }

        var path = uri.Host switch
        {
            "audio.relisten.net" or "audio-bare.relisten.net" => uri.AbsolutePath,
            "archive.org" or "phish.in" => $"/{uri.Host}{uri.AbsolutePath}",
            _ => "",
        };
        return (
                path.StartsWith("/archive.org/download/", StringComparison.Ordinal)
                || path.StartsWith("/phish.in/", StringComparison.Ordinal)
                || path.StartsWith("/trey/", StringComparison.Ordinal)
                || path.StartsWith("/jgb/", StringComparison.Ordinal)
            )
            && path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)
            && !path.Contains("//")
            && !path.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            && !path.Contains("%5c", StringComparison.OrdinalIgnoreCase);
    }
}

// Id is Sonos's item ID for this queue occurrence. OccurrenceId identifies the
// same entry to mobile across edits. Keep the requested SourceTrackId alongside
// the resolved recording in Track.Id so catalog redirects don't change edit identity.
internal sealed record QueueTrack(
    string Id,
    QueueTrackMetadata Track,
    string? OccurrenceId = null,
    string? SourceTrackId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? PlaylistId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? PlaylistEntryId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SonosClip? Clip = null
)
{
    // Queues stored before edits used the Sonos ID and the resolved recording ID.
    [JsonIgnore]
    public string OccurrenceKey => OccurrenceId ?? Id;

    [JsonIgnore]
    public string CatalogTrackId => SourceTrackId ?? ResolvedTrackId;

    [JsonIgnore]
    public string ResolvedTrackId => Track.Id.RecordingId;
}

internal sealed record RemovedQueueTrack(QueueTrack Item, string? AfterItemId);

internal sealed record QueueTrackMetadata(
    MusicObjectId Id,
    string Name,
    int? DurationMillis,
    string ContentType,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        QueueDisplayName? Artist = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        QueueDisplayName? Album = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ImageUrl = null
);

internal sealed record QueueDisplayName(string Name);

internal sealed record MusicObjectId(string ServiceId, string ObjectId)
{
    // Both SMAPI object formats put the resolved catalog ID in the second field.
    [JsonIgnore]
    public string RecordingId => ObjectId.Split(':', 3)[1];

    internal static MusicObjectId ForTrack(string serviceId, string trackId, SonosClip? clip) =>
        new(
            serviceId,
            clip is null
                ? $"TrackU:{trackId}"
                : FormattableString.Invariant($"ClipV1:{trackId}:{clip.StartMs}:{clip.EndMs}")
        );
}

internal sealed record SonosGroup(string HouseholdId, string Id, string Name);

public sealed class SonosHandoff(
    AccountsDbContext db,
    AdvisoryLockService locks,
    SonosProtocol protocol,
    IHttpClientFactory clients,
    SonosAccountLink link,
    TimeProvider clock,
    ILogger<SonosHandoff> logger
)
{
    internal static readonly JsonSerializerOptions QueueJson = new(JsonSerializerDefaults.Web);
    internal const int MaximumQueueOccurrences = 5_000;

    internal static bool ValidOccurrences(SonosOccurrenceInput[]? entries) =>
        entries is { Length: > 0 and <= MaximumQueueOccurrences }
        && entries.All(entry =>
            entry is not null
            && ValidOccurrenceId(entry.OccurrenceId)
            && TrackId.TryParse(entry.TrackId, out _)
            && (entry.PlaylistId == null || PlaylistId.TryParse(entry.PlaylistId, out _))
            && (
                entry.PlaylistEntryId == null
                || (
                    entry.PlaylistId != null
                    && PlaylistEntryId.TryParse(entry.PlaylistEntryId, out _)
                )
            )
        )
        && entries.Select(entry => entry.OccurrenceId).Distinct(StringComparer.Ordinal).Count()
            == entries.Length;

    internal static bool ValidOccurrenceId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 128;

    private const int CatalogBatchSize = 500;
    private static readonly TimeSpan DispatchWindow = TimeSpan.FromSeconds(45);

    private static readonly JsonSerializerOptions CatalogJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private sealed record CatalogResolution(
        CatalogReference[]? References,
        CatalogEntities? Entities
    );

    private sealed record CatalogReference(string Id, string Availability, CatalogTarget? Target);

    private sealed record CatalogTarget(string Kind, string Id);

    private sealed record CatalogEntities(
        CatalogTrack[]? Tracks,
        CatalogRecording[]? Shows,
        CatalogRecording[]? Sources,
        CatalogArtist[]? Artists
    );

    private sealed record PlayableTracks(
        Dictionary<string, CatalogTrack> ByRequestedId,
        Dictionary<string, CatalogRecording> Shows,
        Dictionary<string, CatalogRecording> Sources
    );

    private sealed record CatalogTrack(
        string Id,
        string Title,
        int? Duration,
        string? Mp3Url,
        string? ArtistId,
        string? ShowId,
        string? SourceId
    );

    private sealed record CatalogRecording(
        string Id,
        string? DisplayDate,
        CatalogVenue? ImportedVenue
    );

    private sealed record CatalogVenue(string? Name);

    private sealed record CatalogArtist(string Id, string Name);

    internal async Task<IReadOnlyList<SonosGroup>> GroupsAsync(string token, CancellationToken ct)
    {
        var result = new List<SonosGroup>();
        var households = await protocol.ControlAsync(token, "households", null, ct);
        foreach (var household in households.GetProperty("households").EnumerateArray())
        {
            var householdId = household.GetProperty("id").GetString()!;
            result.AddRange(await HouseholdGroupsAsync(token, householdId, ct));
        }

        return result;
    }

    internal async Task<SonosGroup[]> HouseholdGroupsAsync(
        string token,
        string household,
        CancellationToken ct
    )
    {
        var response = await protocol.ControlAsync(
            token,
            $"households/{Uri.EscapeDataString(household)}/groups",
            null,
            ct
        );
        try
        {
            return response
                .GetProperty("groups")
                .EnumerateArray()
                .Select(group => new SonosGroup(
                    household,
                    group.GetProperty("id").GetString()!,
                    group.GetProperty("name").GetString()!
                ))
                .ToArray();
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException)
        {
            throw new JsonException("Sonos returned malformed group data.", error);
        }
    }

    internal async Task<IReadOnlyList<SonosGroup>> ReadAndRefreshGroupNamesAsync(
        UserId userId,
        string token,
        CancellationToken ct,
        string? household = null
    )
    {
        // Read and save under the same grant lock so a delayed discovery read cannot
        // overwrite a newer regroup read. Handoff publication and disconnect share it.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await locks.LockAsync($"sonos-grant:{userId}", ct);
        var groups = household is null
            ? await GroupsAsync(token, ct)
            : await HouseholdGroupsAsync(token, household, ct);
        if (groups.Count > 0)
        {
            await SaveGroupNamesAsync(userId, groups, ct);
        }
        await transaction.CommitAsync(ct);
        return groups;
    }

    private async Task SaveGroupNamesAsync(
        UserId userId,
        IReadOnlyList<SonosGroup> groups,
        CancellationToken ct
    )
    {
        var households = groups.Select(group => group.HouseholdId).ToArray();
        var ids = groups.Select(group => group.Id).ToArray();
        var names = groups.Select(group => group.Name).ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE user_data.sonos_queues queue SET group_name = fresh.name
            FROM unnest({households}, {ids}, {names}) AS fresh(household, id, name)
            WHERE queue.user_id = {userId.Value} AND queue.household_id = fresh.household
                AND queue.group_id = fresh.id AND queue.status IN ('loaded', 'dispatching')
                AND queue.group_name IS DISTINCT FROM fresh.name
            """,
            ct
        );
    }

    internal async Task<QueueTrack[]?> ResolveTracksAsync(
        string serviceId,
        SonosOccurrenceInput[] entries,
        CancellationToken ct
    )
    {
        var catalog = clients.CreateClient("SonosCatalog");
        var playable = await ResolvePlayableTracksAsync(
            catalog,
            entries.Select(entry => entry.TrackId).ToArray(),
            ct
        );
        if (playable is null)
        {
            return null;
        }

        var artists = await ResolveArtistNamesAsync(catalog, playable.ByRequestedId.Values, ct);
        var items = new QueueTrack[entries.Length];
        for (var index = 0; index < entries.Length; index++)
        {
            if (CreateQueueTrack(serviceId, entries[index], playable, artists) is not { } item)
            {
                return null;
            }

            items[index] = item;
        }

        return items;
    }

    private static async Task<PlayableTracks?> ResolvePlayableTracksAsync(
        HttpClient catalog,
        string[] trackIds,
        CancellationToken ct
    )
    {
        var resolved = new Dictionary<string, CatalogTrack>(StringComparer.Ordinal);
        var shows = new Dictionary<string, CatalogRecording>(StringComparer.Ordinal);
        var sources = new Dictionary<string, CatalogRecording>(StringComparer.Ordinal);
        foreach (var batch in trackIds.Distinct(StringComparer.Ordinal).Chunk(CatalogBatchSize))
        {
            var (references, entities) = await ResolveBatchAsync(catalog, "track", batch, ct);
            if (entities.Tracks is null)
            {
                throw new JsonException("Catalog returned no track entities.");
            }

            foreach (var show in entities.Shows ?? [])
            {
                shows.TryAdd(show.Id, show);
            }

            foreach (var source in entities.Sources ?? [])
            {
                sources.TryAdd(source.Id, source);
            }

            var tracksById = entities.Tracks.ToDictionary(
                track => track.Id,
                StringComparer.Ordinal
            );
            foreach (var reference in references)
            {
                if (
                    reference.Availability is not ("available" or "redirected")
                    || reference.Target is not { Kind: "track" } target
                    || !TrackId.TryParse(target.Id, out _)
                    || !tracksById.TryGetValue(target.Id, out var track)
                    || string.IsNullOrEmpty(track.Mp3Url)
                )
                {
                    return null;
                }

                resolved.Add(reference.Id, track);
            }
        }

        return new PlayableTracks(resolved, shows, sources);
    }

    private static QueueTrack? CreateQueueTrack(
        string serviceId,
        SonosOccurrenceInput entry,
        PlayableTracks playable,
        Dictionary<string, string> artists
    )
    {
        var track = playable.ByRequestedId[entry.TrackId];
        int? durationMs = track.Duration is >= 0 and <= int.MaxValue / 1000
            ? track.Duration * 1000
            : null;
        SonosClip? clip = null;
        if (entry.IsClip)
        {
            if (durationMs is not int duration || !SonosClip.Supports(track.Mp3Url))
            {
                return null;
            }

            clip = entry.Normalize(duration);
            if (!clip.Valid)
            {
                return null;
            }
        }

        var show = track.ShowId is { } showKey ? playable.Shows.GetValueOrDefault(showKey) : null;
        var source = track.SourceId is { } sourceKey
            ? playable.Sources.GetValueOrDefault(sourceKey)
            : null;
        var date = show?.DisplayDate ?? source?.DisplayDate;
        var venue = source?.ImportedVenue?.Name ?? show?.ImportedVenue?.Name;
        var album = string.Join(
            " · ",
            new[] { date, venue }.Where(value => !string.IsNullOrWhiteSpace(value))
        );
        var imageUrl = ShowId.TryParse(track.ShowId, out var showId)
            ? $"https://relisten.net/album-art/{showId.Value:D}.png"
            : null;

        return new QueueTrack(
            entry.LegacyItemId ?? Guid.CreateVersion7().ToString(),
            new QueueTrackMetadata(
                MusicObjectId.ForTrack(serviceId, track.Id, clip),
                track.Title,
                clip is null ? durationMs : clip.EndMs - clip.StartMs,
                "audio/mpeg",
                DisplayName(
                    track.ArtistId is { } artistKey ? artists.GetValueOrDefault(artistKey) : null
                ),
                DisplayName(album),
                imageUrl
            ),
            entry.OccurrenceId,
            entry.TrackId,
            entry.PlaylistId,
            entry.PlaylistEntryId,
            clip
        );
    }

    private async Task<Dictionary<string, string>> ResolveArtistNamesAsync(
        HttpClient catalog,
        IEnumerable<CatalogTrack> tracks,
        CancellationToken ct
    )
    {
        var artists = new Dictionary<string, string>(StringComparer.Ordinal);
        var artistIds = tracks
            .Select(track => track.ArtistId)
            .OfType<string>()
            .Where(id => ArtistId.TryParse(id, out _))
            .Distinct(StringComparer.Ordinal);
        foreach (var batch in artistIds.Chunk(CatalogBatchSize))
        {
            (CatalogReference[] references, CatalogEntities entities) result;
            try
            {
                result = await ResolveBatchAsync(catalog, "artist", batch, ct);
            }
            catch (Exception error)
                when (!ct.IsCancellationRequested
                    && error is HttpRequestException or JsonException or OperationCanceledException
                )
            {
                // The recordings already passed playback validation. Artist names are display-only.
                logger.LogWarning(error, "Could not resolve Sonos artist names");
                break;
            }

            var names = (result.entities.Artists ?? []).ToDictionary(
                artist => artist.Id,
                artist => artist.Name,
                StringComparer.Ordinal
            );
            foreach (var reference in result.references)
            {
                if (
                    reference.Target is { Kind: "artist" } target
                    && names.TryGetValue(target.Id, out var name)
                )
                {
                    artists.TryAdd(reference.Id, name);
                }
            }
        }

        return artists;
    }

    private static async Task<(
        CatalogReference[] References,
        CatalogEntities Entities
    )> ResolveBatchAsync(HttpClient catalog, string kind, string[] batch, CancellationToken ct)
    {
        using var response = await catalog.PostAsJsonAsync(
            "api/v4/catalog/resolve",
            new
            {
                references = batch.Select(id => new
                {
                    kind,
                    scheme = "v4",
                    id,
                }),
            },
            ct
        );
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<CatalogResolution>(CatalogJson, ct);
        if (
            result?.References is null
            || result.Entities is null
            || !batch.SequenceEqual(result.References.Select(reference => reference.Id))
        )
        {
            throw new JsonException("Catalog returned an incomplete Sonos resolve batch.");
        }

        return (result.References, result.Entities);
    }

    private static QueueDisplayName? DisplayName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // Sonos limits album and artist names to 76 characters.
        const int limit = 76;
        var length =
            value.Length > limit && char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit;
        return new QueueDisplayName(value[..Math.Min(value.Length, length)]);
    }

    internal async Task<bool> TryPrepareAsync(
        SonosQueue queue,
        string grantVersion,
        CancellationToken ct
    )
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await locks.LockAllAsync(
            [
                $"sonos-group:{queue.GroupId}",
                $"sonos-queue:{queue.Id}",
                $"sonos-grant:{queue.UserId}",
            ],
            ct
        );
        var now = clock.GetUtcNow();
        if (
            await db.Set<SonosQueue>()
                .AnyAsync(
                    row =>
                        row.Id == queue.Id
                        || (
                            row.GroupId == queue.GroupId
                            && row.Status == "dispatching"
                            && row.DispatchUntil > now
                        ),
                    ct
                )
        )
        {
            return false;
        }

        if (
            !await link.SessionActiveAsync(queue.UserId, queue.SessionId, ct)
            || !await db.Set<SonosGrant>()
                .AnyAsync(
                    row => row.UserId == queue.UserId && row.ProtectedToken == grantVersion,
                    ct
                )
        )
        {
            return false;
        }

        queue.DispatchUntil = now + DispatchWindow;
        db.Add(queue);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    internal async Task DispatchAsync(
        SonosConfiguration config,
        string token,
        SonosQueue queue,
        string credential,
        string itemId,
        int positionMillis,
        CancellationToken ct
    )
    {
        var groupPath = GroupPath(queue.GroupId);

        // Subscribe before taking over the room so a rejected callback doesn't interrupt playback.
        try
        {
            await protocol.ControlAsync(token, $"{groupPath}/playback/subscription", new { }, ct);
        }
        catch (Exception ex)
            when (ex
                    is SonosRequestException
                        or HttpRequestException
                        or OperationCanceledException
                        or JsonException
            )
        {
            await EndDispatchAsync(queue.Id, "failed");
            throw;
        }
        var sessionId = await OpenSessionAsync(token, queue, ct);
        if (sessionId is null)
        {
            return;
        }

        var sessionPath = SonosProtocol.SessionPath(sessionId);
        // A lost subscription can be recovered by reading the room before each command.
        try
        {
            await protocol.ControlAsync(
                token,
                $"{sessionPath}/playbackSession/subscription",
                new { },
                ct
            );
        }
        catch (Exception error)
            when (!ct.IsCancellationRequested
                && error
                    is SonosRequestException
                        or HttpRequestException
                        or JsonException
                        or OperationCanceledException
            )
        {
            logger.LogWarning(error, "Could not subscribe to Sonos session events");
        }

        await LoadQueueAsync(
            config,
            token,
            queue,
            credential,
            itemId,
            positionMillis,
            sessionPath,
            ct
        );
    }

    private async Task<string?> OpenSessionAsync(
        string token,
        SonosQueue queue,
        CancellationToken ct
    )
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockDestinationAsync(queue, ct);
            if (!await CanDispatchAsync(queue, "failed", ct))
            {
                await transaction.CommitAsync(ct);
                return null;
            }

            var result = await protocol.ControlAsync(
                token,
                $"{GroupPath(queue.GroupId)}/playbackSession",
                new { appId = "net.relisten.sonos", appContext = queue.Id.ToString("N") },
                ct
            );
            var sessionId = ReadSessionId(result);
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                throw new JsonException("Sonos did not return a playback session ID.");
            }

            // Persist before load so discovery can recover an acknowledged load with a lost response.
            await db.Set<SonosQueue>()
                .Where(row => row.Id == queue.Id && row.Status == "dispatching")
                .ExecuteUpdateAsync(
                    set => set.SetProperty(row => row.SonosSessionId, sessionId),
                    ct
                );
            await transaction.CommitAsync(ct);
            return sessionId;
        }
        catch (SonosRequestException error)
            when (error.Status
                    is HttpStatusCode.BadRequest
                        or HttpStatusCode.Unauthorized
                        or HttpStatusCode.Forbidden
                        or HttpStatusCode.NotFound
                        or HttpStatusCode.Gone
                || error.Code is "ERROR_INVALID_OBJECT_ID" or "ERROR_INVALID_PARAMETER"
            )
        {
            await EndDispatchAsync(queue.Id, "failed");
            throw;
        }
    }

    private static string? ReadSessionId(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (
            result.TryGetProperty("sessionStatus", out var status)
            && status.ValueKind == JsonValueKind.Object
        )
        {
            result = status;
        }

        return
            result.TryGetProperty("sessionId", out var sessionId)
            && sessionId.ValueKind == JsonValueKind.String
            ? sessionId.GetString()
            : null;
    }

    private async Task LoadQueueAsync(
        SonosConfiguration config,
        string token,
        SonosQueue queue,
        string credential,
        string itemId,
        int positionMillis,
        string sessionPath,
        CancellationToken ct
    )
    {
        // Disconnect serializes with each effect. The player can still read the prepared
        // snapshot while the advisory lock is held.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockDestinationAsync(queue, ct);
        if (!await CanDispatchAsync(queue, "interrupted", ct))
        {
            await transaction.CommitAsync(ct);
            return;
        }

        try
        {
            await protocol.ControlAsync(
                token,
                $"{sessionPath}/playbackSession/loadCloudQueue",
                new
                {
                    queueBaseUrl = new Uri(
                        config.PublicBase,
                        $"sonos/cloud-queue/{queue.Id}/v2.3/"
                    ),
                    httpAuthorization = credential,
                    useHttpAuthorizationForMedia = false,
                    itemId,
                    positionMillis,
                    playOnCompletion = true,
                },
                ct
            );
        }
        catch (SonosRequestException error) when (error.SessionEnded)
        {
            await EndDispatchAsync(queue.Id, "evicted");
            await transaction.CommitAsync(CancellationToken.None);
            throw;
        }
        catch (SonosRequestException error)
            when (error.Status
                    is HttpStatusCode.BadRequest
                        or HttpStatusCode.Unauthorized
                        or HttpStatusCode.Forbidden
                        or HttpStatusCode.NotFound
                || error.Code is "ERROR_INVALID_PARAMETER" or "ERROR_DISALLOWED_BY_POLICY"
            )
        {
            // Create already succeeded. A declined load releases the room but cannot
            // promise that the source playing before create is still there.
            await EndDispatchAsync(queue.Id, "interrupted");
            await transaction.CommitAsync(CancellationToken.None);
            throw;
        }

        await ConfirmLoadedAsync(db, queue, clock.GetUtcNow(), ct);
        await transaction.CommitAsync(ct);
    }

    private Task LockDestinationAsync(SonosQueue queue, CancellationToken ct) =>
        locks.LockAllAsync([$"sonos-group:{queue.GroupId}", $"sonos-grant:{queue.UserId}"], ct);

    private async Task<bool> CanDispatchAsync(
        SonosQueue queue,
        string invalidSessionOutcome,
        CancellationToken ct
    )
    {
        // Disconnect, relink and rejected refresh revoke the queue under the grant lock.
        // Native logout uses a separate transaction, so check the initiating session here too.
        var now = clock.GetUtcNow();
        if (
            !await db.Set<SonosQueue>()
                .AnyAsync(
                    row =>
                        row.Id == queue.Id
                        && row.Status == "dispatching"
                        && row.DispatchUntil > now
                        && row.ExpiresAt > now,
                    ct
                )
        )
        {
            return false;
        }

        if (await link.SessionActiveAsync(queue.UserId, queue.SessionId, ct))
        {
            return true;
        }

        await EndDispatchAsync(queue.Id, invalidSessionOutcome);
        return false;
    }

    private Task<int> EndDispatchAsync(Guid id, string status)
    {
        var dispatch = db.Set<SonosQueue>()
            .Where(row => row.Id == id && row.Status == "dispatching");
        return status == "evicted"
            ? dispatch.EvictAsync(clock.GetUtcNow(), CancellationToken.None)
            : dispatch.ExecuteUpdateAsync(
                set => set.SetProperty(row => row.Status, status),
                CancellationToken.None
            );
    }

    internal async Task ObserveLoadedAsync(string token, SonosQueue queue, CancellationToken ct)
    {
        // A replacement can take over after the dispatch window ends. Read and
        // publish under the same room lock so an old observation cannot win.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockDestinationAsync(queue, ct);
        var status = await protocol.ControlAsync(
            token,
            $"{GroupPath(queue.GroupId)}/playback",
            null,
            ct
        );
        if (
            status.ValueKind != JsonValueKind.Object
            || !status.TryGetProperty("itemId", out var current)
            || current.ValueKind != JsonValueKind.String
        )
        {
            return;
        }

        // Queue-item IDs are generated per occurrence. Seeing one in the room proves it loaded this queue.
        var items = queue.ReadItems();
        if (!items.Any(item => item.Id == current.GetString()))
        {
            return;
        }

        await ConfirmLoadedAsync(db, queue, clock.GetUtcNow(), ct);
        await transaction.CommitAsync(ct);
    }

    // Callers hold the group and grant locks through the load or observation.
    internal static async Task<bool> ConfirmLoadedAsync(
        AccountsDbContext db,
        SonosQueue queue,
        DateTimeOffset confirmedAt,
        CancellationToken ct
    )
    {
        var queues = db.Set<SonosQueue>();
        var loaded = await queues
            .Where(row => row.Id == queue.Id && row.Status == "dispatching")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, "loaded"), ct);
        if (loaded != 1)
        {
            // Another observer may have confirmed this version while we waited for the room.
            return await queues.AnyAsync(
                row =>
                    row.Id == queue.Id
                    && row.Status == "loaded"
                    && row.QueueVersion == queue.QueueVersion,
                ct
            );
        }

        // A room has one cloud queue. A delayed confirmation can replace an older
        // load, but a newer reservation must still be free to finish its handoff.
        await queues
            .Where(row =>
                row.Id != queue.Id
                && row.UserId == queue.UserId
                && row.GroupId == queue.GroupId
                && row.HouseholdId == queue.HouseholdId
                && (row.DispatchUntil == null || row.DispatchUntil <= queue.DispatchUntil)
                && (
                    row.Status == "loaded"
                    || (row.Status == "dispatching" && row.SonosSessionId != null)
                )
            )
            .EvictAsync(confirmedAt, ct);
        return true;
    }

    public static string GroupPath(string id) => $"groups/{Uri.EscapeDataString(id)}";
}
