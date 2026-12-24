using Dapper;
using Npgsql;
using Relisten.Identifiers;
using Relisten.Normalization;
using Relisten.Normalization.Venues;
using Relisten.Persistence;

if (
    args is not (["preview"] or ["apply"] or ["revert", _, _])
    || Environment.GetEnvironmentVariable("DATABASE_URL") is not { Length: > 0 } url
)
{
    Console.Error.WriteLine(
        "Set DATABASE_URL and run VenueHistory preview|apply or revert RUN_UUID MODERATOR_UUID"
    );
    return 2;
}

await using var db = new NpgsqlConnection(PostgresConnectionString.Normalize(url));
await db.OpenAsync();
await using var tx = await db.BeginTransactionAsync();
await db.ExecuteAsync(
    "SET LOCAL lock_timeout='5s'; SELECT pg_advisory_xact_lock(hashtext('norm-venues'))",
    transaction: tx
);
if (args[0] == "revert")
{
    await Revert(Guid.Parse(args[1]), Guid.Parse(args[2]));
    return 0;
}

if (
    !await db.ExecuteScalarAsync<bool>(
        "SELECT to_regprocedure('norm.venue_name_periods(text[])') IS NOT NULL",
        transaction: tx
    )
)
{
    if (args[0] != "preview")
    {
        throw new InvalidOperationException("Deploy migration 39 before importing");
    }
    // Exercise the migration inside the rolled-back rehearsal on older local seeds.
    await db.ExecuteAsync(NormalizationSql.Read("039_venue_name_periods.sql"), transaction: tx);
}

var edits = Read("periods.tsv")
    .Select(r => new Period(r[0], r[1], r[2], r[3], r[4], r[5]))
    .GroupBy(r => r.Id)
    .ToArray();
var moves = Read("moves.tsv").Select(r => new Move(r[0], r[1], r[2], r[3], r[4])).ToArray();
var run = await NormStore.BeginAsync(
    db,
    tx,
    AuthorTypes.Llm,
    NormStore.ConcertHistoryAuthor,
    "Concert date corrections and reviewed venue assignments"
);
var baseline = await SimulateRefresh(run);
var originalKeys = await MatchingKeys();
var count = 0;
foreach (var group in edits)
{
    count += await CorrectPeriods(group, run);
}
var preserved = await PreserveSpellings(run);

// A pre-existing short alias still matches even when it no longer qualifies for merging.
originalKeys.SymmetricExceptWith(await MatchingKeys());
if (originalKeys.Count > 0)
{
    throw new InvalidDataException(
        "Venue matching keys changed: " + string.Join(", ", originalKeys)
    );
}

var moved = await CorrectAssignments(moves, run);
await VerifyLabels();
var unexpected = (await SimulateRefresh(run)).Except(baseline).ToArray();
if (unexpected.Length != 0)
{
    throw new InvalidDataException("Unexpected refresh changes: " + string.Join(", ", unexpected));
}
await run.FinishAsync();
if (args[0] == "apply" && count + moved > 0)
{
    await tx.CommitAsync();
    Console.WriteLine($"Committed {run.Run}");
}
else
{
    await tx.RollbackAsync();
    Console.WriteLine("Rolled back");
}
Console.WriteLine(
    $"{count} period writes across {edits.Length} venues, {preserved} retained spellings, {moved} show moves"
);
return 0;

static IEnumerable<string[]> Read(string file) =>
    File.ReadLines(Path.Combine(AppContext.BaseDirectory, file))
        .Skip(1)
        .Select(line => line.Split('\t'));

async Task<int> CorrectPeriods(IGrouping<string, Period> group, NormStore store)
{
    var id = group.Key;
    var title = await db.QuerySingleAsync<string>(
        "SELECT name FROM norm.venues WHERE id=@id AND merged_into IS NULL FOR UPDATE",
        new { id },
        tx
    );
    var current = (
        await db.QueryAsync<(string Start, string End, string Name, string Author)>(
            """
            SELECT valid_from::text, coalesce(valid_to,'infinity')::text, name, author_type
            FROM norm.venue_names WHERE venue_id=@id AND kind='official'
            AND (valid_from>'-infinity' OR valid_to IS NOT NULL) FOR UPDATE
            """,
            new { id },
            tx
        )
    ).ToArray();
    var actual = current.Select(r => (r.Start, r.End, r.Name)).ToHashSet();
    var desired = group.Where(r => r.Action != "remove").Select(r => (r.Start, r.End, r.Name));
    if (group.Any(r => r.Action is not ("keep" or "remove" or "add")))
    {
        throw new InvalidDataException($"Invalid period action at {id}");
    }
    if (actual.SetEquals(desired))
    {
        return 0;
    }
    var expected = group.Where(r => r.Action != "add").Select(r => (r.Start, r.End, r.Name));
    if (
        title != group.First().Display
        || !actual.SetEquals(expected)
        || current.Any(r => AuthorTypes.IsHuman(r.Author))
    )
    {
        throw new InvalidDataException($"Stale timeline or protected edit at {id} ({title})");
    }

    // valid_from is part of the primary key. Remove only reviewed old periods,
    // keeping all undated names, short forms and spelling aliases intact.
    var removed = 0;
    foreach (var r in group.Where(r => r.Action == "remove"))
    {
        removed += await db.ExecuteAsync(
            """
            DELETE FROM norm.venue_names WHERE venue_id=@id AND kind='official'
            AND valid_from=@start::date AND coalesce(valid_to,'infinity')=@endDate::date AND name=@name
            """,
            new
            {
                id,
                start = r.Start,
                endDate = r.End,
                name = r.Name,
            },
            tx
        );
    }
    var added = group
        .Where(r => r.Action == "add")
        .Select(r => new VenueNameRecord(
            VenueId.Parse(id),
            r.Name,
            VenueNameKind.Official,
            DateOnly.ParseExact(r.Start, "yyyy-MM-dd"),
            r.End == "infinity" ? null : DateOnly.ParseExact(r.End, "yyyy-MM-dd"),
            0.8f
        ))
        .ToArray();
    var written = await store.WriteVenueNamesAsync(added, NormWriteMode.FillOnly);
    if (written != added.Length || removed != group.Count(r => r.Action == "remove"))
    {
        throw new InvalidDataException($"Conflicting period keys at {id}");
    }
    return written + removed;
}

async Task<HashSet<(string Venue, string Key)>> MatchingKeys()
{
    var keys = await db.QueryAsync<(string Venue, string Key)>(
        $"""
        SELECT DISTINCT venue_id, normalized
        FROM ({NormStore.MatchingVenueNamesSql}) names
        WHERE venue_id = ANY(@ids)
        """,
        new { ids = edits.Select(g => g.Key).ToArray() },
        tx
    );
    return keys.ToHashSet();
}

async Task<int> PreserveSpellings(NormStore store)
{
    // Replacing a dated row can remove the only evidence the matcher had
    // for that spelling. Retain just those keys as undated spelling aliases.
    var missing = await db.QueryAsync<(string Venue, string Name)>(
        $"""
        SELECT DISTINCT ON (c.before->>'venue_id',c.before->>'normalized')
               c.before->>'venue_id',c.before->>'name'
        FROM norm.changes c
        WHERE c.run_uuid=@run AND c.table_name='venue_names' AND c.op='delete'
          AND NOT EXISTS (
              SELECT 1 FROM ({NormStore.MatchingVenueNamesSql}) n
              WHERE n.venue_id=c.before->>'venue_id' AND n.normalized=c.before->>'normalized'
          )
        ORDER BY c.before->>'venue_id',c.before->>'normalized',c.id
        """,
        new { run = store.Run },
        tx
    );
    var spellings = missing
        .Select(m => new VenueNameRecord(VenueId.Parse(m.Venue), m.Name, Confidence: 0.8f))
        .ToArray();
    return await store.WriteVenueNamesAsync(spellings, NormWriteMode.FillOnly);
}

async Task<int> CorrectAssignments(Move[] rows, NormStore store)
{
    var updates = new List<ShowVenueRecord>();
    foreach (var row in rows)
    {
        var uuid = UuidTypeId.Parse(row.Show, "show");
        var assignment = await db.QuerySingleAsync<(
            string Venue,
            string Author,
            string Basis,
            string Label
        )>(
            """
            SELECT sv.venue_id,sv.author_type,sv.basis,norm.venue_name_on(v.id,s.date::date)
            FROM shows s JOIN norm.show_venues sv ON sv.show_uuid=s.uuid
            JOIN norm.venues v ON v.id=@target AND v.merged_into IS NULL
            WHERE s.uuid=@uuid AND s.display_date=@date FOR UPDATE OF sv
            """,
            new
            {
                uuid,
                target = row.To,
                date = row.Date,
            },
            tx
        );
        if (assignment.Label != row.Label)
        {
            throw new InvalidDataException(
                $"Unexpected target name for {row.Show}: {assignment.Label}"
            );
        }
        if (assignment.Venue == row.To)
        {
            continue;
        }
        if (
            assignment.Venue != row.From
            || assignment.Basis != ShowVenueBasis.Evidence
            || AuthorTypes.IsHuman(assignment.Author)
        )
        {
            throw new InvalidDataException($"Review {row.Show}: {assignment}");
        }
        updates.Add(new(uuid, VenueId.Parse(row.To), 0.9f));
    }
    var moved = await store.WriteShowVenuesAsync(updates);
    if (moved != updates.Count)
    {
        throw new InvalidDataException("Incomplete show updates");
    }
    if (moved > 0)
    {
        await db.ExecuteAsync("SELECT norm.refresh_artist_venues()", transaction: tx);
    }
    return moved;
}

async Task<string[]> SimulateRefresh(NormStore store)
{
    // Run the actual normalizer to detect title changes and matching collisions.
    // Never publish any of the simulated changes.
    await tx.SaveAsync("refresh");
    await store.RefreshVenueNamesAsync();
    await store.MergeTwinVenuesAsync();
    var changes = await db.QueryAsync<string>(
        """
        SELECT concat(before->>'id', ' ', before->>'name',' -> ',after->>'name',' ',after->>'merged_into') FROM norm.changes WHERE run_uuid=@run AND table_name='venues'
        """,
        new { run = store.Run },
        tx
    );
    await tx.RollbackAsync("refresh");
    return changes.ToArray();
}

async Task Revert(Guid import, Guid moderator)
{
    var author = await db.QuerySingleAsync<string>(
        "SELECT author_ref FROM norm.runs WHERE uuid=@import AND author_type='llm'",
        new { import },
        tx
    );
    if (author != NormStore.ConcertHistoryAuthor)
    {
        throw new InvalidDataException("Expected a concert history import");
    }
    var rollback = await NormStore.BeginAsync(
        db,
        tx,
        AuthorTypes.Moderator,
        moderator.ToString(),
        $"Revert {import}"
    );
    var (reverted, skipped) = await rollback.RevertRunAsync(import);
    if (skipped != 0)
    {
        throw new InvalidDataException($"Rollback conflicts with {skipped} later edits");
    }
    await db.ExecuteAsync("SELECT norm.refresh_artist_venues()", transaction: tx);
    await rollback.FinishAsync();
    await tx.CommitAsync();
    Console.WriteLine($"Reverted {reverted} changes in {rollback.Run}");
}

async Task VerifyLabels()
{
    var targets = Read("targets.tsv").ToArray();
    var conflicts = await db.QueryAsync<string>(
        """
        SELECT concat(id,' ',day,' expected ',label)
        FROM unnest(@ids,@dates,@labels) t(id,day,label)
        WHERE norm.venue_name_on(id,day::date) IS DISTINCT FROM label
        """,
        new
        {
            ids = targets.Select(r => r[0]).ToArray(),
            dates = targets.Select(r => r[1]).ToArray(),
            labels = targets.Select(r => r[2]).ToArray(),
        },
        tx
    );
    if (conflicts.Any())
    {
        throw new InvalidDataException(string.Join(", ", conflicts));
    }
}

record Period(string Id, string Display, string Action, string Start, string End, string Name);

record Move(string Show, string Date, string From, string To, string Label);
