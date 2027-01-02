// The HTTP flow shared by every route that moves money, so that the key, the admission limit,
// the commit and the saved answer cannot drift apart between routes (ADR 0007).
using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Npgsql;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Api;

/// <summary>Runs an already validated money request exactly once for its actor and idempotency key.</summary>
internal static class MoneyRequests
{
    internal const string TransactionsPath = "/api/v1/transactions";
    private const long MaxAmountCents = 100_000_000;

    /// <summary>Applies the limit of a single operation, from one cent to one million reais.</summary>
    internal static bool IsValidAmount(long amountCents) => amountCents is >= 1 and <= MaxAmountCents;

    /// <summary>Declares the session, headers and outcomes that every money route has in common.</summary>
    internal static RouteHandlerBuilder WithMoneyContract(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(SessionPolicy.Customer)
            .WithMetadata(new RequireExpectedActorAttribute(), new RequireIdempotencyKeyAttribute())
            .Produces<CustomerTransaction>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// Checks the key, then reserves it, posts and stores the answer in one database transaction,
    /// or returns the answer that an earlier request with the same key stored.
    /// </summary>
    /// <param name="context">The authenticated request being answered.</param>
    /// <param name="intent">The route and the validated values; their JSON is the fingerprint.</param>
    /// <param name="dataSource">The application role pool.</param>
    /// <param name="admission">The limit shared by all requests that move money.</param>
    /// <param name="post">Posts inside the given transaction and formats the answer to store.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    internal static async Task<IResult> ExecuteAsync(HttpContext context, object intent, NpgsqlDataSource dataSource,
        TransferAdmission admission, Func<NpgsqlTransaction, string, Task<StoredTransferResponse>> post,
        CancellationToken cancellationToken)
    {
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
        // Serialization of object uses the runtime type, so each route keeps its own fixed shape.
        // Validated values are hashed, so JSON formatting and property order on the wire are irrelevant.
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(intent));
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

            response = await post(transaction, actor);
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

    /// <summary>Freezes the receipt of a posted transaction with the address where it can be read again.</summary>
    internal static StoredTransferResponse Created(CustomerTransaction view, JsonSerializerOptions options) =>
        new(201, JsonSerializer.SerializeToUtf8Bytes(view, options), "application/json; charset=utf-8",
            $"{TransactionsPath}/{view.Id}");

    /// <summary>Freezes the original problem details, including its original request ID, for exact replay.</summary>
    internal static StoredTransferResponse Refused(HttpContext context, int status, string code, JsonSerializerOptions options)
    {
        var problem = SessionPolicy.Problem(context, status, code);
        return new(checked((short)problem.StatusCode), JsonSerializer.SerializeToUtf8Bytes(problem.ProblemDetails, options),
            problem.ContentType, null);
    }
}
