using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Api;

/// <summary>Adapts the authenticated customer session to wallet transfers and transaction views.</summary>
internal static class TransferEndpoints
{
    private const string TransfersPath = "/api/v1/transfers";
    private const int MaxDescriptionLength = 200;

    /// <summary>Requires a customer session for both routes and tab identity confirmation for the write.</summary>
    internal static void Map(WebApplication app)
    {
        app.MapPost(TransfersPath, SendAsync)
            .WithMoneyContract()
            .WithDescription("Posts a transfer for the customer session. The browser must send an allowed Origin.")
            .ProducesProblem(StatusCodes.Status404NotFound);
        app.MapGet(MoneyRequests.TransactionsPath + "/{id:guid}", FindAsync)
            .RequireAuthorization(SessionPolicy.Customer)
            .WithDescription("Shows the customer session's own entry and the counterparty name. A 503 returns database_busy with Retry-After or database_unavailable.")
            .Produces<CustomerTransaction>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>Validates the request and maps the wallet's outcome to the answer stored under its key.</summary>
    private static async Task<IResult> SendAsync(TransferRequest request, HttpContext context, WalletTransfers transfers,
        NpgsqlDataSource dataSource, TransferAdmission admission, IOptions<JsonOptions> json, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ReceiverCode) || request.ReceiverCode.Length > 64 || request.ReceiverCode.Contains('\0'))
        {
            return SessionPolicy.Problem(context, 400, "invalid_receiver");
        }

        if (!MoneyRequests.IsValidAmount(request.AmountCents))
        {
            return SessionPolicy.Problem(context, 400, "invalid_amount");
        }

        if (string.IsNullOrWhiteSpace(request.Description) || request.Description.Length > MaxDescriptionLength ||
            request.Description.Contains('\0'))
        {
            return SessionPolicy.Problem(context, 400, "invalid_description");
        }

        // The names and order of these properties are part of the fingerprint of keys already stored.
        var intent = new { Route = TransfersPath, request.ReceiverCode, request.AmountCents, request.Description };
        return await MoneyRequests.ExecuteAsync(context, intent, dataSource, admission, async (transaction, actor) =>
        {
            var result = await transfers.SendAsync(transaction, SessionPolicy.CustomerAccount(context), actor,
                request.ReceiverCode, request.AmountCents, request.Description, cancellationToken);
            return CreateResponse(result, context, json.Value.SerializerOptions);
        }, cancellationToken);
    }

    /// <summary>Formats the commit result once from the validated posting or business refusal.</summary>
    private static StoredTransferResponse CreateResponse(TransferResult result, HttpContext context, JsonSerializerOptions options) =>
        result switch
        {
            CustomerTransaction view => MoneyRequests.Created(view, options),
            UnknownReceiver => MoneyRequests.Refused(context, 404, "unknown_receiver", options),
            SelfTransfer => MoneyRequests.Refused(context, 422, "self_transfer", options),
            TransferInsufficientFunds => MoneyRequests.Refused(context, 422, "insufficient_funds", options),
        };

    /// <summary>Uses one response for absent transactions and transactions outside the caller's account.</summary>
    private static async Task<IResult> FindAsync(Guid id, HttpContext context, WalletTransfers transfers,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var view = await transfers.FindAsync(id, SessionPolicy.CustomerAccount(context), cancellationToken);
            return view is null ? SessionPolicy.Problem(context, 404, "not_found") : TypedResults.Ok(view);
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled)
        {
            // A read changes nothing, so asking the browser to try again is always safe.
            context.Response.Headers.RetryAfter = "2";
            return SessionPolicy.Problem(context, 503, "database_busy");
        }
        catch (NpgsqlException error) when (DatabaseAvailability.IsUnavailable(error))
        {
            return DatabaseAvailability.Problem(context);
        }
    }

    /// <summary>The public transfer input. The sender is supplied by the session.</summary>
    private sealed record TransferRequest(string? ReceiverCode,
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] long AmountCents, string? Description);
}
