// Exposes read-only journal pages without accepting a customer or account identifier from the caller.
using System.Globalization;
using Npgsql;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Api;

/// <summary>Validates the cursor and scopes the statement query to the authenticated customer.</summary>
internal static class StatementEndpoints
{
    /// <summary>Publishes the customer-only statement contract and its request outcomes.</summary>
    internal static void Map(WebApplication app) =>
        app.MapGet("/api/v1/account/entries", ListAsync)
            .RequireAuthorization(SessionPolicy.Customer)
            .WithDescription("Returns up to 20 entries of the active customer in descending journal order. The optional cursor is the positive decimal nextCursor of the previous page and reads older entries; any other value returns 400 invalid_cursor. Expected-Actor, when supplied, must match the current session. A 503 returns database_busy with Retry-After or database_unavailable.")
            .Produces<CustomerStatementPage>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    /// <summary>Lists the session's entries below an optional decimal cursor and prohibits caching.</summary>
    private static async Task<IResult> ListAsync(string? cursor, HttpContext context, WalletStatements statements,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        long? before = null;
        if (context.Request.Query.TryGetValue(nameof(cursor), out var supplied))
        {
            if (supplied.Count != 1 || string.IsNullOrEmpty(cursor) || !cursor.All(char.IsAsciiDigit) ||
                !long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                return SessionPolicy.Problem(context, 400, "invalid_cursor");
            }

            before = id;
        }

        try
        {
            return TypedResults.Ok(await statements.ListAsync(SessionPolicy.CustomerAccount(context), before, cancellationToken));
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled)
        {
            context.Response.Headers.RetryAfter = "2";
            return SessionPolicy.Problem(context, 503, "database_busy");
        }
        catch (NpgsqlException error) when (DatabaseAvailability.IsUnavailable(error))
        {
            return DatabaseAvailability.Problem(context);
        }
    }
}
