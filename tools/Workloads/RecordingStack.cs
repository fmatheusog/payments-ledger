// Creates a disposable ledger stack and verifies its identity before the recorder can write.
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace PaymentsLedger.Workloads;

/// <summary>Owns the disposable API, database and credentials for a single recording.</summary>
internal sealed class RecordingStack : IAsyncDisposable
{
    private static readonly TimeSpan StartupLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InspectionLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CleanupLimit = TimeSpan.FromSeconds(45);
    // Compose runs as a Docker CLI plugin. Its process group must stop before cleanup can begin.
    private const string WslCancellationBridge = """
        exec 3<&0
        setsid "$@" </dev/null 3<&- &
        child=$!
        (
          IFS= read -r signal <&3
          kill -TERM "-$child" 2>/dev/null || kill -TERM "$child" 2>/dev/null || :
          sleep 1
          kill -KILL "-$child" 2>/dev/null || :
        ) &
        watch=$!
        wait "$child"
        status=$?
        # The CLI can exit before the plugin does. Reap the remaining group before handing back to .NET.
        kill -KILL "-$child" 2>/dev/null || :
        kill "$watch" 2>/dev/null || :
        wait "$watch" 2>/dev/null || :
        exit "$status"
        """;
    private readonly string _checkout;
    private readonly string _project = $"ledger-record-{Guid.NewGuid():N}";
    private readonly int _appPort;
    private readonly int _databasePort;

    /// <summary>Stores explicit loopback addresses before accessing Docker.</summary>
    private RecordingStack(string checkout, int appPort, int databasePort)
    {
        _checkout = checkout;
        _appPort = appPort;
        _databasePort = databasePort;
        BaseAddress = new Uri(FormattableString.Invariant($"http://127.0.0.1:{appPort}/"));
    }

    internal Uri BaseAddress { get; }
    internal string ApplicationConnectionString { get; private set; } = "";
    internal string OwnerConnectionString { get; private set; } = "";

    /// <summary>Starts and verifies the project's normal stack with only the recording capacity overridden.</summary>
    internal static async Task<RecordingStack> StartAsync(string checkout, int appPort, int databasePort,
        CancellationToken cancellationToken)
    {
        checkout = Path.GetFullPath(checkout);
        if (!File.Exists(Path.Combine(checkout, "compose.yaml")) ||
            !File.Exists(Path.Combine(checkout, "tools", "Workloads", "compose.record.yaml")))
        {
            throw new InvalidOperationException("Start the recorder with the Payments Ledger checkout root.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(appPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(appPort, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThan(databasePort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(databasePort, 65535);
        if (appPort == databasePort)
        {
            throw new ArgumentException("The API and database need distinct loopback ports.");
        }

        CheckPort(appPort);
        CheckPort(databasePort);

        var stack = new RecordingStack(checkout, appPort, databasePort);
        try
        {
            await stack.ComposeAsync("start the recording stack", StartupLimit, cancellationToken,
                "up", "--build", "--wait", "--wait-timeout", "120");
            await stack.VerifyEndpointAsync("app", 4231, appPort, cancellationToken);
            await stack.VerifyEndpointAsync("db", 5432, databasePort, cancellationToken);

            stack.ApplicationConnectionString = await stack.ReadConnectionStringAsync(
                "ledger_app", "LEDGER_APP_PASSWORD", cancellationToken);
            stack.OwnerConnectionString = await stack.ReadConnectionStringAsync(
                "ledger_owner", "LEDGER_OWNER_PASSWORD", cancellationToken);
            return stack;
        }
        catch (Exception startupFailure)
        {
            try
            {
                await stack.DisposeAsync();
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("The recorder failed to start and remove its temporary stack.",
                    startupFailure, cleanupFailure);
            }

            throw;
        }
    }

    /// <summary>Removes only the generated Compose project and its disposable volume, even on cancellation.</summary>
    public async ValueTask DisposeAsync()
    {
        await ComposeAsync("remove the recording stack", CleanupLimit, CancellationToken.None,
            "down", "--volumes");
    }

    /// <summary>Rejects an existing listener on the native host before Compose binds either port.</summary>
    private static void CheckPort(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
        }
        catch (SocketException failure)
        {
            throw new InvalidOperationException($"Cannot bind recording port {port} on IPv4 loopback.", failure);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Asserts ownership and the exact IPv4 mapping before the recorder opens connections.</summary>
    private async Task VerifyEndpointAsync(string service, int containerPort, int hostPort, CancellationToken token)
    {
        var container = (await ComposeAsync($"find the recording {service} container", InspectionLimit, token,
            "ps", "-q", service)).Trim();
        if (container.Length is < 12 or > 64 || !container.All(char.IsAsciiHexDigit))
        {
            throw new InvalidOperationException($"Compose did not identify one recording {service} container.");
        }

        var label = (await DockerAsync($"verify project ownership of {service}", InspectionLimit, token,
            "inspect", "--format", "{{index .Config.Labels \"com.docker.compose.project\"}}", container)).Trim();
        var endpoint = (await DockerAsync($"verify the published port of {service}", InspectionLimit, token,
            "port", container, FormattableString.Invariant($"{containerPort}/tcp"))).Trim();
        if (label != _project || endpoint != FormattableString.Invariant($"127.0.0.1:{hostPort}"))
        {
            throw new InvalidOperationException($"The recording {service} container failed its project or port check.");
        }
    }

    /// <summary>Reads role credentials only into memory from the verified recording database.</summary>
    private async Task<string> ReadConnectionStringAsync(string role, string variable, CancellationToken token)
    {
        var password = (await ComposeAsync($"read the recording {role} credentials", InspectionLimit, token,
            "exec", "-T", "db", "printenv", variable)).TrimEnd('\r', '\n');
        if (password.Length == 0)
        {
            throw new InvalidOperationException($"The recording database did not expose credentials for {role}.");
        }

        return new DbConnectionStringBuilder
        {
            ["Host"] = "127.0.0.1",
            ["Port"] = _databasePort,
            ["Database"] = "payments_ledger",
            ["Username"] = role,
            ["Password"] = password,
            ["Pooling"] = false,
        }.ConnectionString;
    }

    /// <summary>Uses explicit Compose files and ignores the checkout's developer-specific .env.</summary>
    private Task<string> ComposeAsync(string operation, TimeSpan timeout, CancellationToken token, params string[] arguments) =>
        DockerAsync(operation, timeout, token,
            ["compose", "--env-file", "/dev/null", "-f", "compose.yaml", "-f", "tools/Workloads/compose.record.yaml",
                "-p", _project, ..arguments]);

    /// <summary>Runs only the local Docker engine, draining both streams without exposing their contents.</summary>
    private async Task<string> DockerAsync(string operation, TimeSpan timeout, CancellationToken token, params string[] arguments)
    {
        var wsl = OperatingSystem.IsWindows();
        var start = new ProcessStartInfo(wsl ? "wsl.exe" : "docker")
        {
            WorkingDirectory = _checkout,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = wsl,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // Windows starts Docker in WSL. Remove context and credential overrides on both sides of that boundary.
        if (wsl)
        {
            start.ArgumentList.Add("--exec");
            start.ArgumentList.Add("env");
        }

        foreach (var variable in new[] { "DOCKER_CONTEXT", "DOCKER_HOST", "DOCKER_TLS_VERIFY", "DOCKER_CERT_PATH",
                     "LEDGER_ADMIN_PASSWORD", "LEDGER_OWNER_PASSWORD", "LEDGER_APP_PASSWORD", "COMPOSE_ENV_FILES" })
        {
            start.Environment.Remove(variable);
            if (wsl)
            {
                start.ArgumentList.Add("-u");
                start.ArgumentList.Add(variable);
            }
        }

        if (wsl)
        {
            start.ArgumentList.Add(FormattableString.Invariant($"LEDGER_APP_PORT={_appPort}"));
            start.ArgumentList.Add(FormattableString.Invariant($"LEDGER_DB_PORT={_databasePort}"));
            start.ArgumentList.Add("sh");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(WslCancellationBridge);
            start.ArgumentList.Add("ledger-recording");
            start.ArgumentList.Add("docker");
        }
        else
        {
            start.Environment["LEDGER_APP_PORT"] = _appPort.ToString(CultureInfo.InvariantCulture);
            start.Environment["LEDGER_DB_PORT"] = _databasePort.ToString(CultureInfo.InvariantCulture);
        }

        start.ArgumentList.Add("--host");
        start.ArgumentList.Add("unix:///var/run/docker.sock");
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Docker could not start.");
        var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(stdout, stderr);
            if (process.ExitCode != 0)
            {
                // Output may contain fixture credentials. Retain only the safe operation and exit code.
                throw new InvalidOperationException($"Docker could not {operation} (exit {process.ExitCode}).");
            }

            return await stdout;
        }
        catch (OperationCanceledException)
        {
            await StopDockerAsync(process, wsl);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"Docker timed out trying to {operation}.");
        }
    }

    /// <summary>Stops the CLI before a failed startup tries to remove its project.</summary>
    private static async Task StopDockerAsync(Process process, bool wsl)
    {
        if (process.HasExited) return;
        if (wsl)
        {
            process.StandardInput.Close();
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                return;
            }
            catch (TimeoutException)
            {
                // Fall back to terminating the launcher if the Linux command did not honor its signal.
            }
        }

        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // Exiting between HasExited and Kill also leaves no launcher to wait for.
        }
        await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }
}
