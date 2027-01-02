// Captures the real API responses and committed ledger facts from one disposable run.
using System.Diagnostics;
using Npgsql;

namespace PaymentsLedger.Workloads;

/// <summary>Coordinates the held database locks and concurrent HTTP deliveries for the demo recorder.</summary>
internal static class RecordingCapture
{
    /// <summary>Returns a validated run only when all 200 requests were observed overlapping.</summary>
    internal static async Task<TransferRecording> RunAsync(
        string checkout, string commit, int appPort, int dbPort, CancellationToken token)
    {
        var stack = await RecordingStack.StartAsync(checkout, appPort, dbPort, token);
        Exception? captureFailure = null;
        try
        {
            return await CaptureAsync(stack, commit, token);
        }
        catch (Exception error)
        {
            captureFailure = error;
            throw;
        }
        finally
        {
            try
            {
                await stack.DisposeAsync();
            }
            catch (Exception cleanupFailure) when (captureFailure is not null)
            {
                Console.Error.WriteLine($"Recording also failed to remove its isolated stack ({cleanupFailure.GetType().Name}).");
            }
        }
    }

    /// <summary>Dispatches HTTP deliveries behind the database gate and verifies the committed observations.</summary>
    private static async Task<TransferRecording> CaptureAsync(RecordingStack stack, string commit, CancellationToken token)
    {
        var scenario = RecordingScenario.Create();
        await RecordingDatabase.SeedExtrasAsync(scenario, stack, token);
        await using var monitor = new NpgsqlConnection(stack.ApplicationConnectionString);
        await monitor.OpenAsync(token);
        var opening = await RecordingDatabase.ReadBalancesAsync(monitor, token);
        if (opening.Count != scenario.Accounts.Count || scenario.Accounts.Any(account =>
            !opening.TryGetValue(account.Code, out var actual) ||
            actual.Name != account.Name || actual.Balance != account.OpeningCents))
        {
            throw new InvalidOperationException("The recording database does not have the expected fictional directory and opening balances.");
        }

        using var http = await RecordingHttpRun.SignInAsync(stack.BaseAddress, scenario, token);
        await using var lockConnection = new NpgsqlConnection(stack.ApplicationConnectionString);
        await lockConnection.OpenAsync(token);
        await using var holder = await lockConnection.BeginTransactionAsync(token);
        await RecordingDatabase.HoldAccountsAsync(holder, scenario.Accounts.Select(account => account.Code).ToArray(), token);

        var capturedAt = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        using var requests = CancellationTokenSource.CreateLinkedTokenSource(token);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = http.SendAsync(scenario, start.Task, clock, requests.Token);
        start.SetResult();

        (int Posting, int Duplicate) overlap;
        long release;
        RecordedDelivery[] deliveries;
        try
        {
            overlap = await RecordingDatabase.ObserveWaitersAsync(monitor, token);
            release = RecordingHttpRun.ElapsedMicroseconds(clock);
            await holder.RollbackAsync(token);
            deliveries = await pending;
        }
        catch
        {
            // Abort outstanding HTTP work before tearing down its disposable database.
            await requests.CancelAsync();
            try
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (Exception cleanupError)
            {
                Console.Error.WriteLine($"Recording request cleanup ended with {cleanupError.GetType().Name}.");
            }

            throw;
        }

        var ending = await RecordingDatabase.ReadBalancesAsync(monitor, token);
        var accounts = scenario.Accounts.Select(account => new RecordedAccount(account.Code, opening[account.Code].Name,
            opening[account.Code].Balance, ending[account.Code].Balance)).ToArray();
        var entries = await RecordingDatabase.ReadEntriesAsync(monitor, token);
        var result = new TransferRecording(TransferRecording.CurrentVersion, commit, capturedAt, release,
            overlap.Posting, overlap.Duplicate, accounts, deliveries, entries);
        RecordingValidator.Validate(result);
        await RecordingDatabase.VerifyStoredAnswersAsync(monitor, deliveries, stack.ApplicationConnectionString, token);
        return result;
    }
}
