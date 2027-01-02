using System.Globalization;
using Dapper;
using Npgsql;

namespace PaymentsLedger.Api;

/// <summary>Looks up fictional identities using the runtime role's read-only access to wallet customers.</summary>
internal sealed class CustomerDirectory(NpgsqlDataSource dataSource)
{
    /// <summary>Builds the pool on first use so the process health route needs no database credentials.</summary>
    internal static NpgsqlDataSource CreateDataSource(IConfiguration configuration)
    {
        var password = configuration["LEDGER_APP_PASSWORD"];
        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException("Set LEDGER_APP_PASSWORD before using customer routes.");
        }

        return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
        {
            Host = configuration["LEDGER_DB_HOST"] ?? "127.0.0.1",
            Port = configuration["LEDGER_DB_PORT"] is { } port ? int.Parse(port, CultureInfo.InvariantCulture) : 4232,
            Database = configuration["LEDGER_DB_NAME"] ?? "payments_ledger",
            Username = "ledger_app",
            Password = password,
        });
    }

    /// <summary>Returns only the public choices used by the login and recipient pickers.</summary>
    internal async Task<CustomerChoice[]> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var choices = await connection.QueryAsync<CustomerChoice>(new CommandDefinition("""
            SELECT code, name FROM wallet.customers WHERE code <> 'operator' ORDER BY name, code
            """, cancellationToken: cancellationToken));
        return choices.ToArray();
    }

    /// <summary>Gets the server-side account for the selected public code.</summary>
    internal async Task<CustomerIdentity?> FindAsync(string code, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<CustomerIdentity>(new CommandDefinition("""
            SELECT name, account_id AS accountId FROM wallet.customers WHERE code = @Code
            """, new { Code = code }, cancellationToken: cancellationToken));
    }
}

/// <summary>A fictional customer with the public fields only.</summary>
internal sealed record CustomerChoice(string Code, string Name);

/// <summary>The lookup result used to issue a protected session with the account identifier.</summary>
internal sealed record CustomerIdentity(string Name, Guid AccountId);
