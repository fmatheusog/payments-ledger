using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace PaymentsLedger.Unit;

/// <summary>
/// The health check is a contract with who waits for the API: the page, Docker and CI.
/// The test uses the real pipeline of the application, in memory.
/// </summary>
public sealed class HealthTests(WebApplicationFactory<Program> api)
    : IClassFixture<WebApplicationFactory<Program>>
{
    // The address and the format are compared as text on purpose. A rename in C# would
    // still compile, and would only break whoever is on the other side.
    [Fact]
    public async Task Answers_at_the_documented_address()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        using var client = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://127.0.0.1:4231") });
        using var response = await client.GetAsync("/api/v1/health", cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"status":"ok"}""", await response.Content.ReadAsStringAsync(cancellationToken));
    }
}
