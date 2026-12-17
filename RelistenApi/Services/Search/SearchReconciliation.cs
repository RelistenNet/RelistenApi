using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Relisten.Search;

using Document = Dictionary<string, object>;

// PerformanceId emits 96 bits as 24 lowercase hex digits. Store those bits
// inline rather than retaining four million strings. Other IDs are opaque.
internal readonly record struct SearchDocumentKey(string? Literal, UInt128 Performance)
{
    public static SearchDocumentKey Parse(string id)
    {
        if (
            id.Length == 29
            && id.StartsWith("perf_", StringComparison.Ordinal)
            && !id.AsSpan(5).ContainsAnyExcept("0123456789abcdef")
        )
        {
            return new(
                null,
                UInt128.Parse(
                    id.AsSpan(5),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture
                )
            );
        }

        return new(id, 0);
    }

    public override string ToString() => Literal ?? $"perf_{Performance:x24}";
}

internal readonly record struct SearchFingerprint(Guid ContentHash, double PopularityPercentile)
{
    // Compare with the last value actually served. Small daily shifts eventually
    // accumulate to a write. Every other field, including play counts, is exact.
    internal bool Matches(SearchFingerprint next) =>
        ContentHash == next.ContentHash
        && Math.Abs((decimal)PopularityPercentile - (decimal)next.PopularityPercentile) < 0.001m;

    internal static SearchFingerprint Stamp(Document document)
    {
        document.Remove("content_hash");
        var ranked = document.Remove("popularity_percentile", out var percentile);
        var digest = SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(document, TypesenseClient.Json)
        );
        var hash = new Guid(digest.AsSpan(0, 16));
        document["content_hash"] = hash;
        if (ranked)
        {
            document["popularity_percentile"] = percentile!;
        }
        return new SearchFingerprint(hash, Convert.ToDouble(percentile));
    }
}

internal sealed partial class SearchIndexBuilder
{
    public async Task<(string BuildId, Dictionary<string, long> Writes)> Reconcile(
        string aliasPrefix,
        SearchBuildDocuments documents,
        CancellationToken cancellationToken
    )
    {
        var aliases = await typesense.ReadAliases(cancellationToken);
        var entities = aliases[AliasName(aliasPrefix, SearchIndexSchema.Entities)];
        var buildId =
            BuildId(aliasPrefix, entities)
            ?? throw new InvalidOperationException("No published catalog generation.");
        foreach (var kind in SearchIndexSchema.Collections)
        {
            if (aliases[AliasName(aliasPrefix, kind)] != CollectionName(aliasPrefix, kind, buildId))
            {
                throw new InvalidOperationException(
                    "Catalog aliases disagree. Repair publication before reconciling."
                );
            }
        }

        var writes = new Dictionary<string, long>();
        var stale = new Dictionary<string, string[]>();
        foreach (var (kind, rows) in documents.InBuildOrder())
        {
            var collection = CollectionName(aliasPrefix, kind, buildId);
            var existing = await typesense.ReadFingerprints(collection, cancellationToken);
            var previousCount = existing.Count;
            var changed = await ImportCollection(
                collection,
                rows,
                cancellationToken,
                upsert: true,
                existing
            );
            if (previousCount != 0 && existing.Count == previousCount && changed == 0)
            {
                throw new InvalidOperationException(
                    $"Refusing to clear {collection} after an empty projection."
                );
            }

            writes.Add(kind, changed);
            stale.Add(collection, existing.Keys.Select(key => key.ToString()).ToArray());
            logger.LogInformation(
                "Reconciled {Collection}: {Previous} indexed, {Changed} written, {Stale} obsolete",
                collection,
                previousCount,
                changed,
                existing.Count
            );
        }

        // A rejected batch or an interrupted projection must never authorize deletes.
        // Completed upserts are safe to revisit because each carries its own hash.
        foreach (var (collection, ids) in stale)
        {
            await typesense.DeleteDocuments(collection, ids, cancellationToken);
        }
        return (buildId, writes);
    }
}
