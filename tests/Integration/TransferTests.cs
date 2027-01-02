using System.Net;
using System.Text;
using System.Text.Json;
using Npgsql;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Exercises transfer posting and the customer transaction projection against real PostgreSQL.</summary>
public sealed class TransferTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    private const string TransfersPath = "/api/v1/transfers";
    private const string TransactionsPath = "/api/v1/transactions";
    private static readonly string[] TransactionFields = ["businessDate", "counterpartyName", "createdAt", "description", "entry", "id", "kind"];
    private static readonly string[] EntryFields = ["amountCents", "balanceAfterCents", "id"];

    // Both participants get one entry with their own running balance, while a third customer gets the usual 404.
    [Fact]
    public async Task Transfer_posts_as_the_session_customer_and_exposes_only_each_participants_entry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var payer = Browser(host);
        using var receiver = Browser(host);
        using var other = Browser(host);
        using var payerSession = await EnterAsync(payer, "alba");
        using var receiverSession = await EnterAsync(receiver, "bento");
        using var otherSession = await EnterAsync(other, "cora");
        Assert.Equal(HttpStatusCode.OK, payerSession.StatusCode);
        Assert.Equal(HttpStatusCode.OK, receiverSession.StatusCode);
        Assert.Equal(HttpStatusCode.OK, otherSession.StatusCode);

        using var posted = await SendAsync(payer, "alba", """
            {"receiverCode":"bento","amountCents":1250,"description":"Shared lunch","actor":"cora","payerAccountId":"4a20f1ac-7948-4e18-812c-a1f9671dde0b"}
            """);
        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);
        using var created = await ReadJsonAsync(posted);
        var id = created.RootElement.GetProperty("id").GetGuid();
        Assert.Equal($"{TransactionsPath}/{id}", posted.Headers.Location?.OriginalString);
        Assert.Equal("transfer", created.RootElement.GetProperty("kind").GetString());
        Assert.Equal("Shared lunch", created.RootElement.GetProperty("description").GetString());
        AssertEntry(created.RootElement, "Bento Ipê", -1250, 48_750);

        using var payerView = await payer.GetAsync(posted.Headers.Location, cancellationToken);
        using var payerJson = await ReadJsonAsync(payerView);
        Assert.Equal(HttpStatusCode.OK, payerView.StatusCode);
        Assert.True(JsonElement.DeepEquals(created.RootElement, payerJson.RootElement));

        using var receiverView = await receiver.GetAsync(posted.Headers.Location, cancellationToken);
        using var receiverJson = await ReadJsonAsync(receiverView);
        Assert.Equal(HttpStatusCode.OK, receiverView.StatusCode);
        AssertEntry(receiverJson.RootElement, "Alba da Nuvem", 1250, 43_250);

        using var outside = await other.GetAsync(posted.Headers.Location, cancellationToken);
        using var missing = await other.GetAsync($"{TransactionsPath}/{Guid.Empty}", cancellationToken);
        using var outsideBody = await ReadJsonAsync(outside);
        using var missingBody = await ReadJsonAsync(missing);
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        Assert.Equal(outside.StatusCode, missing.StatusCode);
        Assert.Equal("not_found", outsideBody.RootElement.GetProperty("code").GetString());
        Assert.Equal(ProblemFields(outsideBody), ProblemFields(missingBody));

        using var operatorSession = await EnterAsync(other, "operator");
        Assert.Equal(HttpStatusCode.OK, operatorSession.StatusCode);
        using var operatorView = await other.GetAsync(posted.Headers.Location, cancellationToken);
        await AssertProblemAsync(operatorView, HttpStatusCode.Forbidden, "role_required");

        using var anonymous = Browser(host);
        using var anonymousView = await anonymous.GetAsync(posted.Headers.Location, cancellationToken);
        await AssertProblemAsync(anonymousView, HttpStatusCode.Unauthorized, "session_required");

        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var query = new NpgsqlCommand("SELECT actor FROM ledger.transactions WHERE id = @id", connection);
        query.Parameters.AddWithValue("id", id);
        Assert.Equal("alba", await query.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Compares the public problem fields apart from the per-request diagnostic identifier.</summary>
    private static string[] ProblemFields(JsonDocument problem) => problem.RootElement.EnumerateObject()
        .Where(property => property.Name != "requestId").Select(property => property.ToString()).ToArray();

    // All refusals return their public code and leave the number of ledger transfers unchanged.
    [Theory]
    [InlineData("alba", "alba", "alba", "1", "Lunch", 422, "self_transfer")]
    [InlineData("alba", "alba", "operator", "1", "Lunch", 404, "unknown_receiver")]
    [InlineData("alba", "alba", "missing-customer", "1", "Lunch", 404, "unknown_receiver")]
    [InlineData("alba", "alba", "bento", "100000000", "Lunch", 422, "insufficient_funds")]
    [InlineData("alba", "alba", "bento", "100000001", "Lunch", 400, "invalid_amount")]
    [InlineData("alba", "alba", "bento", "0", "Lunch", 400, "invalid_amount")]
    [InlineData("alba", "alba", "bento", "1.5", "Lunch", 400, "invalid_request")]
    [InlineData("alba", "alba", "bento", "\"1\"", "Lunch", 400, "invalid_request")]
    [InlineData("alba", "alba", "", "1", "Lunch", 400, "invalid_receiver")]
    [InlineData("alba", "alba", "bento", "1", "  ", 400, "invalid_description")]
    [InlineData("alba", "alba", "bento", "1", "Lunch\0", 400, "invalid_description")]
    [InlineData("alba", null, "bento", "1", "Lunch", 400, "expected_actor_required")]
    [InlineData("alba", "bento", "bento", "1", "Lunch", 409, "session_changed")]
    [InlineData("operator", "operator", "bento", "1", "Lunch", 403, "role_required")]
    [InlineData(null, null, "bento", "1", "Lunch", 401, "session_required")]
    public async Task Transfer_refusals_leave_the_ledger_untouched(string? actor, string? expectedActor, string receiver,
        string amount, string description, int status, string code)
    {
        await using var host = await StartAsync(database);
        using var browser = Browser(host);
        if (actor is not null)
        {
            using var session = await EnterAsync(browser, actor);
            Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        }

        var before = await CountTransfersAsync();
        using var refused = await SendAsync(browser, expectedActor,
            $$"""{"receiverCode":{{JsonSerializer.Serialize(receiver)}},"amountCents":{{amount}},"description":{{JsonSerializer.Serialize(description)}}}""");
        await AssertProblemAsync(refused, (HttpStatusCode)status, code);
        Assert.Equal(before, await CountTransfersAsync());
    }

    // A valid session and amount still require a same-site browser origin before money moves.
    [Theory]
    [InlineData(null)]
    [InlineData("https://outside.example")]
    public async Task Missing_or_unapproved_origin_leaves_the_ledger_untouched(string? origin)
    {
        await using var host = await StartAsync(database);
        using var browser = Browser(host);
        using var session = await EnterAsync(browser, "alba");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);

        var before = await CountTransfersAsync();
        using var refused = await SendAsync(browser, "alba",
            """{"receiverCode":"bento","amountCents":1,"description":"Lunch"}""", origin);
        await AssertProblemAsync(refused, HttpStatusCode.Forbidden, "invalid_origin");
        Assert.Equal(before, await CountTransfersAsync());
    }

    // The statement opens this read, so a blocked table has to answer like the list does: busy and retryable, not 500.
    [Fact]
    public async Task A_blocked_transaction_read_returns_database_busy()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var browser = Browser(host);
        using var session = await EnterAsync(browser, "alba");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);

        // Only the owner may lock the whole table; the lock is released when the transaction is disposed.
        await using var owner = new NpgsqlConnection(database.OwnerConnectionString);
        await owner.OpenAsync(cancellationToken);
        await using var transaction = await owner.BeginTransactionAsync(cancellationToken);
        await using var block = new NpgsqlCommand("LOCK TABLE ledger.transactions IN ACCESS EXCLUSIVE MODE", owner, transaction);
        await block.ExecuteNonQueryAsync(cancellationToken);

        using var busy = await browser.GetAsync($"{TransactionsPath}/{Guid.NewGuid()}", cancellationToken);
        await AssertProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "database_busy");
        Assert.Equal(TimeSpan.FromSeconds(2), busy.Headers.RetryAfter?.Delta);
    }

    /// <summary>Confirms the complete wire projection, including the absence of extra balances and account identifiers.</summary>
    private static void AssertEntry(JsonElement transaction, string counterparty, long amount, long balance)
    {
        Assert.Equal(TransactionFields,
            transaction.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(counterparty, transaction.GetProperty("counterpartyName").GetString());
        var entry = transaction.GetProperty("entry");
        Assert.Equal(EntryFields,
            entry.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(amount, entry.GetProperty("amountCents").GetInt64());
        Assert.Equal(balance, entry.GetProperty("balanceAfterCents").GetInt64());
    }

    /// <summary>Posts a raw JSON body so the tests can exercise binding and application validation.</summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, string? expectedActor, string body,
        string? origin = Local)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TransfersPath)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (expectedActor is not null) request.Headers.Add("Expected-Actor", expectedActor);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await browser.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>Checks the stable code returned by the production problem response.</summary>
    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        using var problem = await ReadJsonAsync(response);
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
    }

    /// <summary>Counts persisted transfers without depending on the order in which the tests run.</summary>
    private async Task<long> CountTransfersAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = database.AppConnection();
        await connection.OpenAsync(cancellationToken);
        await using var query = new NpgsqlCommand("SELECT count(*) FROM ledger.transactions WHERE kind = 'transfer'", connection);
        return Assert.IsType<long>(await query.ExecuteScalarAsync(cancellationToken));
    }
}
