// Reads the real journal and prepares only the two extra customers in the disposable recording database.
using Npgsql;
using PaymentsLedger.Database;
using PaymentsLedger.Ledger;

namespace PaymentsLedger.Workloads;

/// <summary>Connects the recording scenario to the real ledger without changing the wallet's seed.</summary>
internal static class RecordingDatabase
{
    /// <summary>Creates the additional fictional identities as owner and funds them via normal postings as the app role.</summary>
    internal static async Task SeedExtrasAsync(RecordingScenario scenario, RecordingStack stack, CancellationToken token)
    {
        var extras = scenario.Accounts.Where(account => account.RequiresSeed).ToArray();
        var ids = new Guid[extras.Length];
        await using (var owner = new NpgsqlConnection(stack.OwnerConnectionString))
        {
            await owner.OpenAsync(token);
            await using var identities = await owner.BeginTransactionAsync(token);
            for (var index = 0; index < extras.Length; index++)
            {
                await using var insert = new NpgsqlCommand("""
                    WITH account AS (INSERT INTO ledger.accounts (kind) VALUES ('customer') RETURNING id)
                    INSERT INTO wallet.customers (code, name, account_id)
                    SELECT @code, @name, id FROM account RETURNING account_id
                    """, owner, identities);
                insert.Parameters.AddWithValue("code", extras[index].Code);
                insert.Parameters.AddWithValue("name", extras[index].Name);
                ids[index] = (Guid)(await insert.ExecuteScalarAsync(token))!;
            }

            await identities.CommitAsync(token);
        }

        await using var app = new NpgsqlConnection(stack.ApplicationConnectionString);
        await app.OpenAsync(token);
        await using var settlementQuery = new NpgsqlCommand("SELECT id FROM ledger.accounts WHERE kind = 'settlement'", app);
        var settlement = (Guid)(await settlementQuery.ExecuteScalarAsync(token))!;
        var posting = new LedgerPosting(TimeProvider.System);
        for (var index = 0; index < extras.Length; index++)
        {
            var account = extras[index];
            await using var transaction = await app.BeginTransactionAsync(token);
            var result = await posting.PostAsync(transaction, new Posting("deposit", "fixture", "Opening recording deposit",
                [new(settlement, -account.OpeningCents), new(ids[index], account.OpeningCents)]), token);
            if (result.Value is not Posted)
            {
                throw new InvalidOperationException($"The opening deposit for {account.Code} did not post.");
            }

            await transaction.CommitAsync(token);
        }
    }

    /// <summary>Reads the directory and its actual opening or ending balances without using an HTTP receipt.</summary>
    internal static async Task<Dictionary<string, (string Name, long Balance)>> ReadBalancesAsync(
        NpgsqlConnection connection, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT c.code, c.name, a.balance
            FROM wallet.customers c JOIN ledger.accounts a ON a.id = c.account_id
            """, connection);
        var balances = new Dictionary<string, (string Name, long Balance)>(StringComparer.Ordinal);
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            balances.Add(rows.GetString(0), (rows.GetString(1), rows.GetInt64(2)));
        }

        return balances;
    }

    /// <summary>Holds every scenario account before dispatch, guaranteeing a real overlapping wait.</summary>
    internal static async Task HoldAccountsAsync(NpgsqlTransaction transaction, string[] actors, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM ledger.lock_accounts(ARRAY(
                SELECT account_id FROM wallet.customers WHERE code = ANY(@actors)))
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("actors", actors);
        if (!Equals((long)actors.Length, await command.ExecuteScalarAsync(token)))
        {
            throw new InvalidOperationException("The recording fixture did not lock every planned customer.");
        }
    }

    /// <summary>Waits for PostgreSQL to observe reservation and account-lock waiters in a single snapshot.</summary>
    internal static async Task<(int Posting, int Duplicate)> ObserveWaitersAsync(
        NpgsqlConnection monitor, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE query LIKE '%ledger.lock_accounts%')::int,
                   count(*) FILTER (WHERE query LIKE '%INSERT INTO api.idempotency_keys%')::int
            FROM pg_stat_activity
            WHERE datname = current_database() AND usename = current_user AND wait_event_type = 'Lock'
            """, monitor);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var posting = 0;
        var duplicate = 0;
        try
        {
            while (true)
            {
                await using (var row = await command.ExecuteReaderAsync(deadline.Token))
                {
                    if (!await row.ReadAsync(deadline.Token))
                    {
                        throw new InvalidOperationException("PostgreSQL returned no recording wait counts.");
                    }

                    posting = row.GetInt32(0);
                    duplicate = row.GetInt32(1);
                    if (posting == 180 && duplicate == 20) return (posting, duplicate);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
            }
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"PostgreSQL did not observe all 200 requests waiting at once. Last snapshot: {posting} posting, {duplicate} duplicate.", error);
        }
    }

    /// <summary>Reads each actual ledger entry after the API requests have all finished.</summary>
    internal static async Task<RecordedEntry[]> ReadEntriesAsync(NpgsqlConnection connection, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT e.id, e.transaction_id, c.code, e.amount, e.balance_after
            FROM ledger.entries e
            JOIN ledger.transactions t ON t.id = e.transaction_id
            LEFT JOIN wallet.customers c ON c.account_id = e.account_id
            WHERE t.kind = 'transfer'
            ORDER BY e.id
            """, connection);
        var entries = new List<RecordedEntry>();
        await using var rows = await command.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
        {
            if (rows.IsDBNull(2))
            {
                throw new InvalidOperationException("A recorded transfer entry does not belong to a customer.");
            }

            entries.Add(new RecordedEntry(rows.GetInt64(0), rows.GetGuid(1), rows.GetString(2),
                rows.GetInt64(3), rows.GetInt64(4)));
        }

        return entries.ToArray();
    }

    /// <summary>Checks captured original answers against the committed bytes and runs the ledger verifier.</summary>
    internal static async Task VerifyStoredAnswersAsync(NpgsqlConnection connection, RecordedDelivery[] deliveries,
        string connectionString, CancellationToken token)
    {
        var originals = deliveries.Where(delivery => !delivery.Replayed &&
            (delivery.Status == 201 || delivery.Answer.GetProperty("code").GetString() == "insufficient_funds"))
            .ToDictionary(delivery => (delivery.Actor, delivery.Key));
        await using var command = new NpgsqlCommand("""
            SELECT actor, key, response_status, response_body, response_location
            FROM api.idempotency_keys
            """, connection);
        await using (var rows = await command.ExecuteReaderAsync(token))
        {
            while (await rows.ReadAsync(token))
            {
                if (!originals.Remove((rows.GetString(0), rows.GetString(1)), out var delivery) ||
                    rows.IsDBNull(2) || rows.IsDBNull(3) ||
                    rows.GetInt16(2) != delivery.Status ||
                    !string.Equals(System.Text.Encoding.UTF8.GetString(rows.GetFieldValue<byte[]>(3)),
                        delivery.Answer.GetRawText(), StringComparison.Ordinal) ||
                    (rows.IsDBNull(4) ? null : rows.GetString(4)) != delivery.Location)
                {
                    throw new InvalidOperationException("An observed response differs from the database journal.");
                }
            }
        }

        if (originals.Count != 0 || (await LedgerVerifier.FindProblemsAsync(connectionString, token)).Length != 0)
        {
            throw new InvalidOperationException("Recording journal verification did not pass.");
        }
    }
}
