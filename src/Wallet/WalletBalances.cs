using Dapper;
using Npgsql;

namespace PaymentsLedger.Wallet;

/// <summary>Reads the balance maintained by Ledger for a single session account.</summary>
public sealed class WalletBalances(NpgsqlDataSource dataSource)
{
    /// <summary>Reads under the ledger lock, which the implicit transaction releases when the statement ends.</summary>
    public async Task<long?> FindAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition("""
            SELECT balance FROM ledger.lock_accounts(ARRAY[@AccountId]) WHERE kind = 'customer'
            """, new { AccountId = accountId }, cancellationToken: cancellationToken));
    }
}
