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
    public async ValueTask InitializeAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            await ExecuteAsAdminAsync($"CREATE DATABASE {Template} OWNER ledger_owner TEMPLATE template0", cancellationToken);
            await ExecuteAsAdminAsync($"REVOKE ALL ON DATABASE {Template} FROM PUBLIC", cancellationToken);
            await Migrator.ApplyAsync(OwnerConnection.Settings(Template).ConnectionString, cancellationToken);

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
}
