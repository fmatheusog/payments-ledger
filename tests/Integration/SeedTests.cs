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
}
