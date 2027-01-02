// Moves money between a customer and the settlement account, which mirrors the money held by the
// fictional provider (ADR 0004). The provider confirms at once, so nothing is left pending.
using Dapper;
using Npgsql;
using PaymentsLedger.Ledger;

namespace PaymentsLedger.Wallet;

/// <summary>Posts deposits and withdrawals through Ledger, each with a new provider reference.</summary>
public sealed class WalletProviderMovements(LedgerPosting ledger)
{
    /// <summary>Stages money entering the customer's account and reads the receipt in the caller's transaction.</summary>
    public Task<ProviderMovementResult> DepositAsync(NpgsqlTransaction transaction, Guid accountId, string actor,
        long amountCents, CancellationToken cancellationToken) =>
        PostAsync(transaction, "deposit", "Deposit", accountId, actor, amountCents, cancellationToken);

    /// <summary>Stages money leaving the customer's account, unless the balance does not cover it.</summary>
    public Task<ProviderMovementResult> WithdrawAsync(NpgsqlTransaction transaction, Guid accountId, string actor,
        long amountCents, CancellationToken cancellationToken) =>
        PostAsync(transaction, "withdrawal", "Withdrawal", accountId, actor, -amountCents, cancellationToken);

    /// <summary>
    /// Posts the customer's signed change against the settlement account. The Ledger locks both
    /// before it reads the balance and the clock, so a movement that waited for the settlement
    /// account gets the business date of the moment it was allowed to continue (ADR 0009).
    /// </summary>
    private async Task<ProviderMovementResult> PostAsync(NpgsqlTransaction transaction, string kind, string description,
        Guid accountId, string actor, long customerAmountCents, CancellationToken cancellationToken)
    {
        var connection = transaction.Connection ?? throw new InvalidOperationException("A movement requires an active transaction.");
        var settlementId = await connection.QuerySingleAsync<Guid>(new CommandDefinition("""
            SELECT id FROM ledger.accounts WHERE kind = 'settlement'
            """, transaction: transaction, cancellationToken: cancellationToken));

        // The fictional provider has no service to call, so its reference is created here. It is what
        // reconciliation pairs on, and the database refuses to save the same one twice.
        var reference = $"PRV-{Guid.NewGuid():N}";
        var result = await ledger.PostAsync(transaction, new Posting(kind, actor, description,
            [new(accountId, customerAmountCents), new(settlementId, -customerAmountCents)], reference), cancellationToken);
        if (result is InsufficientFunds) return new ProviderInsufficientFunds();
        if (result is not Posted posted)
        {
            // The account came from a wallet identity and the settlement account was just read.
            throw new InvalidOperationException("A wallet or settlement account is missing from the ledger.");
        }

        return await CustomerTransactionRead.FindAsync(connection, transaction, posted.TransactionId, accountId, cancellationToken)
            ?? throw new InvalidOperationException("The staged movement is missing its customer entry.");
    }
}

/// <summary>The staged resource or a refusal that leaves the ledger untouched.</summary>
public union ProviderMovementResult(CustomerTransaction, ProviderInsufficientFunds);

/// <summary>The customer cannot cover the requested withdrawal.</summary>
public sealed record ProviderInsufficientFunds;
