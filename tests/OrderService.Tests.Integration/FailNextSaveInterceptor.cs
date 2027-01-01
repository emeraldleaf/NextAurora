using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OrderService.Domain;

namespace OrderService.Tests.Integration;

/// <summary>
/// Test-only EF interceptor that makes the next save of an <see cref="Order"/> fail, once, after a test calls
/// <see cref="FailOnce"/>. It stands in for a short database error: the first attempt fails, and
/// the next one finds everything working again. Until then it does nothing.
/// </summary>
public sealed class FailNextSaveInterceptor : SaveChangesInterceptor
{
    private int _failuresLeft;
    private int _failures;

    /// <summary>How many saves have failed so far. A test checks it, to be sure its error happened.</summary>
    public int Failures => Volatile.Read(ref _failures);

    public void FailOnce() => Interlocked.Exchange(ref _failuresLeft, 1);

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        // Only Order saves count, so Wolverine's own bookkeeping can't use the failure up.
        var savesOrder = eventData.Context?.ChangeTracker.Entries<Order>()
            .Any(e => e.State is EntityState.Added or EntityState.Modified) ?? false;
        if (savesOrder && Interlocked.Exchange(ref _failuresLeft, 0) == 1)
        {
            Interlocked.Increment(ref _failures);
            throw new TimeoutException("Simulated short database error.");
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
