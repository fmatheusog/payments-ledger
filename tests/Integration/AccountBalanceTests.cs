using System.Net;
using System.Net.Http.Json;
using Npgsql;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Exercises the balance resource with real cookies, ledger writes and PostgreSQL reads.</summary>
public sealed class AccountBalanceTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    private const string AccountPath = "/api/v1/account";

    // The same resource shows each session's own balance before and after a committed transfer.
    [Fact]
    public async Task Balance_follows_the_session_and_reflects_a_committed_transfer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var payer = Browser(host);
        using var receiver = Browser(host);
        using var payerSession = await EnterAsync(payer, "alba");
        using var receiverSession = await EnterAsync(receiver, "bento");
        Assert.Equal(HttpStatusCode.OK, payerSession.StatusCode);
        Assert.Equal(HttpStatusCode.OK, receiverSession.StatusCode);

        using var initialPayer = await payer.GetAsync(AccountPath + "?actor=bento", cancellationToken);
        using var initialReceiver = await receiver.GetAsync(AccountPath + "?actor=alba", cancellationToken);
        await AssertBalanceAsync(initialPayer, 50_000);
        await AssertBalanceAsync(initialReceiver, 42_000);

        using var transfer = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfers")
        {
            Content = JsonContent.Create(new { receiverCode = "bento", amountCents = 1_250L, description = "Shared lunch" }),
        };
        transfer.Headers.Add("Origin", Local);
        transfer.Headers.Add("Expected-Actor", "alba");
        transfer.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var posted = await payer.SendAsync(transfer, cancellationToken);
        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);

        using var updatedPayer = await payer.GetAsync(AccountPath, cancellationToken);
        using var updatedReceiver = await receiver.GetAsync(AccountPath, cancellationToken);
        await AssertBalanceAsync(updatedPayer, 48_750);
        await AssertBalanceAsync(updatedReceiver, 43_250);
    }

    // The cookie policy refuses callers without the customer role before any balance is returned.
    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized, "session_required")]
    [InlineData("operator", HttpStatusCode.Forbidden, "role_required")]
    public async Task Balance_requires_a_customer_session(string? actor, HttpStatusCode status, string code)
    {
        await using var host = await StartAsync(database);
        using var browser = Browser(host);
        if (actor is not null)
        {
            using var session = await EnterAsync(browser, actor);
            Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        }

        using var response = await browser.GetAsync(AccountPath, TestContext.Current.CancellationToken);
        await AssertProblemAsync(response, status, code);
    }

    // The optional header identifies an outdated tab and never selects another account.
    [Fact]
    public async Task Balance_refuses_a_stale_expected_actor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var browser = Browser(host);
        using var previous = await EnterAsync(browser, "alba");
        using var current = await EnterAsync(browser, "bento");
        Assert.Equal(HttpStatusCode.OK, previous.StatusCode);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);

        using var stale = new HttpRequestMessage(HttpMethod.Get, AccountPath);
        stale.Headers.Add("Expected-Actor", "alba");
        using var denied = await browser.SendAsync(stale, cancellationToken);
        await AssertProblemAsync(denied, HttpStatusCode.Conflict, "session_changed");

        using var matching = new HttpRequestMessage(HttpMethod.Get, AccountPath);
        matching.Headers.Add("Expected-Actor", "bento");
        using var accepted = await browser.SendAsync(matching, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    // Hold a real account lock; the read must time out cleanly and recover after release.
    [Fact]
    public async Task A_busy_account_returns_retry_after_and_recovers()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var browser = Browser(host);
        using var session = await EnterAsync(browser, "alba");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);

        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT balance FROM ledger.lock_accounts(ARRAY[(SELECT account_id FROM wallet.customers WHERE code = 'alba')])
            """, connection, transaction);
        var balance = Assert.IsType<long>(await command.ExecuteScalarAsync(cancellationToken));

        using var busy = await browser.GetAsync(AccountPath, cancellationToken);
        await AssertProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "database_busy");
        Assert.Equal(TimeSpan.FromSeconds(2), busy.Headers.RetryAfter?.Delta);
        Assert.True(busy.Headers.CacheControl?.NoStore);

        await transaction.RollbackAsync(cancellationToken);
        using var recovered = await browser.GetAsync(AccountPath, cancellationToken);
        await AssertBalanceAsync(recovered, balance);
    }

    /// <summary>Checks that the wire resource exposes only an integer balance and prohibits caching.</summary>
    private static async Task AssertBalanceAsync(HttpResponseMessage response, long cents)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = await ReadJsonAsync(response);
        var balance = Assert.Single(body.RootElement.EnumerateObject());
        Assert.Equal("balanceCents", balance.Name);
        Assert.Equal(cents, balance.Value.GetInt64());
    }

    /// <summary>Checks the policy's problem response without exposing an account balance.</summary>
    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = await ReadJsonAsync(response);
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        Assert.False(body.RootElement.TryGetProperty("balanceCents", out _));
    }
}
