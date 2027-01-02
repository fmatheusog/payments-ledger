// Records one actual isolated transfer run, or validates a previously recorded file without Docker.
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using PaymentsLedger.Workloads;

var verb = args.Length == 0 ? string.Empty : args[0];
if (args.Length > 2 || verb is not ("record" or "validate-recording"))
{
    Console.Error.WriteLine("Usage: dotnet run --project tools/Workloads -- <record|validate-recording> [path]");
    return 2;
}

using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(6));
Console.CancelKeyPress += (_, signal) =>
{
    signal.Cancel = true;
    stop.Cancel();
};
try
{
    var path = Path.GetFullPath(args.Length == 2 ? args[1] : "web/public/recordings/simultaneous-transfers.json");
    if (verb == "validate-recording")
    {
        await using var file = File.OpenRead(path);
        var saved = await RecordingValidator.ReadAsync(file, stop.Token);
        Console.WriteLine($"Verified {saved.Deliveries.Length} recorded requests from {saved.Commit}.");
        return 0;
    }

    var commit = await ReadCleanCommitAsync(stop.Token);
    var appPort = ReadPort("LEDGER_APP_PORT", 4227);
    var dbPort = ReadPort("LEDGER_DB_PORT", 4228);
    Console.WriteLine($"Starting an isolated recording from {commit}.");
    var result = await CaptureFromCommitAsync(commit, appPort, dbPort, stop.Token);
    await SaveAtomicallyAsync(path, result, stop.Token);
    Console.WriteLine($"Recorded {result.Deliveries.Length} requests and {result.Entries.Length} entries.");
    return 0;
}
catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
{
    // Parser paths and filesystem messages can include input supplied outside the recorder.
    Console.Error.WriteLine($"Recording could not read, validate or save its evidence ({error.GetType().Name}).");
    return 1;
}
catch (Exception error) when (error is InvalidOperationException or
    TimeoutException or OperationCanceledException or HttpRequestException or FormatException or ArgumentException)
{
    // These messages are supplied by the recorder or a local file/HTTP operation, never by the database driver.
    Console.Error.WriteLine($"Recording failed ({error.GetType().Name}): {error.Message}");
    return 1;
}
catch (AggregateException error)
{
    var failures = string.Join(", ", error.InnerExceptions.Select(failure => failure.GetType().Name));
    Console.Error.WriteLine($"Recording failed to start and remove its isolated Compose project ({failures}).");
    return 1;
}
catch (JsonException)
{
    Console.Error.WriteLine("Recording failed because the isolated API returned invalid JSON.");
    return 1;
}
catch (Npgsql.NpgsqlException error)
{
    Console.Error.WriteLine($"Recording failed in the isolated database ({error.GetType().Name}).");
    return 1;
}

/// <summary>Reads an optional host port and rejects values that could bind an unexpected target.</summary>
static int ReadPort(string variable, int fallback)
{
    var value = Environment.GetEnvironmentVariable(variable);
    if (string.IsNullOrEmpty(value)) return fallback;
    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
    {
        throw new FormatException($"{variable} must be a TCP port.");
    }

    return port;
}

/// <summary>Requires a reproducible source snapshot before a real recording can be attributed to it.</summary>
static async Task<string> ReadCleanCommitAsync(CancellationToken token)
{
    if (!File.Exists("compose.yaml") || !File.Exists("payments-ledger.slnx"))
    {
        throw new InvalidOperationException("Run the recorder from the Payments Ledger checkout root.");
    }

    var changed = await GitAsync(["status", "--porcelain", "--untracked-files=all"], token);
    if (changed.Length != 0)
    {
        throw new InvalidOperationException("Record from a clean checkout so the file identifies its real source commit.");
    }

    return await GitAsync(["rev-parse", "HEAD"], token);
}

/// <summary>Builds Compose from the attributed Git object so checkout changes cannot alter the run.</summary>
static async Task<TransferRecording> CaptureFromCommitAsync(string commit, int appPort, int dbPort, CancellationToken token)
{
    var temporary = Directory.CreateTempSubdirectory("payments-ledger-record-");
    var captureFailed = false;
    try
    {
        var archive = Path.Combine(temporary.FullName, "source.zip");
        var checkout = Path.Combine(temporary.FullName, "source");
        await GitAsync(["archive", "--format=zip", $"--output={archive}", commit], token);
        ZipFile.ExtractToDirectory(archive, checkout);
        return await RecordingCapture.RunAsync(checkout, commit, appPort, dbPort, token);
    }
    catch
    {
        captureFailed = true;
        throw;
    }
    finally
    {
        try
        {
            // This is the unique directory created above, never the user's checkout or destination.
            temporary.Delete(recursive: true);
        }
        catch (Exception cleanupFailure) when (captureFailed)
        {
            Console.Error.WriteLine($"Recording also failed to remove its source snapshot ({cleanupFailure.GetType().Name}).");
        }
    }
}

/// <summary>Gets local repository metadata without a shell or exposing the checkout status details.</summary>
static async Task<string> GitAsync(string[] arguments, CancellationToken token)
{
    var info = new ProcessStartInfo("git")
    {
        RedirectStandardOutput = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };
    // Local replacement refs do not define the tree stored under the published object ID.
    info.ArgumentList.Add("--no-replace-objects");
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Git.");
    var output = await process.StandardOutput.ReadToEndAsync(token);
    await process.WaitForExitAsync(token);
    if (process.ExitCode != 0) throw new InvalidOperationException("Could not read Git metadata.");
    return output.Trim();
}

/// <summary>Replaces the destination only after the complete recording was validated and written successfully.</summary>
static async Task SaveAtomicallyAsync(string path, TransferRecording result, CancellationToken token)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
    try
    {
        await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await RecordingValidator.WriteAsync(file, result, token);
        }

        File.Move(temporary, path, overwrite: true);
    }
    finally
    {
        if (File.Exists(temporary)) File.Delete(temporary);
    }
}
