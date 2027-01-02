using System.Text.Json.Serialization;
using Npgsql;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Api;

/// <summary>Returns the current balance for the authenticated customer's account.</summary>
internal static class AccountEndpoints
{
    /// <summary>Publishes the balance contract and requires the customer policy.</summary>
    internal static void Map(WebApplication app) =>
        app.MapGet("/api/v1/account", GetAsync)
            .RequireAuthorization(SessionPolicy.Customer)
            .WithDescription("Reads the current customer session's balance in cents. If supplied, Expected-Actor must match the session. A 503 returns database_busy with Retry-After or database_unavailable.")
            .Produces<AccountBalance>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    /// <summary>Looks up the session account and prevents the browser from caching the balance.</summary>
    private static async Task<IResult> GetAsync(HttpContext context, WalletBalances balances, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var balance = await balances.FindAsync(SessionPolicy.CustomerAccount(context), cancellationToken);
            return balance is long cents ? TypedResults.Ok(new AccountBalance(cents)) : SessionPolicy.Problem(context, 404, "not_found");
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled)
        {
            context.Response.Headers.RetryAfter = "2";
            return SessionPolicy.Problem(context, 503, "database_busy");
        }
        // The balance is a read. An interrupted transfer needs its own commit-outcome handling.
        catch (NpgsqlException error) when (error is PostgresException serverError
            ? serverError.SqlState is PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown
                or PostgresErrorCodes.CannotConnectNow or PostgresErrorCodes.TooManyConnections
            : error.IsTransient)
        {
            return SessionPolicy.Problem(context, 503, "database_unavailable");
        }
    }

    /// <summary>The public balance in whole cents, without the internal account identifier.</summary>
    private sealed record AccountBalance([property: JsonNumberHandling(JsonNumberHandling.Strict)] long BalanceCents);
}
