using System;
using System.Data;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;

namespace Relisten.Catalog;

/// <summary>
/// Owns one repeatable-read snapshot for a catalog read. Readers must pass this
/// transaction to every command; materialized results may outlive the session.
/// </summary>
public sealed class CatalogReadSession : IAsyncDisposable
{
    private static readonly Meter Meter = new("Relisten.Catalog");
    private static readonly Counter<long> Commands = Meter.CreateCounter<long>(
        "catalog.read.commands"
    );

    private readonly bool _ownsSnapshot;

    private CatalogReadSession(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        bool ownsSnapshot = true
    )
    {
        Connection = connection;
        Transaction = transaction;
        _ownsSnapshot = ownsSnapshot;
    }

    // Search's builder owns the longer snapshot. Catalog metadata readers can
    // share it without opening another connection or disposing it.
    internal static CatalogReadSession Borrow(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction
    ) => new(connection, transaction, ownsSnapshot: false);

    public NpgsqlConnection Connection { get; }
    public NpgsqlTransaction Transaction { get; }

    public static async Task<CatalogReadSession> Open(
        DbService db,
        CancellationToken cancellationToken
    )
    {
        var connection = db.CreateConnection(longTimeout: false, readOnly: true);
        try
        {
            await connection.OpenAsync(cancellationToken);
            var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                cancellationToken
            );
            // Bounded pages can have high planner estimates: production JIT spent
            // 3.2s compiling a page query that executes in 23ms without it. Scope
            // this to catalog reads; other transactions retain their JIT policy.
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "SET TRANSACTION READ ONLY; SET LOCAL jit = off",
                    transaction: transaction,
                    commandTimeout: 30,
                    cancellationToken: cancellationToken
                )
            );
            return new(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    internal static async Task<T> RunSearch<T>(
        DbService db,
        CancellationToken token,
        Func<CatalogReadSession, Task<T>> search,
        int? statementTimeoutSeconds = null
    )
    {
        await using var session = await Open(db, token);
        try
        {
            if (statementTimeoutSeconds is { } seconds)
            {
                await session.Connection.ExecuteAsync(
                    session.Command($"SET LOCAL statement_timeout = '{seconds}s'", null, token)
                );
            }

            return await search(session);
        }
        catch (Exception error)
            when (session.Connection.State == ConnectionState.Open
                && error
                    is OperationCanceledException
                        or PostgresException { SqlState: PostgresErrorCodes.QueryCanceled }
            )
        {
            // A timeout during auto-prepare can leave this connector missing result
            // metadata (npgsql/npgsql#6391). Reset its statements before reuse.
            await session.Transaction.RollbackAsync();
            session.Connection.UnprepareAll();
            throw;
        }
    }

    public CommandDefinition Command(
        string sql,
        object? parameters,
        CancellationToken cancellationToken
    )
    {
        Commands.Add(1);
        return new(
            sql,
            parameters,
            Transaction,
            commandTimeout: _ownsSnapshot ? 30 : 600,
            cancellationToken: cancellationToken
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (!_ownsSnapshot)
        {
            return;
        }

        try
        {
            await Transaction.DisposeAsync();
        }
        finally
        {
            await Connection.DisposeAsync();
        }
    }
}
