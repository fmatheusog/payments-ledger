// Transfers lock two customers and provider movements lock a customer and the settlement account.
// This runs both kinds together, where a wrong lock order would show as a deadlock (ADR 0005).
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using PaymentsLedger.Database;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Checks that simultaneous deposits, withdrawals and transfers end only in expected answers.</summary>
public sealed class MixedMovementTests : IAsyncLifetime
{
    private static readonly string[] Customers = ["alba", "bento", "cora", "dante", "eva", "felix", "gabi", "hugo"];
    private readonly LedgerDatabase _database = new();

    /// <summary>Starts with its own ledger, so that the verifier sees only this workload.</summary>
    public ValueTask InitializeAsync() => _database.InitializeAsync();

    /// <summary>Removes only the isolated database of this test.</summary>
    public ValueTask DisposeAsync() => _database.DisposeAsync();

    // Each customer deposits, withdraws, pays the next one and asks for more than anyone has, all at once.
    [Fact]
    public async Task Concurrent_movements_and_transfers_end_in_201_or_insufficient_funds_and_verify_cleanly()
    {
        var token = TestContext.Current.CancellationToken;
        await using var baseHost = await StartAsync(_database);
        // Requests wait in line instead of getting 429 or 503. The small pool leaves connections for other tests.
        await using var host = baseHost.WithWebHostBuilder(builder => builder
            .UseSetting("Database:MaxPoolSize", "20")
            .UseSetting("Database:LockTimeoutMilliseconds", "15000")
            .UseSetting("Database:StatementTimeoutMilliseconds", "18000")
            .UseSetting("Transfers:MaxActive", "12")
            .UseSetting("Transfers:QueueLimit", "200")
            .UseSetting("Transfers:QueueWaitMilliseconds", "30000"));
        var browsers = new List<HttpClient>();
        try
        {
            foreach (var customer in Customers)
            {
                var browser = host.CreateClient(new() { BaseAddress = new Uri(Local) });
                browsers.Add(browser);
                using var session = await EnterAsync(browser, customer);
                Assert.Equal(HttpStatusCode.OK, session.StatusCode);
            }

            var requests = new List<Task<HttpResponseMessage>>();
            for (var round = 0; round < 3; round++)
            {
                for (var index = 0; index < Customers.Length; index++)
                {
                    var receiver = Customers[(index + 1) % Customers.Length];
                    requests.Add(SendAsync(browsers[index], Customers[index], "/api/v1/deposits", """{"amountCents":700}"""));
                    requests.Add(SendAsync(browsers[index], Customers[index], "/api/v1/withdrawals", """{"amountCents":900}"""));
                    requests.Add(SendAsync(browsers[index], Customers[index], "/api/v1/transfers",
                        $$"""{"receiverCode":"{{receiver}}","amountCents":1100,"description":"Fictional split"}"""));
                    requests.Add(SendAsync(browsers[index], Customers[index], "/api/v1/withdrawals", """{"amountCents":100000000}"""));
                }
            }

            var replies = await Task.WhenAll(requests);
            var created = 0;
            var refused = 0;
            foreach (var reply in replies)
            {
                using (reply)
                {
                    if (reply.StatusCode == HttpStatusCode.Created)
                    {
                        created++;
                        continue;
                    }

                    Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.StatusCode);
                    using var problem = await ReadJsonAsync(reply);
                    Assert.Equal("insufficient_funds", problem.RootElement.GetProperty("code").GetString());
                    refused++;
                }
            }

            // The opening balances cover every small debit, and nobody can cover the large one.
            Assert.Equal((72, 24), (created, refused));
        }
        finally
        {
            foreach (var browser in browsers) browser.Dispose();
        }

        await using var connection = _database.AppConnection();
        Assert.Empty(await LedgerVerifier.FindProblemsAsync(connection.ConnectionString, token));
    }

    /// <summary>Posts one money request as the customer's page would, with a new key.</summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, string actor, string route, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Origin", Local);
        request.Headers.Add("Expected-Actor", actor);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        return await browser.SendAsync(request, TestContext.Current.CancellationToken);
    }
}
