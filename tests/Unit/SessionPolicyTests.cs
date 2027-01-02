using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PaymentsLedger.Api;

namespace PaymentsLedger.Unit;

/// <summary>Exercises the production middleware around routes that only exist in this test host.</summary>
public sealed class SessionPolicyTests
{
    private const string Local = "http://127.0.0.1:4231";
    private const string Dev = "http://127.0.0.1:4230";

    // Protected sessions travel as a dedicated cookie whose keys are scoped to a host lifetime.
    [Fact]
    public async Task Cookie_attributes_and_ephemeral_keys_protect_the_session()
    {
        await using var host = await StartAsync();
        using var client = Client(host);
        using var login = await SendAsync(client, HttpMethod.Post, "/session/customer/alba", Local);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith($"{SessionPolicy.CookieName}=", cookie, StringComparison.Ordinal);
        Assert.Contains("; httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("; samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        var ticket = cookie.Split(';', 2)[0];

        using var allowed = await SendAsync(client, HttpMethod.Get, "/customer", cookie: ticket);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        await using var restarted = await StartAsync();
        using var restartedClient = Client(restarted);
        using var expired = await SendAsync(restartedClient, HttpMethod.Get, "/customer", cookie: ticket);
        await AssertProblemAsync(expired, HttpStatusCode.Unauthorized, "session_required");
    }

    // Each protected role must reject a valid session carrying the other role.
    [Theory]
    [InlineData("customer", "/operator")]
    [InlineData("operator", "/customer")]
    public async Task Valid_session_cannot_use_the_other_role(string role, string path)
    {
        await using var host = await StartAsync();
        using var client = Client(host);
        var cookie = await SignInAsync(client, role);

        using var denied = await SendAsync(client, HttpMethod.Get, path, cookie: cookie);
        await AssertProblemAsync(denied, HttpStatusCode.Forbidden, "role_required");
        using var permitted = await SendAsync(client, HttpMethod.Get, $"/{role}", cookie: cookie);
        Assert.Equal(HttpStatusCode.OK, permitted.StatusCode);
    }

    // Verify the Host check also applies to anonymous, read-only requests.
    [Fact]
    public async Task Unknown_host_is_refused_for_reads()
    {
        await using var host = await StartAsync();
        using var client = Client(host);
        using var denied = await SendAsync(client, HttpMethod.Get, "http://example.invalid/public");
        await AssertProblemAsync(denied, HttpStatusCode.BadRequest, "invalid_host");
    }

    // Login itself must use a known origin, and the Vite address is a development exception.
    [Theory]
    [InlineData(null)]
    [InlineData("http://example.invalid")]
    [InlineData(Dev)]
    public async Task Production_refuses_mutation_from_missing_or_unapproved_origin(string? origin)
    {
        await using var host = await StartAsync();
        using var client = Client(host);
        using var denied = await SendAsync(client, HttpMethod.Post, "/session/customer/alba", origin);
        await AssertProblemAsync(denied, HttpStatusCode.Forbidden, "invalid_origin");
    }

    [Fact]
    public async Task Development_accepts_the_Vite_origin_and_forwarded_host()
    {
        await using var host = await StartAsync(Environments.Development);
        using var client = Client(host);
        using var login = await SendAsync(client, HttpMethod.Post, $"{Dev}/session/customer/alba", Dev);
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
    }

    // A stale tab gets a session conflict even if the new session has a different role.
    [Theory]
    [InlineData("customer", null, HttpStatusCode.BadRequest, "expected_actor_required")]
    [InlineData("customer", "bento", HttpStatusCode.Conflict, "session_changed")]
    [InlineData("customer", "alba", HttpStatusCode.NoContent, null)]
    [InlineData("operator", "bento", HttpStatusCode.Conflict, "session_changed")]
    [InlineData("operator", "alba", HttpStatusCode.Forbidden, "role_required")]
    [InlineData("operator", null, HttpStatusCode.Forbidden, "role_required")]
    public async Task Actor_check_compares_the_header_to_the_authenticated_claim(
        string role, string? actor, HttpStatusCode status, string? code)
    {
        await using var host = await StartAsync();
        using var client = Client(host);
        var cookie = await SignInAsync(client, role);
        using var result = await SendAsync(client, HttpMethod.Post, "/mutation", Local, cookie, actor);
        if (code is null) Assert.Equal(status, result.StatusCode);
        else await AssertProblemAsync(result, status, code);
    }

    // The error can be correlated even when the original exception has details that must stay private.
    [Fact]
    public async Task Problem_and_structured_log_share_the_request_identifier()
    {
        var logs = new RequestLog();
        await using var host = await StartAsync(logs: logs);
        using var client = Client(host);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/fail?description=fixture-description")
        {
            Content = new StringContent("fixture-body"),
        };
        request.Headers.Add("Origin", Local);
        using var denied = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var id = await AssertProblemAsync(denied, HttpStatusCode.InternalServerError, "internal_error");
        Assert.Contains(logs.Messages, entry => entry.RequestId == id && entry.Message.Contains("500", StringComparison.Ordinal));
        Assert.All(logs.Messages, entry => Assert.DoesNotContain("fixture-", entry.Message, StringComparison.Ordinal));
    }

    /// <summary>Builds an isolated in-memory server using the real session policy.</summary>
    private static async Task<WebApplication> StartAsync(string? environment = null, RequestLog? logs = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment ?? Environments.Production });
        builder.WebHost.UseTestServer();
        if (logs is not null) builder.Logging.AddProvider(logs);
        SessionPolicy.Add(builder);
        var app = builder.Build();
        SessionPolicy.Use(app);

        app.MapGet("/public", () => TypedResults.Ok());
        app.MapPost("/json", (TestBody _) => TypedResults.NoContent());
        app.MapPost("/session/{role}/{actor}", async (string role, string actor, HttpContext context) =>
        {
            var claims = new[] { new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.NameIdentifier, actor) };
            await context.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
            return TypedResults.NoContent();
        });
        app.MapGet("/customer", () => TypedResults.Ok()).RequireAuthorization(SessionPolicy.Customer);
        app.MapGet("/operator", () => TypedResults.Ok()).RequireAuthorization(SessionPolicy.Operator);
        app.MapPost("/mutation", () => TypedResults.NoContent()).RequireAuthorization(SessionPolicy.Customer)
            .WithMetadata(new RequireExpectedActorAttribute());
        // Models an endpoint exception containing a description that must stay private.
        app.MapPost("/fail", (IResult (HttpContext _) => throw new InvalidOperationException("fixture-description")));
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    // Invalid request bodies should have the same public error in every environment.
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task Malformed_JSON_returns_an_invalid_request_problem(string environment)
    {
        await using var host = await StartAsync(environment);
        using var client = Client(host);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/json")
        {
            Content = new StringContent("{", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Origin", Local);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "invalid_request");
    }

    /// <summary>Body bound by the framework in the test route.</summary>
    private sealed record TestBody(string Value);

    /// <summary>Uses the same loopback address as a local browser instead of TestServer's default.</summary>
    private static HttpClient Client(WebApplication host)
    {
        var client = host.GetTestClient();
        client.BaseAddress = new Uri(Local);
        return client;
    }

    /// <summary>Gets the protected test session through the same cookie middleware as the application.</summary>
    private static async Task<string> SignInAsync(HttpClient client, string role)
    {
        using var response = await SendAsync(client, HttpMethod.Post, $"/session/{role}/alba", Local);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return Assert.Single(response.Headers.GetValues("Set-Cookie")).Split(';', 2)[0];
    }

    /// <summary>Sends headers explicitly to exercise the application's policy rather than browser behavior.</summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path,
        string? origin = null, string? cookie = null, string? actor = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (actor is not null) request.Headers.Add(SessionPolicy.ExpectedActor, actor);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>Asserts the shared problem response and returns its request identifier for log checks.</summary>
    private static async Task<string> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        Assert.False(problem.RootElement.TryGetProperty("detail", out _));
        var id = problem.RootElement.GetProperty("requestId").GetString();
        Assert.False(string.IsNullOrEmpty(id));
        return id;
    }

    /// <summary>Captures formatted logs and structured request identifiers for assertions.</summary>
    private sealed class RequestLog : ILoggerProvider, ILogger
    {
        internal ConcurrentQueue<(string? RequestId, string Message)> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }

        /// <summary>Stores only the message and its structured RequestId field.</summary>
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var fields = state as IEnumerable<KeyValuePair<string, object?>>;
            var id = fields?.FirstOrDefault(field => field.Key == "RequestId").Value as string;
            Messages.Enqueue((id, formatter(state, exception)));
        }
    }
}
