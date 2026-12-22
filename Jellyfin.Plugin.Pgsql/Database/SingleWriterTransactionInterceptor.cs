using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Jellyfin.Plugin.Pgsql.Database;

/// <summary>
/// Lets one transaction run at a time, which is what Jellyfin gets from SQLite.
/// </summary>
/// <remarks>
/// Inside a transaction Jellyfin looks up which rows exist and inserts the missing ones: genres, studios, tags, people,
/// user data. SQLite takes its write lock when a transaction begins, so nothing can get in between. PostgreSQL lets two
/// library scan workers insert the same new value, and the slower one fails with a duplicate key and loses its whole item.
/// An advisory lock taken first closes that gap. It belongs to the transaction, so PostgreSQL releases it on commit,
/// rollback or a lost connection. Anything outside a transaction, such as browsing, does not wait for it.
/// </remarks>
public sealed class SingleWriterTransactionInterceptor : DbTransactionInterceptor
{
    // "jellyfin" in ASCII. Advisory locks are scoped to the database, so other applications on the server are unaffected.
    private const string AcquireLockSql = "SELECT pg_advisory_xact_lock(7666653153817160046)";

    /// <inheritdoc/>
    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        try
        {
            using var command = CreateCommand(connection, result);
            command.ExecuteNonQuery();
        }
        catch
        {
            // Entity Framework never gets to see this transaction, so it would stay open on the connection.
            result.Dispose();
            throw;
        }

        return base.TransactionStarted(connection, eventData, result);
    }

    /// <inheritdoc/>
    public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        try
        {
            var command = CreateCommand(connection, result);
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await result.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return await base.TransactionStartedAsync(connection, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    private static DbCommand CreateCommand(DbConnection connection, DbTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.CommandText = AcquireLockSql;
        command.Transaction = transaction;
        return command;
    }
}
