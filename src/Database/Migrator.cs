using DbUp;
using Npgsql;

namespace PaymentsLedger.Database;

/// <summary>Applies the embedded forward-only SQL scripts and records them in the database.</summary>
public static class Migrator
{
    /// <summary>Serializes migration runners on one database until the journal is up to date.</summary>
    public static async Task ApplyAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        // DbUp opens its own connections. A separate unpooled session holds the migration lock
        // across reading the journal and all script transactions, including the first run.
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        await using var session = new NpgsqlConnection(settings.ConnectionString);
        await session.OpenAsync(cancellationToken);
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_lock(4232, 1)", session);
        await gate.ExecuteNonQueryAsync(cancellationToken);

        // Keep the journal in public, whose usage is revoked from runtime roles by the first script.
        // Variable replacement would otherwise interpret PostgreSQL's dollar-quoted function bodies.
        var result = DeployChanges.To
            .PostgresqlDatabase(connectionString, "public")
            .WithScriptsEmbeddedInAssembly(typeof(Migrator).Assembly)
            .WithVariablesDisabled()
            .WithTransactionPerScript()
            .LogToConsole()
            .Build()
            .PerformUpgrade();

        if (!result.Successful)
        {
            throw new InvalidOperationException("The database migration failed.", result.Error);
        }
    }
}
