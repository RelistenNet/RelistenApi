using Relisten.Accounts.Contracts.Identifiers;

namespace Relisten.Accounts.Contracts.History;

/// <summary>Keep the submitted values, including QualifiedAt, stable across retries.</summary>
public sealed record PlayUpload(
    PlayId PlayId,
    string TrackId,
    DateTimeOffset QualifiedAt,
    DateTimeOffset StartedAt,
    short AppType,
    bool Offline,
    string Origin,
    PlaylistId? PlaylistId = null,
    PlaylistEntryId? PlaylistEntryId = null,
    int? CatalogDurationMs = null
);

public sealed record PlayBatchUpload(int ContractVersion, IReadOnlyList<PlayUpload> Plays);

/// <summary>Results appear in request order. A rejected item may have no usable play ID.</summary>
public sealed record PlayBatchUploaded(
    int ContractVersion,
    IReadOnlyList<PlayUploadResult> Results
);

public sealed record PlayUploadResult(PlayId? PlayId, string Status);

/// <summary>Keep NextCursor even on an empty page or when HasMore is false.</summary>
public sealed record PlayHistoryPage(
    int ContractVersion,
    IReadOnlyList<PlayHistoryItem> Plays,
    string NextCursor,
    bool HasMore
);

/// <summary>QualifiedAt and StartedAt are UTC RFC 3339 strings with six fractional digits.</summary>
public sealed record PlayHistoryItem(
    string PlayId,
    string TrackId,
    string QualifiedAt,
    string StartedAt,
    short AppType,
    bool Offline,
    string Origin,
    string? PlaylistId,
    string? PlaylistEntryId,
    int? CatalogDurationMs
);
