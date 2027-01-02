// Deposits and withdrawals through the real API and PostgreSQL. The database is shared by the tests
// of this class, so each one compares with what it read before instead of expecting fixed balances.
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using PaymentsLedger.Api;
using PaymentsLedger.Database;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Checks how money enters and leaves the wallet through the fictional provider.</summary>
public sealed class ProviderMovementTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    private const string Deposits = "/api/v1/deposits";
    private const string Withdrawals = "/api/v1/withdrawals";

    // One entry for the customer, the opposite one in the settlement account, and a new reference each time.
    [Fact]
    public async Task Deposit_and_withdrawal_mirror_the_settlement_account_with_unique_references()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var alba = await EnterCustomerAsync(host, "alba");
        using var other = await EnterCustomerAsync(host, "bento");
        var before = await ReadLedgerAsync("alba");

        using var deposit = await SendAsync(alba, "alba", Deposits, """{"amountCents":100000000}""");
        using var smallest = await SendAsync(alba, "alba", Deposits, """{"amountCents":1}""");
        using var withdrawal = await SendAsync(alba, "alba", Withdrawals, """{"amountCents":100000000}""");

        await AssertReceiptAsync(deposit, "deposit", "Deposit", 100_000_000, before.Customer + 100_000_000);
        await AssertReceiptAsync(smallest, "deposit", "Deposit", 1, before.Customer + 100_000_001);
        var created = await AssertReceiptAsync(withdrawal, "withdrawal", "Withdrawal", -100_000_000, before.Customer + 1);
        var after = await ReadLedgerAsync("alba");
        Assert.Equal(before.Customer + 1, after.Customer);
        Assert.Equal(before.Settlement - 1, after.Settlement);

        // Both the detail and the statement show the same receipt, with nobody on the other side.
        using var detail = await alba.GetAsync(withdrawal.Headers.Location, token);
        using var detailBody = await ReadJsonAsync(detail);
        Assert.True(JsonElement.DeepEquals(created, detailBody.RootElement));
        using var statement = await alba.GetAsync("/api/v1/account/entries", token);
        using var page = await ReadJsonAsync(statement);
        var items = page.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.True(JsonElement.DeepEquals(created, items[0]));
        Assert.All(items.Take(3), item => Assert.Equal(JsonValueKind.Null, item.GetProperty("counterpartyName").ValueKind));
        using var outside = await other.GetAsync(withdrawal.Headers.Location, token);
        await AssertProblemAsync(outside, HttpStatusCode.NotFound, "not_found");

        // Each movement has exactly the two entries that cancel out, and its own provider reference.
        var ids = new[] { Id(deposit), Id(smallest), Id(withdrawal) };
        await using var connection = database.AppConnection();
        await connection.OpenAsync(token);
        await using var query = new NpgsqlCommand("""
            SELECT count(DISTINCT t.external_reference) FILTER (WHERE t.external_reference ~ '^PRV-[0-9a-f]{32}$'),
                   count(*), sum(e.amount)::bigint, count(*) FILTER (WHERE a.kind = 'settlement')
            FROM ledger.transactions t
            JOIN ledger.entries e ON e.transaction_id = t.id
            JOIN ledger.accounts a ON a.id = e.account_id
            WHERE t.id = ANY (@ids) AND t.actor = 'alba'
            """, connection);
        query.Parameters.AddWithValue("ids", ids);
        await using var row = await query.ExecuteReaderAsync(token);
        Assert.True(await row.ReadAsync(token));
        Assert.Equal((3L, 6L, 0L, 3L), (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3)));
        await AssertVerifiesAsync();
    }

    // A refused request must not add a transaction or move either balance.
    [Theory]
    [InlineData("alba", "alba", """{"amountCents":0}""", 400, "invalid_amount")]
    [InlineData("alba", "alba", """{"amountCents":-1}""", 400, "invalid_amount")]
    [InlineData("alba", "alba", """{"amountCents":100000001}""", 400, "invalid_amount")]
    [InlineData("alba", "alba", "{}", 400, "invalid_amount")]
    [InlineData("alba", "alba", """{"amountCents":1.5}""", 400, "invalid_request")]
    [InlineData("alba", "alba", """{"amountCents":"1"}""", 400, "invalid_request")]
    [InlineData("alba", null, """{"amountCents":1}""", 400, "expected_actor_required")]
    [InlineData("alba", "bento", """{"amountCents":1}""", 409, "session_changed")]
    [InlineData("operator", "operator", """{"amountCents":1}""", 403, "role_required")]
    [InlineData(null, null, """{"amountCents":1}""", 401, "session_required")]
    public async Task Invalid_requests_to_either_route_leave_the_ledger_untouched(string? actor, string? expectedActor,
        string body, int status, string code)
    {
        await using var host = await StartAsync(database);
        using var browser = actor is null ? Browser(host) : await EnterCustomerAsync(host, actor);
        var before = await ReadLedgerAsync("alba");

        foreach (var route in new[] { Deposits, Withdrawals })
        {
            using var refused = await SendAsync(browser, expectedActor, route, body);
            await AssertProblemAsync(refused, (HttpStatusCode)status, code);
        }

        Assert.Equal(before, await ReadLedgerAsync("alba"));
    }

    // The browser origin and the key are required before any money moves.
    [Theory]
    [InlineData(Deposits)]
    [InlineData(Withdrawals)]
    public async Task Missing_origin_or_key_leaves_the_ledger_untouched(string route)
    {
        await using var host = await StartAsync(database);
        using var alba = await EnterCustomerAsync(host, "alba");
        var before = await ReadLedgerAsync("alba");

        using var noOrigin = await SendAsync(alba, "alba", route, """{"amountCents":1}""", origin: null);
        await AssertProblemAsync(noOrigin, HttpStatusCode.Forbidden, "invalid_origin");
        using var foreign = await SendAsync(alba, "alba", route, """{"amountCents":1}""", origin: "https://outside.example");
        await AssertProblemAsync(foreign, HttpStatusCode.Forbidden, "invalid_origin");
        using var noKey = await SendAsync(alba, "alba", route, """{"amountCents":1}""", key: "");
        await AssertProblemAsync(noKey, HttpStatusCode.BadRequest, "idempotency_key_required");

        Assert.Equal(before, await ReadLedgerAsync("alba"));
    }

    // The stored receipt comes back byte for byte, and the key cannot be reused for anything else.
    [Theory]
    [InlineData(Deposits, Withdrawals)]
    [InlineData(Withdrawals, Deposits)]
    public async Task Replay_returns_the_stored_receipt_and_a_different_request_is_refused(string route, string otherRoute)
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var alba = await EnterCustomerAsync(host, "alba");
        var key = Guid.NewGuid().ToString("N");
        var before = await ReadLedgerAsync("alba");

        using var original = await SendAsync(alba, "alba", route, """{"amountCents":25}""", key);
        Assert.Equal(HttpStatusCode.Created, original.StatusCode);
        Assert.False(original.Headers.Contains("Idempotency-Replayed"));
        var posted = await ReadLedgerAsync("alba");
        Assert.Equal(before.Transactions + 1, posted.Transactions);

        using var replay = await SendAsync(alba, "alba", route, """{ "amountCents" : 25 }""", key);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal(original.Headers.Location, replay.Headers.Location);
        Assert.Equal(await original.Content.ReadAsByteArrayAsync(token), await replay.Content.ReadAsByteArrayAsync(token));

        using var otherAmount = await SendAsync(alba, "alba", route, """{"amountCents":26}""", key);
        await AssertProblemAsync(otherAmount, HttpStatusCode.UnprocessableEntity, "idempotency_key_reused");
        using var sameAmountElsewhere = await SendAsync(alba, "alba", otherRoute, """{"amountCents":25}""", key);
        await AssertProblemAsync(sameAmountElsewhere, HttpStatusCode.UnprocessableEntity, "idempotency_key_reused");
        using var asTransfer = await SendAsync(alba, "alba", "/api/v1/transfers",
            """{"receiverCode":"bento","amountCents":25,"description":"Fictional lunch"}""", key);
        await AssertProblemAsync(asTransfer, HttpStatusCode.UnprocessableEntity, "idempotency_key_reused");
        Assert.Equal(posted, await ReadLedgerAsync("alba"));
        await AssertVerifiesAsync();
    }

    // One cent too many is refused, and that refusal stays final for its key even after money arrives.
    [Fact]
    public async Task Withdrawal_above_the_balance_moves_nothing_and_is_replayed()
    {
        await using var host = await StartAsync(database);
        using var dante = await EnterCustomerAsync(host, "dante");
        var before = await ReadLedgerAsync("dante");
        var body = FormattableString.Invariant($$"""{"amountCents":{{before.Customer + 1}}}""");
        var key = Guid.NewGuid().ToString("N");

        using var refused = await SendAsync(dante, "dante", Withdrawals, body, key);
        await AssertProblemAsync(refused, HttpStatusCode.UnprocessableEntity, "insufficient_funds");
        Assert.Equal(before, await ReadLedgerAsync("dante"));

        using var funding = await SendAsync(dante, "dante", Deposits, """{"amountCents":1}""");
        Assert.Equal(HttpStatusCode.Created, funding.StatusCode);
        using var replay = await SendAsync(dante, "dante", Withdrawals, body, key);
        await AssertProblemAsync(replay, HttpStatusCode.UnprocessableEntity, "insufficient_funds");
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
        using var newIntent = await SendAsync(dante, "dante", Withdrawals, body);
        await AssertReceiptAsync(newIntent, "withdrawal", "Withdrawal", -(before.Customer + 1), 0);
        await AssertVerifiesAsync();
    }

    // Twenty withdrawals of a tenth of the balance: the account lock lets exactly ten of them pass.
    [Fact]
    public async Task Concurrent_withdrawals_never_overdraw()
    {
        await using var baseHost = await StartAsync(database);
        // All requests wait in line on the same rows. A high limit keeps a slow machine from turning that into 503.
        await using var host = baseHost.WithWebHostBuilder(builder => builder
            .UseSetting("Database:LockTimeoutMilliseconds", "15000")
            .UseSetting("Database:StatementTimeoutMilliseconds", "18000"));
        using var hugo = await EnterCustomerAsync(host, "hugo");
        var before = await ReadLedgerAsync("hugo");
        var tenth = before.Customer / 10;
        Assert.Equal(before.Customer, tenth * 10);
        var body = FormattableString.Invariant($$"""{"amountCents":{{tenth}}}""");

        var replies = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => SendAsync(hugo, "hugo", Withdrawals, body)));
        try
        {
            Assert.Equal(10, replies.Count(reply => reply.StatusCode == HttpStatusCode.Created));
            foreach (var reply in replies.Where(reply => reply.StatusCode != HttpStatusCode.Created))
            {
                await AssertProblemAsync(reply, HttpStatusCode.UnprocessableEntity, "insufficient_funds");
            }
        }
        finally
        {
            foreach (var reply in replies) reply.Dispose();
        }

        var after = await ReadLedgerAsync("hugo");
        Assert.Equal(new Balances(before.Transactions + 10, 0, before.Settlement + before.Customer), after);
        await AssertVerifiesAsync();
    }

    /// <summary>The number of transactions and the two balances that a movement can change.</summary>
    private sealed record Balances(long Transactions, long Customer, long Settlement);

    /// <summary>Reads the customer's and the settlement balance in one statement, so they belong together.</summary>
    private async Task<Balances> ReadLedgerAsync(string code)
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = database.AppConnection();
        await connection.OpenAsync(token);
        await using var query = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM ledger.transactions),
                   (SELECT a.balance FROM ledger.accounts a JOIN wallet.customers c ON c.account_id = a.id
                    WHERE c.code = @code),
                   (SELECT balance FROM ledger.accounts WHERE kind = 'settlement')
            """, connection);
        query.Parameters.AddWithValue("code", code);
        await using var row = await query.ExecuteReaderAsync(token);
        Assert.True(await row.ReadAsync(token));
        return new Balances(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2));
    }

    /// <summary>Runs the same check as the verify command, with the application role.</summary>
    private async Task AssertVerifiesAsync()
    {
        await using var connection = database.AppConnection();
        Assert.Empty(await LedgerVerifier.FindProblemsAsync(connection.ConnectionString,
            TestContext.Current.CancellationToken));
    }

    /// <summary>Gets a simulated session cookie for the named fictional actor.</summary>
    private static async Task<HttpClient> EnterCustomerAsync(WebApplicationFactory<Health> host,
        string actor)
    {
        var client = host.CreateClient(new() { BaseAddress = new Uri(Local) });
        using var session = await EnterAsync(client, actor);
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        return client;
    }

    /// <summary>
    /// Posts raw JSON as the page showing the expected actor would, with a new key. A null actor or
    /// origin, or an empty key, leaves that header out.
    /// </summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, string? expectedActor, string route,
        string body, string? key = null, string? origin = Local)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (expectedActor is not null) request.Headers.Add("Expected-Actor", expectedActor);
        if (key != "") request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
        return await browser.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>Reads the transaction identifier from the address of a created receipt.</summary>
    private static Guid Id(HttpResponseMessage response) =>
        Guid.Parse(response.Headers.Location!.OriginalString.Split('/')[^1]);

    /// <summary>Checks the receipt of a movement with the provider, which has no counterparty.</summary>
    private static async Task<JsonElement> AssertReceiptAsync(HttpResponseMessage response, string kind, string description,
        long amount, long balance)
    {
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = await ReadJsonAsync(response);
        var receipt = body.RootElement;
        Assert.Equal($"/api/v1/transactions/{receipt.GetProperty("id").GetGuid()}", response.Headers.Location?.OriginalString);
        Assert.Equal(kind, receipt.GetProperty("kind").GetString());
        Assert.Equal(description, receipt.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("counterpartyName").ValueKind);
        Assert.Equal(amount, receipt.GetProperty("entry").GetProperty("amountCents").GetInt64());
        Assert.Equal(balance, receipt.GetProperty("entry").GetProperty("balanceAfterCents").GetInt64());
        return receipt.Clone();
    }

    /// <summary>Checks the stable code returned by the production problem response.</summary>
    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        using var problem = await ReadJsonAsync(response);
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
    }
}
