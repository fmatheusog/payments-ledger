// Deposits and withdrawals form one line on the settlement account (ADR 0005). These tests hold that
// row with a second connection and observe what a movement does while it waits and after it.
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PaymentsLedger.Api;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Checks the order of lock and clock, and the admission limit shared with transfers.</summary>
public sealed class ProviderSettlementLockTests : IAsyncLifetime
{
    private readonly LedgerDatabase _database = new();

    /// <summary>Starts each scenario with its own ledger.</summary>
    public ValueTask InitializeAsync() => _database.InitializeAsync();

    /// <summary>Removes only the isolated database of this test.</summary>
    public ValueTask DisposeAsync() => _database.DisposeAsync();

    // A movement that waited past midnight belongs to the new day, so a closed day gains nothing (ADR 0009).
    [Theory]
    [InlineData("/api/v1/deposits")]
    [InlineData("/api/v1/withdrawals")]
    public async Task The_business_date_is_read_only_after_the_settlement_account_is_locked(string route)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        // One second before midnight in America/Sao_Paulo, which is three hours behind UTC.
        var clock = new AdjustableClock(new DateTimeOffset(2026, 12, 1, 2, 59, 59, TimeSpan.Zero));
        await using var baseHost = await StartAsync(_database);
        await using var host = Configure(baseHost, clock, []);
        using var browser = await EnterAlbaAsync(host);
        await using var blocker = _database.AppConnection();
        await blocker.OpenAsync(token);
        await using var hold = await blocker.BeginTransactionAsync(token);
        await HoldSettlementAsync(hold, token);

        var waiting = SendAsync(browser, route, """{"amountCents":100}""", token);
        await WaitUntilBlockedAsync(hold, token);
        clock.Now = clock.Now.AddSeconds(2);
        await hold.RollbackAsync(token);
        using var response = await waiting;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var receipt = await ReadJsonAsync(response);
        Assert.Equal("2026-12-01", receipt.RootElement.GetProperty("businessDate").GetString());
    }

    // There is one pool, so a deposit that holds the only permit also keeps transfers and withdrawals out.
    [Fact]
    public async Task Movements_and_transfers_share_one_admission_limit()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var baseHost = await StartAsync(_database);
        await using var host = Configure(baseHost, TimeProvider.System, new()
        {
            ["Transfers:MaxActive"] = "1",
            ["Transfers:QueueLimit"] = "0",
        });
        using var browser = await EnterAlbaAsync(host);
        await using var blocker = _database.AppConnection();
        await blocker.OpenAsync(token);
        await using var hold = await blocker.BeginTransactionAsync(token);
        await HoldSettlementAsync(hold, token);

        var active = SendAsync(browser, "/api/v1/deposits", """{"amountCents":100}""", token);
        await WaitUntilBlockedAsync(hold, token);
        using var withdrawal = await SendAsync(browser, "/api/v1/withdrawals", """{"amountCents":100}""", token);
        using var transfer = await SendAsync(browser, "/api/v1/transfers",
            """{"receiverCode":"bento","amountCents":100,"description":"Fictional lunch"}""", token);

        foreach (var refused in new[] { withdrawal, transfer })
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), refused.Headers.RetryAfter?.Delta);
            using var problem = await ReadJsonAsync(refused);
            Assert.Equal("transfer_queue_full", problem.RootElement.GetProperty("code").GetString());
        }

        await hold.RollbackAsync(token);
        using var accepted = await active;
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
    }

    /// <summary>Replaces the clock and raises the database limits above the time the test holds the row.</summary>
    private static WebApplicationFactory<Health> Configure(DemoApiFactory host, TimeProvider clock,
        Dictionary<string, string?> settings) =>
        host.WithWebHostBuilder(builder =>
        {
            settings["Database:LockTimeoutMilliseconds"] = "15000";
            settings["Database:StatementTimeoutMilliseconds"] = "18000";
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services => services.AddSingleton(clock));
        });

    /// <summary>Enters as the fictional customer used by every request here.</summary>
    private static async Task<HttpClient> EnterAlbaAsync(WebApplicationFactory<Health> host)
    {
        var browser = host.CreateClient(new() { BaseAddress = new Uri(Local) });
        using var session = await EnterAsync(browser, "alba");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        return browser;
    }

    /// <summary>Posts one money request with a new key.</summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, string route, string body,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Origin", Local);
        request.Headers.Add("Expected-Actor", "alba");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        return await browser.SendAsync(request, token);
    }

    /// <summary>Locks only the settlement account, as an import of a statement will.</summary>
    private static async Task HoldSettlementAsync(NpgsqlTransaction hold, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT balance FROM ledger.lock_accounts(ARRAY[(SELECT id FROM ledger.accounts WHERE kind = 'settlement')])
            """, hold.Connection, hold);
        _ = Assert.IsType<long>(await command.ExecuteScalarAsync(token));
    }

    /// <summary>Returns once the API's connection is waiting for the row held by the test.</summary>
    private async Task WaitUntilBlockedAsync(NpgsqlTransaction hold, CancellationToken token)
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
        while (!Equals(true, await probe.ExecuteScalarAsync(token)))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        }
    }

    /// <summary>A clock that the test moves across midnight while a request waits.</summary>
    private sealed class AdjustableClock(DateTimeOffset start) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = start;

        /// <summary>Returns the instant chosen by the test.</summary>
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
