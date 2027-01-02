// Sends the planned deliveries to an isolated wallet and captures only the public HTTP result.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace PaymentsLedger.Workloads;

/// <summary>Owns one private session per fictional customer for a single recording.</summary>
internal sealed class RecordingHttpRun : IDisposable
{
    private static readonly string[] ReplayedValue = ["true"];
    private readonly Dictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);

    /// <summary>Signs in each account before starting the clock or letting transfers contend.</summary>
    internal static async Task<RecordingHttpRun> SignInAsync(Uri baseAddress, RecordingScenario scenario, CancellationToken token)
    {
        if (!baseAddress.IsAbsoluteUri || baseAddress.Scheme != Uri.UriSchemeHttp || baseAddress.Host != "127.0.0.1" ||
            baseAddress.AbsolutePath != "/" || baseAddress.UserInfo.Length != 0 ||
            baseAddress.Query.Length != 0 || baseAddress.Fragment.Length != 0)
        {
            throw new ArgumentException("The recording requires an isolated IPv4 loopback wallet origin.", nameof(baseAddress));
        }

        var run = new RecordingHttpRun();
        try
        {
            foreach (var account in scenario.Accounts)
            {
                // Sharing a cookie jar would allow a later sign-in to replace another actor's session.
                var transport = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
                var client = new HttpClient(transport)
                {
                    BaseAddress = baseAddress,
                    Timeout = TimeSpan.FromSeconds(80),
                    MaxResponseContentBufferSize = 64 * 1024,
                };
                if (!run._clients.TryAdd(account.Code, client))
                {
                    client.Dispose();
                    throw new InvalidOperationException($"The recording contains duplicate account {account.Code}.");
                }

                using var request = CreatePost(client, "/api/v1/session", new { actor = account.Code });
                using var response = await client.SendAsync(request, token);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    throw new InvalidOperationException($"Sign-in for {account.Code} returned HTTP {(int)response.StatusCode}.");
                }

                var session = await response.Content.ReadFromJsonAsync<SessionReply>(token);
                if (session?.Actor != account.Code || session.Role != "customer" || session.Name != account.Name ||
                    transport.CookieContainer.GetCookies(new Uri(baseAddress, "/api/v1/transfers")).Count == 0)
                {
                    throw new InvalidOperationException($"Sign-in did not establish the planned customer session for {account.Code}.");
                }
            }

            return run;
        }
        catch
        {
            run.Dispose();
            throw;
        }
    }

    /// <summary>Queues one task per delivery behind the same gate so the requests can reach the server together.</summary>
    internal Task<RecordedDelivery[]> SendAsync(RecordingScenario scenario, Task startSignal, Stopwatch clock, CancellationToken token) =>
        Task.WhenAll(scenario.Deliveries.Select(delivery => CaptureAsync(delivery, startSignal, clock, token)));

    /// <summary>Converts the shared monotonic clock to recording units without floating-point rounding.</summary>
    internal static long ElapsedMicroseconds(Stopwatch clock) => clock.Elapsed.Ticks / TimeSpan.TicksPerMicrosecond;

    /// <summary>Discards session cookies by disposing their owning HTTP clients.</summary>
    public void Dispose()
    {
        foreach (var client in _clients.Values) client.Dispose();
        _clients.Clear();
    }

    /// <summary>Records the actual status, replay marker, location and public JSON after one POST.</summary>
    private async Task<RecordedDelivery> CaptureAsync(RecordingDelivery delivery, Task startSignal, Stopwatch clock,
        CancellationToken token)
    {
        var client = _clients[delivery.Actor];
        using var request = CreatePost(client, "/api/v1/transfers", delivery.Body);
        request.Headers.Add("Expected-Actor", delivery.Actor);
        request.Headers.Add("Idempotency-Key", delivery.Key);
        await startSignal.WaitAsync(token);

        var started = ElapsedMicroseconds(clock);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, token);
        // Capturing after the buffered send includes the time to receive the entire answer, not just its headers.
        var ended = ElapsedMicroseconds(clock);

        var replayed = response.Headers.TryGetValues("Idempotency-Replayed", out var marker);
        if (replayed && !marker!.SequenceEqual(ReplayedValue, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Delivery {delivery.Number} returned an invalid replay marker.");
        }

        // Preserve the full UTF-8 answer through JsonElement. Reject transport bytes the parser would discard
        // so equality with the stored raw JSON also establishes equality with the actual HTTP body.
        var bytes = await response.Content.ReadAsByteArrayAsync(token);
        using var answer = JsonDocument.Parse(bytes);
        if (!bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(answer.RootElement.GetRawText())))
        {
            throw new InvalidDataException($"Delivery {delivery.Number} returned bytes outside its UTF-8 JSON answer.");
        }

        return new RecordedDelivery(delivery.Number, delivery.Actor, delivery.Key, delivery.Body, started, ended,
            (int)response.StatusCode, replayed, response.Headers.Location?.OriginalString, answer.RootElement.Clone());
    }

    /// <summary>Builds a same-origin POST with a body that refuses any second transport serialization.</summary>
    private static HttpRequestMessage CreatePost<T>(HttpClient client, string path, T body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new SingleDeliveryContent(JsonSerializer.SerializeToUtf8Bytes(body, JsonSerializerOptions.Web)),
        };
        request.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        request.Headers.ExpectContinue = false;
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return request;
    }

    /// <summary>Checks the public sign-in view without retaining or recording response headers.</summary>
    private sealed record SessionReply(string Actor, string Name, string Role);

    /// <summary>Fails the capture if the transport ever tries to send the same POST body again.</summary>
    private sealed class SingleDeliveryContent(byte[] payload) : HttpContent
    {
        private int _writes;

        /// <summary>Writes the JSON request body at most once.</summary>
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        /// <summary>Rejects a second write attempt before any bytes can reach the API again.</summary>
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _writes, 1) != 0)
            {
                throw new InvalidOperationException("The recording cannot resend a POST.");
            }

            return stream.WriteAsync(payload, cancellationToken).AsTask();
        }

        /// <summary>Lets HTTP send the known JSON length without serializing the body into a temporary buffer.</summary>
        protected override bool TryComputeLength(out long length)
        {
            length = payload.LongLength;
            return true;
        }
    }
}
