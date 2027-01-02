// Keeps the replay record on the same PostgreSQL transaction as the wallet posting.
using Npgsql;
using NpgsqlTypes;

namespace PaymentsLedger.Api;

/// <summary>Reserves, reads and completes one actor-scoped request key.</summary>
internal static class IdempotencyKeys
{
    internal const string Header = "Idempotency-Key";
    internal const string ReplayedHeader = "Idempotency-Replayed";
    internal const int MaxLength = 64;

    /// <summary>Waits on a duplicate's unique index entry before deciding who owns the key.</summary>
    internal static async Task<bool> ReserveAsync(NpgsqlTransaction transaction, string actor, string key,
        byte[] fingerprint, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO api.idempotency_keys (actor, key, fingerprint)
            VALUES (@actor, @key, @fingerprint)
            ON CONFLICT (actor, key) DO NOTHING
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("fingerprint", fingerprint);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Uses a new Read Committed statement snapshot to read the winner's committed response.</summary>
    internal static async Task<(byte[] Fingerprint, StoredTransferResponse Response)> ReadAsync(
        NpgsqlTransaction transaction, string actor, string key, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT fingerprint, response_status, response_body, response_content_type, response_location
            FROM api.idempotency_keys WHERE actor = @actor AND key = @key
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("key", key);
        await using var row = await command.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken) || row.IsDBNull(1))
        {
            // A missing or incomplete result is a broken invariant. Posting again could duplicate money.
            throw new InvalidOperationException("A conflicting reservation has no committed response.");
        }

        return (row.GetFieldValue<byte[]>(0), new StoredTransferResponse(row.GetInt16(1),
            row.GetFieldValue<byte[]>(2), row.GetString(3), row.IsDBNull(4) ? null : row.GetString(4)));
    }

    /// <summary>Persists the original status, bytes and headers before any response reaches the client.</summary>
    internal static async Task CompleteAsync(NpgsqlTransaction transaction, string actor, string key,
        StoredTransferResponse response, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE api.idempotency_keys
            SET response_status = @status, response_body = @body,
                response_content_type = @contentType, response_location = @location
            WHERE actor = @actor AND key = @key AND response_status IS NULL
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("status", response.Status);
        command.Parameters.AddWithValue("body", response.Body);
        command.Parameters.AddWithValue("contentType", response.ContentType);
        command.Parameters.Add("location", NpgsqlDbType.Text).Value = (object?)response.Location ?? DBNull.Value;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The transaction did not complete its idempotency reservation.");
        }
    }
}

/// <summary>Writes the stored representation directly for both the first response and a replay.</summary>
internal sealed record StoredTransferResponse(short Status, byte[] Body, string ContentType, string? Location,
    bool Replayed = false) : IResult
{
    /// <summary>Sends the bytes without regenerating JSON or changing the original resource location.</summary>
    public Task ExecuteAsync(HttpContext context)
    {
        var response = context.Response;
        response.StatusCode = Status;
        response.ContentType = ContentType;
        response.ContentLength = Body.Length;
        response.Headers.CacheControl = "no-store";
        if (Location is not null) response.Headers.Location = Location;
        if (Replayed) response.Headers[IdempotencyKeys.ReplayedHeader] = "true";
        return response.Body.WriteAsync(Body, context.RequestAborted).AsTask();
    }
}

/// <summary>Marks write operations that require an idempotency header in the API contract.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequireIdempotencyKeyAttribute : Attribute;
