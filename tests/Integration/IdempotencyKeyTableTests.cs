// Exercises request reservation and reply storage under the API's actual PostgreSQL role.
using Npgsql;
using NpgsqlTypes;
using PaymentsLedger.Database;

namespace PaymentsLedger.Integration;

/// <summary>Checks the database rules on which the API's replay transaction relies.</summary>
public sealed class IdempotencyKeyTableTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    private const string Insert = """
        INSERT INTO api.idempotency_keys (actor, key, fingerprint)
        VALUES (@actor, @key, @fingerprint)
        """;
    private const string Finish = """
        UPDATE api.idempotency_keys
        SET response_status = @status, response_body = @body,
            response_content_type = @contentType, response_location = @location
        WHERE actor = @actor AND key = @key AND response_status IS NULL
        """;

    // Duplicate delivery cannot reserve the same actor's key again. Another actor can use that key.
    [Fact]
    public async Task Reservation_collides_only_within_the_same_actor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = database.AppConnection();
        await app.OpenAsync(cancellationToken);
        var key = new string('k', 64);

        Assert.Equal(1, await ReserveAsync(app, "cedro", key, cancellationToken));
        Assert.Equal(0, await ReserveAsync(app, "cedro", key, cancellationToken));
        Assert.Equal(1, await ReserveAsync(app, "ipe", key, cancellationToken));
    }

    // Invalid identities and malformed fingerprints must fail at the storage boundary.
    [Theory]
    [InlineData(0, 1, 32)]
    [InlineData(65, 1, 32)]
    [InlineData(1, 0, 32)]
    [InlineData(1, 65, 32)]
    [InlineData(1, 1, 31)]
    [InlineData(1, 1, 33)]
    public async Task Reservations_require_bounded_identity_and_a_32_byte_fingerprint(
        int actorLength, int keyLength, int fingerprintLength)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = database.AppConnection();
        await app.OpenAsync(cancellationToken);
        await using var insert = new NpgsqlCommand(Insert, app);
        insert.Parameters.AddWithValue("actor", new string('a', actorLength));
        insert.Parameters.AddWithValue("key", new string('k', keyLength));
        insert.Parameters.AddWithValue("fingerprint", new byte[fingerprintLength]);

        var error = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync(cancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    // Every saved answer must be replayable. An unfinished reservation may have no Location either.
    [Theory]
    [InlineData(null, true, true, false)]
    [InlineData(201, false, true, false)]
    [InlineData(201, true, false, false)]
    [InlineData(null, false, false, true)]
    [InlineData(500, true, true, false)]
    public async Task Partial_or_unexpected_responses_cannot_be_saved(
        int? status, bool hasBody, bool hasContentType, bool hasLocation)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = database.AppConnection();
        await app.OpenAsync(cancellationToken);
        var key = Guid.NewGuid().ToString("N");
        Assert.Equal(1, await ReserveAsync(app, "cedro", key, cancellationToken));

        await using var finish = new NpgsqlCommand(Finish, app);
        finish.Parameters.AddWithValue("actor", "cedro");
        finish.Parameters.AddWithValue("key", key);
        finish.Parameters.Add("status", NpgsqlDbType.Smallint).Value = status is int code ? (short)code : DBNull.Value;
        finish.Parameters.Add("body", NpgsqlDbType.Bytea).Value = hasBody ? "{}"u8.ToArray() : DBNull.Value;
        finish.Parameters.Add("contentType", NpgsqlDbType.Text).Value = hasContentType ? "application/json" : DBNull.Value;
        finish.Parameters.Add("location", NpgsqlDbType.Text).Value = hasLocation ? "/api/v1/transactions/fictitious" : DBNull.Value;

        var error = await Assert.ThrowsAsync<PostgresException>(() => finish.ExecuteNonQueryAsync(cancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("idempotency_response_complete", error.ConstraintName);
    }

    // Aborting the transaction releases the reservation even after an answer was saved; a retry can own it.
    [Fact]
    public async Task Rollback_releases_the_key_and_commit_preserves_the_exact_wire_answer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var writer = database.AppConnection();
        await using var reader = database.AppConnection();
        await writer.OpenAsync(cancellationToken);
        await reader.OpenAsync(cancellationToken);
        var body = """{"message": "cedro e ipê"}"""u8.ToArray();
        const string location = "/api/v1/transactions/fictitious";

        await using (var attempt = await writer.BeginTransactionAsync(cancellationToken))
        {
            Assert.Equal(1, await ReserveAsync(writer, "cedro", "rollback", cancellationToken, attempt));
            await FinishAsync(attempt, body, location, cancellationToken);
            await attempt.RollbackAsync(cancellationToken);
        }

        await using (var attempt = await writer.BeginTransactionAsync(cancellationToken))
        {
            Assert.Equal(1, await ReserveAsync(writer, "cedro", "rollback", cancellationToken, attempt));
            await FinishAsync(attempt, body, location, cancellationToken);
            await attempt.CommitAsync(cancellationToken);
        }

        await using var query = new NpgsqlCommand("""
            SELECT response_status, response_body, response_content_type, response_location
            FROM api.idempotency_keys WHERE actor = 'cedro' AND key = 'rollback'
            """, reader);
        await using var row = await query.ExecuteReaderAsync(cancellationToken);
        Assert.True(await row.ReadAsync(cancellationToken));
        Assert.Equal((short)201, row.GetInt16(0));
        Assert.Equal(body, row.GetFieldValue<byte[]>(1));
        Assert.Equal("application/json", row.GetString(2));
        Assert.Equal(location, row.GetString(3));
    }

    // Check effective grants, including any permissions inherited from another PostgreSQL role.
    [Fact]
    public async Task Runtime_grants_allow_reserving_and_finishing_without_rewriting_identity_or_deleting()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = database.AppConnection();
        await app.OpenAsync(cancellationToken);
        await using var privileges = new NpgsqlCommand("""
            SELECT current_user = 'ledger_app'
              AND NOT EXISTS (
                SELECT FROM (VALUES ('SELECT'), ('INSERT'), ('UPDATE'), ('DELETE'), ('TRUNCATE'),
                                    ('REFERENCES'), ('TRIGGER'), ('MAINTAIN')) AS rights(privilege)
                WHERE has_table_privilege('api.idempotency_keys', rights.privilege) <> (rights.privilege = 'SELECT')
              )
              AND NOT EXISTS (
                SELECT FROM pg_attribute
                CROSS JOIN (VALUES ('SELECT'), ('INSERT'), ('UPDATE'), ('REFERENCES')) AS rights(privilege)
                WHERE attrelid = 'api.idempotency_keys'::regclass AND attnum > 0 AND NOT attisdropped
                  AND has_column_privilege(attrelid, attnum, rights.privilege) <> (
                    rights.privilege = 'SELECT'
                    OR (rights.privilege = 'INSERT' AND attname IN ('actor', 'key', 'fingerprint'))
                    OR (rights.privilege = 'UPDATE' AND attname IN
                        ('response_status', 'response_body', 'response_content_type', 'response_location'))
                  )
              )
            """, app);
        Assert.Equal(true, await privileges.ExecuteScalarAsync(cancellationToken));
    }

    // Apply the new migration to a real 0004 database with ledger data, then run it again.
    [Fact]
    public async Task Upgrade_from_0004_preserves_existing_accounts_and_enables_reservations()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var previous = new LedgerDatabase();
        await previous.InitializeThroughAsync("0004_wallet_customers.sql");
        var account = await previous.CreateAccountAsync("customer", cancellationToken);

        await using var app = previous.AppConnection();
        await app.OpenAsync(cancellationToken);
        await using var exists = new NpgsqlCommand("SELECT to_regclass('api.idempotency_keys') IS NOT NULL", app);
        Assert.Equal(false, await exists.ExecuteScalarAsync(cancellationToken));

        await Migrator.ApplyAsync(previous.OwnerConnectionString, cancellationToken);
        await Migrator.ApplyAsync(previous.OwnerConnectionString, cancellationToken);

        await using var retained = new NpgsqlCommand("SELECT EXISTS (SELECT FROM ledger.accounts WHERE id = @id)", app);
        retained.Parameters.AddWithValue("id", account);
        Assert.Equal(true, await retained.ExecuteScalarAsync(cancellationToken));
        Assert.Equal(1, await ReserveAsync(app, "cedro", "first-after-upgrade", cancellationToken));
    }

    /// <summary>Uses the insert-first path to distinguish a new reservation from a duplicate.</summary>
    private static async Task<int> ReserveAsync(
        NpgsqlConnection app, string actor, string key, CancellationToken cancellationToken, NpgsqlTransaction? transaction = null)
    {
        await using var reserve = new NpgsqlCommand(Insert + " ON CONFLICT (actor, key) DO NOTHING", app, transaction);
        reserve.Parameters.AddWithValue("actor", actor);
        reserve.Parameters.AddWithValue("key", key);
        reserve.Parameters.AddWithValue("fingerprint", new byte[32]);
        return await reserve.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Saves the exact response bytes while the reservation transaction is still open.</summary>
    private static async Task FinishAsync(
        NpgsqlTransaction attempt, byte[] body, string location, CancellationToken cancellationToken)
    {
        await using var finish = new NpgsqlCommand(Finish, attempt.Connection, attempt);
        finish.Parameters.AddWithValue("actor", "cedro");
        finish.Parameters.AddWithValue("key", "rollback");
        finish.Parameters.AddWithValue("status", (short)201);
        finish.Parameters.AddWithValue("body", body);
        finish.Parameters.AddWithValue("contentType", "application/json");
        finish.Parameters.AddWithValue("location", location);
        Assert.Equal(1, await finish.ExecuteNonQueryAsync(cancellationToken));
    }
}
