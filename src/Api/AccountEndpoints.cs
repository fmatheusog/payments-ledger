using System.Text.Json.Serialization;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Api;

/// <summary>Returns the current balance for the authenticated customer's account.</summary>
internal static class AccountEndpoints
{
    /// <summary>Publishes the balance contract and requires the customer policy.</summary>
    internal static void Map(WebApplication app) =>
        app.MapGet("/api/v1/account", GetAsync)
            .RequireAuthorization(SessionPolicy.Customer)
            .WithDescription("Reads the current customer session's balance in cents. If supplied, Expected-Actor must match the session.")
            .Produces<AccountBalance>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

    /// <summary>Looks up the session account and prevents the browser from caching the balance.</summary>
    private static async Task<IResult> GetAsync(HttpContext context, WalletBalances balances, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var balance = await balances.FindAsync(SessionPolicy.CustomerAccount(context), cancellationToken);
        return balance is long cents ? TypedResults.Ok(new AccountBalance(cents)) : SessionPolicy.Problem(context, 404, "not_found");
    }

    /// <summary>The public balance in whole cents, without the internal account identifier.</summary>
    private sealed record AccountBalance([property: JsonNumberHandling(JsonNumberHandling.Strict)] long BalanceCents);
}
