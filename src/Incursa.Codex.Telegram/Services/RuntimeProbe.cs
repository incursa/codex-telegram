using System.Diagnostics;
using Incursa.OpenAI.Codex;

namespace Incursa.Codex.Telegram.Services;

internal enum RuntimeHealth { Missing, Broken, SignedOut, Ready }

internal sealed record RuntimeReport(RuntimeHealth Health, Version? Version = null)
{
    public string Describe() => $"CLI {Version?.ToString() ?? "version unknown"}. " + (Health switch
    {
        RuntimeHealth.Missing => "Executable missing. Use /runtime install confirm.",
        RuntimeHealth.Broken => "The CLI failed a local check. Check permissions and configuration on the host, or use /runtime repair confirm.",
        RuntimeHealth.SignedOut => "Sign-in required. Use /runtime login confirm at the host or /runtime device for a headless machine, then /runtime status. Never send credentials here.",
        _ => "Credentials present and app-server responding. Use /status to return to work or /new to start a session.",
    });
}

internal interface IRuntimeProbe
{
    Task<RuntimeReport> InspectAsync(string? executable, CancellationToken token);
    Task<bool> LoginAsync(string executable, CancellationToken token);
    Task<bool> DeviceLoginAsync(string executable, CancellationToken token);
}

internal sealed class RuntimeProbe(IReadOnlyDictionary<string, string>? environment) : IRuntimeProbe
{
    internal static IReadOnlyDictionary<string, string> ChildEnvironment(IReadOnlyDictionary<string, string>? source)
    {
        var values = new Dictionary<string, string>(source ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach (string name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Concat(values.Keys.ToArray()))
        {
            if (name.StartsWith("CODEX_TELEGRAM_", StringComparison.OrdinalIgnoreCase)
                || name.Equals("TELEGRAM_BOT_TOKEN", StringComparison.OrdinalIgnoreCase)
                || name.Equals("TelegramBot__Token", StringComparison.OrdinalIgnoreCase))
            {
                values[name] = string.Empty;
            }
        }

        return values;
    }

    public async Task<RuntimeReport> InspectAsync(string? executable, CancellationToken token)
    {
        if (executable is null || !File.Exists(executable))
        {
            return new(RuntimeHealth.Missing);
        }

        Version? version = null;
        try
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var result = await RunAsync(executable, ["--version"], deadline.Token);
            if (result.ExitCode != 0 || !TryVersion(result.Output, out version))
            {
                return new(RuntimeHealth.Broken);
            }

            var status = await RunAsync(executable, ["login", "status"], deadline.Token);
            bool signedOut = status.ExitCode == 1 && status.SignedOut;
            if (!signedOut && status.ExitCode != 0)
            {
                return new(RuntimeHealth.Broken, version);
            }

            await using CodexClient client = new(new CodexClientOptions
            {
                BackendSelection = CodexBackendSelection.AppServer,
                CodexPathOverride = executable,
                Environment = environment,
            });
            await client.InitializeAsync(deadline.Token);
            return new(signedOut ? RuntimeHealth.SignedOut : RuntimeHealth.Ready, version);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return new(RuntimeHealth.Broken, version);
        }
    }

    public async Task<bool> LoginAsync(string executable, CancellationToken token)
        => (await RunAsync(executable, ["login"], token)).ExitCode == 0;

    internal static bool InteractiveTerminal => CanUseTerminal(Console.IsInputRedirected, Console.IsOutputRedirected, Console.IsErrorRedirected);

    internal static bool CanUseTerminal(bool inputRedirected, bool outputRedirected, bool errorRedirected)
        => !inputRedirected && !outputRedirected && !errorRedirected;

    internal ProcessStartInfo DeviceStartInfo(string executable)
    {
        ProcessStartInfo start = new(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { "login", "--device-auth" },
        };
        foreach (var pair in ChildEnvironment(environment))
        {
            start.Environment[pair.Key] = pair.Value;
        }
        return start;
    }

    public async Task<bool> DeviceLoginAsync(string executable, CancellationToken token)
    {
        if (!InteractiveTerminal)
        {
            return false;
        }
        using Process process = Process.Start(DeviceStartInfo(executable)) ?? throw new InvalidOperationException();
        try
        {
            await process.WaitForExitAsync(token);
            return process.ExitCode == 0;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    internal static bool TryVersion(string output, out Version? version)
    {
        version = null;
        string[] parts = output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 && parts[0] == "codex-cli" && Version.TryParse(parts[1], out version)
            && version.Build >= 0 && version.Revision < 0;
    }

    private async Task<(int ExitCode, string Output, bool SignedOut)> RunAsync(
        string executable, string[] arguments, CancellationToken token)
    {
        ProcessStartInfo start = new(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                start.Environment[pair.Key] = pair.Value;
            }
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException();
        process.StandardInput.Close();
        try
        {
            Task<string> stdout = DrainAsync(process.StandardOutput, token);
            Task<string> stderr = DrainAsync(process.StandardError, token);
            await process.WaitForExitAsync(token);
            await Task.WhenAll(stdout, stderr);
            return (process.ExitCode, stdout.Result,
                stderr.Result.Trim().Equals("Not logged in", StringComparison.OrdinalIgnoreCase)
                || stdout.Result.Trim().Equals("Not logged in", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken token)
    {
        char[] buffer = new char[2048];
        string first = string.Empty;
        int length;
        while ((length = await reader.ReadAsync(buffer, token)) != 0)
        {
            if (first.Length < buffer.Length)
            {
                first += new string(buffer, 0, length);
            }
        }

        return first;
    }
}
