using Npgsql;
using PaymentsLedger.Database;

namespace PaymentsLedger.Integration;

/// <summary>Tests upgrades of isolated older schemas that already contain ledger history.</summary>
public sealed class LedgerUpgradeTests
{
    // Existing balances and entry IDs must survive creating and replaying the statement migration.
    [Fact]
    public async Task Statement_index_can_be_added_to_a_database_with_posted_entries()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = new LedgerDatabase();
        await database.InitializeThroughAsync("0005_api_idempotency_keys.sql");
        await using var app = database.AppConnection();
        Assert.Equal(8, await DemoSeed.ApplyAsync(database.OwnerConnectionString, app.ConnectionString, cancellationToken));
        await app.OpenAsync(cancellationToken);
        var opening = await ReadOpeningEntryAsync(app, cancellationToken);
        Assert.Equal(50_000L, opening.Balance);

        // Existing installations apply this forward-only migration after the seed has posted.
        await Migrator.ApplyAsync(database.OwnerConnectionString, cancellationToken);
        await Migrator.ApplyAsync(database.OwnerConnectionString, cancellationToken);
        Assert.Equal(opening, await ReadOpeningEntryAsync(app, cancellationToken));

        await using var indexCheck = new NpgsqlCommand("""
            SELECT pg_get_indexdef(indexrelid)
            FROM pg_index
            WHERE indexrelid = 'ledger.entries_account_statement'::regclass
              AND indisvalid AND indisready
            """, app);
        var definition = Assert.IsType<string>(await indexCheck.ExecuteScalarAsync(cancellationToken));
        Assert.Contains("USING btree (account_id, id DESC)", definition, StringComparison.Ordinal);
    }

    /// <summary>Identifies the same posted entry before and after adding the statement index.</summary>
    private static async Task<(long Entry, Guid Transaction, long Amount, long Balance)> ReadOpeningEntryAsync(
        NpgsqlConnection app, CancellationToken cancellationToken)
    {
        await using var read = new NpgsqlCommand("""
            SELECT e.id, e.transaction_id, e.amount, e.balance_after
            FROM ledger.entries AS e
            JOIN wallet.customers AS c ON c.account_id = e.account_id
            WHERE c.code = 'alba'
            ORDER BY e.id DESC
            LIMIT 1
            """, app);
        await using var rows = await read.ExecuteReaderAsync(cancellationToken);
        Assert.True(await rows.ReadAsync(cancellationToken));
        return (rows.GetInt64(0), rows.GetGuid(1), rows.GetInt64(2), rows.GetInt64(3));
    }

    // The migration must reject old partial history after creating its triggers, rolling them back with the journal.
    [Fact]
    public async Task Invalid_existing_history_rolls_back_the_guarantees_migration()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var database = new LedgerDatabase();
        await database.InitializeThroughAsync("0002_ledger_tables.sql");
        var account = await database.CreateAccountAsync("customer", cancellationToken);
        Guid id;

        // Only this disposable 0002 database can commit a transaction with a missing second entry.
        await using (var app = database.AppConnection())
        {
            await app.OpenAsync(cancellationToken);
            await using var posting = await app.BeginTransactionAsync(cancellationToken);
            id = await LedgerDatabase.CreateTransactionAsync(posting, "deposit", cancellationToken);
            Assert.Equal(25L, await LedgerDatabase.InsertEntryAsync(posting, id, account, 25L, cancellationToken));
            await posting.CommitAsync(cancellationToken);
        }

        var migration = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Migrator.ApplyAsync(database.OwnerConnectionString, cancellationToken));
        var cause = Assert.IsType<PostgresException>(migration.InnerException);
        Assert.Equal(PostgresErrorCodes.CheckViolation, cause.SqlState);
        Assert.Equal("Existing ledger history is incomplete or unbalanced", cause.MessageText);

        await using var owner = new NpgsqlConnection(database.OwnerConnectionString);
        await owner.OpenAsync(cancellationToken);
        await using var state = new NpgsqlCommand("""
            SELECT to_regprocedure('ledger.check_transaction()') IS NULL
              AND to_regprocedure('ledger.refuse_change()') IS NULL
              AND NOT EXISTS (
                SELECT FROM pg_trigger
                WHERE tgrelid IN ('ledger.transactions'::regclass, 'ledger.entries'::regclass)
                  AND tgname IN ('transactions_check_entries', 'entries_check_transaction',
                                 'transactions_refuse_change', 'entries_refuse_change')
              )
              AND ARRAY(SELECT scriptname FROM public.schemaversions ORDER BY scriptname) =
                ARRAY['0001_schemas.sql', '0002_ledger_tables.sql']::varchar[]
              AND EXISTS (
                SELECT FROM ledger.transactions t
                JOIN ledger.entries e ON e.transaction_id = t.id
                WHERE t.id = @id AND t.entry_count = 2
                GROUP BY t.id HAVING count(*) = 1 AND sum(e.amount) = 25
              )
            """, owner);
        state.Parameters.AddWithValue("id", id);
        Assert.Equal(true, await state.ExecuteScalarAsync(cancellationToken));
    }
}
