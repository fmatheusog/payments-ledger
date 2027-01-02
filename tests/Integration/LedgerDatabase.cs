using Npgsql;
using PaymentsLedger.Database;

namespace PaymentsLedger.Integration;

/// <summary>Gives a test group its own copy of a migrated database and the runtime role.</summary>
public sealed class LedgerDatabase : IAsyncLifetime
{
    private readonly string _suffix = Guid.NewGuid().ToString("N");
    private string Template => $"ledger_template_{_suffix}";
    private string Database => $"ledger_test_{_suffix}";

    /// <summary>The migration owner for tests that have to inspect the journal.</summary>
    internal string OwnerConnectionString => OwnerConnection.Settings(Database).ConnectionString;

    /// <summary>The application role in the isolated copy, without superuser or schema ownership.</summary>
    internal NpgsqlConnection AppConnection() => new(ConnectionString("ledger_app", "LEDGER_APP_PASSWORD", Database));

    /// <summary>Migrates the template as owner before cloning it without active connections.</summary>
    public ValueTask InitializeAsync() => InitializeAsync(static _ => true);

    /// <summary>Creates an isolated database at the requested migration version for an upgrade test.</summary>
    internal ValueTask InitializeThroughAsync(string lastScript) =>
        InitializeAsync(name => string.CompareOrdinal(name, lastScript) <= 0);

    /// <summary>Runs the selected migrations on a fresh template before cloning it.</summary>
    private async ValueTask InitializeAsync(Func<string, bool> includeScript)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            await ExecuteAsAdminAsync($"CREATE DATABASE {Template} OWNER ledger_owner TEMPLATE template0", cancellationToken);
            await ExecuteAsAdminAsync($"REVOKE ALL ON DATABASE {Template} FROM PUBLIC", cancellationToken);
            await Migrator.ApplyAsync(OwnerConnection.Settings(Template).ConnectionString, includeScript, cancellationToken);

            // Object grants are copied. Database-level CONNECT has to be set on the clone.
            await ExecuteAsAdminAsync($"CREATE DATABASE {Database} OWNER ledger_owner TEMPLATE {Template}", cancellationToken);
            await ExecuteAsAdminAsync($"REVOKE ALL ON DATABASE {Database} FROM PUBLIC", cancellationToken);
            await ExecuteAsAdminAsync($"GRANT CONNECT ON DATABASE {Database} TO ledger_app", cancellationToken);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    /// <summary>Removes only the uniquely named databases created by this fixture.</summary>
    public async ValueTask DisposeAsync()
    {
        await ExecuteAsAdminAsync($"DROP DATABASE IF EXISTS {Database}", CancellationToken.None);
        await ExecuteAsAdminAsync($"DROP DATABASE IF EXISTS {Template}", CancellationToken.None);
    }

    /// <summary>Uses PostgreSQL's bootstrap role only for creating and deleting test databases.</summary>
    private static async Task ExecuteAsAdminAsync(string sql, CancellationToken cancellationToken)
    {
        // All interpolated names consist only of a fixed prefix and a generated hexadecimal ID.
        await using var connection = new NpgsqlConnection(ConnectionString("postgres", "LEDGER_ADMIN_PASSWORD", "postgres"));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Shares the same host and port with the migration command and loads only the role's password.</summary>
    private static string ConnectionString(string user, string passwordVariable, string database)
    {
        var settings = OwnerConnection.Address(database);
        settings.Username = user;
        settings.Password = Environment.GetEnvironmentVariable(passwordVariable);
        if (string.IsNullOrEmpty(settings.Password))
        {
            throw new InvalidOperationException($"Set {passwordVariable} before running the database tests.");
        }

        return settings.ConnectionString;
    }

    /// <summary>Creates an empty account exactly as the database owner will do in the seed.</summary>
    internal async Task<Guid> CreateAccountAsync(string kind, CancellationToken cancellationToken)
    {
        await using var owner = new NpgsqlConnection(OwnerConnectionString);
        await owner.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("INSERT INTO ledger.accounts (kind) VALUES (@kind) RETURNING id", owner);
        command.Parameters.AddWithValue("kind", kind);
        return Assert.IsType<Guid>(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Starts a two-sided fictional transaction through the application's normal grants.</summary>
    internal static async Task<Guid> CreateTransactionAsync(NpgsqlTransaction transaction, string kind, CancellationToken cancellationToken, short count = 2)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO ledger.transactions (kind, entry_count, business_date, actor, description)
            VALUES (@kind, @count, DATE '2026-10-01', 'fixture', 'Test account movement') RETURNING id
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("count", count);
        return Assert.IsType<Guid>(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Reads the generated balance, with no row returned if the account is already in the transaction.</summary>
    internal static async Task<object?> InsertEntryAsync(NpgsqlTransaction transaction, Guid id, Guid account, long amount,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO ledger.entries (transaction_id, account_id, amount)
            VALUES (@id, @account, @amount)
            ON CONFLICT (transaction_id, account_id) DO NOTHING
            RETURNING balance_after
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("amount", amount);
        return await command.ExecuteScalarAsync(cancellationToken);
    }
}
