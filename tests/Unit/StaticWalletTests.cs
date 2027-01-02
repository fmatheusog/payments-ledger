using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace PaymentsLedger.Unit;

/// <summary>Runs the real HTTP pipeline with a test-only wallet build in the web root.</summary>
public sealed class StaticWalletTests(WebApplicationFactory<Program> api)
    : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Local = "http://127.0.0.1:4231";

    /// <summary>Serves the wallet shell and its same-origin module at their published paths.</summary>
    [Fact]
    public async Task Serves_the_wallet_page_and_its_module()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = WithWalletFiles();
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Local) });

        using var page = await client.GetAsync("/", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Contains("src=\"/assets/wallet.js\"", await page.Content.ReadAsStringAsync(cancellationToken));

        using var module = await client.GetAsync("/assets/wallet.js", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, module.StatusCode);
        Assert.Contains("javascript", module.Content.Headers.ContentType?.MediaType);
        Assert.Contains("export const walletFixture = true;", await module.Content.ReadAsStringAsync(cancellationToken));

        using var health = await client.GetAsync("/api/v1/health", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("""{"status":"ok"}""", await health.Content.ReadAsStringAsync(cancellationToken));
    }

    /// <summary>Keeps missing URLs and reserved API paths on the problem response pipeline.</summary>
    [Theory]
    [InlineData("/api")]
    [InlineData("/api/v1/missing")]
    [InlineData("/api/fixture.html")]
    [InlineData("/assets/missing.js")]
    [InlineData("/missing")]
    public async Task Returns_not_found_for_urls_without_a_public_file_or_endpoint(string path)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = WithWalletFiles();
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Local) });

        using var response = await client.GetAsync(path, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
        Assert.Equal("not_found", problem!.RootElement.GetProperty("code").GetString());
    }

    /// <summary>Applies the same host allowlist before serving the wallet page.</summary>
    [Fact]
    public async Task Rejects_an_invalid_host_for_the_wallet_page()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var host = WithWalletFiles();
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://external.invalid:4231") });

        using var response = await client.GetAsync("/", cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
        Assert.Equal("invalid_host", problem!.RootElement.GetProperty("code").GetString());
    }

    /// <summary>Points this test host at the separate fixture copied to its output directory.</summary>
    private WebApplicationFactory<Program> WithWalletFiles() =>
        api.WithWebHostBuilder(host => host.UseWebRoot(Path.Combine(AppContext.BaseDirectory, "StaticWallet")));
}
