using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using PaymentsLedger.Api;
using PaymentsLedger.Database;

namespace PaymentsLedger.Integration;

/// <summary>Runs the real API against the isolated seeded database used by a group of HTTP tests.</summary>
internal sealed class DemoApiFactory(NpgsqlConnectionStringBuilder settings) : WebApplicationFactory<Health>
{
    internal const string Local = "http://127.0.0.1:4231";
    internal const string SessionPath = "/api/v1/session";

    /// <summary>Applies the demo seed using the test database's roles before serving requests.</summary>
    internal static async Task<DemoApiFactory> StartAsync(LedgerDatabase database)
    {
        await using var connection = database.AppConnection();
        await DemoSeed.ApplyAsync(database.OwnerConnectionString, connection.ConnectionString, TestContext.Current.CancellationToken);
        return new DemoApiFactory(new NpgsqlConnectionStringBuilder(connection.ConnectionString));
    }

    /// <summary>Represents a local browser, retaining cookies between requests.</summary>
    internal static HttpClient Browser(DemoApiFactory host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Local) });

    /// <summary>Submits the public actor code with the supplied origin.</summary>
    internal static async Task<HttpResponseMessage> EnterAsync(HttpClient browser, string actor, string? origin = Local)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, SessionPath) { Content = JsonContent.Create(new { actor }) };
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await browser.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>Parses a resource or a problem response from the real routes.</summary>
    internal static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonDocument>(TestContext.Current.CancellationToken)
        ?? throw new InvalidOperationException("Expected a JSON response.");

    /// <summary>Supplies the isolated database settings on this API host only.</summary>
    protected override void ConfigureWebHost(IWebHostBuilder host) =>
        host.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LEDGER_DB_HOST"] = settings.Host,
            ["LEDGER_DB_PORT"] = settings.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["LEDGER_DB_NAME"] = settings.Database,
            ["LEDGER_APP_PASSWORD"] = settings.Password,
        }));
}
