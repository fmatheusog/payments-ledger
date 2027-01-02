using Npgsql;

namespace PaymentsLedger.Integration;

/// <summary>Proves final ledger invariants on PostgreSQL, including the commit boundary.</summary>
public sealed class LedgerGuaranteeTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    // Inserts can complete provisionally. A failed commit rolls their account changes back as well.
    [Theory]
    [InlineData(0, "ledger_entry_count")]
    [InlineData(1, "ledger_entry_count")]
    [InlineData(2, "ledger_zero_sum")]
    public async Task Commit_refuses_incomplete_or_unbalanced_entries(int actual, string constraint)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var accounts = new[]
        {
            await database.CreateAccountAsync("customer", cancellationToken),
            await database.CreateAccountAsync("customer", cancellationToken),
        };
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var id = await LedgerDatabase.CreateTransactionAsync(transaction, "transfer", cancellationToken);

        foreach (var account in accounts.Take(actual))
        {
            Assert.Equal(10L, await LedgerDatabase.InsertEntryAsync(transaction, id, account, 10L, cancellationToken));
        }

        var error = await Assert.ThrowsAsync<PostgresException>(() => transaction.CommitAsync(cancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(constraint, error.ConstraintName);
        Assert.Equal(0L, await ReadBalanceAsync(connection, accounts[0], cancellationToken));
        await using var verify = new NpgsqlCommand("SELECT count(*) FROM ledger.transactions WHERE id = @id", connection);
        verify.Parameters.AddWithValue("id", id);
        Assert.Equal(0L, await verify.ExecuteScalarAsync(cancellationToken));
    }

    // Reject the header before any entry can be inserted, even in a statement that would insert entries too.
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task A_transaction_must_declare_at_least_two_entries(short count, bool withEntries)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var account = await database.CreateAccountAsync("customer", cancellationToken);
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH header AS (
              INSERT INTO ledger.transactions (kind, entry_count, business_date, actor, description)
              VALUES ('deposit', @count, DATE '2026-10-01', 'fixture', 'Invalid header') RETURNING id
            )
            INSERT INTO ledger.entries (transaction_id, account_id, amount)
            SELECT id, @account, 1 FROM header WHERE @withEntries
            """, connection);
        command.Parameters.AddWithValue("count", count);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("withEntries", withEntries);

        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(cancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("transactions_entry_count_check", error.ConstraintName);
        Assert.Equal(0L, await ReadBalanceAsync(connection, account, cancellationToken));
    }

    // The new pair balances and its debit is funded. Only the closed entry count prevents the append.
    [Fact]
    public async Task Commit_refuses_a_balanced_pair_appended_to_an_old_transaction()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var settlement = await database.CreateAccountAsync("settlement", cancellationToken);
        var original = await database.CreateAccountAsync("customer", cancellationToken);
        var sender = await database.CreateAccountAsync("customer", cancellationToken);
        var receiver = await database.CreateAccountAsync("customer", cancellationToken);
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        var old = await DepositAsync(connection, settlement, original, cancellationToken);
        await DepositAsync(connection, settlement, sender, cancellationToken);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Assert.Equal(95L, await LedgerDatabase.InsertEntryAsync(transaction, old, sender, -5L, cancellationToken));
        Assert.Equal(5L, await LedgerDatabase.InsertEntryAsync(transaction, old, receiver, 5L, cancellationToken));
        var error = await Assert.ThrowsAsync<PostgresException>(() => transaction.CommitAsync(cancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("ledger_entry_count", error.ConstraintName);
        Assert.Equal(100L, await ReadBalanceAsync(connection, sender, cancellationToken));
        Assert.Equal(0L, await ReadBalanceAsync(connection, receiver, cancellationToken));
    }

    // The role grants refuse the app, and the trigger also catches an accidental maintenance statement.
    [Theory]
    [InlineData("UPDATE ledger.transactions SET description = 'changed'")]
    [InlineData("UPDATE ledger.entries SET amount = 1")]
    [InlineData("DELETE FROM ledger.transactions")]
    [InlineData("DELETE FROM ledger.entries")]
    [InlineData("TRUNCATE ledger.transactions, ledger.entries")]
    [InlineData("TRUNCATE ledger.entries")]
    public async Task History_cannot_be_changed_by_the_app_or_owner(string sql)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = database.AppConnection();
        await app.OpenAsync(cancellationToken);
        await using var appCommand = new NpgsqlCommand(sql, app);
        var appError = await Assert.ThrowsAsync<PostgresException>(() => appCommand.ExecuteNonQueryAsync(cancellationToken));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, appError.SqlState);

        await using var owner = new NpgsqlConnection(database.OwnerConnectionString);
        await owner.OpenAsync(cancellationToken);
        await using var ownerCommand = new NpgsqlCommand(sql, owner);
        var ownerError = await Assert.ThrowsAsync<PostgresException>(() => ownerCommand.ExecuteNonQueryAsync(cancellationToken));
        Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, ownerError.SqlState);
    }

    // Read effective privileges, so privilege inherited through another role also fails this check.
    [Fact]
    public async Task Ledger_privileges_match_the_column_and_function_allowlist()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT NOT EXISTS (
              SELECT FROM pg_class c
              CROSS JOIN (VALUES ('SELECT'), ('INSERT'), ('UPDATE'), ('DELETE'), ('TRUNCATE'),
                                 ('REFERENCES'), ('TRIGGER'), ('MAINTAIN')) AS rights(privilege)
              WHERE c.relnamespace = 'ledger'::regnamespace AND c.relkind = 'r'
                AND has_table_privilege(c.oid, rights.privilege) <> (rights.privilege = 'SELECT')
            ) AND NOT EXISTS (
              SELECT FROM pg_class c JOIN pg_attribute a ON a.attrelid = c.oid
              CROSS JOIN (VALUES ('SELECT'), ('INSERT'), ('UPDATE'), ('REFERENCES')) AS rights(privilege)
              WHERE c.relnamespace = 'ledger'::regnamespace AND c.relkind = 'r'
                AND a.attnum > 0 AND NOT a.attisdropped
                AND has_column_privilege(c.oid, a.attnum, rights.privilege) <> (
                  rights.privilege = 'SELECT' OR (rights.privilege = 'INSERT' AND (
                    (c.relname = 'transactions' AND a.attname IN
                      ('kind', 'entry_count', 'business_date', 'external_reference', 'actor', 'description'))
                    OR (c.relname = 'entries' AND a.attname IN ('transaction_id', 'account_id', 'amount'))
                  ))
                )
            ) AND ARRAY(
              SELECT p.oid::regprocedure::text FROM pg_proc p
              WHERE p.pronamespace = 'ledger'::regnamespace AND has_function_privilege(p.oid, 'EXECUTE')
            ) = ARRAY['ledger.lock_accounts(uuid[])']
            """, connection);

        Assert.Equal(true, await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Funds a fictional customer with a balanced transaction through the app role.</summary>
    private static async Task<Guid> DepositAsync(NpgsqlConnection connection, Guid settlement, Guid customer, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var id = await LedgerDatabase.CreateTransactionAsync(transaction, "deposit", cancellationToken);
        await LedgerDatabase.InsertEntryAsync(transaction, id, settlement, -100L, cancellationToken);
        await LedgerDatabase.InsertEntryAsync(transaction, id, customer, 100L, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return id;
    }

    /// <summary>Reads the committed balance after a rejected posting.</summary>
    private static async Task<long> ReadBalanceAsync(NpgsqlConnection connection, Guid account, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT balance FROM ledger.accounts WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", account);
        return Assert.IsType<long>(await command.ExecuteScalarAsync(cancellationToken));
    }
}
