using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using Relisten.Normalization.Artists;

namespace Relisten.Ingestion.Intake;

public static class ArtistLabelExport
{
    public static async Task<int> ExportAsync(
        DbService database,
        string path,
        CancellationToken cancellationToken = default
    )
    {
        await using var connection = database.CreateConnection(longTimeout: false, readOnly: false);
        await connection.OpenAsync(cancellationToken);

        // Replace the requested file only after a complete, readable export.
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            int count;
            await using (var output = new StreamWriter(temporary))
            {
                count = await WriteAsync(connection, output, cancellationToken: cancellationToken);
            }
            File.Move(temporary, path, overwrite: true);
            return count;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static async Task<int> WriteAsync(
        NpgsqlConnection connection,
        TextWriter output,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default
    )
    {
        var rows = await connection.QueryAsync<ReviewedArtistLabel>(
            new CommandDefinition(
                """
                SELECT d.normalized_label AS "NormalizedLabel", d.label AS "Label", d.action AS "Action",
                       a.slug AS "ArtistSlug", d.new_artist_name AS "NewArtistName", d.promote AS "Promote",
                       d.author_ref AS "AuthorRef", coalesce(r.answer->>'reason', '') AS "Reason"
                FROM norm.artist_label_decisions d
                JOIN norm.review_items r ON r.uuid = d.review_item_uuid
                LEFT JOIN artists a ON a.uuid = d.artist_uuid
                WHERE d.ended_at IS NULL
                ORDER BY d.normalized_label COLLATE "C"
                """,
                transaction: transaction,
                cancellationToken: cancellationToken
            )
        );

        await output.WriteLineAsync(ArtistLabelDecisionCsv.Header.AsMemory(), cancellationToken);
        var count = 0;
        foreach (var row in rows)
        {
            if (row.Action == "artist" && string.IsNullOrWhiteSpace(row.ArtistSlug))
            {
                throw new InvalidDataException(
                    "An active artist label points to an artist without a slug."
                );
            }

            string?[] fields =
            [
                row.NormalizedLabel,
                ArtistLabelText.RemoveEmail(row.Label) ?? "[redacted]",
                row.Action,
                row.ArtistSlug,
                row.NewArtistName,
                row.Promote ? "true" : "false",
                ArtistLabelText.RemoveEmail(row.AuthorRef) ?? "[redacted]",
                row.Reason,
            ];
            var line = string.Join(",", fields.Select(Quote));
            await output.WriteLineAsync(line.AsMemory(), cancellationToken);
            count++;
        }

        return count;
    }

    private static string Quote(string? value) =>
        "\"" + (ArtistLabelText.RemoveEmail(value) ?? "").Replace("\"", "\"\"") + "\"";
}
