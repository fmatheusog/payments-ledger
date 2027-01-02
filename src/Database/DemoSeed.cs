using System.Data;
using Dapper;
using Npgsql;
using PaymentsLedger.Ledger;

namespace PaymentsLedger.Database;

/// <summary>Creates fictional accounts and posts their opening deposits through the normal ledger path.</summary>
internal static class DemoSeed
{
    private static readonly (string Code, string Name, long OpeningCents)[] Customers =
    [
        ("alba", "Alba da Nuvem", 50_000),
        ("bento", "Bento Ipê", 42_000),
        ("cora", "Cora das Flores", 65_000),
        ("dante", "Dante do Vale", 30_000),
        ("eva", "Eva Estelar", 75_000),
        ("felix", "Félix do Lago", 28_000),
        ("gabi", "Gabi do Farol", 36_000),
        ("hugo", "Hugo da Lua", 54_000),
    ];

    /// <summary>Serializes seed executions and returns the number of new deposits posted.</summary>
    internal static async Task<int> ApplyAsync(string ownerConnectionString, string appConnectionString, CancellationToken cancellationToken)
    {
        // The unpooled session serializes seed runs, including those recovering from a partial run.
        // PostgreSQL releases the session lock on disposal, even when either credential fails.
        var unpooled = new NpgsqlConnectionStringBuilder(ownerConnectionString) { Pooling = false };
        await using var owner = new NpgsqlConnection(unpooled.ConnectionString);
        await owner.OpenAsync(cancellationToken);
        await owner.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_lock(4232, 2)", cancellationToken: cancellationToken));

        await using var app = new NpgsqlConnection(appConnectionString);
        await app.OpenAsync(cancellationToken);
        await EnsureAccountsAsync(owner, cancellationToken);

        var settlement = await app.QuerySingleAsync<Guid>(new CommandDefinition("""
            SELECT id FROM ledger.accounts WHERE kind = 'settlement'
            """, cancellationToken: cancellationToken));
        var poster = new LedgerPosting(new OpeningClock());
        var posted = 0;
        foreach (var customer in Customers)
        {
            // Each posting is committed separately so the next one can acquire a fresh ordered set of locks.
            await using var transaction = await app.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            var account = await app.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT account_id FROM wallet.customers WHERE code = @Code
                """, new { customer.Code }, transaction, cancellationToken: cancellationToken));

            // A stable reference survives later spending. Verify that any existing opening is ours.
            var reference = $"opening:v1:{customer.Code}";
            var alreadyPosted = await app.QuerySingleAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (
                  SELECT FROM ledger.transactions t
                  JOIN ledger.entries credit ON credit.transaction_id = t.id AND credit.account_id = @Account
                  JOIN ledger.entries debit ON debit.transaction_id = t.id AND debit.account_id = @Settlement
                  WHERE t.external_reference = @Reference AND t.kind = 'deposit' AND t.actor = 'seed'
                    AND t.entry_count = 2 AND credit.amount = @Amount AND debit.amount = -@Amount
                )
                """, new { Account = account, Settlement = settlement, Reference = reference, Amount = customer.OpeningCents },
                transaction, cancellationToken: cancellationToken));
            if (!alreadyPosted)
            {
                var result = await poster.PostAsync(transaction, new Posting("deposit", "seed", "Opening deposit",
                    [new(settlement, -customer.OpeningCents), new(account, customer.OpeningCents)], reference), cancellationToken);
                if (result is not Posted)
                {
                    throw new InvalidOperationException($"Could not post the opening deposit for {customer.Code}: {result.Value}.");
                }
                posted++;
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return posted;
    }

    /// <summary>Creates the identities and empty accounts as owner, without moving money.</summary>
    private static async Task EnsureAccountsAsync(NpgsqlConnection owner, CancellationToken cancellationToken)
    {
        await using var transaction = await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await owner.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ledger.accounts (kind) VALUES ('settlement'), ('fees'), ('suspense')
            ON CONFLICT (kind) WHERE kind <> 'customer' DO NOTHING
            """, transaction: transaction, cancellationToken: cancellationToken));

        foreach (var customer in Customers)
        {
            // If the identity already exists, the CTE produces no account and cannot leave an orphan.
            await owner.ExecuteAsync(new CommandDefinition("""
                WITH account AS (
                  INSERT INTO ledger.accounts (kind)
                  SELECT 'customer' WHERE NOT EXISTS (SELECT FROM wallet.customers WHERE code = @Code)
                  RETURNING id
                )
                INSERT INTO wallet.customers (code, name, account_id)
                SELECT @Code, @Name, id FROM account
                """, new { customer.Code, customer.Name }, transaction, cancellationToken: cancellationToken));

            // An existing code may already belong to a different identity or a system account.
            // Abort setup before posting any openings instead of funding that account.
            var matches = await owner.QuerySingleAsync<bool>(new CommandDefinition("""
                SELECT c.name = @Name AND a.kind = 'customer'
                FROM wallet.customers c JOIN ledger.accounts a ON a.id = c.account_id
                WHERE c.code = @Code
                """, new { customer.Code, customer.Name }, transaction, cancellationToken: cancellationToken));
            if (!matches)
            {
                throw new InvalidOperationException($"Seed customer code {customer.Code} belongs to a different identity or account kind.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Gives the fictional opening transactions a reproducible business date.</summary>
    private sealed class OpeningClock : TimeProvider
    {
        /// <summary>Uses a point well inside the opening day in São Paulo.</summary>
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 1, 15, 0, 0, TimeSpan.Zero);
    }
}
