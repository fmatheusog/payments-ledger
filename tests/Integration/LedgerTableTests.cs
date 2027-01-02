using Npgsql;

namespace PaymentsLedger.Integration;

/// <summary>Exercises entry insertion and balance updates through the application role.</summary>
public sealed class LedgerTableTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    // A conflicting entry must leave both the recorded balances and the account balances intact.
    [Fact]
    public async Task Applies_balances_only_to_inserted_entries()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var customer = await CreateAccountAsync("customer", cancellationToken);
        var settlement = await CreateAccountAsync("settlement", cancellationToken);
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Request the higher identifier first and check that the function returns the sorted rows.
        var ordered = new[] { customer, settlement }.OrderBy(id => id.ToString(), StringComparer.Ordinal).ToArray();
        await using (var locks = new NpgsqlCommand("SELECT id, balance FROM ledger.lock_accounts(@ids)", connection, transaction))
        {
            locks.Parameters.AddWithValue("ids", ordered.Reverse().ToArray());
            await using var reader = await locks.ExecuteReaderAsync(cancellationToken);
            foreach (var account in ordered)
            {
                Assert.True(await reader.ReadAsync(cancellationToken));
                Assert.Equal(account, reader.GetGuid(0));
                Assert.Equal(0L, reader.GetInt64(1));
            }
            Assert.False(await reader.ReadAsync(cancellationToken));
        }

        var id = await CreateTransactionAsync(transaction, "deposit", cancellationToken);
        Assert.Equal(150L, await InsertEntryAsync(transaction, id, customer, 150L, cancellationToken));
        Assert.Equal(-150L, await InsertEntryAsync(transaction, id, settlement, -150L, cancellationToken));
        Assert.Null(await InsertEntryAsync(transaction, id, customer, 150L, cancellationToken));
        await transaction.CommitAsync(cancellationToken);

        await using var balances = new NpgsqlCommand("""
            SELECT a.balance, e.balance_after
            FROM ledger.accounts a JOIN ledger.entries e ON e.account_id = a.id
            WHERE e.transaction_id = @id
            ORDER BY a.balance
            """, connection);
        balances.Parameters.AddWithValue("id", id);
        await using var rows = await balances.ExecuteReaderAsync(cancellationToken);
        foreach (var expected in new[] { -150L, 150L })
        {
            Assert.True(await rows.ReadAsync(cancellationToken));
            Assert.Equal(expected, rows.GetInt64(0));
            Assert.Equal(expected, rows.GetInt64(1));
        }
        Assert.False(await rows.ReadAsync(cancellationToken));
    }

    // The accounts constraint is the last line of defense if a caller omits its funds check.
    [Fact]
    public async Task Refuses_an_entry_that_overdraws_a_customer_account()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var customer = await CreateAccountAsync("customer", cancellationToken);
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var id = await CreateTransactionAsync(transaction, "withdrawal", cancellationToken);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertEntryAsync(transaction, id, customer, -1L, cancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("customer_balance_nonnegative", error.ConstraintName);
        await transaction.RollbackAsync(cancellationToken);

        await using var balance = new NpgsqlCommand("SELECT balance FROM ledger.accounts WHERE id = @id", connection);
        balance.Parameters.AddWithValue("id", customer);
        Assert.Equal(0L, await balance.ExecuteScalarAsync(cancellationToken));
    }

    // No app grant allows bypassing the database-generated identifiers, timestamps or balances.
    [Fact]
    public async Task App_role_cannot_write_ledger_computed_fields()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT NOT has_column_privilege('ledger.accounts', 'balance', 'UPDATE')
              AND NOT has_column_privilege('ledger.entries', 'balance_after', 'INSERT')
              AND NOT has_column_privilege('ledger.entries', 'id', 'INSERT')
              AND NOT has_column_privilege('ledger.transactions', 'id', 'INSERT')
              AND NOT has_column_privilege('ledger.transactions', 'created_at', 'INSERT')
              AND NOT has_function_privilege('ledger.apply_entry()', 'EXECUTE')
              AND NOT has_function_privilege('ledger.fill_balance()', 'EXECUTE')
            """, connection);
        Assert.Equal(true, await command.ExecuteScalarAsync(cancellationToken));
    }

    // A plain balance read would let the competing writer take the row while the app transaction is open.
    [Fact]
    public async Task Holds_account_locks_until_the_transaction_ends()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var customer = await CreateAccountAsync("customer", cancellationToken);
        await using var app = database.AppConnection();
        await app.OpenAsync(cancellationToken);
        await using var transaction = await app.BeginTransactionAsync(cancellationToken);
        await using var locks = new NpgsqlCommand("SELECT balance FROM ledger.lock_accounts(@ids)", app, transaction);
        locks.Parameters.AddWithValue("ids", new[] { customer });
        Assert.Equal(0L, await locks.ExecuteScalarAsync(cancellationToken));

        await using var other = new NpgsqlConnection(database.OwnerConnectionString);
        await other.OpenAsync(cancellationToken);
        await using var competing = new NpgsqlCommand("""
            SELECT balance FROM ledger.accounts WHERE id = @id FOR NO KEY UPDATE NOWAIT
            """, other);
        competing.Parameters.AddWithValue("id", customer);
        var error = await Assert.ThrowsAsync<PostgresException>(() => competing.ExecuteScalarAsync(cancellationToken));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);

        await transaction.CommitAsync(cancellationToken);
        Assert.Equal(0L, await competing.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Creates an empty account exactly as the database owner will do in the seed.</summary>
    private async Task<Guid> CreateAccountAsync(string kind, CancellationToken cancellationToken)
    {
        await using var owner = new NpgsqlConnection(database.OwnerConnectionString);
        await owner.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("INSERT INTO ledger.accounts (kind) VALUES (@kind) RETURNING id", owner);
        command.Parameters.AddWithValue("kind", kind);
        return Assert.IsType<Guid>(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Starts a two-sided fictional transaction through the application's normal grants.</summary>
    private static async Task<Guid> CreateTransactionAsync(NpgsqlTransaction transaction, string kind, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO ledger.transactions (kind, entry_count, business_date, actor, description)
            VALUES (@kind, 2, DATE '2026-10-01', 'fixture', 'Test account movement') RETURNING id
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("kind", kind);
        return Assert.IsType<Guid>(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Reads the generated balance, with no row returned if the account is already in the transaction.</summary>
    private static async Task<object?> InsertEntryAsync(NpgsqlTransaction transaction, Guid id, Guid account, long amount,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO ledger.entries (transaction_id, account_id, amount)
            VALUES (@id, @account, @amount)
            ON CONFLICT (transaction_id, account_id) DO NOTHING
            RETURNING balance_after
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("amount", amount);
        return await command.ExecuteScalarAsync(cancellationToken);
    }
}
