using System.Data;
using Dapper;
using Npgsql;
using PaymentsLedger.Ledger;

namespace PaymentsLedger.Wallet;

/// <summary>Posts customer transfers through Ledger and reads transaction details scoped to one account.</summary>
public sealed class WalletTransfers(NpgsqlDataSource dataSource, LedgerPosting ledger)
{
    /// <summary>Resolves the receiver, stages both entries through Ledger and commits before returning the payer's view.</summary>
    public async Task<TransferResult> SendAsync(Guid payerAccountId, string actor, string receiverCode, long amountCents,
        string description, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var receiver = await CustomerDirectory.FindAsync(connection, receiverCode, cancellationToken);
        if (receiver is null) return new UnknownReceiver();
        if (receiver.AccountId == payerAccountId) return new SelfTransfer();

        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var result = await ledger.PostAsync(transaction, new Posting("transfer", actor, description,
            [new(payerAccountId, -amountCents), new(receiver.AccountId, amountCents)]), cancellationToken);
        if (result is InsufficientFunds) return new TransferInsufficientFunds();
        if (result is not Posted posted)
        {
            // Both accounts came from wallet identities that reference ledger accounts.
            throw new InvalidOperationException("A wallet account is missing from the ledger.");
        }

        var view = await ReadAsync(connection, transaction, posted.TransactionId, payerAccountId, cancellationToken)
            ?? throw new InvalidOperationException("The staged transfer is missing its payer entry.");
        await transaction.CommitAsync(cancellationToken);
        return view;
    }

    /// <summary>Looks up the transaction only when it has an entry for the caller's account.</summary>
    public async Task<CustomerTransaction?> FindAsync(Guid id, Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await ReadAsync(connection, null, id, accountId, cancellationToken);
    }

    /// <summary>Projects the caller's entry and only the name of a single counterparty, when one exists.</summary>
    private static async Task<CustomerTransaction?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid id, Guid accountId, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<TransactionRow>(new CommandDefinition("""
            SELECT movement.id, movement.kind, movement.description, CAST(movement.business_date AS timestamp) AS businessDate,
                   movement.created_at AS createdAt, own.id AS entryId, own.amount AS amountCents,
                   own.balance_after AS balanceAfterCents, counterparty.name AS counterpartyName
            FROM ledger.transactions AS movement
            JOIN ledger.entries AS own ON own.transaction_id = movement.id AND own.account_id = @AccountId
            LEFT JOIN ledger.entries AS other ON movement.entry_count = 2
                AND other.transaction_id = movement.id AND other.account_id <> own.account_id
            LEFT JOIN wallet.customers AS counterparty ON counterparty.account_id = other.account_id
            WHERE movement.id = @Id
            """, new { Id = id, AccountId = accountId }, transaction, cancellationToken: cancellationToken));

        return row is null ? null : new CustomerTransaction(row.Id, row.Kind, row.Description, DateOnly.FromDateTime(row.BusinessDate),
            row.CreatedAt, new CustomerEntry(row.EntryId, row.AmountCents, row.BalanceAfterCents), row.CounterpartyName);
    }

    /// <summary>The flat SQL projection used to build the customer's nested resource.</summary>
    private sealed record TransactionRow(Guid Id, string Kind, string Description, DateTime BusinessDate, DateTime CreatedAt,
        long EntryId, long AmountCents, long BalanceAfterCents, string? CounterpartyName);
}

/// <summary>A transaction as seen by the owner of one participating account.</summary>
public sealed record CustomerTransaction(Guid Id, string Kind, string Description, DateOnly BusinessDate, DateTime CreatedAt,
    CustomerEntry Entry, string? CounterpartyName);

/// <summary>The customer's own signed movement in cents and resulting balance.</summary>
public sealed record CustomerEntry(long Id, long AmountCents, long BalanceAfterCents);

/// <summary>The committed resource or a business refusal that leaves the ledger untouched.</summary>
public union TransferResult(CustomerTransaction, UnknownReceiver, SelfTransfer, TransferInsufficientFunds);

/// <summary>No wallet customer has the supplied public recipient code.</summary>
public sealed record UnknownReceiver;

/// <summary>The resolved recipient owns the payer's account.</summary>
public sealed record SelfTransfer;

/// <summary>The payer cannot cover the requested transfer.</summary>
public sealed record TransferInsufficientFunds;
