using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using Relisten.Normalization.Songs;
using Relisten.Persistence;

if (
    args is not (["preview" or "apply", _] or ["revert", _, _])
    || Environment.GetEnvironmentVariable("DATABASE_URL") is not { Length: > 0 } url
)
{
    Console.Error.WriteLine(
        "Set DATABASE_URL and run ImportSongAliases preview|apply FILE.json or revert RUN_UUID MODERATOR_UUID"
    );
    return 2;
}

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
};

try
{
    var settings = new NpgsqlConnectionStringBuilder(PostgresConnectionString.Normalize(url))
    {
        CommandTimeout = 180,
    };
    await using var connection = new NpgsqlConnection(settings.ConnectionString);
    await connection.OpenAsync();
    if (args[0] == "revert")
    {
        if (!Guid.TryParse(args[1], out var import) || !Guid.TryParse(args[2], out var moderator))
        {
            throw new InvalidDataException("Expected the import run UUID and moderator UUID.");
        }
        var rollback = await AliasRollback.RevertAsync(connection, import, moderator);
        Console.WriteLine(JsonSerializer.Serialize(rollback, json));
        return 0;
    }

    var manifest =
        JsonSerializer.Deserialize<AliasImport>(await File.ReadAllTextAsync(args[1]), json)
        ?? throw new InvalidDataException("Empty alias document.");
    var report = await manifest.RunAsync(connection, apply: args[0] == "apply");
    Console.WriteLine(JsonSerializer.Serialize(report, json));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(
        ex switch
        {
            InvalidDataException or IOException or JsonException => ex.Message,
            PostgresException pg => $"PostgreSQL {pg.SqlState}: {pg.MessageText}",
            NpgsqlException pg =>
                $"Database operation failed ({pg.GetBaseException().GetType().Name}). {pg.Message}",
            _ => $"Alias import failed ({ex.GetType().Name}).",
        }
    );
    return 1;
}
