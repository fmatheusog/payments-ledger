using System.Data;
using Npgsql;
using PaymentsLedger.Database;
using PaymentsLedger.Ledger;

namespace PaymentsLedger.Integration;

/// <summary>Verifies that the ledger check uses the posted history rather than trusting stored balances.</summary>
public sealed class LedgerVerifierTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    // A privileged maintenance error can leave the final balance or only the intermediate history wrong.
    [Fact]
    public async Task Reports_drift_and_detects_a_bad_entry_sequence_even_after_balances_match()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = database.AppConnection();
        var settings = app.ConnectionString;
        await DemoSeed.ApplyAsync(database.OwnerConnectionString, settings, cancellationToken);
        Assert.Empty(await LedgerVerifier.FindProblemsAsync(settings, cancellationToken));

        await using var owner = new NpgsqlConnection(database.OwnerConnectionString);
        await owner.OpenAsync(cancellationToken);
        var payer = await AccountAsync(owner, "alba", cancellationToken);
        var recipient = await AccountAsync(owner, "bento", cancellationToken);

        // A one-cent maintenance slip affects the aggregate and this account, but not the old entries.
        await SetBalanceAsync(owner, payer, 50_001, cancellationToken);
        var drift = await LedgerVerifier.FindProblemsAsync(settings, cancellationToken);
        Assert.Equal(2, drift.Length);
        Assert.Contains($"Account balance differs from entries: {payer}", drift);
        Assert.Contains("Account balances do not sum to zero", drift);

        await app.OpenAsync(cancellationToken);
        await using (var posting = await app.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
        {
            var result = await new LedgerPosting(TimeProvider.System).PostAsync(posting,
                new Posting("transfer", "fixture", "Posting while the stored balance is off", [new(payer, -10), new(recipient, 10)]),
                cancellationToken);
            Assert.IsType<Posted>(result.Value);
            await posting.CommitAsync(cancellationToken);
        }

        // Correcting the total does not correct the balance recorded on the newest entry.
        await SetBalanceAsync(owner, payer, 49_990, cancellationToken);
        var sequenceError = Assert.Single(await LedgerVerifier.FindProblemsAsync(settings, cancellationToken));
        Assert.StartsWith("Entry balance is out of sequence", sequenceError, StringComparison.Ordinal);
    }

    /// <summary>Looks up a specific fictional customer's account in the test database.</summary>
    private static async Task<Guid> AccountAsync(NpgsqlConnection owner, string code, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT account_id FROM wallet.customers WHERE code = @code", owner);
        command.Parameters.AddWithValue("code", code);
        return Assert.IsType<Guid>(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Models an accidental owner update in the disposable database without changing any entries or triggers.</summary>
    private static async Task SetBalanceAsync(NpgsqlConnection owner, Guid id, long balance, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE ledger.accounts SET balance = @balance WHERE id = @id", owner);
        command.Parameters.AddWithValue("balance", balance);
        command.Parameters.AddWithValue("id", id);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(cancellationToken));
    }
}
