// Verifies a seeded, high-contention HTTP workload while PostgreSQL accepts live writes.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using PaymentsLedger.Api;
using PaymentsLedger.Database;
using PaymentsLedger.Integration;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Concurrency;

/// <summary>Checks real transfers from multiple concurrent fictional customers against an independent balance model.</summary>
public sealed class RandomTransferTests(LedgerDatabase database, ITestOutputHelper output) : IClassFixture<LedgerDatabase>
{
    private const int Seed = 20_261_001;
    private const int ClientCount = 50;
    private const int TransfersPerClient = 200;
    private const int TotalTransfers = ClientCount * TransfersPerClient;
    private const int MaxAmount = 40;
    private static readonly TimeSpan WorkloadLimit = TimeSpan.FromMinutes(5);

    // A fixed seed reproduces the intended transfers independently of PostgreSQL's scheduling order.
    [Fact]
    public async Task Ten_thousand_transfers_preserve_the_ledger_during_and_after_the_load()
    {
        output.WriteLine($"Seed {Seed}; {ClientCount} clients; {TotalTransfers} transfers.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(WorkloadLimit);
        var token = deadline.Token;

        await using var baseHost = await DemoApiFactory.StartAsync(database);
        await using var host = baseHost.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:LockTimeoutMilliseconds"] = "20000",
                ["Database:StatementTimeoutMilliseconds"] = "25000",
                ["Logging:LogLevel:Default"] = "Warning",
            })));
        await WorkloadSeed.AddCustomersAsync(database, token);

        var opening = await WorkloadSeed.ReadBalancesAsync(database, token);
        Assert.Equal(WorkloadSeed.CustomerCount, opening.Count);
        var actors = opening.Keys.Order(StringComparer.Ordinal).ToArray();
        var plans = BuildPlans(actors);
        var expected = PredictBalances(opening, plans);
        await using var settings = database.AppConnection();

        var firstReceipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = Stopwatch.StartNew();
        var writers = Task.WhenAll(plans.Select(plan =>
            RunClientAsync(host, plan, () => firstReceipt.TrySetResult(), token)));
        var snapshots = VerifyWhileWritingAsync(settings.ConnectionString, writers, firstReceipt.Task, token);
        await Task.WhenAll(writers, snapshots);
        clock.Stop();

        var checkpoint = await snapshots;
        output.WriteLine(FormattableString.Invariant(
            $"Seed {Seed}; workload and live checks {clock.Elapsed.TotalSeconds:F2} s; {checkpoint.Count} clean live snapshots; committed transfers advanced from {checkpoint.Start} to {checkpoint.End} across a verification."));
        Assert.True(checkpoint.Start > 0 && checkpoint.Start < checkpoint.End && checkpoint.End < TotalTransfers,
            $"Seed {Seed}: no live verification completed while commits were observed.");

        var receipts = (await writers).SelectMany(ids => ids).ToHashSet();
        Assert.Equal(TotalTransfers, receipts.Count);
        await AssertPersistedReceiptsAsync(database, receipts, token);

        var actual = await WorkloadSeed.ReadBalancesAsync(database, token);
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (actor, balance) in expected)
        {
            Assert.True(actual.TryGetValue(actor, out var persisted) && persisted == balance,
                $"Seed {Seed}: {actor} expected {balance} cents, found {persisted}.");
        }

        Assert.Empty(await LedgerVerifier.FindProblemsAsync(settings.ConnectionString, token));
    }

    /// <summary>Builds each request before concurrency begins, so the same RNG seed always yields the same per-client work.</summary>
    private static ClientPlan[] BuildPlans(string[] actors)
    {
        var random = new Random(Seed);
        var clients = new ClientPlan[ClientCount];
        for (var client = 0; client < clients.Length; client++)
        {
            // Fixed assignments create account contention without making the random draw depend on scheduling.
            var payer = client % actors.Length;
            var moves = new Move[TransfersPerClient];
            for (var index = 0; index < moves.Length; index++)
            {
                var receiver = random.Next(actors.Length - 1);
                if (receiver >= payer) receiver++;
                moves[index] = new Move(actors[receiver], random.NextInt64(1, MaxAmount + 1));
            }

            clients[client] = new ClientPlan(client + 1, actors[payer], moves);
        }

        return clients;
    }

    /// <summary>Predicts each account result from the request schedule, independent of any response or ledger order.</summary>
    private static Dictionary<string, long> PredictBalances(Dictionary<string, long> opening, ClientPlan[] plans)
    {
        var predicted = new Dictionary<string, long>(opening, StringComparer.Ordinal);
        foreach (var payer in plans.GroupBy(plan => plan.Actor, StringComparer.Ordinal))
        {
            // Even if every debit arrives before any credit, no valid transfer should be refused.
            Assert.True(opening[payer.Key] >= payer.Sum(plan => plan.Moves.Sum(move => move.AmountCents)),
                $"Seed {Seed}: {payer.Key} cannot cover the planned debits.");
        }

        foreach (var plan in plans)
        {
            foreach (var move in plan.Moves)
            {
                predicted[plan.Actor] -= move.AmountCents;
                predicted[move.Receiver] += move.AmountCents;
            }
        }

        return predicted;
    }

    /// <summary>Signs in once and makes each planned request through the real API without retries.</summary>
    private static async Task<Guid[]> RunClientAsync(WebApplicationFactory<Health> host, ClientPlan plan,
        Action received, CancellationToken token)
    {
        using var browser = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(DemoApiFactory.Local) });
        using var login = new HttpRequestMessage(HttpMethod.Post, DemoApiFactory.SessionPath)
        {
            Content = JsonContent.Create(new { actor = plan.Actor }),
        };
        login.Headers.Add("Origin", DemoApiFactory.Local);
        using var session = await browser.SendAsync(login, token);
        Assert.True(session.StatusCode == HttpStatusCode.OK,
            $"Seed {Seed}: client {plan.Number} ({plan.Actor}) sign-in returned {(int)session.StatusCode}.");

        var receipts = new Guid[plan.Moves.Length];
        for (var index = 0; index < receipts.Length; index++)
        {
            var move = plan.Moves[index];
            var context = $"Seed {Seed}: client {plan.Number} ({plan.Actor}), request {index + 1}";
            try
            {
                using var post = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfers")
                {
                    Content = JsonContent.Create(new
                    {
                        receiverCode = move.Receiver,
                        amountCents = move.AmountCents,
                        description = "Fictional concurrent transfer",
                    }),
                };
                post.Headers.Add("Origin", DemoApiFactory.Local);
                post.Headers.Add("Expected-Actor", plan.Actor);
                post.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                using var response = await browser.SendAsync(post, token);
                Assert.True(response.StatusCode == HttpStatusCode.Created,
                    $"{context} returned {(int)response.StatusCode}.");
                Assert.False(response.Headers.Contains("Idempotency-Replayed"), $"{context} replayed a fresh key.");
                var receipt = await response.Content.ReadFromJsonAsync<CustomerTransaction>(token);
                Assert.NotNull(receipt);
                Assert.Equal(-move.AmountCents, receipt.Entry.AmountCents);
                Assert.NotEqual(Guid.Empty, receipt.Id);
                receipts[index] = receipt.Id;
                received();
            }
            catch (Exception error)
            {
                throw new InvalidOperationException($"{context} failed.", error);
            }
        }

        return receipts;
    }

    /// <summary>Measures committed progress around a verifier snapshot on an independent connection.</summary>
    private static async Task<(int Count, long Start, long End)> VerifyWhileWritingAsync(
        string settings, Task writers, Task firstReceipt, CancellationToken token)
    {
        await Task.WhenAny(firstReceipt, writers).WaitAsync(token);
        await using var monitor = new NpgsqlConnection(settings);
        await monitor.OpenAsync(token);
        await using var count = new NpgsqlCommand("SELECT count(*) FROM ledger.transactions WHERE kind = 'transfer'", monitor);
        var samples = 0;
        long observedStart = 0;
        long observedEnd = 0;
        while (!writers.IsCompleted)
        {
            // HTTP receipts can still arrive after the last commit, so count real postings at each boundary.
            var start = (long)(await count.ExecuteScalarAsync(token))!;
            var issues = await LedgerVerifier.FindProblemsAsync(settings, token);
            var end = (long)(await count.ExecuteScalarAsync(token))!;
            Assert.True(issues.Length == 0,
                $"Seed {Seed}: live verification after {start} commits found {string.Join("; ", issues.Take(5))}.");
            samples++;
            if (observedStart == 0 && start > 0 && end > start && end < TotalTransfers)
            {
                observedStart = start;
                observedEnd = end;
            }

            await Task.WhenAny(writers, Task.Delay(TimeSpan.FromMilliseconds(100), token));
        }

        return (samples, observedStart, observedEnd);
    }

    /// <summary>Matches every HTTP receipt ID to a committed transfer with its two ledger entries.</summary>
    private static async Task AssertPersistedReceiptsAsync(LedgerDatabase database, HashSet<Guid> receipts, CancellationToken token)
    {
        await using var connection = database.AppConnection();
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT t.id, count(e.id)
            FROM ledger.transactions t
            LEFT JOIN ledger.entries e ON e.transaction_id = t.id
            WHERE t.kind = 'transfer'
            GROUP BY t.id
            """, connection);
        await using var rows = await command.ExecuteReaderAsync(token);
        var persisted = new HashSet<Guid>();
        while (await rows.ReadAsync(token))
        {
            Assert.Equal(2L, rows.GetInt64(1));
            Assert.True(persisted.Add(rows.GetGuid(0)));
        }

        Assert.True(receipts.SetEquals(persisted), $"Seed {Seed}: receipt IDs differ from the committed transfers.");
    }

    /// <summary>Identifies a fixed session and its pre-generated movements.</summary>
    private sealed record ClientPlan(int Number, string Actor, Move[] Moves);

    /// <summary>Describes a positive integer transfer to another fictional customer.</summary>
    private sealed record Move(string Receiver, long AmountCents);
}
