// Expands only the disposable concurrency database with extra fictional customers.
using System.Data;
using Npgsql;
using PaymentsLedger.Integration;
using PaymentsLedger.Ledger;

namespace PaymentsLedger.Concurrency;

/// <summary>Creates accounts as owner and posts their opening funds through the ledger as the application role.</summary>
internal static class WorkloadSeed
{
    internal const int CustomerCount = 20;

    /// <summary>Adds twelve identities to the eight already seeded by the demo API fixture.</summary>
    internal static async Task AddCustomersAsync(LedgerDatabase database, CancellationToken token)
    {
        await using var owner = new NpgsqlConnection(database.OwnerConnectionString);
        await owner.OpenAsync(token);
        await using var identity = await owner.BeginTransactionAsync(token);

        var accounts = new Guid[12];
        for (var index = 0; index < accounts.Length; index++)
        {
            await using var create = new NpgsqlCommand("""
                WITH account AS (
                  INSERT INTO ledger.accounts (kind) VALUES ('customer') RETURNING id
                )
                INSERT INTO wallet.customers (code, name, account_id)
                SELECT @code, @name, id FROM account RETURNING account_id
                """, owner, identity);
            create.Parameters.AddWithValue("code", FormattableString.Invariant($"workload-{index + 1:D2}"));
            create.Parameters.AddWithValue("name", FormattableString.Invariant($"Fictional workload customer {index + 1:D2}"));
            accounts[index] = Assert.IsType<Guid>(await create.ExecuteScalarAsync(token));
        }

        // The owner only prepares identities. Opening deposits use the same grants as transfers.
        await identity.CommitAsync(token);
        await using var app = database.AppConnection();
        await app.OpenAsync(token);
        await using var findSettlement = new NpgsqlCommand("SELECT id FROM ledger.accounts WHERE kind = 'settlement'", app);
        var settlement = Assert.IsType<Guid>(await findSettlement.ExecuteScalarAsync(token));
        var ledger = new LedgerPosting(TimeProvider.System);
        foreach (var account in accounts)
        {
            const long amount = 30_000;
            await using var transaction = await app.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            var result = await ledger.PostAsync(transaction, new Posting("deposit", "fixture", "Opening workload deposit",
                [new(settlement, -amount), new(account, amount)]), token);
            Assert.IsType<Posted>(result.Value);
            await transaction.CommitAsync(token);
        }
    }

    /// <summary>Reads the persisted customer balances without going through the wallet projection.</summary>
    internal static async Task<Dictionary<string, long>> ReadBalancesAsync(LedgerDatabase database, CancellationToken token)
    {
        await using var app = database.AppConnection();
        await app.OpenAsync(token);
        await using var query = new NpgsqlCommand("""
            SELECT customer.code, account.balance
            FROM wallet.customers AS customer JOIN ledger.accounts AS account ON account.id = customer.account_id
            ORDER BY customer.code
            """, app);
        await using var rows = await query.ExecuteReaderAsync(token);
        var balances = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await rows.ReadAsync(token))
        {
            balances.Add(rows.GetString(0), rows.GetInt64(1));
        }

        return balances;
    }
}
