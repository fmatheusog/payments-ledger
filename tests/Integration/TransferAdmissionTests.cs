// Exercises bounded transfer admission while a real PostgreSQL posting holds the only permit.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using PaymentsLedger.Api;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Checks that queued requests never exhaust the connection pool or reserve a rejected key.</summary>
public sealed class TransferAdmissionTests : IAsyncLifetime
{
    private readonly LedgerDatabase _database = new();

    /// <summary>Starts with a fresh ledger for each independent queue scenario.</summary>
    public ValueTask InitializeAsync() => _database.InitializeAsync();

    /// <summary>Removes only the isolated database and template owned by this test.</summary>
    public ValueTask DisposeAsync() => _database.DisposeAsync();
    // Exactly one contender may wait. Cancellation frees the queue slot independently of the active permit.
    [Fact]
    public async Task A_full_queue_returns_429_and_canceling_a_waiter_allows_the_next_transfer()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var baseHost = await StartAsync(_database);
        await using var host = WithAdmission(baseHost, "8000");
        using var browser = OpenBrowser(host);
        using var login = await EnterAsync(browser, "alba");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        await using var blocker = _database.AppConnection();
        await blocker.OpenAsync(token);
        await using var hold = await blocker.BeginTransactionAsync(token);
        await HoldPayerAsync(hold, token);

        var active = SendAsync(browser, Guid.NewGuid(), token);
        await WaitForPostingAsync(hold, token);

        using var leftCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var rightCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var leftKey = Guid.NewGuid();
        var rightKey = Guid.NewGuid();
        var left = SendAsync(browser, leftKey, leftCancellation.Token);
        var right = SendAsync(browser, rightKey, rightCancellation.Token);
        var excess = await Task.WhenAny(left, right).WaitAsync(TimeSpan.FromSeconds(4), token);
        AssertRejected(await excess);
        var waiting = excess == left ? right : left;
        var waitingKey = excess == left ? rightKey : leftKey;
        var excessKey = excess == left ? leftKey : rightKey;
        Assert.False(waiting.IsCompleted);

        // Read an unrelated account; the payer's own balance intentionally waits on its account lock.
        using var reader = OpenBrowser(host);
        using var readerSession = await EnterAsync(reader, "cora");
        Assert.Equal(HttpStatusCode.OK, readerSession.StatusCode);
        await AssertReadRoutesAsync(reader, token);
        (excess == left ? rightCancellation : leftCancellation).Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        await AssertLedgerStateAsync(excessKey, expectedTransfers: 0, token);
        var replacement = SendAsync(browser, excessKey, token);
        var probeKey = Guid.NewGuid();
        var probe = SendAsync(browser, probeKey, token);

        // Observe the replacement slot while the original request still owns the active permit.
        var nowExcess = await Task.WhenAny(replacement, probe).WaitAsync(TimeSpan.FromSeconds(4), token);
        AssertRejected(await nowExcess);
        var admitted = nowExcess == replacement ? probe : replacement;
        var unusedKey = nowExcess == replacement ? excessKey : probeKey;
        Assert.False(admitted.IsCompleted);

        await hold.RollbackAsync(token);
        Assert.Equal(HttpStatusCode.Created, (await active).Status);
        var accepted = await admitted;
        Assert.Equal(HttpStatusCode.Created, accepted.Status);
        Assert.False(accepted.Replayed);
        await AssertLedgerStateAsync(waitingKey, expectedTransfers: 2, token);
        await AssertLedgerStateAsync(unusedKey, expectedTransfers: 2, token);
    }

    // A request that waited too long is refused before a key or ledger entry can be committed.
    [Fact]
    public async Task A_queue_deadline_returns_429_and_the_same_key_can_be_used_after_release()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var baseHost = await StartAsync(_database);
        await using var host = WithAdmission(baseHost, "700");
        using var browser = OpenBrowser(host);
        using var login = await EnterAsync(browser, "alba");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        await using var blocker = _database.AppConnection();
        await blocker.OpenAsync(token);
        await using var hold = await blocker.BeginTransactionAsync(token);
        await HoldPayerAsync(hold, token);

        var active = SendAsync(browser, Guid.NewGuid(), token);
        await WaitForPostingAsync(hold, token);
        var key = Guid.NewGuid();
        var waited = Stopwatch.StartNew();
        var rejected = await SendAsync(browser, key, token);
        AssertRejected(rejected);
        Assert.True(waited.Elapsed >= TimeSpan.FromMilliseconds(450), "The request must actually wait in the queue.");
        Assert.False(active.IsCompleted);
        await AssertLedgerStateAsync(key, expectedTransfers: 0, token);

        await hold.RollbackAsync(token);
        Assert.Equal(HttpStatusCode.Created, (await active).Status);
        var accepted = await SendAsync(browser, key, token);
        Assert.Equal(HttpStatusCode.Created, accepted.Status);
        Assert.False(accepted.Replayed);
    }

    /// <summary>Uses one active transfer and one queued slot without shrinking the pool to either limit.</summary>
    private static WebApplicationFactory<Health> WithAdmission(DemoApiFactory host, string waitMilliseconds) =>
        host.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:MaxPoolSize"] = "4",
                ["Database:LockTimeoutMilliseconds"] = "15000",
                ["Database:StatementTimeoutMilliseconds"] = "18000",
                ["Transfers:MaxActive"] = "1",
                ["Transfers:QueueLimit"] = "1",
                ["Transfers:QueueWaitMilliseconds"] = waitMilliseconds,
            })));

    /// <summary>Shares one cookie jar across the requests from the fictional customer.</summary>
    private static HttpClient OpenBrowser(WebApplicationFactory<Health> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Local) });

    /// <summary>Holds the real payer row while leaving balance reads available through MVCC.</summary>
    private static async Task HoldPayerAsync(NpgsqlTransaction hold, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT balance FROM ledger.lock_accounts(ARRAY[(SELECT account_id FROM wallet.customers WHERE code = 'alba')])
            """, hold.Connection, hold);
        _ = Assert.IsType<long>(await command.ExecuteScalarAsync(token));
    }

    /// <summary>Starts contenders only after the active HTTP request reaches PostgreSQL and waits on the fixture lock.</summary>
    private async Task WaitForPostingAsync(NpgsqlTransaction hold, CancellationToken token)
    {
        await using var holderId = new NpgsqlCommand("SELECT pg_backend_pid()", hold.Connection, hold);
        var blocker = Assert.IsType<int>(await holderId.ExecuteScalarAsync(token));
        // A separate autocommit reader refreshes pg_stat_activity on every observation.
        await using var monitor = _database.AppConnection();
        await monitor.OpenAsync(token);
        await using var probe = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT FROM pg_stat_activity
                WHERE datname = current_database() AND usename = current_user
                  AND wait_event_type = 'Lock' AND query LIKE '%ledger.lock_accounts%'
                  AND @blocker = ANY(pg_blocking_pids(pid))
            )
            """, monitor);
        probe.Parameters.AddWithValue("blocker", blocker);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (!Equals(true, await probe.ExecuteScalarAsync(deadline.Token)))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
        }
    }

    /// <summary>Checks both a database-backed route and the independent liveness endpoint while transfers are full.</summary>
    private static async Task AssertReadRoutesAsync(HttpClient browser, CancellationToken token)
    {
        using var balanceRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/account");
        balanceRequest.Headers.Add("Expected-Actor", "cora");
        using var balance = await browser.SendAsync(balanceRequest, token);
        Assert.Equal(HttpStatusCode.OK, balance.StatusCode);

        using var health = await browser.GetAsync("/api/v1/health", token);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    /// <summary>Confirms a refused or canceled attempt never took ownership of its key or posted money.</summary>
    private async Task AssertLedgerStateAsync(Guid unusedKey, long expectedTransfers, CancellationToken token)
    {
        await using var app = _database.AppConnection();
        await app.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM ledger.transactions WHERE kind = 'transfer') = @count
               AND NOT EXISTS (SELECT FROM api.idempotency_keys WHERE actor = 'alba' AND key = @key)
            """, app);
        command.Parameters.AddWithValue("count", expectedTransfers);
        command.Parameters.AddWithValue("key", unusedKey.ToString());
        Assert.Equal(true, await command.ExecuteScalarAsync(token));
    }

    /// <summary>Confirms the bounded retry response without leaking or consuming the saved intent.</summary>
    private static void AssertRejected(Reply error)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, error.Status);
        Assert.Equal("transfer_queue_full", error.Code);
        Assert.Equal(TimeSpan.FromSeconds(1), error.RetryAfter);
        Assert.False(error.Replayed);
    }

    /// <summary>Posts a new fictional transfer and captures only the receipt's public outcome.</summary>
    private static async Task<Reply> SendAsync(HttpClient browser, Guid key, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfers")
        {
            Content = JsonContent.Create(new { receiverCode = "bento", amountCents = 100, description = "Admission fixture" }),
        };
        request.Headers.Add("Origin", Local);
        request.Headers.Add("Expected-Actor", "alba");
        request.Headers.Add("Idempotency-Key", key.ToString());

        using var response = await browser.SendAsync(request, token);
        using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        var code = json is not null && json.RootElement.TryGetProperty("code", out var value) ? value.GetString() : null;
        return new Reply(response.StatusCode, code, response.Headers.RetryAfter?.Delta,
            response.Headers.Contains("Idempotency-Replayed"));
    }

    /// <summary>Retains the public status and relevant headers without retaining the HTTP response.</summary>
    private sealed record Reply(HttpStatusCode Status, string? Code, TimeSpan? RetryAfter, bool Replayed);
}
