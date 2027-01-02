using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;
using PaymentsLedger.Api;
using PaymentsLedger.Database;

namespace PaymentsLedger.Integration;

/// <summary>Exercises the real session routes against a disposable copy of the seeded wallet.</summary>
public sealed class DemoSessionTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    private const string Local = "http://127.0.0.1:4231";
    private const string SessionPath = "/api/v1/session";

    // The recipient picker exposes only names and public codes without requiring a session.
    [Fact]
    public async Task Customers_lists_only_the_public_fields()
    {
        await using var host = await StartAsync();
        using var browser = Browser(host);
        using var response = await browser.GetAsync("/api/v1/customers", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await ReadJsonAsync(response);
        var choices = body.RootElement.EnumerateArray().ToArray();
        Assert.Equal(8, choices.Length);
        Assert.Contains(choices, choice => choice.GetProperty("code").GetString() == "alba");
        Assert.All(choices, choice =>
        {
            Assert.Equal(2, choice.EnumerateObject().Count());
            Assert.False(string.IsNullOrWhiteSpace(choice.GetProperty("name").GetString()));
        });
    }

    // The cookie carries the server's role and, for a customer, the account resolved from the directory.
    [Theory]
    [InlineData("alba", "customer", "Alba da Nuvem")]
    [InlineData("operator", "operator", "Operator")]
    public async Task Enter_creates_a_session_for_the_selected_fixture(string actor, string role, string name)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync();
        using var browser = Browser(host);
        using var entered = await EnterAsync(browser, actor, Local);
        Assert.Equal(HttpStatusCode.OK, entered.StatusCode);
        using var body = await ReadJsonAsync(entered);
        Assert.Equal(actor, body.RootElement.GetProperty("actor").GetString());
        Assert.Equal(name, body.RootElement.GetProperty("name").GetString());
        Assert.Equal(role, body.RootElement.GetProperty("role").GetString());
        Assert.Equal(3, body.RootElement.EnumerateObject().Count());

        var cookie = SetCookieHeaderValue.Parse(Assert.Single(entered.Headers.GetValues("Set-Cookie")));
        var scheme = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var ticket = scheme.TicketDataFormat.Unprotect(cookie.Value.Value!);
        Assert.NotNull(ticket);
        Assert.True(ticket.Principal.IsInRole(role));
        var account = ticket.Principal.FindFirstValue(DemoSessionEndpoints.AccountClaim);
        if (role == "operator")
        {
            Assert.Null(account);
        }
        else
        {
            await using var app = database.AppConnection();
            await app.OpenAsync(cancellationToken);
            await using var lookup = new NpgsqlCommand("SELECT account_id FROM wallet.customers WHERE code = @code", app);
            lookup.Parameters.AddWithValue("code", actor);
            Assert.Equal(Assert.IsType<Guid>(await lookup.ExecuteScalarAsync(cancellationToken)).ToString(), account);
        }
    }

    // Unknown choices and requests lacking a trusted origin must not establish a cookie.
    [Theory]
    [InlineData("that-customer-is-absent", Local, HttpStatusCode.NotFound, "unknown_actor")]
    [InlineData("", Local, HttpStatusCode.BadRequest, "invalid_actor")]
    [InlineData("alba", null, HttpStatusCode.Forbidden, "invalid_origin")]
    public async Task Invalid_choices_or_origins_do_not_create_sessions(string actor, string? origin, HttpStatusCode status, string code)
    {
        await using var host = await StartAsync();
        using var browser = Browser(host);
        using var denied = await EnterAsync(browser, actor, origin);
        Assert.Equal(status, denied.StatusCode);
        Assert.False(denied.Headers.Contains("Set-Cookie"));
        using var problem = await ReadJsonAsync(denied);
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        Assert.True(problem.RootElement.TryGetProperty("requestId", out _));
    }

    // An outdated tab can recover the current actor, and browser sign-out clears that session.
    [Fact]
    public async Task Changing_actor_allows_recovery_without_the_stale_header_and_logout_clears_the_cookie()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = await StartAsync();
        using var browser = Browser(host);
        using var customer = await EnterAsync(browser, "alba", Local);
        using var staff = await EnterAsync(browser, "operator", Local);
        Assert.Equal(HttpStatusCode.OK, customer.StatusCode);
        Assert.Equal(HttpStatusCode.OK, staff.StatusCode);

        using var outdated = new HttpRequestMessage(HttpMethod.Get, SessionPath);
        outdated.Headers.Add("Expected-Actor", "alba");
        using var denied = await browser.SendAsync(outdated, cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        using var problem = await ReadJsonAsync(denied);
        Assert.Equal("session_changed", problem.RootElement.GetProperty("code").GetString());

        using var recovered = await browser.GetAsync(SessionPath, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.True(recovered.Headers.CacheControl?.NoStore);
        using var body = await ReadJsonAsync(recovered);
        Assert.Equal("operator", body.RootElement.GetProperty("actor").GetString());

        using var exit = new HttpRequestMessage(HttpMethod.Delete, SessionPath);
        exit.Headers.Add("Origin", Local);
        using var exited = await browser.SendAsync(exit, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, exited.StatusCode);
        var cleared = SetCookieHeaderValue.Parse(Assert.Single(exited.Headers.GetValues("Set-Cookie")));
        Assert.Equal(0, cleared.Value.Length);
        Assert.True(cleared.Expires < DateTimeOffset.UtcNow);
        using var after = await browser.GetAsync(SessionPath, cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    /// <summary>Runs the real API with connection settings that point only at this test database.</summary>
    private async Task<WebApplicationFactory<CustomerDirectory>> StartAsync()
    {
        await using var connection = database.AppConnection();
        await DemoSeed.ApplyAsync(database.OwnerConnectionString, connection.ConnectionString, TestContext.Current.CancellationToken);
        return new SessionFactory(new NpgsqlConnectionStringBuilder(connection.ConnectionString));
    }

    /// <summary>Represents a local browser, retaining cookies between requests.</summary>
    private static HttpClient Browser(WebApplicationFactory<CustomerDirectory> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Local) });

    /// <summary>Submits the public actor code with the supplied origin.</summary>
    private static async Task<HttpResponseMessage> EnterAsync(HttpClient browser, string actor, string? origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, SessionPath) { Content = JsonContent.Create(new { actor }) };
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await browser.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>Parses either an actor view or a problem response from the real routes.</summary>
    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonDocument>(TestContext.Current.CancellationToken)
        ?? throw new InvalidOperationException("Expected a JSON response.");

    /// <summary>Supplies the test database settings on this API host only.</summary>
    private sealed class SessionFactory(NpgsqlConnectionStringBuilder settings) : WebApplicationFactory<CustomerDirectory>
    {
        protected override void ConfigureWebHost(IWebHostBuilder host) =>
            host.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LEDGER_DB_HOST"] = settings.Host,
                ["LEDGER_DB_PORT"] = settings.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["LEDGER_DB_NAME"] = settings.Database,
                ["LEDGER_APP_PASSWORD"] = settings.Password,
            }));
    }
}
