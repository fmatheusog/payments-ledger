// Proves the wallet's account lock order and insufficient-funds behavior against PostgreSQL.
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using PaymentsLedger.Api;
using PaymentsLedger.Database;
using PaymentsLedger.Integration;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Concurrency;

/// <summary>Holds the real account locks until every competing HTTP request is observed waiting.</summary>
public sealed class TransferConcurrencyTests : IAsyncLifetime
{
    private readonly LedgerDatabase _database = new();

    /// <summary>Gives each case a fresh migrated database with no earlier transfers.</summary>
    public ValueTask InitializeAsync() => _database.InitializeAsync();

    /// <summary>Drops the isolated database and template after the test host releases its connections.</summary>
    public ValueTask DisposeAsync() => _database.DisposeAsync();

    // The losers must see the latest locked balance and receive a business refusal.
    [Fact]
    public async Task One_hundred_overlapping_transfers_can_only_spend_the_available_funds()
    {
        await using var seeded = await StartAsync(_database);
        await using var host = WithConcurrencyTimeouts(seeded);
        using var alba = await SignInAsync(host, "alba");

        var batch = Enumerable.Range(0, 100).Select(_ => new Transfer(alba, "alba", "bento")).ToArray();
        var replies = await RaceAsync(batch);

        var accepted = replies.Where(reply => reply.Status == HttpStatusCode.Created).ToArray();
        var refused = replies.Where(reply => reply.Status == HttpStatusCode.UnprocessableEntity).ToArray();
        Assert.Equal(100, replies.Length);
        Assert.Equal(50, accepted.Length);
        Assert.Equal(50, refused.Length);
        Assert.Equal(50, accepted.Select(reply => reply.ReceiptId).Distinct().Count());
        Assert.All(refused, reply => Assert.Equal("insufficient_funds", reply.Code));
        await AssertLedgerAsync(50, albaBalance: 0, bentoBalance: 92_000);
    }

    // Sharing the same account pair in reverse must preserve both balances without a deadlock.
    [Fact]
    public async Task Overlapping_transfers_in_both_directions_commit_without_a_deadlock()
    {
        await using var seeded = await StartAsync(_database);
        await using var host = WithConcurrencyTimeouts(seeded);
        using var alba = await SignInAsync(host, "alba");
        using var bento = await SignInAsync(host, "bento");

        // Alternate submission order without assuming which account PostgreSQL locks first.
        var batch = Enumerable.Range(0, 100)
            .Select(index => index % 2 == 0 ? new Transfer(alba, "alba", "bento") : new Transfer(bento, "bento", "alba"))
            .ToArray();
        var replies = await RaceAsync(batch);

        Assert.All(replies, reply => Assert.Equal(HttpStatusCode.Created, reply.Status));
        Assert.Equal(100, replies.Select(reply => reply.ReceiptId).Distinct().Count());
        await AssertLedgerAsync(100, albaBalance: 50_000, bentoBalance: 42_000);
    }

    /// <summary>Raises only this test host's time budgets, leaving production settings intact.</summary>
    private static WebApplicationFactory<Health> WithConcurrencyTimeouts(DemoApiFactory host) =>
        host.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:LockTimeoutMilliseconds"] = "20000",
                ["Database:StatementTimeoutMilliseconds"] = "25000",
                ["Database:MaxPoolSize"] = "120",
                ["Transfers:MaxActive"] = "105",
            })));

    /// <summary>Retains the API-issued cookie for one fictional customer.</summary>
    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Health> host, string actor)
    {
        var browser = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Local) });
        browser.Timeout = TimeSpan.FromSeconds(50);
        try
        {
            using var session = await EnterAsync(browser, actor);
            Assert.Equal(HttpStatusCode.OK, session.StatusCode);
            return browser;
        }
        catch
        {
            browser.Dispose();
            throw;
        }
    }

    /// <summary>Releases the held accounts only after PostgreSQL confirms the full batch overlaps.</summary>
    private async Task<Reply[]> RaceAsync(Transfer[] batch)
    {
        var token = TestContext.Current.CancellationToken;
        await using var blocker = _database.AppConnection();
        await blocker.OpenAsync(token);
        await using var monitor = _database.AppConnection();
        await monitor.OpenAsync(token);
        await using var held = await blocker.BeginTransactionAsync(token);
        await using var holdAccounts = new NpgsqlCommand("""
            SELECT count(*) FROM ledger.lock_accounts(
                ARRAY(SELECT account_id FROM wallet.customers WHERE code IN ('alba', 'bento')))
            """, blocker, held);
        Assert.Equal(2L, await holdAccounts.ExecuteScalarAsync(token));

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = batch.Select(async transfer =>
        {
            await gate.Task.WaitAsync(token);
            return await SendAsync(transfer, token);
        }).ToArray();
        gate.SetResult();

        long overlap;
        try
        {
            overlap = await WaitForOverlapAsync(monitor, batch.Length, token);
        }
        finally
        {
            await held.RollbackAsync(CancellationToken.None);
        }

        var replies = await Task.WhenAll(requests);
        Assert.Equal(batch.Length, overlap);
        return replies;
    }

    /// <summary>Uses server lock evidence rather than inferring overlap from task submission.</summary>
    private static async Task<long> WaitForOverlapAsync(NpgsqlConnection monitor, int expected, CancellationToken token)
    {
        await using var query = new NpgsqlCommand("""
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND usename = current_user
              AND wait_event_type = 'Lock' AND query LIKE '%ledger.lock_accounts%'
            """, monitor);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));

        long count = 0;
        try
        {
            do
            {
                count = Assert.IsType<long>(await query.ExecuteScalarAsync(deadline.Token));
                if (count == expected) break;
                await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
            } while (true);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // The caller drains the batch after releasing the locks and reports the observed count.
        }

        return count;
    }

    /// <summary>Submits one request with a fresh key and summarizes the status and body without retrying.</summary>
    private static async Task<Reply> SendAsync(Transfer transfer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfers")
        {
            Content = JsonContent.Create(new { receiverCode = transfer.Recipient, amountCents = 1000, description = "Concurrent fixture transfer" }),
        };
        request.Headers.Add("Origin", Local);
        request.Headers.Add("Expected-Actor", transfer.Actor);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await transfer.Browser.SendAsync(request, token);
        using var body = await ReadJsonAsync(response);
        Assert.False(response.Headers.Contains("Idempotency-Replayed"));

        if (response.StatusCode == HttpStatusCode.Created)
            return new Reply(response.StatusCode, body.RootElement.GetProperty("id").GetGuid(), null);

        var code = body.RootElement.GetProperty("code").GetString();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity,
            $"Unexpected transfer status {(int)response.StatusCode} ({code}).");
        return new Reply(response.StatusCode, null, code);
    }

    /// <summary>Checks observed rows and balances, then invokes the read-only verifier used by the CLI.</summary>
    private async Task AssertLedgerAsync(int transfers, long albaBalance, long bentoBalance)
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = _database.AppConnection();
        var appConnectionString = connection.ConnectionString;
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM ledger.transactions WHERE kind = 'transfer'),
                (SELECT count(*) FROM ledger.entries AS e
                    JOIN ledger.transactions AS t ON t.id = e.transaction_id WHERE t.kind = 'transfer'),
                (SELECT a.balance FROM wallet.customers AS c JOIN ledger.accounts AS a ON c.account_id = a.id WHERE c.code = 'alba'),
                (SELECT a.balance FROM wallet.customers AS c JOIN ledger.accounts AS a ON c.account_id = a.id WHERE c.code = 'bento')
            """, connection);
        await using var row = await command.ExecuteReaderAsync(token);
        Assert.True(await row.ReadAsync(token));
        Assert.Equal((long)transfers, row.GetInt64(0));
        Assert.Equal(2L * transfers, row.GetInt64(1));
        Assert.Equal(albaBalance, row.GetInt64(2));
        Assert.Equal(bentoBalance, row.GetInt64(3));
        Assert.Empty(await LedgerVerifier.FindProblemsAsync(appConnectionString, token));
    }

    /// <summary>Identifies a single transfer and the authenticated browser that submits it.</summary>
    private sealed record Transfer(HttpClient Browser, string Actor, string Recipient);

    /// <summary>Retains only the receipt or refusal fields required by the concurrency assertions.</summary>
    private sealed record Reply(HttpStatusCode Status, Guid? ReceiptId, string? Code);
}
