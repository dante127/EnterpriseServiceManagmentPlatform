using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ServiceManagement.Infrastructure.Persistence;

namespace ServiceManagement.Infrastructure.BackgroundJobs;

/// <summary>
/// Cross-instance mutual exclusion for background jobs, built on SQL Server application
/// locks (<c>sp_getapplock</c>). A job either owns the lock and runs, or skips the tick -
/// so running several API replicas can never execute the same cycle twice.
///
/// Two properties matter and both are deliberate:
///
/// 1. The lock is owned by an explicit <b>transaction</b>, not by the session. With
///    <c>@LockOwner = 'Session'</c> the lock lives on whichever pooled connection was
///    checked out, so anything that closes or resets that connection mid-cycle (the
///    connection reset that <c>EnableRetryOnFailure</c> installs, a retry after a
///    transient fault, EF's own connection management) silently released the lock while
///    the job kept running - reintroducing exactly the double execution it prevents.
///    A transaction-owned lock cannot escape its transaction.
///
/// 2. The cycle runs through <see cref="IExecutionStrategy"/> (derived from
///    <c>CreateExecutionStrategy</c>). The DbContext enables retry-on-failure, and EF
///    refuses to save inside a user-initiated transaction unless that transaction is
///    itself executed as a retriable unit. Going through the strategy keeps the retry
///    behaviour and makes the whole cycle - lock, work, commit - the unit of retry, so a
///    transient fault re-acquires the lock rather than running the work unprotected.
///
/// Cycles are expected to be idempotent, because the strategy may replay them.
/// </summary>
internal static class DatabaseJobLock
{
    private const int LockTimeoutMilliseconds = 0;

    /// <summary>
    /// Runs <paramref name="work"/> while holding the named lock. Returns false - without
    /// running the work - when another instance already holds it, so the caller can skip
    /// this tick, and lets exceptions from the work propagate so the caller can log them.
    /// </summary>
    public static async Task<bool> RunExclusivelyAsync(
        ApplicationDbContext context,
        string resource,
        Func<CancellationToken, Task> work,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        ArgumentNullException.ThrowIfNull(work);

        var acquired = false;

        var strategy = context.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(async () =>
        {
            acquired = false;

            await using var transaction = await context.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken);

            var returnCode = await ExecuteLockCommandAsync(
                transaction.GetDbTransaction(),
                "sp_getapplock",
                resource,
                cancellationToken);

            if (returnCode < 0)
            {
                // Contended. Disposing the transaction releases nothing (we never got the
                // lock) and keeps the connection usable for the next tick.
                return;
            }

            acquired = true;

            try
            {
                await work(cancellationToken);

                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                // Discard partial work so a failed cycle leaves no half-applied state;
                // ending the transaction also releases the lock.
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }
        });

        return acquired;
    }

    private static async Task<int> ExecuteLockCommandAsync(
        DbTransaction transaction,
        string procedure,
        string resource,
        CancellationToken cancellationToken)
    {
        await using var command = transaction.Connection!.CreateCommand();

        command.Transaction = transaction;
        command.CommandText = procedure;
        command.CommandType = CommandType.StoredProcedure;
        command.CommandTimeout = 5;

        command.Parameters.Add(CreateParameter(command, "@Resource", resource));
        command.Parameters.Add(CreateParameter(command, "@LockMode", "Exclusive"));
        command.Parameters.Add(CreateParameter(command, "@LockOwner", "Transaction"));
        command.Parameters.Add(CreateParameter(command, "@LockTimeout", LockTimeoutMilliseconds));

        var returnValue = command.CreateParameter();
        returnValue.ParameterName = "@result";
        returnValue.DbType = DbType.Int32;
        returnValue.Direction = ParameterDirection.ReturnValue;
        command.Parameters.Add(returnValue);

        await command.ExecuteNonQueryAsync(cancellationToken);

        return returnValue.Value is null or DBNull
            ? int.MinValue
            : Convert.ToInt32(returnValue.Value);
    }

    private static DbParameter CreateParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        return parameter;
    }
}
