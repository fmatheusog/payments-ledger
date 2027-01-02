using System.Data;
using Npgsql;
using PaymentsLedger.Database;
using PaymentsLedger.Ledger;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Integration;

/// <summary>Verifies that preparing a wallet receipt does not commit the caller's transaction.</summary>
public sealed class WalletTransferTransactionTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    // Simulate failing to save a response after staging the movement and reading the payer's projection.
    [Fact]
    public async Task Caller_can_roll_back_a_transfer_after_reading_its_receipt()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = database.AppConnection();
        await DemoSeed.ApplyAsync(database.OwnerConnectionString, app.ConnectionString, cancellationToken);
        await using var dataSource = NpgsqlDataSource.Create(app.ConnectionString);
        var customers = new CustomerDirectory(dataSource);
        var payer = Assert.IsType<CustomerIdentity>(await customers.FindAsync("alba", cancellationToken)).AccountId;
        var recipient = Assert.IsType<CustomerIdentity>(await customers.FindAsync("bento", cancellationToken)).AccountId;
        var wallet = new WalletTransfers(dataSource, new LedgerPosting(TimeProvider.System));
        var balances = new WalletBalances(dataSource);
        const long amount = 1250;

        await app.OpenAsync(cancellationToken);
        await using var transaction = await app.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var result = await wallet.SendAsync(transaction, payer, "alba", "bento", amount, "Shared lunch", cancellationToken);
        var receipt = Assert.IsType<CustomerTransaction>(result.Value);
        Assert.Equal(-amount, receipt.Entry.AmountCents);
        Assert.Equal(48_750, receipt.Entry.BalanceAfterCents);
        Assert.Null(await wallet.FindAsync(receipt.Id, payer, cancellationToken));

        await transaction.RollbackAsync(cancellationToken);

        Assert.Equal(50_000, await balances.FindAsync(payer, cancellationToken));
        Assert.Equal(42_000, await balances.FindAsync(recipient, cancellationToken));
        await using var query = new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT FROM ledger.transactions WHERE id = @id)
               AND NOT EXISTS (SELECT FROM ledger.entries WHERE transaction_id = @id)
            """, app);
        query.Parameters.AddWithValue("id", receipt.Id);
        Assert.Equal(true, await query.ExecuteScalarAsync(cancellationToken));
    }
}
