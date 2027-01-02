// Exercises statement requests with real customer cookies and persisted journal entries.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Verifies that the API returns only the active customer's statement and rejects invalid cursors.</summary>
public sealed class AccountStatementTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    private const string StatementPath = "/api/v1/account/entries";

    // The alternate actor query is untrusted; the customer gets only their persisted opening entry.
    [Fact]
    public async Task Statement_returns_the_opening_entry_for_the_authenticated_account()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var browser = Browser(host);
        using var session = await EnterAsync(browser, "alba");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);

        using var response = await browser.GetAsync(StatementPath + "?actor=bento", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = await ReadJsonAsync(response);
        var line = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("deposit", line.GetProperty("kind").GetString());
        Assert.Equal(50_000L, line.GetProperty("entry").GetProperty("amountCents").GetInt64());
        Assert.Equal(50_000L, line.GetProperty("entry").GetProperty("balanceAfterCents").GetInt64());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("nextCursor").ValueKind);

        // The numeric range, rather than the number of leading zeroes, defines a valid cursor.
        using var pastFirst = await browser.GetAsync(StatementPath + "?cursor=00000000000000000001", token);
        Assert.Equal(HttpStatusCode.OK, pastFirst.StatusCode);
        using var empty = await ReadJsonAsync(pastFirst);
        Assert.Empty(empty.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, empty.RootElement.GetProperty("nextCursor").ValueKind);
    }

    // A posting between two requests must neither repeat nor hide an older line. Twenty-five lines force a page boundary.
    [Fact]
    public async Task Statement_pages_stay_stable_when_a_new_transfer_arrives_between_them()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var payer = Browser(host);
        using var session = await EnterAsync(payer, "cora");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        for (var transfer = 0; transfer < 24; transfer++) await TransferAsync(payer, "cora", "dante", 100);

        using var firstResponse = await payer.GetAsync(StatementPath, token);
        using var first = await ReadJsonAsync(firstResponse);
        var firstLines = first.RootElement.GetProperty("items").EnumerateArray().ToArray();
        var cursor = first.RootElement.GetProperty("nextCursor").GetString();
        Assert.Equal(20, firstLines.Length);
        Assert.Equal(EntryId(firstLines[^1]).ToString(System.Globalization.CultureInfo.InvariantCulture), cursor);

        await TransferAsync(payer, "cora", "dante", 100);
        using var secondResponse = await payer.GetAsync($"{StatementPath}?cursor={cursor}", token);
        using var second = await ReadJsonAsync(secondResponse);
        var secondLines = second.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(JsonValueKind.Null, second.RootElement.GetProperty("nextCursor").ValueKind);

        // The 25 lines that existed on the first read appear exactly once, newest first, down to the opening deposit.
        var all = firstLines.Concat(secondLines).ToArray();
        Assert.Equal(25, all.Length);
        var ids = all.Select(EntryId).ToArray();
        Assert.Equal(ids.Distinct().OrderDescending(), ids);
        Assert.Equal(Enumerable.Range(0, 25).Select(index => 62_600L + index * 100L),
            all.Select(line => line.GetProperty("entry").GetProperty("balanceAfterCents").GetInt64()));
        Assert.Equal("deposit", all[^1].GetProperty("kind").GetString());
        Assert.Equal("Dante do Vale", all[0].GetProperty("counterpartyName").GetString());
    }

    // Each side of a transfer sees its own signed amount, and another account's cursor never widens what a session reads.
    [Fact]
    public async Task Statement_keeps_customer_histories_apart()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var payer = Browser(host);
        using var receiver = Browser(host);
        using var outsider = Browser(host);
        using var payerSession = await EnterAsync(payer, "eva");
        using var receiverSession = await EnterAsync(receiver, "felix");
        using var outsiderSession = await EnterAsync(outsider, "gabi");
        await TransferAsync(payer, "eva", "felix", 700);

        using var receivedResponse = await receiver.GetAsync(StatementPath, token);
        using var received = await ReadJsonAsync(receivedResponse);
        var incoming = received.RootElement.GetProperty("items")[0];
        Assert.Equal(700L, incoming.GetProperty("entry").GetProperty("amountCents").GetInt64());
        Assert.Equal(28_700L, incoming.GetProperty("entry").GetProperty("balanceAfterCents").GetInt64());
        Assert.Equal("Eva Estelar", incoming.GetProperty("counterpartyName").GetString());

        // A cursor above every existing entry still returns only the signed-in customer's lines.
        using var foreignResponse = await outsider.GetAsync($"{StatementPath}?cursor={EntryId(incoming) + 1}", token);
        using var foreign = await ReadJsonAsync(foreignResponse);
        var own = Assert.Single(foreign.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(36_000L, own.GetProperty("entry").GetProperty("balanceAfterCents").GetInt64());

        // A tab that still believes it belongs to another customer is told the session changed.
        using var stale = new HttpRequestMessage(HttpMethod.Get, StatementPath);
        stale.Headers.Add("Expected-Actor", "eva");
        using var refused = await outsider.SendAsync(stale, token);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        using var problem = await ReadJsonAsync(refused);
        Assert.Equal("session_changed", problem.RootElement.GetProperty("code").GetString());
    }

    /// <summary>Reads the journal entry identifier that orders a statement line.</summary>
    private static long EntryId(JsonElement line) => line.GetProperty("entry").GetProperty("id").GetInt64();

    /// <summary>Posts one real transfer through the public route, with its own idempotency key.</summary>
    private static async Task TransferAsync(HttpClient browser, string payer, string receiver, long amountCents)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfers")
        {
            Content = JsonContent.Create(new { receiverCode = receiver, amountCents, description = "Statement line" }),
        };
        request.Headers.Add("Origin", Local);
        request.Headers.Add("Expected-Actor", payer);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await browser.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // A cursor changes the scan boundary only. Authentication must still happen before reading the ledger.
    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized, "session_required")]
    [InlineData("operator", HttpStatusCode.Forbidden, "role_required")]
    public async Task Statement_requires_a_customer_session(string? actor, HttpStatusCode status, string code)
    {
        await using var host = await StartAsync(database);
        using var browser = Browser(host);
        if (actor is not null)
        {
            using var session = await EnterAsync(browser, actor);
            Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        }

        using var response = await browser.GetAsync(StatementPath + "?cursor=1", TestContext.Current.CancellationToken);
        Assert.Equal(status, response.StatusCode);
        using var body = await ReadJsonAsync(response);
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        Assert.False(body.RootElement.TryGetProperty("items", out _));
    }

    // A supplied cursor must be exactly one positive signed-64-bit decimal value.
    [Fact]
    public async Task Statement_rejects_blank_repeated_and_out_of_range_cursors()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var browser = Browser(host);
        using var session = await EnterAsync(browser, "alba");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);

        foreach (var query in new[] { "cursor=", "cursor=1&cursor=2", "cursor=0", "cursor=%2B1",
                     "cursor=1%00", "cursor=9223372036854775808" })
        {
            using var response = await browser.GetAsync(StatementPath + "?" + query, token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var body = await ReadJsonAsync(response);
            Assert.Equal("invalid_cursor", body.RootElement.GetProperty("code").GetString());
        }
    }
}
