// Posts wallet transfers and reads their receipts using the customer's own entry.
using Npgsql;
using PaymentsLedger.Ledger;

namespace PaymentsLedger.Wallet;

/// <summary>Posts customer transfers through Ledger and reads transaction details scoped to one account.</summary>
public sealed class WalletTransfers(NpgsqlDataSource dataSource, LedgerPosting ledger)
{
    /// <summary>Stages the transfer and reads the payer's view inside the caller's transaction.</summary>
    public async Task<TransferResult> SendAsync(NpgsqlTransaction transaction, Guid payerAccountId, string actor,
        string receiverCode, long amountCents, string description, CancellationToken cancellationToken)
    {
        var connection = transaction.Connection ?? throw new InvalidOperationException("A transfer requires an active transaction.");
        var receiver = await CustomerDirectory.FindAsync(connection, transaction, receiverCode, cancellationToken);
        if (receiver is null) return new UnknownReceiver();
        if (receiver.AccountId == payerAccountId) return new SelfTransfer();

        var result = await ledger.PostAsync(transaction, new Posting("transfer", actor, description,
            [new(payerAccountId, -amountCents), new(receiver.AccountId, amountCents)]), cancellationToken);
        if (result is InsufficientFunds) return new TransferInsufficientFunds();
        if (result is not Posted posted)
        {
            // Both accounts came from wallet identities that reference ledger accounts.
            throw new InvalidOperationException("A wallet account is missing from the ledger.");
        }

        return await CustomerTransactionRead.FindAsync(connection, transaction, posted.TransactionId, payerAccountId, cancellationToken)
            ?? throw new InvalidOperationException("The staged transfer is missing its payer entry.");
    }

    /// <summary>Looks up the transaction only when it has an entry for the caller's account.</summary>
    public async Task<CustomerTransaction?> FindAsync(Guid id, Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await CustomerTransactionRead.FindAsync(connection, null, id, accountId, cancellationToken);
    }
}

/// <summary>A transaction as seen by the owner of one participating account.</summary>
public sealed record CustomerTransaction(Guid Id, string Kind, string Description, DateOnly BusinessDate, DateTime CreatedAt,
    CustomerEntry Entry, string? CounterpartyName);

/// <summary>The customer's own signed movement in cents and resulting balance.</summary>
public sealed record CustomerEntry(long Id, long AmountCents, long BalanceAfterCents);

/// <summary>The staged resource or a business refusal that leaves the ledger untouched.</summary>
public union TransferResult(CustomerTransaction, UnknownReceiver, SelfTransfer, TransferInsufficientFunds);

/// <summary>No wallet customer has the supplied public recipient code.</summary>
public sealed record UnknownReceiver;

/// <summary>The resolved recipient owns the payer's account.</summary>
public sealed record SelfTransfer;

/// <summary>The payer cannot cover the requested transfer.</summary>
public sealed record TransferInsufficientFunds;
