// Exercises transfer fault handling through the real API and isolated PostgreSQL transactions.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using PaymentsLedger.Api;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Proves that a failure after posting but before commit leaves no money movement or reservation.</summary>
public sealed class TransferFailureTests : IAsyncLifetime
{
    private const string Actor = "alba";
    private const string Recipient = "bento";
    private const string GateKey = "precommit-fixture";
    private const string RejectedKey = "constraint-fixture";
    private const string Constraint = "fixture_refuses_saved_answer";
    private const string Description = "Fictional interrupted purchase";
    private const int Amount = 1_250;
    private const int Gate = 270_011_543;
    private const string BlockedSession = """
        FROM pg_stat_activity
        WHERE datname = current_database()
          AND datname ~ '^ledger_test_[0-9a-f]{32}$'
          AND usename = current_user AND usename = 'ledger_app'
          AND backend_type = 'client backend'
          AND pid <> pg_backend_pid() AND pid <> @blocker
          AND wait_event_type = 'Lock' AND wait_event = 'advisory'
          AND @blocker = ANY(pg_blocking_pids(pid))
          AND query LIKE '%UPDATE api.idempotency_keys%'
        """;
    private readonly LedgerDatabase _database = new();

    /// <summary>Gives each fault its own database clone and leaves all runtime constraints active.</summary>
    public ValueTask InitializeAsync() => _database.InitializeAsync();

    /// <summary>Removes the isolated clone and any database objects installed to inject the fault.</summary>
    public ValueTask DisposeAsync() => _database.DisposeAsync();

    // The control proves the gate can release a normally committing transfer. The interrupted run tests recovery from the same boundary.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupting_after_the_answer_is_staged_only_retries_when_nothing_committed(bool interrupt)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        var token = deadline.Token;

        await using var baseHost = await StartAsync(_database);
        await ExecuteAsOwnerAsync($$"""
            CREATE FUNCTION api.fixture_hold_saved_answer() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                -- Confirm the barrier was reached after both entries were staged in this transaction.
                IF (SELECT count(*) FROM ledger.entries
                    WHERE transaction_id = (convert_from(NEW.response_body, 'UTF8')::jsonb ->> 'id')::uuid) <> 2 THEN
                    RAISE EXCEPTION 'Fixture reached before both entries were staged';
                END IF;
                PERFORM pg_advisory_xact_lock({{Gate}});
                RETURN NEW;
            END;
            $body$;

            CREATE TRIGGER fixture_hold_saved_answer
                AFTER UPDATE OF response_status ON api.idempotency_keys
                FOR EACH ROW WHEN (NEW.actor = '{{Actor}}' AND NEW.key = '{{GateKey}}' AND NEW.response_status = 201)
                EXECUTE FUNCTION api.fixture_hold_saved_answer();
            """, token);
        await using var host = baseHost.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:LockTimeoutMilliseconds"] = "15000",
                ["Database:StatementTimeoutMilliseconds"] = "20000",
            })));
        using var browser = await SignedInBrowserAsync(host);

        await using var holder = _database.AppConnection();
        await holder.OpenAsync(token);
        await using var monitor = _database.AppConnection();
        await monitor.OpenAsync(token);

        Task<HttpResponseMessage> posting;
        await using (var gate = await holder.BeginTransactionAsync(token))
        {
            await using var lockGate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@gate), pg_backend_pid()", holder, gate);
            lockGate.Parameters.AddWithValue("gate", Gate);
            int blocker;
            await using (var row = await lockGate.ExecuteReaderAsync(token))
            {
                Assert.True(await row.ReadAsync(token));
                blocker = row.GetInt32(1);
            }

            posting = SendTransferAsync(browser, GateKey, token);
            var blocked = await ObserveBlockedSessionAsync(monitor, blocker, token);
            await AssertPersistedStateAsync(GateKey, posted: false, token);
            Assert.False(posting.IsCompleted);

            if (interrupt)
            {
                // Select only the original app session in this cloned database. Loss of identity cannot target another PID.
                await using var terminate = new NpgsqlCommand("SELECT pg_terminate_backend(pid, 3000)\n" + BlockedSession +
                    "\nAND pid = @pid AND backend_start = @started", monitor);
                terminate.Parameters.AddWithValue("blocker", blocker);
                terminate.Parameters.AddWithValue("pid", blocked.Pid);
                terminate.Parameters.AddWithValue("started", blocked.Started);
                Assert.Equal(true, await terminate.ExecuteScalarAsync(token));
            }
        }

        using var response = await posting;
        if (interrupt)
        {
            // The server cannot expose its connection failure or retain any row from the interrupted transaction.
            await AssertPrivateFailureAsync(response, token);
            await AssertPersistedStateAsync(GateKey, posted: false, token);
            using var recovered = await SendTransferAsync(browser, GateKey, token);
            await AssertCommittedReplayAsync(browser, GateKey, recovered, token);
            return;
        }

        await AssertCommittedReplayAsync(browser, GateKey, response, token);
    }

    // A CHECK rejects completion of the reservation only. The API must conceal it and retain the structured error for operators.
    [Fact]
    public async Task A_constraint_refusal_logs_the_request_and_hides_database_details()
    {
        var token = TestContext.Current.CancellationToken;
        await using var baseHost = await StartAsync(_database);
        await ExecuteAsOwnerAsync($$"""
            ALTER TABLE api.idempotency_keys
                ADD CONSTRAINT {{Constraint}}
                CHECK (actor <> '{{Actor}}' OR key <> '{{RejectedKey}}' OR response_status IS DISTINCT FROM 201)
            """, token);
        using var errors = new RequestErrors();
        await using var host = baseHost.WithWebHostBuilder(builder => builder.ConfigureLogging(logs => logs.AddProvider(errors)));
        using var browser = await SignedInBrowserAsync(host);

        using var response = await SendTransferAsync(browser, RejectedKey, token);
        var requestId = await AssertPrivateFailureAsync(response, token);
        var error = Assert.Single(errors.Events, entry => entry.RequestId == requestId && entry.Level == LogLevel.Error);
        Assert.Equal(nameof(PostgresException), error.ExceptionType);
        await AssertPersistedStateAsync(RejectedKey, posted: false, token);

        // A different key still commits with the same CHECK installed in the fixture.
        var allowedKey = Guid.NewGuid().ToString();
        using var allowed = await SendTransferAsync(browser, allowedKey, token);
        await AssertCommittedReplayAsync(browser, allowedKey, allowed, token);
    }

    /// <summary>Waits for PostgreSQL to observe the request paused inside the specific completion statement.</summary>
    private static async Task<(int Pid, DateTime Started)> ObserveBlockedSessionAsync(
        NpgsqlConnection monitor, int blocker, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await using var find = new NpgsqlCommand("SELECT pid, backend_start\n" + BlockedSession, monitor);
        find.Parameters.AddWithValue("blocker", blocker);

        while (true)
        {
            await using (var rows = await find.ExecuteReaderAsync(deadline.Token))
            {
                if (await rows.ReadAsync(deadline.Token))
                {
                    var identity = (rows.GetInt32(0), rows.GetDateTime(1));
                    Assert.False(await rows.ReadAsync(deadline.Token), "The fixture must block exactly one transfer.");
                    return identity;
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
        }
    }

    /// <summary>Installs fault injection only as owner of the disposable test clone.</summary>
    private async Task ExecuteAsOwnerAsync(string sql, CancellationToken token)
    {
        await using var owner = new NpgsqlConnection(_database.OwnerConnectionString);
        await owner.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, owner);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>Creates the normal customer cookie inside the HTTP proof's host.</summary>
    private static async Task<HttpClient> SignedInBrowserAsync(WebApplicationFactory<Health> host)
    {
        var browser = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Local) });
        try
        {
            using var session = await EnterAsync(browser, Actor);
            Assert.Equal(HttpStatusCode.OK, session.StatusCode);
            return browser;
        }
        catch
        {
            browser.Dispose();
            throw;
        }
    }

    /// <summary>Uses the same confirmed fields and key for each request in the recovery proof.</summary>
    private static async Task<HttpResponseMessage> SendTransferAsync(HttpClient browser, string key, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfers")
        {
            Content = JsonContent.Create(new { receiverCode = Recipient, amountCents = Amount, description = Description }),
        };
        request.Headers.Add("Origin", Local);
        request.Headers.Add("Expected-Actor", Actor);
        request.Headers.Add("Idempotency-Key", key);
        return await browser.SendAsync(request, token);
    }

    /// <summary>Checks that the browser only receives the stable problem and its correlation ID.</summary>
    private static async Task<string> AssertPrivateFailureAsync(HttpResponseMessage response, CancellationToken token)
    {
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.Contains("Idempotency-Replayed"));
        var text = await response.Content.ReadAsStringAsync(token);
        using var problem = JsonDocument.Parse(text);
        Assert.Equal(500, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("internal_error", problem.RootElement.GetProperty("code").GetString());
        Assert.False(problem.RootElement.TryGetProperty("detail", out _));
        Assert.DoesNotContain(Constraint, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("23514", text, StringComparison.Ordinal);
        Assert.DoesNotContain("api.idempotency_keys", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PostgresException", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("stackTrace", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Description, text, StringComparison.Ordinal);
        var id = problem.RootElement.GetProperty("requestId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(id));
        return id;
    }

    /// <summary>Proves one committed posting and a byte-identical replay, including its Location.</summary>
    private async Task AssertCommittedReplayAsync(HttpClient browser, string key, HttpResponseMessage original, CancellationToken token)
    {
        Assert.Equal(HttpStatusCode.Created, original.StatusCode);
        Assert.NotNull(original.Headers.Location);
        Assert.False(original.Headers.Contains("Idempotency-Replayed"));
        using var replay = await SendTransferAsync(browser, key, token);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal(original.Headers.Location, replay.Headers.Location);
        Assert.Equal(original.Content.Headers.ContentType, replay.Content.Headers.ContentType);
        Assert.Equal(await original.Content.ReadAsByteArrayAsync(token), await replay.Content.ReadAsByteArrayAsync(token));
        await AssertPersistedStateAsync(key, posted: true, token);
    }

    /// <summary>Counts persisted data and reads both balances using the app role on a new connection.</summary>
    private async Task AssertPersistedStateAsync(string key, bool posted, CancellationToken token)
    {
        await using var app = _database.AppConnection();
        await app.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM api.idempotency_keys WHERE actor = @actor AND key = @key),
                   (SELECT count(*) FROM ledger.transactions WHERE kind = 'transfer'),
                   (SELECT count(*) FROM ledger.entries e JOIN ledger.transactions t ON t.id = e.transaction_id
                     WHERE t.kind = 'transfer'),
                   (SELECT balance FROM ledger.accounts a JOIN wallet.customers c ON c.account_id = a.id
                     WHERE c.code = @actor),
                   (SELECT balance FROM ledger.accounts a JOIN wallet.customers c ON c.account_id = a.id
                     WHERE c.code = @recipient)
            """, app);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("actor", Actor);
        command.Parameters.AddWithValue("recipient", Recipient);
        await using var row = await command.ExecuteReaderAsync(token);
        Assert.True(await row.ReadAsync(token));
        Assert.Equal(posted ? 1L : 0L, row.GetInt64(0));
        Assert.Equal(posted ? 1L : 0L, row.GetInt64(1));
        Assert.Equal(posted ? 2L : 0L, row.GetInt64(2));
        Assert.Equal(posted ? 48_750L : 50_000L, row.GetInt64(3));
        Assert.Equal(posted ? 43_250L : 42_000L, row.GetInt64(4));
    }

    /// <summary>Captures structured error correlation without keeping the original database exception.</summary>
    private sealed class RequestErrors : ILoggerProvider, ILogger
    {
        internal ConcurrentQueue<(string RequestId, LogLevel Level, string? ExceptionType)> Events { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }

        /// <summary>Records the request ID and exception class exposed by the production error logger.</summary>
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var fields = state as IEnumerable<KeyValuePair<string, object?>>;
            if (fields?.FirstOrDefault(field => field.Key == "RequestId").Value is string id)
            {
                var type = fields.FirstOrDefault(field => field.Key == "ExceptionType").Value as string;
                Events.Enqueue((id, logLevel, type));
            }
        }
    }
}
