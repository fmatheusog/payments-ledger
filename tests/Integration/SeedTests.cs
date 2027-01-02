using System.Data;
using Npgsql;
using PaymentsLedger.Database;
using PaymentsLedger.Ledger;

namespace PaymentsLedger.Integration;

/// <summary>Checks seed replay against an isolated database and the real application credentials.</summary>
public sealed class SeedTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    // Two starting processes share the same openings, and later spending does not trigger another deposit.
    [Fact]
    public async Task Seed_posts_each_opening_once_even_after_the_money_is_spent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = database.AppConnection();
        var connectionString = app.ConnectionString;
        var deposited = await Task.WhenAll(
            DemoSeed.ApplyAsync(database.OwnerConnectionString, connectionString, cancellationToken),
            DemoSeed.ApplyAsync(database.OwnerConnectionString, connectionString, cancellationToken));
        Assert.Equal(8, deposited.Sum());
        Assert.Contains(0, deposited);

        await app.OpenAsync(cancellationToken);
        await using var accounts = new NpgsqlCommand("""
            SELECT account_id FROM wallet.customers WHERE code IN ('alba', 'bento') ORDER BY code
            """, app);
        Guid payer;
        Guid recipient;
        await using (var rows = await accounts.ExecuteReaderAsync(cancellationToken))
        {
            Assert.True(await rows.ReadAsync(cancellationToken));
            payer = rows.GetGuid(0);
            Assert.True(await rows.ReadAsync(cancellationToken));
            recipient = rows.GetGuid(0);
        }

        await using (var transaction = await app.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
        {
            var result = await new LedgerPosting(TimeProvider.System).PostAsync(transaction,
                new Posting("transfer", "fixture", "Spend after opening", [new(payer, -100), new(recipient, 100)]), cancellationToken);
            Assert.IsType<Posted>(result.Value);
            await transaction.CommitAsync(cancellationToken);
        }

        Assert.Equal(0, await DemoSeed.ApplyAsync(database.OwnerConnectionString, connectionString, cancellationToken));
        await using var state = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM wallet.customers) = 8
              AND (SELECT count(*) FROM ledger.accounts) = 11
              AND (SELECT count(*) FROM ledger.accounts WHERE kind IN ('settlement', 'fees', 'suspense')) = 3
              AND (SELECT count(*) FROM ledger.transactions WHERE kind = 'deposit' AND actor = 'seed') = 8
              AND (SELECT count(*) FROM ledger.transactions) = 9
              AND (SELECT count(*) FROM ledger.entries) = 18
              AND (SELECT balance FROM ledger.accounts WHERE id = @payer) = 49900
              AND (SELECT balance FROM ledger.accounts WHERE id = @recipient) = 42100
            """, app);
        state.Parameters.AddWithValue("payer", payer);
        state.Parameters.AddWithValue("recipient", recipient);
        Assert.Equal(true, await state.ExecuteScalarAsync(cancellationToken));
    }

    // Require the seed to queue behind a lock held independently of both seed connections.
    [Fact]
    public async Task Seed_waits_for_the_existing_seed_session()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var cancellationToken = timeout.Token;
        await using var isolated = new LedgerDatabase();
        await isolated.InitializeAsync();
        await using var lockHolder = new NpgsqlConnection(isolated.OwnerConnectionString);
        await lockHolder.OpenAsync(cancellationToken);
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_lock(4232, 2)", lockHolder);
        await gate.ExecuteNonQueryAsync(cancellationToken);

        await using var app = isolated.AppConnection();
        var seed = DemoSeed.ApplyAsync(isolated.OwnerConnectionString, app.ConnectionString, cancellationToken);
        await using var waiting = new NpgsqlCommand("""
            SELECT EXISTS (
              SELECT FROM pg_locks
              WHERE locktype = 'advisory' AND classid = 4232 AND objid = 2 AND NOT granted
                AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
            )
            """, lockHolder);
        while (!seed.IsCompleted && await waiting.ExecuteScalarAsync(cancellationToken) is false)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }

        Assert.False(seed.IsCompleted);
        await lockHolder.CloseAsync();
        Assert.Equal(8, await seed);
    }

    // An identity collision must never open a deposit for a different customer or a system account.
    [Theory]
    [InlineData("Other fictional customer", "customer")]
    [InlineData("Alba da Nuvem", "fees")]
    public async Task Seed_refuses_a_customer_code_with_a_different_identity_or_account_kind(string name, string kind)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var isolated = new LedgerDatabase();
        await isolated.InitializeAsync();
        var account = await isolated.CreateAccountAsync(kind, cancellationToken);
        await using var owner = new NpgsqlConnection(isolated.OwnerConnectionString);
        await owner.OpenAsync(cancellationToken);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO wallet.customers (code, name, account_id) VALUES ('alba', @name, @account)
            """, owner);
        insert.Parameters.AddWithValue("name", name);
        insert.Parameters.AddWithValue("account", account);
        Assert.Equal(1, await insert.ExecuteNonQueryAsync(cancellationToken));

        await using var app = isolated.AppConnection();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DemoSeed.ApplyAsync(isolated.OwnerConnectionString, app.ConnectionString, cancellationToken));
        Assert.Equal("Seed customer code alba belongs to a different identity or account kind.", error.Message);

        await using var state = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM wallet.customers) = 1
              AND (SELECT count(*) FROM ledger.accounts) = 1
              AND NOT EXISTS (SELECT FROM ledger.transactions)
              AND EXISTS (SELECT FROM wallet.customers WHERE code = 'alba' AND name = @name AND account_id = @account)
            """, owner);
        state.Parameters.AddWithValue("name", name);
        state.Parameters.AddWithValue("account", account);
        Assert.Equal(true, await state.ExecuteScalarAsync(cancellationToken));
    }
}
