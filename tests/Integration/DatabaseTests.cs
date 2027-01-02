using Npgsql;
using PaymentsLedger.Database;

namespace PaymentsLedger.Integration;

/// <summary>Proves the schema startup and grants on the PostgreSQL that runs the application.</summary>
public sealed class DatabaseTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    // If the bootstrap script ran with the wrong grants, a healthy TCP connection would still work.
    [Fact]
    public async Task Application_role_can_use_module_schemas_but_cannot_create_objects()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT current_user = 'ledger_app'
              AND NOT EXISTS (
                SELECT FROM (VALUES ('ledger'), ('wallet'), ('reconciliation'), ('api')) AS modules(name)
                WHERE NOT has_schema_privilege(name, 'USAGE') OR has_schema_privilege(name, 'CREATE')
              )
              AND NOT has_schema_privilege('public', 'USAGE')
              AND NOT has_database_privilege(current_database(), 'CREATE')
              AND NOT has_database_privilege(current_database(), 'TEMP')
              AND NOT EXISTS (
                SELECT FROM (VALUES ('ledger_app'), ('ledger_owner')) AS roles(name)
                WHERE has_database_privilege(name, 'postgres', 'CONNECT')
                   OR has_database_privilege(name, 'template1', 'CONNECT')
              )
              AND NOT EXISTS (
                SELECT FROM pg_roles
                WHERE rolname IN ('ledger_app', 'ledger_owner')
                  AND (rolsuper OR rolcreatedb OR rolcreaterole)
              )
            """, connection);

        Assert.Equal(true, await command.ExecuteScalarAsync(cancellationToken));
    }

    // The clone already has the journal. Repeating the command must skip the CREATE SCHEMA script.
    [Fact]
    public async Task Repeating_migrations_preserves_the_single_journal_entry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await Migrator.ApplyAsync(database.OwnerConnectionString, cancellationToken);

        await using var connection = new NpgsqlConnection(database.OwnerConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM public.schemaversions WHERE scriptname = '0001_schemas.sql'
            """, connection);

        Assert.Equal(1L, await command.ExecuteScalarAsync(cancellationToken));
    }

    // A runner without the advisory lock finishes instead of waiting behind the existing runner.
    [Fact]
    public async Task A_second_runner_waits_for_the_migration_lock()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var cancellationToken = timeout.Token;
        await using var connection = new NpgsqlConnection(database.OwnerConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_lock(4232, 1)", connection);
        await gate.ExecuteNonQueryAsync(cancellationToken);

        var second = Migrator.ApplyAsync(database.OwnerConnectionString, cancellationToken);
        await using var held = new NpgsqlCommand("""
            SELECT EXISTS (
              SELECT FROM pg_locks
              WHERE locktype = 'advisory' AND classid = 4232 AND objid = 1 AND NOT granted
                AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
            )
            """, connection);
        while (!second.IsCompleted && await held.ExecuteScalarAsync(cancellationToken) is false)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }

        Assert.False(second.IsCompleted);
        // A session advisory lock is released when the unpooled connection ends.
        await connection.CloseAsync();
        await second;
    }
}
