// Exercises statement requests with real customer cookies and persisted journal entries.
using System.Net;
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
