using Npgsql;

namespace PaymentsLedger.Database;

/// <summary>Connects the tooling to the same application role used for posting money.</summary>
internal static class AppConnection
{
    /// <summary>Reads only the application's password and shares the migration host settings.</summary>
    internal static NpgsqlConnectionStringBuilder Settings(string? database = null)
    {
        var password = Environment.GetEnvironmentVariable("LEDGER_APP_PASSWORD");
        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException("Set LEDGER_APP_PASSWORD before running seed or verify.");
        }

        var settings = OwnerConnection.Address(database);
        settings.Username = "ledger_app";
        settings.Password = password;
        return settings;
    }
}
