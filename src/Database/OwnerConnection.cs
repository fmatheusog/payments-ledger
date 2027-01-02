using Npgsql;

namespace PaymentsLedger.Database;

/// <summary>Connects the migrations to the owner role without giving the API owner credentials.</summary>
public static class OwnerConnection
{
    /// <summary>Uses the Compose address by default and reads the password from the environment.</summary>
    public static NpgsqlConnectionStringBuilder Settings(string? database = null)
    {
        var password = Environment.GetEnvironmentVariable("LEDGER_OWNER_PASSWORD");
        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException("Set LEDGER_OWNER_PASSWORD before running migrations.");
        }

        var settings = Address(database);
        settings.Username = "ledger_owner";
        settings.Password = password;
        return settings;
    }

    /// <summary>Returns the shared database address without setting a role or reading its password.</summary>
    public static NpgsqlConnectionStringBuilder Address(string? database = null) =>
        new()
        {
            Host = Environment.GetEnvironmentVariable("LEDGER_DB_HOST") ?? "127.0.0.1",
            Port = Environment.GetEnvironmentVariable("LEDGER_DB_PORT") is { } port
                ? int.Parse(port, System.Globalization.CultureInfo.InvariantCulture)
                : 4232,
            Database = database ?? Environment.GetEnvironmentVariable("LEDGER_DB_NAME") ?? "payments_ledger",
            // The CLI has a short lifetime, and the tests must be able to copy and drop databases.
            Pooling = false,
        };
}
