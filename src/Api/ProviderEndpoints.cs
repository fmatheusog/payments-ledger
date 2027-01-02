// Adds and withdraws money through the fictional provider for the customer in the session.
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Api;

/// <summary>Adapts the deposit and withdrawal routes to the wallet and the shared money flow.</summary>
internal static class ProviderEndpoints
{
    private const string DepositsPath = "/api/v1/deposits";
    private const string WithdrawalsPath = "/api/v1/withdrawals";

    /// <summary>Publishes both routes with the same session, header and outcome contract as transfers.</summary>
    internal static void Map(WebApplication app)
    {
        app.MapPost(DepositsPath, DepositAsync)
            .WithMoneyContract()
            .WithDescription("Adds money from the fictional provider to the customer session. The browser must send an allowed Origin.");
        app.MapPost(WithdrawalsPath, WithdrawAsync)
            .WithMoneyContract()
            .WithDescription("Withdraws money of the customer session to the fictional provider. The browser must send an allowed Origin.");
    }

    /// <summary>Handles money entering the wallet.</summary>
    private static Task<IResult> DepositAsync(ProviderMovementRequest request, HttpContext context, WalletProviderMovements movements,
        NpgsqlDataSource dataSource, TransferAdmission admission, IOptions<JsonOptions> json, CancellationToken cancellationToken) =>
        MoveAsync(DepositsPath, movements.DepositAsync, request, context, dataSource, admission,
            json.Value.SerializerOptions, cancellationToken);

    /// <summary>Handles money leaving the wallet.</summary>
    private static Task<IResult> WithdrawAsync(ProviderMovementRequest request, HttpContext context, WalletProviderMovements movements,
        NpgsqlDataSource dataSource, TransferAdmission admission, IOptions<JsonOptions> json, CancellationToken cancellationToken) =>
        MoveAsync(WithdrawalsPath, movements.WithdrawAsync, request, context, dataSource, admission,
            json.Value.SerializerOptions, cancellationToken);

    /// <summary>Validates the amount and stores the posted receipt or the refusal under the request's key.</summary>
    private static async Task<IResult> MoveAsync(string route,
        Func<NpgsqlTransaction, Guid, string, long, CancellationToken, Task<ProviderMovementResult>> move,
        ProviderMovementRequest request, HttpContext context, NpgsqlDataSource dataSource, TransferAdmission admission,
        JsonSerializerOptions options, CancellationToken cancellationToken)
    {
        if (!MoneyRequests.IsValidAmount(request.AmountCents))
        {
            return SessionPolicy.Problem(context, 400, "invalid_amount");
        }

        // The route is part of the fingerprint: a deposit's key cannot be reused for a withdrawal.
        var intent = new { Route = route, request.AmountCents };
        return await MoneyRequests.ExecuteAsync(context, intent, dataSource, admission, async (transaction, actor) =>
        {
            var result = await move(transaction, SessionPolicy.CustomerAccount(context), actor, request.AmountCents,
                cancellationToken);
            return result switch
            {
                CustomerTransaction view => MoneyRequests.Created(view, options),
                ProviderInsufficientFunds => MoneyRequests.Refused(context, 422, "insufficient_funds", options),
            };
        }, cancellationToken);
    }

    /// <summary>The public input of both routes. The account is supplied by the session.</summary>
    private sealed record ProviderMovementRequest(
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] long AmountCents);
}
