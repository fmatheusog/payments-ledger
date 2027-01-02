// Proves transfer idempotency with overlapping HTTP requests and real PostgreSQL lock waits.
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using PaymentsLedger.Api;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Observes concurrent requests through their committed ledger entries and stored replies.</summary>
public sealed class IdempotencyConcurrencyTests : IAsyncLifetime
{
    private const string Actor = "alba";
    private const string Key = "transfer-race";
    private const string Transfer = """{"receiverCode":"bento","amountCents":1250,"description":"Shared lunch"}""";
    private const string OtherTransfer = """{"receiverCode":"bento","amountCents":2100,"description":"Shared ride"}""";
    private readonly LedgerDatabase _database = new();

    /// <summary>Starts each proof with its own migrated database and opening balances.</summary>
    public ValueTask InitializeAsync() => _database.InitializeAsync();

    /// <summary>Removes the test database and its template.</summary>
    public ValueTask DisposeAsync() => _database.DisposeAsync();

    // The held payer lock guarantees that the copies reach PostgreSQL while the first request is open.
    [Fact]
    public async Task Fifty_concurrent_copies_post_once_and_replay_the_original_receipt()
    {
        var replies = await RaceAsync(Enumerable.Repeat(Transfer, 50).ToArray());
        Assert.All(replies, reply => Assert.Equal(HttpStatusCode.Created, reply.Status));
        var original = Assert.Single(replies, reply => !reply.Replayed);
        Assert.Equal(49, replies.Count(reply => reply.Replayed));
        Assert.All(replies, reply =>
        {
            Assert.Equal(original.Body, reply.Body);
            Assert.Equal(original.Location, reply.Location);
        });

        await AssertPostedOnceAsync(original, 1_250, "Shared lunch");
    }

    // Different contents dispute the same key while the winner still holds its reservation.
    [Fact]
    public async Task Concurrent_different_contents_share_one_key_and_only_the_winner_posts()
    {
        var replies = await RaceAsync([Transfer, OtherTransfer]);
        var original = Assert.Single(replies, reply => reply.Status == HttpStatusCode.Created);
        var rejected = Assert.Single(replies, reply => reply.Status == HttpStatusCode.UnprocessableEntity);
        Assert.False(original.Replayed);
        Assert.False(rejected.Replayed);
        Assert.Null(rejected.Location);
        AssertProblem(rejected, "idempotency_key_reused");

        var firstWon = replies[0].Status == HttpStatusCode.Created;
        await AssertPostedOnceAsync(original, firstWon ? 1_250 : 2_100, firstWon ? "Shared lunch" : "Shared ride");
    }

    // A duplicate-key lock timeout is distinct from a statement timeout or a blocked account.
    [Theory]
    [InlineData(true, "500", "5000", HttpStatusCode.Conflict, "request_in_progress")]
    [InlineData(true, "5000", "500", HttpStatusCode.ServiceUnavailable, "database_busy")]
    [InlineData(false, "500", "5000", HttpStatusCode.ServiceUnavailable, "database_busy")]
    public async Task Timeout_is_retryable_with_the_same_key_after_the_blocker_rolls_back(
        bool reserveKey, string lockTimeout, string statementTimeout, HttpStatusCode status, string code)
    {
        var token = TestContext.Current.CancellationToken;
        await using var baseHost = await StartAsync(_database);
        await using var host = HostWithTimeouts(baseHost, lockTimeout, statementTimeout);
        using var browser = await SignedInBrowserAsync(host);

        await using var blocker = _database.AppConnection();
        await blocker.OpenAsync(token);
        await using var held = await blocker.BeginTransactionAsync(token);
        if (reserveKey)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO api.idempotency_keys (actor, key, fingerprint)
                VALUES (@actor, @key, @fingerprint)
                """, blocker, held);
            command.Parameters.AddWithValue("actor", Actor);
            command.Parameters.AddWithValue("key", Key);
            command.Parameters.AddWithValue("fingerprint", new byte[32]);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
        }
        else
        {
            await LockPayerAsync(held, token);
        }

        var busy = await SendAsync(browser, Transfer, token);
        Assert.Equal(status, busy.Status);
        Assert.Equal(TimeSpan.FromSeconds(2), busy.RetryAfter);
        Assert.False(busy.Replayed);
        AssertProblem(busy, code);

        await held.RollbackAsync(token);
        await using (var query = new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT FROM api.idempotency_keys)
               AND NOT EXISTS (SELECT FROM ledger.transactions WHERE kind = 'transfer')
            """, blocker))
        {
            Assert.Equal(true, await query.ExecuteScalarAsync(token));
        }

        var recovered = await SendAsync(browser, Transfer, token);
        Assert.Equal(HttpStatusCode.Created, recovered.Status);
        Assert.False(recovered.Replayed);
        await AssertPostedOnceAsync(recovered, 1_250, "Shared lunch");
    }

    /// <summary>Keeps the leader and duplicates blocked until PostgreSQL confirms the entire race overlaps.</summary>
    private async Task<Reply[]> RaceAsync(string[] bodies)
    {
        var token = TestContext.Current.CancellationToken;
        await using var baseHost = await StartAsync(_database);
        await using var host = HostWithTimeouts(baseHost, "20000", "25000");
        using var browser = await SignedInBrowserAsync(host);

        await using var monitor = _database.AppConnection();
        await monitor.OpenAsync(token);
        await using var blocker = _database.AppConnection();
        await blocker.OpenAsync(token);
        await using var held = await blocker.BeginTransactionAsync(token);
        await LockPayerAsync(held, token);

        // Task launch alone cannot prove overlap, so release the lock only after observing database waits.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = bodies.Select(async body =>
        {
            await gate.Task.WaitAsync(token);
            return await SendAsync(browser, body, token);
        }).ToArray();
        gate.SetResult();

        var overlapped = await WaitForOverlapAsync(monitor, bodies.Length - 1, token);
        await held.RollbackAsync(token);
        var replies = await Task.WhenAll(calls);
        Assert.True(overlapped, $"Expected one pending posting and {bodies.Length - 1} requests waiting on the key.");
        return replies;
    }

    /// <summary>Waits only for PostgreSQL's evidence that the posting and duplicate statements are blocked.</summary>
    private static async Task<bool> WaitForOverlapAsync(NpgsqlConnection monitor, int duplicates, CancellationToken token)
    {
        await using var probe = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE query LIKE '%ledger.lock_accounts%') = 1
               AND count(*) FILTER (WHERE query LIKE '%INSERT INTO api.idempotency_keys%') = @duplicates
            FROM pg_stat_activity
            WHERE datname = current_database() AND usename = current_user AND wait_event_type = 'Lock'
            """, monitor);
        probe.Parameters.AddWithValue("duplicates", duplicates);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (!Equals(true, await probe.ExecuteScalarAsync(deadline.Token)))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
            }

            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Uses the ledger's row-lock function without changing balances.</summary>
    private static async Task LockPayerAsync(NpgsqlTransaction held, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT balance FROM ledger.lock_accounts(ARRAY[(SELECT account_id FROM wallet.customers WHERE code = @actor)])
            """, held.Connection, held);
        command.Parameters.AddWithValue("actor", Actor);
        Assert.Equal(50_000L, await command.ExecuteScalarAsync(token));
    }

    /// <summary>Checks the committed pair, both balances, and the winning stored reply.</summary>
    private async Task AssertPostedOnceAsync(Reply reply, long amount, string description)
    {
        var token = TestContext.Current.CancellationToken;
        using var json = JsonDocument.Parse(reply.Body);
        var id = json.RootElement.GetProperty("id").GetGuid();
        Assert.Equal($"/api/v1/transactions/{id}", reply.Location);
        Assert.Equal(description, json.RootElement.GetProperty("description").GetString());

        await using var connection = _database.AppConnection();
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM ledger.transactions WHERE kind = 'transfer'),
                   (SELECT count(*) FROM ledger.entries WHERE transaction_id = @id),
                   (SELECT account.balance FROM ledger.accounts AS account
                      JOIN wallet.customers AS customer ON customer.account_id = account.id WHERE customer.code = @actor),
                   (SELECT account.balance FROM ledger.accounts AS account
                      JOIN wallet.customers AS customer ON customer.account_id = account.id WHERE customer.code = 'bento'),
                   (SELECT response_body FROM api.idempotency_keys
                      WHERE actor = @actor AND key = @key AND response_status = 201 AND response_location = @location)
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("actor", Actor);
        command.Parameters.AddWithValue("key", Key);
        command.Parameters.AddWithValue("location", reply.Location!);
        await using var row = await command.ExecuteReaderAsync(token);
        Assert.True(await row.ReadAsync(token));
        Assert.Equal(1L, row.GetInt64(0));
        Assert.Equal(2L, row.GetInt64(1));
        Assert.Equal(50_000L - amount, row.GetInt64(2));
        Assert.Equal(42_000L + amount, row.GetInt64(3));
        Assert.Equal(reply.Body, row.GetFieldValue<byte[]>(4));
    }

    /// <summary>Sets deadlines for this API host without affecting any other database client.</summary>
    private static WebApplicationFactory<Health> HostWithTimeouts(DemoApiFactory host, string lockTimeout, string statementTimeout) =>
        host.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:LockTimeoutMilliseconds"] = lockTimeout,
                ["Database:StatementTimeoutMilliseconds"] = statementTimeout,
            })));

    /// <summary>Provides the same authenticated session cookie to all copies.</summary>
    private static async Task<HttpClient> SignedInBrowserAsync(WebApplicationFactory<Health> host)
    {
        var browser = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Local) });
        using var session = await EnterAsync(browser, Actor);
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        return browser;
    }

    /// <summary>Sends the raw body and scoped key and snapshots the public reply.</summary>
    private static async Task<Reply> SendAsync(HttpClient browser, string body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfers")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Origin", Local);
        request.Headers.Add("Expected-Actor", Actor);
        request.Headers.Add("Idempotency-Key", Key);
        using var response = await browser.SendAsync(request, token);
        var replayed = response.Headers.TryGetValues("Idempotency-Replayed", out var values);
        if (replayed) Assert.Equal("true", Assert.Single(values!));
        return new Reply(response.StatusCode, await response.Content.ReadAsByteArrayAsync(token),
            response.Headers.Location?.OriginalString, response.Headers.RetryAfter?.Delta, replayed);
    }

    /// <summary>Checks the public problem code for the refused request.</summary>
    private static void AssertProblem(Reply reply, string code)
    {
        using var json = JsonDocument.Parse(reply.Body);
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
    }

    /// <summary>Captures the HTTP response independently of its lifetime on the test server.</summary>
    private sealed record Reply(HttpStatusCode Status, byte[] Body, string? Location, TimeSpan? RetryAfter, bool Replayed);
}
