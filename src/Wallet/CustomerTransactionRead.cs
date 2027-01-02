// Projects an immutable transaction through the entry owned by the customer.
using Dapper;
using Npgsql;

namespace PaymentsLedger.Wallet;

/// <summary>Keeps the statement and receipt on the same customer-scoped transaction projection.</summary>
internal static class CustomerTransactionRead
{
    private const string Columns = """
        SELECT movement.id, movement.kind, movement.description, CAST(movement.business_date AS timestamp) AS businessDate,
               movement.created_at AS createdAt, own.id AS entryId, own.amount AS amountCents,
               own.balance_after AS balanceAfterCents, counterparty.name AS counterpartyName
        """;

    private const string Joins = """
        JOIN ledger.transactions AS movement ON movement.id = own.transaction_id
        LEFT JOIN ledger.entries AS other ON movement.entry_count = 2
            AND other.transaction_id = movement.id AND other.account_id <> own.account_id
        LEFT JOIN wallet.customers AS counterparty ON counterparty.account_id = other.account_id
        """;

    /// <summary>Reads a detail or staged receipt only through one entry belonging to the caller's account.</summary>
    internal static async Task<CustomerTransaction?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid id, Guid accountId, CancellationToken cancellationToken)
    {
        const string sql = $"""
            {Columns}
            FROM ledger.entries AS own
            {Joins}
            WHERE own.account_id = @AccountId AND own.transaction_id = @Id
            """;
        var row = await connection.QuerySingleOrDefaultAsync<TransactionRow>(new CommandDefinition(sql,
            new { Id = id, AccountId = accountId }, transaction, cancellationToken: cancellationToken));
        return row?.ToView();
    }

    /// <summary>Selects a bounded page from the account index before reading transaction descriptions and names.</summary>
    internal static async Task<CustomerTransaction[]> ListAsync(NpgsqlConnection connection, Guid accountId, long? before,
        int limit, CancellationToken cancellationToken)
    {
        // Use a separate predicate for the first page so later pages have a direct index range condition.
        var upperBound = before.HasValue ? "AND id < @Before" : "";
        var sql = $"""
            {Columns}
            FROM (
                SELECT id, transaction_id, account_id, amount, balance_after
                FROM ledger.entries
                WHERE account_id = @AccountId {upperBound}
                ORDER BY id DESC
                LIMIT @Limit
            ) AS own
            {Joins}
            ORDER BY own.id DESC
            """;
        var rows = await connection.QueryAsync<TransactionRow>(new CommandDefinition(sql,
            new { AccountId = accountId, Before = before, Limit = limit }, cancellationToken: cancellationToken));
        return rows.Select(row => row.ToView()).ToArray();
    }

    /// <summary>Maps only the customer's own recorded amount and balance, plus the public counterparty name.</summary>
    private sealed record TransactionRow(Guid Id, string Kind, string Description, DateTime BusinessDate, DateTime CreatedAt,
        long EntryId, long AmountCents, long BalanceAfterCents, string? CounterpartyName)
    {
        /// <summary>Builds the public projection shared by the statement and the individual receipt.</summary>
        internal CustomerTransaction ToView() => new(Id, Kind, Description, DateOnly.FromDateTime(BusinessDate),
            CreatedAt, new CustomerEntry(EntryId, AmountCents, BalanceAfterCents), CounterpartyName);
    }
}
