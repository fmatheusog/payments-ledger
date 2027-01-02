using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Api;

/// <summary>Adapts the authenticated customer session to wallet transfers and transaction views.</summary>
internal static class TransferEndpoints
{
    private const string TransfersPath = "/api/v1/transfers";
    private const string TransactionsPath = "/api/v1/transactions";
    private const int MaxDescriptionLength = 200;

    /// <summary>Requires a customer session for both routes and tab identity confirmation for the write.</summary>
    internal static void Map(WebApplication app)
    {
        app.MapPost(TransfersPath, SendAsync)
            .RequireAuthorization(SessionPolicy.Customer)
            .WithMetadata(new RequireExpectedActorAttribute(), new RequireIdempotencyKeyAttribute())
            .WithDescription("Posts a transfer for the customer session. The browser must send an allowed Origin.")
            .Produces<CustomerTransaction>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapGet(TransactionsPath + "/{id:guid}", FindAsync)
            .RequireAuthorization(SessionPolicy.Customer)
            .WithDescription("Shows the customer session's own entry and the counterparty name. A 503 returns database_busy with Retry-After or database_unavailable.")
            .Produces<CustomerTransaction>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>Validates the request, owns the posting transaction and maps wallet refusals.</summary>
    private static async Task<IResult> SendAsync(TransferRequest request, HttpContext context, WalletTransfers transfers,
        NpgsqlDataSource dataSource, TransferAdmission admission, IOptions<JsonOptions> json, CancellationToken cancellationToken)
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

        var keys = context.Request.Headers[IdempotencyKeys.Header];
        if (keys.Count == 0) return SessionPolicy.Problem(context, 400, "idempotency_key_required");
        if (keys.Count != 1 || keys[0] is not { } key || string.IsNullOrWhiteSpace(key) ||
            key.Length > IdempotencyKeys.MaxLength || key.Contains(',') || key.Any(char.IsControl))
        {
            return SessionPolicy.Problem(context, 400, "invalid_idempotency_key");
        }

        // Hold the permit until the transaction and connection have both been disposed.
        using var permit = await admission.AcquireAsync(cancellationToken);
        if (permit is not { IsAcquired: true })
        {
            context.Response.Headers.RetryAfter = "1";
            return SessionPolicy.Problem(context, StatusCodes.Status429TooManyRequests, "transfer_queue_full");
        }

        var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        // Use a fixed shape and validated values. JSON formatting and property order on the wire are irrelevant.
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { Route = TransfersPath, request.ReceiverCode, request.AmountCents, request.Description }));
        await using var connection = await DatabaseAvailability.TryOpenAsync(dataSource, cancellationToken);
        if (connection is null) return DatabaseAvailability.Problem(context);
        // A separate SELECT after a conflicting insertion must observe the winner's newly committed row.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        StoredTransferResponse response;
        try
        {
            bool reserved;
            try
            {
                reserved = await IdempotencyKeys.ReserveAsync(transaction, actor, key, fingerprint, cancellationToken);
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                context.Response.Headers.RetryAfter = "2";
                return SessionPolicy.Problem(context, 409, "request_in_progress");
            }

            if (!reserved)
            {
                var saved = await IdempotencyKeys.ReadAsync(transaction, actor, key, cancellationToken);
                return saved.Fingerprint.AsSpan().SequenceEqual(fingerprint)
                    ? saved.Response with { Replayed = true }
                    : SessionPolicy.Problem(context, 422, "idempotency_key_reused");
            }

            var result = await transfers.SendAsync(transaction, SessionPolicy.CustomerAccount(context), actor,
                request.ReceiverCode, request.AmountCents, request.Description, cancellationToken);
            response = CreateResponse(result, context, json.Value.SerializerOptions);
            await IdempotencyKeys.CompleteAsync(transaction, actor, key, response, cancellationToken);
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled)
        {
            // A wait outside key arbitration or a statement timeout cannot commit the posting.
            context.Response.Headers.RetryAfter = "2";
            return SessionPolicy.Problem(context, 503, "database_busy");
        }

        // Commit before sending anything. A commit failure leaves the outcome uncertain; do not retry here.
        await transaction.CommitAsync(cancellationToken);
        return response;
    }

    /// <summary>Formats the commit result once from the validated posting or business refusal.</summary>
    private static StoredTransferResponse CreateResponse(TransferResult result, HttpContext context, JsonSerializerOptions options) =>
        result switch
        {
            CustomerTransaction view => new StoredTransferResponse(201,
                JsonSerializer.SerializeToUtf8Bytes(view, options), "application/json; charset=utf-8",
                $"{TransactionsPath}/{view.Id}"),
            UnknownReceiver => StoreProblem(SessionPolicy.Problem(context, 404, "unknown_receiver"), options),
            SelfTransfer => StoreProblem(SessionPolicy.Problem(context, 422, "self_transfer"), options),
            TransferInsufficientFunds => StoreProblem(SessionPolicy.Problem(context, 422, "insufficient_funds"), options),
        };

    /// <summary>Freezes the original problem details, including its original request ID, for exact replay.</summary>
    private static StoredTransferResponse StoreProblem(ProblemHttpResult problem, JsonSerializerOptions options) =>
        new(checked((short)problem.StatusCode), JsonSerializer.SerializeToUtf8Bytes(problem.ProblemDetails, options),
            problem.ContentType, null);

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
