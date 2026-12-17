using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Relisten.Vendor.ArchiveOrg;

public sealed class ArchiveOrgSearchClient
{
    private const string IntakeScope =
        "(collection:"
        + ArchiveItemScrapeClient.TapersSection
        + " OR collection:"
        + ArchiveItemScrapeClient.AadamJacobs
        + ")";

    private const int PageSize = 1000;
    private const int MaxQueryLength = 2000;
    private readonly HttpClient httpClient;

    public ArchiveOrgSearchClient(HttpClient httpClient)
    {
        this.httpClient = httpClient;
    }

    public async Task<IList<SearchDoc>> FetchAllAsync(
        string? collection,
        int? year,
        Action<string>? log = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        var query = $"collection:{collection}";
        if (year.HasValue)
        {
            query += $" AND year:{year.Value}";
        }

        var result = await FetchAsync(query, log);

        if (result.docs.Count != result.numFound)
        {
            throw new InvalidDataException(
                $"Archive.org search was incomplete: fetched {result.docs.Count} of {result.numFound} results."
            );
        }

        return result.docs;
    }

    /// <summary>Finds one item within its artist collection without enumerating the entire collection.</summary>
    public async Task<SearchDoc?> FetchItemAsync(
        string? collection,
        string identifier,
        bool intake = false
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        var scope = intake ? IntakeScope : $"collection:{collection}";
        var result = await FetchAsync(
            $"{scope} AND identifier:{Quote(identifier)}",
            null,
            includeCreators: intake
        );
        if (
            result.docs.Count != result.numFound
            || result.docs.Any(doc => doc.identifier != identifier)
        )
        {
            throw new InvalidDataException("Archive returned an invalid targeted search result.");
        }

        return result.docs.SingleOrDefault();
    }

    public async Task<IList<SearchDoc>> FetchByCreatorsAsync(
        IReadOnlyList<string> creators,
        int? year = null,
        IReadOnlyCollection<string>? assignedIds = null
    )
    {
        var collectionQuery = IntakeScope;
        if (year.HasValue)
        {
            collectionQuery += $" AND year:{year.Value}";
        }

        var docs = new Dictionary<string, SearchDoc>(StringComparer.Ordinal);
        var queries = CreatorQueries(collectionQuery, creators);
        if (assignedIds is { Count: > 0 })
        {
            queries = queries.Concat(
                Batches(collectionQuery + " AND identifier:(", assignedIds.Select(Quote))
            );
        }
        foreach (var query in queries)
        {
            foreach (var doc in await FetchCompleteIntakeQueryAsync(query))
            {
                docs.TryAdd(doc.identifier, doc);
            }
        }

        return docs.Values.ToList();
    }

    private static IEnumerable<string> CreatorQueries(
        string collectionQuery,
        IReadOnlyList<string> creators
    )
    {
        var prefix = collectionQuery + " AND creator:(";
        // Each value of an Archive creator array is indexed separately. Match any of its
        // values here, then compare the full normalized label in the importer.
        var terms = creators
            .SelectMany(creator =>
                creator.Split("; ", StringSplitOptions.RemoveEmptyEntries).Prepend(creator)
            )
            .Select(RemoveCreatorQuotes)
            .Where(creator => creator.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Select(Quote)
            .ToArray();
        if (terms.Any(term => Uri.EscapeDataString(prefix + term + ")").Length >= MaxQueryLength))
        {
            yield return collectionQuery;
            yield break;
        }

        foreach (var query in Batches(prefix, terms))
        {
            yield return query;
        }
        if (creators.Contains(string.Empty))
        {
            yield return collectionQuery + " AND -creator:[* TO *]";
        }
    }

    private static IEnumerable<string> Batches(string prefix, IEnumerable<string> terms)
    {
        List<string> batch = [];
        foreach (var term in terms)
        {
            if (Uri.EscapeDataString(prefix + term + ")").Length >= MaxQueryLength)
            {
                throw new InvalidDataException(
                    "Archive identifier exceeds the search length limit."
                );
            }
            if (
                Uri.EscapeDataString(prefix + string.Join(" OR ", batch.Append(term)) + ")").Length
                >= MaxQueryLength
            )
            {
                yield return prefix + string.Join(" OR ", batch) + ")";
                batch.Clear();
            }
            batch.Add(term);
        }
        if (batch.Count > 0)
        {
            yield return prefix + string.Join(" OR ", batch) + ")";
        }
    }

    private async Task<IList<SearchDoc>> FetchCompleteIntakeQueryAsync(string query)
    {
        var result = await FetchAsync(query, null, includeCreators: true);
        if (result.docs.Count == result.numFound)
        {
            return result.docs;
        }

        // Restart with a stable sort before paging so the implicit first response and
        // the explicit pages cannot disagree about the position of a tape.
        var docs = new Dictionary<string, SearchDoc>(StringComparer.Ordinal);
        for (var offset = 0; offset < result.numFound; offset += PageSize)
        {
            var page = await FetchAsync(query, null, includeCreators: true, offset: offset);
            if (
                page.numFound != result.numFound
                || page.docs.Count != Math.Min(PageSize, result.numFound - offset)
                || page.docs.Any(doc => !docs.TryAdd(doc.identifier, doc))
            )
            {
                throw new InvalidDataException(
                    "Archive.org creator search was incomplete or changed while paging."
                );
            }
        }
        return docs.Values.ToList();
    }

    // Archive rejects literal quotes inside creator phrases, even when escaped.
    private static string RemoveCreatorQuotes(string creator)
    {
        if (!creator.Contains('"'))
        {
            return creator;
        }

        return string.Join(
            ' ',
            creator.Replace('"', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        );
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private async Task<SearchResponse> FetchAsync(
        string query,
        Action<string>? log,
        bool includeCreators = false,
        int? offset = null
    )
    {
        // Let Archive choose the retrieval path from the hit count; a large numeric rows
        // value forces scrolling even for small collections. Omit page/sort to avoid deep paging.
        var url =
            $"https://archive.org/advancedsearch.php?q={Uri.EscapeDataString(query)}"
            + "&fl[]=date&fl[]=identifier&fl[]=year&fl[]=addeddate&fl[]=reviewdate"
            + "&fl[]=indexdate&fl[]=publicdate&fl[]=updatedate";
        if (includeCreators)
        {
            url += "&fl[]=creator";
        }
        url += offset.HasValue
            ? $"&rows={PageSize}&page={offset.Value / PageSize + 1}&sort[]=identifier%20asc&output=json"
            : "&rows=*&output=json";
        log?.Invoke($"All shows URL: {url}");

        using var response = await httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync();
        var root = JsonConvert.DeserializeObject<SearchRootObject>(
            json.Replace("\"0000-01-01T00:00:00Z\"", "null"),
            new TolerantArchiveDateTimeConverter()
        );

        if (!string.IsNullOrEmpty(root?.error))
        {
            throw new InvalidDataException($"Archive.org search failed: {root.error}");
        }

        if (root?.responseHeader?.status != 0 || root.response?.docs == null)
        {
            throw new InvalidDataException("Archive.org search returned an invalid response.");
        }

        var result = root.response;
        if (
            result.start != (offset ?? 0)
            || result.numFound < 0
            || result.docs.Count > result.numFound
            || result.docs.Any(doc => string.IsNullOrWhiteSpace(doc?.identifier))
            || result.docs.Select(doc => doc.identifier).Distinct(StringComparer.Ordinal).Count()
                != result.docs.Count
        )
        {
            throw new InvalidDataException(
                "Archive.org search returned invalid counts or identifiers."
            );
        }

        if (includeCreators)
        {
            foreach (var doc in result.docs)
            {
                doc.creator = doc
                    .creator?.Select(ArchiveItemScrapeClient.RemoveEmail)
                    .OfType<string>()
                    .ToList();
            }
        }

        log?.Invoke($"Fetched {result.docs.Count} of {result.numFound} archive.org results");
        return result;
    }
}
