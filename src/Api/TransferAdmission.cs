// Bounds the requests that move money before they can take database connections.
using System.Threading.RateLimiting;

namespace PaymentsLedger.Api;

/// <summary>Shares the pool size used by the data source and by the admission of money requests.</summary>
internal sealed class DatabaseCapacity
{
    /// <summary>Captures the pool limit when the host first resolves a database service.</summary>
    public DatabaseCapacity(IConfiguration configuration)
    {
        MaxPoolSize = configuration.GetValue("Database:MaxPoolSize", 100);
        if (MaxPoolSize <= 0)
        {
            throw new InvalidOperationException("Database:MaxPoolSize must be positive.");
        }
    }

    internal int MaxPoolSize { get; }
}

/// <summary>
/// Lets validated transfers, deposits and withdrawals wait briefly for a permit without borrowing
/// from the pool. They share one limit because they share one pool.
/// </summary>
internal sealed class TransferAdmission : IDisposable
{
    private readonly ConcurrencyLimiter limiter;
    private readonly TimeSpan queueWait;

    /// <summary>Reserves pool capacity for reads and constructs one FIFO queue for all money requests.</summary>
    public TransferAdmission(DatabaseCapacity database, IConfiguration configuration)
    {
        var maxActive = configuration.GetValue("Transfers:MaxActive", 64);
        var queueLimit = configuration.GetValue("Transfers:QueueLimit", 16);
        var waitMilliseconds = configuration.GetValue("Transfers:QueueWaitMilliseconds", 250);

        if (maxActive <= 0 || maxActive >= database.MaxPoolSize)
        {
            throw new InvalidOperationException("Transfers:MaxActive must be positive and less than Database:MaxPoolSize.");
        }

        if (queueLimit < 0 || waitMilliseconds <= 0)
        {
            throw new InvalidOperationException("Transfers:QueueLimit must be nonnegative and Transfers:QueueWaitMilliseconds must be positive.");
        }

        queueWait = TimeSpan.FromMilliseconds(waitMilliseconds);
        limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = maxActive,
            QueueLimit = queueLimit,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        });
    }

    /// <summary>Returns a rejected or absent lease on overload and propagates request cancellation.</summary>
    internal async ValueTask<RateLimitLease?> AcquireAsync(CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(queueWait);
        try
        {
            return await limiter.AcquireAsync(permitCount: 1, wait.Token);
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Releases the shared limiter at host shutdown.</summary>
    public void Dispose() => limiter.Dispose();
}
