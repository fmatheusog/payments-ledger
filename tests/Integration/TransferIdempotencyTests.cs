// Exercise idempotency through the same authenticated HTTP routes used by the wallet.
using System.Net;
using System.Text;
using Npgsql;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Checks validation, exact replay and the authenticated scope of a transfer key.</summary>
public sealed class TransferIdempotencyTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    private const string Header = "Idempotency-Key";
    private const string Replayed = "Idempotency-Replayed";
    private const string Transfer = """{"receiverCode":"bento","amountCents":10,"description":"Açúcar fictício"}""";

    // Invalid requests leave the key free for a new, valid posting.
    [Fact]
    public async Task Header_and_body_validation_run_before_the_key_is_reserved()
    {
        await using var host = await StartAsync(database);
        using var alba = await EnterCustomerAsync(host, "alba");
        var key = Guid.NewGuid().ToString("N");

        using var missing = await SendAsync(alba, "alba", Transfer, []);
        await AssertProblemAsync(missing, HttpStatusCode.BadRequest, "idempotency_key_required");
        using var tooLong = await SendAsync(alba, "alba", Transfer, [new string('a', 65)]);
        await AssertProblemAsync(tooLong, HttpStatusCode.BadRequest, "invalid_idempotency_key");
        using var repeated = await SendAsync(alba, "alba", Transfer, [key, "another-key"]);
        await AssertProblemAsync(repeated, HttpStatusCode.BadRequest, "invalid_idempotency_key");
        using var malformed = await SendAsync(alba, "alba", Transfer.Replace(":10,", ":0,", StringComparison.Ordinal), [key]);
        await AssertProblemAsync(malformed, HttpStatusCode.BadRequest, "invalid_amount");

        using var accepted = await SendAsync(alba, "alba", Transfer, [key]);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        Assert.False(accepted.Headers.Contains(Replayed));
    }

    // Equivalent JSON order produces the same fingerprint. A different amount cannot replace the receipt.
    [Fact]
    public async Task Replay_returns_original_bytes_and_location_only_to_the_original_actor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var alba = await EnterCustomerAsync(host, "alba");
        using var cora = await EnterCustomerAsync(host, "cora");
        var key = Guid.NewGuid().ToString("N");

        using var original = await SendAsync(alba, "alba", Transfer, [key]);
        Assert.Equal(HttpStatusCode.Created, original.StatusCode);
        Assert.False(original.Headers.Contains(Replayed));
        using var replay = await SendAsync(alba, "alba",
            """{ "description": "Açúcar fictício", "amountCents": 10, "receiverCode": "bento" }""", [key]);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues(Replayed)));
        Assert.Equal(original.Headers.Location, replay.Headers.Location);
        Assert.Equal(original.Content.Headers.ContentType, replay.Content.Headers.ContentType);
        Assert.Equal(await original.Content.ReadAsByteArrayAsync(cancellationToken),
            await replay.Content.ReadAsByteArrayAsync(cancellationToken));

        using var mismatch = await SendAsync(alba, "alba", Transfer.Replace(":10,", ":11,", StringComparison.Ordinal), [key]);
        await AssertProblemAsync(mismatch, HttpStatusCode.UnprocessableEntity, "idempotency_key_reused");
        Assert.False(mismatch.Headers.Contains(Replayed));
        using var stale = await SendAsync(cora, "alba", Transfer, [key]);
        await AssertProblemAsync(stale, HttpStatusCode.Conflict, "session_changed");
        using var independent = await SendAsync(cora, "cora", Transfer, [key]);
        Assert.Equal(HttpStatusCode.Created, independent.StatusCode);
        Assert.False(independent.Headers.Contains(Replayed));
        Assert.NotEqual(original.Headers.Location, independent.Headers.Location);
    }

    // A final refusal must replay byte-for-byte even once a new transfer could succeed.
    [Fact]
    public async Task Insufficient_funds_stays_final_for_the_original_key_after_a_deposit()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var dante = await EnterCustomerAsync(host, "dante");
        using var eva = await EnterCustomerAsync(host, "eva");
        using var balance = await dante.GetAsync("/api/v1/account", cancellationToken);
        using var balanceBody = await ReadJsonAsync(balance);
        var cents = balanceBody.RootElement.GetProperty("balanceCents").GetInt64() + 1;
        var body = FormattableString.Invariant($$"""{"receiverCode":"eva","amountCents":{{cents}},"description":"Fictional purchase"}""");
        var key = Guid.NewGuid().ToString("N");

        using var original = await SendAsync(dante, "dante", body, [key]);
        await AssertProblemAsync(original, HttpStatusCode.UnprocessableEntity, "insufficient_funds");
        using var funding = await SendAsync(eva, "eva",
            """{"receiverCode":"dante","amountCents":1,"description":"Fictional reimbursement"}""", [Guid.NewGuid().ToString("N")]);
        Assert.Equal(HttpStatusCode.Created, funding.StatusCode);
        using var replay = await SendAsync(dante, "dante", body, [key]);
        await AssertProblemAsync(replay, HttpStatusCode.UnprocessableEntity, "insufficient_funds");
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues(Replayed)));
        Assert.Equal(await original.Content.ReadAsByteArrayAsync(cancellationToken),
            await replay.Content.ReadAsByteArrayAsync(cancellationToken));

        using var accepted = await SendAsync(dante, "dante", body, [Guid.NewGuid().ToString("N")]);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
    }

    // A corrupt legacy reservation must fail closed and remain unchanged for diagnosis.
    [Fact]
    public async Task Incomplete_existing_reservation_is_never_reposted()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var alba = await EnterCustomerAsync(host, "alba");
        var key = Guid.NewGuid().ToString("N");
        await using var app = database.AppConnection();
        await app.OpenAsync(cancellationToken);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO api.idempotency_keys (actor, key, fingerprint) VALUES ('alba', @key, @fingerprint)
            """, app);
        insert.Parameters.AddWithValue("key", key);
        insert.Parameters.AddWithValue("fingerprint", new byte[32]);
        Assert.Equal(1, await insert.ExecuteNonQueryAsync(cancellationToken));

        await using var count = new NpgsqlCommand("SELECT count(*) FROM ledger.transactions WHERE actor = 'alba' AND kind = 'transfer'", app);
        var before = await count.ExecuteScalarAsync(cancellationToken);
        using var refusal = await SendAsync(alba, "alba", Transfer, [key]);
        Assert.Equal(before, await count.ExecuteScalarAsync(cancellationToken));
        await AssertProblemAsync(refusal, HttpStatusCode.InternalServerError, "internal_error");
        Assert.False(refusal.Headers.Contains(Replayed));
        await using var verify = new NpgsqlCommand("""
            SELECT response_status IS NULL FROM api.idempotency_keys WHERE actor = 'alba' AND key = @key
            """, app);
        verify.Parameters.AddWithValue("key", key);
        Assert.Equal(true, await verify.ExecuteScalarAsync(cancellationToken));
    }

    // Keys never expire, so a change to this hash would refuse the replay of transfers already stored. The literal
    // is the SHA-256 of {"Route":"/api/v1/transfers","ReceiverCode":"bento","AmountCents":1250,"Description":"A\u00E7\u00FAcar"},
    // the JSON that the transfer endpoint hashed before its flow was shared with deposits and withdrawals.
    [Fact]
    public async Task Transfer_fingerprint_stays_the_one_of_keys_already_stored()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(database);
        using var alba = await EnterCustomerAsync(host, "alba");
        var key = Guid.NewGuid().ToString("N");

        using var accepted = await SendAsync(alba, "alba",
            """{"receiverCode":"bento","amountCents":1250,"description":"Açúcar"}""", [key]);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);

        await using var app = database.AppConnection();
        await app.OpenAsync(cancellationToken);
        await using var query = new NpgsqlCommand(
            "SELECT encode(fingerprint, 'hex') FROM api.idempotency_keys WHERE actor = 'alba' AND key = @key", app);
        query.Parameters.AddWithValue("key", key);
        Assert.Equal("87c8ef1f8ecec71ea9361e65037afd46d147ca971d3607617a93af10dccfb063",
            await query.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Gets a simulated session cookie for the named fictional actor.</summary>
    private static async Task<HttpClient> EnterCustomerAsync(DemoApiFactory host, string actor)
    {
        var client = Browser(host);
        try
        {
            using var session = await EnterAsync(client, actor);
            Assert.Equal(HttpStatusCode.OK, session.StatusCode);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Sends raw JSON and explicit header values to test normal and invalid requests.</summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string actor, string body, string[] keys)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfers")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Origin", Local);
        request.Headers.Add("Expected-Actor", actor);
        if (keys.Length != 0) request.Headers.Add(Header, keys);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>Checks an observable refusal without assuming an identifier generated by the host.</summary>
    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        using var problem = await ReadJsonAsync(response);
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
    }
}
