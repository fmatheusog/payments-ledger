// Container probes exercise real application behavior without an extra runtime package.
using System.Text.Json;
using PaymentsLedger.Ledger;

namespace PaymentsLedger.Api;

/// <summary>Runs one-shot verification commands instead of starting another API listener.</summary>
internal static class ContainerChecks
{
    /// <summary>Requires a successful read of the seeded directory through the normal HTTP policy.</summary>
    internal static async Task<int> CheckReadyAsync()
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(4),
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:4231/api/v1/customers");
        // The published port can differ from the container port used by the probe.
        request.Headers.Host = Environment.GetEnvironmentVariable("SessionHttp__Authorities__0") ?? "127.0.0.1:4231";

        try
        {
            using var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                Console.Error.WriteLine($"Customer directory returned HTTP {(int)response.StatusCode}.");
                return 1;
            }

            using var directory = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (directory.RootElement.ValueKind == JsonValueKind.Array && directory.RootElement.GetArrayLength() > 0)
            {
                return 0;
            }

            Console.Error.WriteLine("The customer directory is empty or invalid.");
            return 1;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        {
            Console.Error.WriteLine($"Customer directory probe failed ({error.GetType().Name}).");
            return 1;
        }
    }

    /// <summary>Verifies the real calendar rule immediately before and after São Paulo midnight.</summary>
    internal static int CheckBusinessDate()
    {
        var midnight = new DateTimeOffset(2026, 10, 1, 3, 0, 0, TimeSpan.Zero);
        var before = BusinessCalendar.DateAt(midnight.AddSeconds(-1));
        var after = BusinessCalendar.DateAt(midnight);
        Console.WriteLine(FormattableString.Invariant($"Business dates: {before:yyyy-MM-dd}, {after:yyyy-MM-dd}"));
        return before == new DateOnly(2026, 9, 30) && after == new DateOnly(2026, 10, 1) ? 0 : 1;
    }
}
