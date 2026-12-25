using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Inferno.Tests;

/// <summary>
/// Holds one writer just before it starts writing (a transaction begins, or a
/// write statement runs outside a transaction), so a test can let another
/// writer finish first. Armed for a single use; nothing is held while it waits,
/// so the other writer is not blocked by SQLite's write lock.
/// </summary>
internal sealed class WriteGate : DbTransactionInterceptor, IDbCommandInterceptor
{
    private readonly object _gate = new();
    private int _skip = -1;
    private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Task that completes once the armed writer is held.</summary>
    public Task Reached => _reached.Task;

    /// <param name="skip">Write starts to let through before holding one.</param>
    public void Arm(int skip = 0)
    {
        lock (_gate)
        {
            _reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _skip = skip;
        }
    }

    public void Release() => _released.TrySetResult();

    public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        await HoldAsync(cancellationToken);
        return result;
    }

    public async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (IsWriteOutsideTransaction(command))
        {
            await HoldAsync(cancellationToken);
        }

        return result;
    }

    public async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (IsWriteOutsideTransaction(command))
        {
            await HoldAsync(cancellationToken);
        }

        return result;
    }

    private static bool IsWriteOutsideTransaction(DbCommand command)
    {
        if (command.Transaction is not null)
        {
            return false;
        }

        var text = command.CommandText.TrimStart();
        return text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase);
    }

    private async Task HoldAsync(CancellationToken cancellationToken)
    {
        Task released;
        lock (_gate)
        {
            if (_skip < 0)
            {
                return;
            }

            if (_skip > 0)
            {
                _skip--;
                return;
            }

            _skip = -1;
            _reached.TrySetResult();
            released = _released.Task;
        }

        await released.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
    }
}
