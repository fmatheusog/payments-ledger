// Proves the controls from ADR 0005 using disposable databases with all ledger constraints enabled.
using Npgsql;
using PaymentsLedger.Database;
using PaymentsLedger.Integration;
using static PaymentsLedger.Integration.LedgerDatabase;

namespace PaymentsLedger.Concurrency;

/// <summary>Shows the three failures prevented by locking all accounts before the first ledger entry.</summary>
public sealed class UnorderedPostingTests : IAsyncLifetime
{
    private readonly LedgerDatabase _database = new();

    /// <summary>Creates fresh fictional accounts through the same seed as the local demo.</summary>
    public async ValueTask InitializeAsync()
    {
        await _database.InitializeAsync();
        await using var app = _database.AppConnection();
        await DemoSeed.ApplyAsync(_database.OwnerConnectionString, app.ConnectionString, TestContext.Current.CancellationToken);
    }

    /// <summary>Removes only this test's ledger database and template.</summary>
    public ValueTask DisposeAsync() => _database.DisposeAsync();

    // Both directions hold their payer's lock before either asks for the other account.
    [Fact]
    public async Task Opposite_postings_without_ordered_locks_have_one_deadlock_victim()
    {
        using var budget = TestBudget();
        var token = budget.Token;
        await using var left = _database.AppConnection();
        var settings = left.ConnectionString;
        await using var right = _database.AppConnection();
        await left.OpenAsync(token);
        await right.OpenAsync(token);
        var (alba, bento) = await AccountsAsync(left, token);

        await using var outbound = await left.BeginTransactionAsync(token);
        await using var inbound = await right.BeginTransactionAsync(token);
        var outboundId = await CreateTransactionAsync(outbound, "transfer", token);
        var inboundId = await CreateTransactionAsync(inbound, "transfer", token);
        Assert.Equal(49_000L, await InsertEntryAsync(outbound, outboundId, alba, -1_000, token));
        Assert.Equal(41_000L, await InsertEntryAsync(inbound, inboundId, bento, -1_000, token));

        var results = await Task.WhenAll(
            CreditAndCommitAsync(outbound, outboundId, bento, token),
            CreditAndCommitAsync(inbound, inboundId, alba, token));

        Assert.Single(results, static state => state is null);
        Assert.Single(results, static state => state == PostgresErrorCodes.DeadlockDetected);
        Assert.Equal((1L, 2L), await TransferCountsAsync(left, token));
        var outboundWon = results[0] is null;
        Assert.Equal(outboundWon ? 49_000L : 51_000L, await BalanceAsync(left, alba, token));
        Assert.Equal(outboundWon ? 43_000L : 41_000L, await BalanceAsync(left, bento, token));
        Assert.Empty(await LedgerVerifier.FindProblemsAsync(settings, token));
    }

    // Both transactions approve the amount against the same unlocked balance.
    [Fact]
    public async Task An_unlocked_balance_leaves_the_nonnegative_constraint_to_refuse_a_stale_debit()
    {
        using var budget = TestBudget();
        var token = budget.Token;
        await using var first = _database.AppConnection();
        var settings = first.ConnectionString;
        await using var second = _database.AppConnection();
        await first.OpenAsync(token);
        await second.OpenAsync(token);
        var (alba, bento) = await AccountsAsync(first, token);

        Assert.Equal((0L, 0L), await TransferCountsAsync(first, token));
        Assert.Equal(42_000L, await BalanceAsync(first, bento, token));
        await using var winner = await first.BeginTransactionAsync(token);
        await using var stale = await second.BeginTransactionAsync(token);

        Assert.Equal(50_000L, await BalanceAsync(first, alba, token, winner));
        Assert.Equal(50_000L, await BalanceAsync(second, alba, token, stale));
        await StageAsync(winner, alba, bento, 40_000, token);
        await winner.CommitAsync(token);

        var staleId = await CreateTransactionAsync(stale, "transfer", token);
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            InsertEntryAsync(stale, staleId, alba, -40_000, token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("customer_balance_nonnegative", error.ConstraintName);
        await stale.RollbackAsync(token);

        Assert.Equal((1L, 2L), await TransferCountsAsync(first, token));
        Assert.Equal(10_000L, await BalanceAsync(first, alba, token));
        Assert.Equal(82_000L, await BalanceAsync(first, bento, token));
        Assert.Empty(await LedgerVerifier.FindProblemsAsync(settings, token));
    }

    // A waiting INSERT takes an entry ID before the balance trigger acquires its account lock.
    [Fact]
    public async Task A_waiting_entry_has_an_earlier_id_than_a_debit_applied_before_it()
    {
        using var budget = TestBudget();
        var token = budget.Token;
        await using var blocker = _database.AppConnection();
        var settings = blocker.ConnectionString;
        await using var waiter = _database.AppConnection();
        await blocker.OpenAsync(token);
        await waiter.OpenAsync(token);
        var (alba, bento) = await AccountsAsync(blocker, token);
        var waiterPid = await BackendPidAsync(waiter, token);
        var blockerPid = await BackendPidAsync(blocker, token);

        await using var holding = await blocker.BeginTransactionAsync(token);
        await using var waiting = await waiter.BeginTransactionAsync(token);
        var firstId = await StageAsync(holding, alba, bento, 100, token);
        var secondId = await CreateTransactionAsync(waiting, "transfer", token);
        var debit = InsertEntryAsync(waiting, secondId, alba, -200, token);
        Guid thirdId;
        try
        {
            // B still owns the row and can apply a distinct posting while A's entry is waiting.
            await WaitForBlockerAsync(holding, waiterPid, blockerPid, token);
            thirdId = await StageAsync(holding, alba, bento, 300, token);
            await holding.CommitAsync(token);

            Assert.Equal(49_400L, await debit);
            Assert.Equal(42_600L, await InsertEntryAsync(waiting, secondId, bento, 200, token));
            await waiting.CommitAsync(token);
        }
        finally
        {
            // Drain the in-flight statement before disposing its connection if the schedule fails.
            if (!debit.IsCompleted)
            {
                await budget.CancelAsync();
                try
                {
                    await debit;
                }
                catch (OperationCanceledException) when (budget.IsCancellationRequested)
                {
                    // The original scheduling failure remains the test result.
                }
            }
        }

        await using var entries = new NpgsqlCommand("""
            SELECT id, transaction_id, balance_after FROM ledger.entries
            WHERE account_id = @account AND transaction_id = ANY(@transfers)
            ORDER BY id
            """, blocker);
        entries.Parameters.AddWithValue("account", alba);
        entries.Parameters.AddWithValue("transfers", new[] { firstId, secondId, thirdId });
        var history = new List<(long Entry, Guid Transfer, long Balance)>();
        await using (var reader = await entries.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                history.Add((reader.GetInt64(0), reader.GetGuid(1), reader.GetInt64(2)));
            }
        }

        Assert.Equal([firstId, secondId, thirdId], history.Select(static entry => entry.Transfer));
        Assert.Equal([49_900L, 49_400L, 49_600L], history.Select(static entry => entry.Balance));
        Assert.Equal((3L, 6L), await TransferCountsAsync(blocker, token));
        Assert.Equal(49_400L, await BalanceAsync(blocker, alba, token));
        Assert.Equal(42_600L, await BalanceAsync(blocker, bento, token));
        var problems = await LedgerVerifier.FindProblemsAsync(settings, token);
        Assert.Equal(2, problems.Length);
        Assert.Contains($"Entry balance is out of sequence or negative for a customer: {history[1].Entry}", problems);
        Assert.Contains($"Entry balance is out of sequence or negative for a customer: {history[2].Entry}", problems);
    }

    /// <summary>Ensures a changed database schedule fails safely instead of leaving a test stuck.</summary>
    private static CancellationTokenSource TestBudget()
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        return budget;
    }

    /// <summary>Lets the winning posting commit and captures only the expected deadlock victim.</summary>
    private static async Task<string?> CreditAndCommitAsync(
        NpgsqlTransaction transaction, Guid posting, Guid receiver, CancellationToken token)
    {
        try
        {
            Assert.IsType<long>(await InsertEntryAsync(transaction, posting, receiver, 1_000, token));
            await transaction.CommitAsync(token);
            return null;
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.DeadlockDetected)
        {
            await transaction.RollbackAsync(token);
            return error.SqlState;
        }
    }

    /// <summary>Stages one complete transfer through the normal triggers, without taking the previous ordered lock.</summary>
    private static async Task<Guid> StageAsync(
        NpgsqlTransaction transaction, Guid payer, Guid receiver, long cents, CancellationToken token)
    {
        var posting = await CreateTransactionAsync(transaction, "transfer", token);
        Assert.IsType<long>(await InsertEntryAsync(transaction, posting, payer, -cents, token));
        Assert.IsType<long>(await InsertEntryAsync(transaction, posting, receiver, cents, token));
        return posting;
    }

    /// <summary>Finds the two fictional accounts using only the application's read permissions.</summary>
    private static async Task<(Guid Alba, Guid Bento)> AccountsAsync(NpgsqlConnection app, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT account_id FROM wallet.customers WHERE code IN ('alba', 'bento') ORDER BY code
            """, app);
        await using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        var alba = reader.GetGuid(0);
        Assert.True(await reader.ReadAsync(token));
        return (alba, reader.GetGuid(0));
    }

    /// <summary>Reads the stored whole-cent account balance without taking a row lock.</summary>
    private static async Task<long> BalanceAsync(NpgsqlConnection app, Guid account, CancellationToken token,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand("SELECT balance FROM ledger.accounts WHERE id = @account", app, transaction);
        command.Parameters.AddWithValue("account", account);
        return Assert.IsType<long>(await command.ExecuteScalarAsync(token));
    }

    /// <summary>Counts only committed transfer records and their entries, excluding opening deposits.</summary>
    private static async Task<(long Transfers, long Entries)> TransferCountsAsync(NpgsqlConnection app, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(DISTINCT t.id), count(e.id)
            FROM ledger.transactions t LEFT JOIN ledger.entries e ON e.transaction_id = t.id
            WHERE t.kind = 'transfer'
            """, app);
        await using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>Identifies the actual PostgreSQL backend while it is free to query.</summary>
    private static async Task<int> BackendPidAsync(NpgsqlConnection app, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT pg_backend_pid()", app);
        return Assert.IsType<int>(await command.ExecuteScalarAsync(token));
    }

    /// <summary>Waits for PostgreSQL's own evidence of the blocked insert, rather than assuming it from elapsed time.</summary>
    private static async Task WaitForBlockerAsync(
        NpgsqlTransaction transaction, int waiter, int blocker, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT @blocker = ANY(pg_blocking_pids(@waiter))",
            transaction.Connection, transaction);
        command.Parameters.AddWithValue("waiter", waiter);
        command.Parameters.AddWithValue("blocker", blocker);
        while (!Equals(true, await command.ExecuteScalarAsync(token)))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), token);
        }
    }
}
