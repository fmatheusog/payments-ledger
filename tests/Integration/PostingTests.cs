using Npgsql;
using PaymentsLedger.Ledger;

namespace PaymentsLedger.Integration;

/// <summary>Exercises the posting path under the database's real application role.</summary>
public sealed class PostingTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    // Both a two-sided posting and a split posting preserve each account's signed cents.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Posts_two_or_three_entries_with_the_local_business_date(bool split)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var source = await database.CreateAccountAsync(split ? "suspense" : "settlement", cancellationToken);
        var customer = await database.CreateAccountAsync("customer", cancellationToken);
        var entries = new List<PostingEntry> { new(source, -150), new(customer, split ? 125 : 150) };
        if (split)
        {
            entries.Add(new PostingEntry(await database.CreateAccountAsync("customer", cancellationToken), 25));
        }

        var clock = new FixedClock();
        Posted posted;
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            var result = await new LedgerPosting(clock).PostAsync(transaction, NewPosting(entries), cancellationToken);
            posted = Assert.IsType<Posted>(result.Value);
            Assert.Equal(new DateOnly(2026, 10, 1), posted.BusinessDate);
            Assert.Equal(1, clock.Reads);
            await transaction.CommitAsync(cancellationToken);
        }

        await using var read = new NpgsqlCommand("""
            SELECT e.account_id, e.amount, e.balance_after, a.balance, t.business_date, t.entry_count
            FROM ledger.transactions t JOIN ledger.entries e ON e.transaction_id = t.id
            JOIN ledger.accounts a ON a.id = e.account_id
            WHERE t.id = @id
            """, connection);
        read.Parameters.AddWithValue("id", posted.TransactionId);
        var saved = new Dictionary<Guid, long>();
        await using var rows = await read.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            var amount = rows.GetInt64(1);
            saved.Add(rows.GetGuid(0), amount);
            Assert.Equal(amount, rows.GetInt64(2));
            Assert.Equal(amount, rows.GetInt64(3));
            Assert.Equal(posted.BusinessDate, rows.GetFieldValue<DateOnly>(4));
            Assert.Equal((short)entries.Count, rows.GetInt16(5));
        }
        Assert.Equal(entries.Count, saved.Count);
        Assert.All(entries, entry => Assert.Equal(entry.Amount, saved[entry.AccountId]));
    }

    // A refusal must leave the caller's transaction usable and must not need a business date.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_account_and_insufficient_funds_are_typed_refusals(bool missingAccount)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var source = await database.CreateAccountAsync("customer", cancellationToken);
        var destination = missingAccount ? Guid.NewGuid() : await database.CreateAccountAsync("customer", cancellationToken);
        var clock = new FixedClock();
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var result = await new LedgerPosting(clock).PostAsync(transaction,
            NewPosting([new(source, -10), new(destination, 10)]), cancellationToken);

        if (missingAccount)
        {
            Assert.Equal(destination, Assert.IsType<UnknownAccount>(result.Value).AccountId);
        }
        else
        {
            Assert.Equal(source, Assert.IsType<InsufficientFunds>(result.Value).AccountId);
        }
        Assert.Equal(0, clock.Reads);
        await transaction.CommitAsync(cancellationToken);

        await using var check = new NpgsqlCommand("SELECT count(*) FROM ledger.entries WHERE account_id = @id", connection);
        check.Parameters.AddWithValue("id", source);
        Assert.Equal(0L, await check.ExecuteScalarAsync(cancellationToken));
    }

    // A successful result is provisional. An enclosing use case can undo the ledger and its balances.
    [Fact]
    public async Task Caller_rollback_discards_the_transaction_entries_and_balances()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var source = await database.CreateAccountAsync("fees", cancellationToken);
        var customer = await database.CreateAccountAsync("customer", cancellationToken);
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var result = await new LedgerPosting(new FixedClock()).PostAsync(transaction,
            NewPosting([new(source, -70), new(customer, 70)]), cancellationToken);
        var posted = Assert.IsType<Posted>(result.Value);
        await transaction.RollbackAsync(cancellationToken);

        await using var check = new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT FROM ledger.transactions WHERE id = @id)
              AND NOT EXISTS (SELECT FROM ledger.entries WHERE transaction_id = @id)
              AND 2 = (SELECT count(*) FROM ledger.accounts WHERE id = ANY(@accounts) AND balance = 0)
            """, connection);
        check.Parameters.AddWithValue("id", posted.TransactionId);
        check.Parameters.AddWithValue("accounts", new[] { source, customer });
        Assert.Equal(true, await check.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Uses fictional posting metadata throughout the tests.</summary>
    private static Posting NewPosting(IReadOnlyList<PostingEntry> entries) => new("transfer", "fixture", "Integration posting", entries);

    /// <summary>Simulates a UTC date that is still the previous day in the business time zone.</summary>
    private sealed class FixedClock : TimeProvider
    {
        internal int Reads { get; private set; }

        /// <summary>Counts business-date reads so tests can assert refusals leave the clock untouched.</summary>
        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return new DateTimeOffset(2026, 10, 2, 2, 30, 0, TimeSpan.Zero);
        }
    }
}
