using System.Data;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Npgsql;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Api;

/// <summary>Adapts the authenticated customer session to wallet transfers and transaction views.</summary>
internal static class TransferEndpoints
{
    private const string TransactionsPath = "/api/v1/transactions";
    private const int MaxDescriptionLength = 200;

    /// <summary>Requires a customer session for both routes and tab identity confirmation for the write.</summary>
    internal static void Map(WebApplication app)
    {
        app.MapPost("/api/v1/transfers", SendAsync)
            .RequireAuthorization(SessionPolicy.Customer)
            .WithMetadata(new RequireExpectedActorAttribute())
            .WithDescription("Posts a transfer for the customer session. The browser must send an allowed Origin.")
            .Produces<CustomerTransaction>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        app.MapGet(TransactionsPath + "/{id:guid}", FindAsync)
            .RequireAuthorization(SessionPolicy.Customer)
            .WithDescription("Shows the customer session's own entry and the counterparty name.")
            .Produces<CustomerTransaction>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    /// <summary>Validates the request, owns the posting transaction and maps wallet refusals.</summary>
    private static async Task<IResult> SendAsync(TransferRequest request, HttpContext context, WalletTransfers transfers,
        NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ReceiverCode) || request.ReceiverCode.Length > 64 || request.ReceiverCode.Contains('\0'))
        {
            return SessionPolicy.Problem(context, 400, "invalid_receiver");
        }

        if (request.AmountCents is < 1 or > 100_000_000)
        {
            return SessionPolicy.Problem(context, 400, "invalid_amount");
        }

        if (string.IsNullOrWhiteSpace(request.Description) || request.Description.Length > MaxDescriptionLength ||
            request.Description.Contains('\0'))
        {
            return SessionPolicy.Problem(context, 400, "invalid_description");
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // Read Committed lets a posting see the latest balance after waiting on an account lock.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var result = await transfers.SendAsync(transaction, SessionPolicy.CustomerAccount(context),
            context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, request.ReceiverCode, request.AmountCents,
            request.Description, cancellationToken);

        // A business refusal disposes the open transaction without committing.
        if (result.Value is CustomerTransaction)
        {
            // Keep commit errors on the existing unknown-outcome path, with no retry.
            await transaction.CommitAsync(cancellationToken);
        }

        return result switch
        {
            CustomerTransaction view => TypedResults.Created($"{TransactionsPath}/{view.Id}", view),
            UnknownReceiver => SessionPolicy.Problem(context, 404, "unknown_receiver"),
            SelfTransfer => SessionPolicy.Problem(context, 422, "self_transfer"),
            TransferInsufficientFunds => SessionPolicy.Problem(context, 422, "insufficient_funds"),
        };
    }

    /// <summary>Uses one response for absent transactions and transactions outside the caller's account.</summary>
    private static async Task<IResult> FindAsync(Guid id, HttpContext context, WalletTransfers transfers,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var view = await transfers.FindAsync(id, SessionPolicy.CustomerAccount(context), cancellationToken);
        return view is null ? SessionPolicy.Problem(context, 404, "not_found") : TypedResults.Ok(view);
    }

    /// <summary>The public transfer input. The sender is supplied by the session.</summary>
    private sealed record TransferRequest(string? ReceiverCode,
        [property: JsonNumberHandling(JsonNumberHandling.Strict)] long AmountCents, string? Description);
}
