using Dapper;
using Npgsql;

namespace PaymentsLedger.Wallet;

/// <summary>Looks up fictional identities using the runtime role's read-only access to wallet customers.</summary>
public sealed class CustomerDirectory(NpgsqlDataSource dataSource)
{
    /// <summary>Returns only the public choices used by the login and recipient pickers.</summary>
    public async Task<CustomerChoice[]> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var choices = await connection.QueryAsync<CustomerChoice>(new CommandDefinition("""
            SELECT code, name FROM wallet.customers WHERE code <> 'operator' ORDER BY name, code
            """, cancellationToken: cancellationToken));
        return choices.ToArray();
    }

    /// <summary>Gets the server-side account for the selected public code.</summary>
    public async Task<CustomerIdentity?> FindAsync(string code, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await FindAsync(connection, null, code, cancellationToken);
    }

    /// <summary>Shares the recipient query with the transfer without leaving its posting transaction.</summary>
    internal static Task<CustomerIdentity?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string code,
        CancellationToken cancellationToken) =>
        connection.QuerySingleOrDefaultAsync<CustomerIdentity>(new CommandDefinition("""
            SELECT name, account_id AS accountId FROM wallet.customers WHERE code = @Code AND code <> 'operator'
            """, new { Code = code }, transaction, cancellationToken: cancellationToken));
}

/// <summary>A fictional customer with the public fields only.</summary>
public sealed record CustomerChoice(string Code, string Name);

/// <summary>The identity resolved on the server for a public customer code.</summary>
public sealed record CustomerIdentity(string Name, Guid AccountId);
