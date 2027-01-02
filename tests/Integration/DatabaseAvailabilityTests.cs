// Simulates an unavailable PostgreSQL endpoint without using the development database.
using System.Net;
using System.Net.Sockets;
using Npgsql;
using static PaymentsLedger.Integration.DemoApiFactory;

namespace PaymentsLedger.Integration;

/// <summary>Separates process liveness and operator access from wallet database availability.</summary>
public sealed class DatabaseAvailabilityTests
{
    // Bind an ephemeral loopback port without listening, so all database connections are refused.
    [Fact]
    public async Task Unavailable_directory_and_customer_sign_in_return_503_while_the_host_stays_live()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var offline = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        offline.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = Assert.IsType<IPEndPoint>(offline.LocalEndPoint);

        await using var host = new DemoApiFactory(new NpgsqlConnectionStringBuilder
        {
            Host = IPAddress.Loopback.ToString(),
            Port = endpoint.Port,
            Database = "offline_fixture",
            Password = "offline-fixture",
        });
        using var browser = Browser(host);

        using var directory = await browser.GetAsync("/api/v1/customers", cancellationToken);
        await AssertUnavailableAsync(directory);
        using var customer = await EnterAsync(browser, "alba");
        await AssertUnavailableAsync(customer);

        using var health = await browser.GetAsync("/api/v1/health", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var healthDocument = await ReadJsonAsync(health);
        Assert.Equal("ok", healthDocument.RootElement.GetProperty("status").GetString());

        using var operatorSession = await EnterAsync(browser, "operator");
        Assert.Equal(HttpStatusCode.OK, operatorSession.StatusCode);
        using var session = await ReadJsonAsync(operatorSession);
        Assert.Equal("operator", session.RootElement.GetProperty("role").GetString());
    }

    /// <summary>Verifies the public outage problem contains no provider diagnostics.</summary>
    private static async Task AssertUnavailableAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = await ReadJsonAsync(response);
        Assert.Equal("database_unavailable", body.RootElement.GetProperty("code").GetString());
        Assert.False(body.RootElement.TryGetProperty("detail", out _));
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("requestId").GetString()));
    }
}
