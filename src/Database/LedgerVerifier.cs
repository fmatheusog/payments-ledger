using System.Data;
using Dapper;
using Npgsql;

namespace PaymentsLedger.Database;

/// <summary>Recalculates the ledger as the application role without writing check results.</summary>
internal static class LedgerVerifier
{
    /// <summary>Returns every invariant violation visible in one read-only snapshot.</summary>
    internal static async Task<string[]> FindProblemsAsync(string appConnectionString, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(appConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        // Set the PostgreSQL access mode before the first read acquires the snapshot.
        await connection.ExecuteAsync(new CommandDefinition("SET TRANSACTION READ ONLY", transaction: transaction,
            cancellationToken: cancellationToken));

        // Use PostgreSQL numeric sums and compare every saved balance to the history in entry ID order.
        var problems = await connection.QueryAsync<string>(new CommandDefinition("""
            WITH account_totals AS (
              SELECT account_id, sum(amount) AS total FROM ledger.entries GROUP BY account_id
            ), entry_history AS (
              SELECT id, account_id, balance_after,
                sum(amount) OVER (PARTITION BY account_id ORDER BY id ROWS UNBOUNDED PRECEDING) AS expected_balance
              FROM ledger.entries
            )
            SELECT 'Transaction entry count or sum differs: ' || t.id AS problem
            FROM ledger.transactions t LEFT JOIN ledger.entries e ON e.transaction_id = t.id
            GROUP BY t.id
            HAVING count(e.id) <> t.entry_count OR coalesce(sum(e.amount), 0) <> 0
            UNION ALL
            SELECT 'Account balance differs from entries: ' || a.id
            FROM ledger.accounts a LEFT JOIN account_totals totals ON totals.account_id = a.id
            WHERE a.balance <> coalesce(totals.total, 0)
            UNION ALL
            SELECT 'Entry balance is out of sequence or negative for a customer: ' || h.id
            FROM entry_history h JOIN ledger.accounts a ON a.id = h.account_id
            WHERE h.balance_after <> h.expected_balance OR (a.kind = 'customer' AND h.expected_balance < 0)
            UNION ALL
            SELECT 'Account balances do not sum to zero'
            FROM ledger.accounts HAVING sum(balance) <> 0
            ORDER BY problem
            """, transaction: transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return problems.ToArray();
    }
}
