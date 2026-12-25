using System;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Relisten.Controllers.V4;

namespace Relisten.Services.Health;

public interface IReadinessCheck
{
    Task CheckAsync(CancellationToken cancellationToken);
}

internal sealed class DatabaseReadinessCheck(DbService db, ClientKeyRegistry clientKeys)
    : IReadinessCheck
{
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (!clientKeys.IsReady)
        {
            throw new InvalidOperationException(
                "Waiting for the initial catalog client key snapshot."
            );
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));

        await CheckConnectionAsync(readOnly: true, timeout.Token);
        await CheckConnectionAsync(readOnly: false, timeout.Token);
    }

    private async Task CheckConnectionAsync(bool readOnly, CancellationToken cancellationToken)
    {
        await using var connection = db.CreateConnection(longTimeout: false, readOnly);
        await connection.OpenAsync(cancellationToken);
        await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                "SELECT 1",
                commandTimeout: 3,
                cancellationToken: cancellationToken
            )
        );
    }
}
