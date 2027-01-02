using System.Text.Json;

namespace Incursa.Codex.Telegram.Services;

// A running host always keeps its original binary. Only the next host reads a
// new selection. Neither a failed download nor a restart rewrites user settings.
internal sealed class RuntimeSetup
{
    private sealed record Selection(Guid? Current, Guid? Previous, bool HasPrevious);

    private readonly string _root;
    private readonly string? _external;
    private readonly IRuntimeDistribution _distribution;
    private readonly IRuntimeProbe _probe;
    private readonly Guid? _running;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string Selector => Path.Combine(_root, "selection.json");

    internal RuntimeSetup(string dataRoot, string? configured, IRuntimeDistribution distribution, IRuntimeProbe probe)
    {
        _root = Path.GetFullPath(Path.Combine(dataRoot, "runtime"));
        _external = ResolveExternal(configured);
        _distribution = distribution;
        _probe = probe;
        _running = ReadCurrent(_root);
    }

    internal string? Executable => Resolve(_running);

    internal static string? SelectedExecutable(string dataRoot)
    {
        string root = Path.Combine(dataRoot, "runtime");
        return ReadCurrent(root) is Guid id ? ManagedPath(root, id) : null;
    }

    private static Guid? ReadCurrent(string root)
    {
        try
        {
            return Read(Path.Combine(root, "selection.json")).Current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // Keep diagnostics available without silently selecting another account.
            return Guid.Empty;
        }
    }

    internal const string Help = "Use /runtime status for local readiness or /runtime check for the latest CLI. "
        + "Use /runtime install confirm for a missing CLI, /runtime repair confirm for a broken copy, "
        + "or /runtime upgrade confirm for the latest stable version. These select a separate copy for the next bot start. "
        + "Use /runtime rollback confirm to restore the previous selection. "
        + "Use /runtime login confirm for browser sign-in or /runtime device for a headless host. Never send credentials here. /update manages the bot itself.";

    internal static string? ResolveExternal(string? configured)
    {
        string name = OperatingSystem.IsWindows() ? "codex.exe" : "codex";
        if (!string.IsNullOrWhiteSpace(configured) && configured != "codex")
        {
            if (!Path.IsPathFullyQualified(configured))
            {
                return null;
            }

            if (!OperatingSystem.IsWindows() || configured.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return configured;
            }

            return Path.GetFileName(configured).Equals("codex.cmd", StringComparison.OrdinalIgnoreCase)
                ? ResolveNpm(Path.GetDirectoryName(configured)!) : null;
        }

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(dir))
            {
                continue;
            }

            string candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            if (OperatingSystem.IsWindows() && ResolveNpm(dir) is { } npm)
            {
                return npm;
            }
        }

        return null;
    }

    private static string? ResolveNpm(string directory)
    {
        string architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";
        string vendor = Path.Combine(directory, "node_modules", "@openai", "codex", "node_modules",
            "@openai", "codex-win32-" + architecture, "vendor");
        return FindNative(vendor);
    }

    private static string? FindNative(string vendor)
    {
        try
        {
            if (!Directory.Exists(vendor))
            {
                return null;
            }

            foreach (string target in Directory.EnumerateDirectories(vendor))
            {
                foreach (string folder in new[] { "bin", "codex" })
                {
                    string path = Path.Combine(target, folder, OperatingSystem.IsWindows() ? "codex.exe" : "codex");
                    if (File.Exists(path))
                    {
                        return path;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // An inaccessible installation must not prevent setup from starting.
        }

        return null;
    }

    private string Slot(Guid id) => Path.Combine(_root, id.ToString("N"));
    private string? Resolve(Guid? id) => id is null ? _external : ManagedPath(_root, id.Value);

    private static string ManagedPath(string root, Guid id)
    {
        string slot = Path.Combine(root, id.ToString("N"));
        return FindNative(Path.Combine(slot, "package", "vendor")) ?? Path.Combine(slot, "missing");
    }

    private Selection Read() => Read(Selector);

    private static Selection Read(string selector) => !File.Exists(selector) ? new(null, null, false)
        : JsonSerializer.Deserialize<Selection>(File.ReadAllBytes(selector)) ?? throw new InvalidDataException();

    private async Task CommitAsync(Selection selection, CancellationToken token)
    {
        string temp = Path.Combine(_root, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(selection), token);
            token.ThrowIfCancellationRequested();
            File.Move(temp, Selector, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal const string DeviceHelp = "Enable device code login in account or workspace settings. On the host, run the bot with --device-login in a private terminal under the same account and configuration. Finish in your browser, then use /runtime status. Never send codes or links here.";

    internal string? MaintenanceSummary { get; private set; }

    internal async Task CheckStableAsync(CancellationToken token)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            Version latest = await _distribution.LatestAsync(deadline.Token);
            MaintenanceSummary = $"Daily check: stable CLI {latest}. Use /runtime check to compare.";
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            MaintenanceSummary = "Daily CLI check unavailable. Retry with /runtime check.";
        }
    }

    public Task<string> ExecuteAsync(string action, Func<Task<bool>> idle, CancellationToken cancellation)
        => ExecuteCoreAsync(action, idle, null, cancellation);

    internal async Task<(bool Ready, string Message)> SignInAtTerminalAsync(CancellationToken cancellation)
    {
        bool ready = false;
        string message = await ExecuteCoreAsync("login confirm", () => Task.FromResult(true), () => ready = true, cancellation);
        return (ready, message);
    }

    private async Task<string> ExecuteCoreAsync(string action, Func<Task<bool>> idle, Action? terminalReady, CancellationToken cancellation)
    {
        if (action == "device")
        {
            return DeviceHelp;
        }
        if (!await _gate.WaitAsync(0, cancellation))
        {
            return "A CLI operation is still running. Wait for its result, then use /runtime status.";
        }

        try
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            var token = deadline.Token;
            Selection state = Read();
            string? path = Resolve(state.Current);
            bool pending = state.Current != _running;
            const string restart = "Wait for all work to finish, restart the bot, then use /runtime status.";
            string recovery = state.HasPrevious ? " Use /runtime rollback confirm to restore the previous selection." : "";
            if (action is "status" or "check")
            {
                RuntimeReport report = await _probe.InspectAsync(path, token);
                string result = pending
                    ? $"Next start: CLI {report.Version} ({report.Health}). {restart}"
                    : (state.Current is null ? "External " : "Managed ") + report.Describe();
                if (action == "check")
                {
                    try
                    {
                        using CancellationTokenSource check = CancellationTokenSource.CreateLinkedTokenSource(token);
                        check.CancelAfter(TimeSpan.FromSeconds(12));
                        Version latest = await _distribution.LatestAsync(check.Token);
                        result += $" Latest stable CLI: {latest}.";
                        if (!pending && report.Version is { } current && latest > current)
                        {
                            result += " Use /runtime upgrade confirm.";
                        }
                    }
                    catch (Exception) when (!cancellation.IsCancellationRequested)
                    {
                        result += " Latest version unavailable. Check registry access and retry.";
                    }
                }

                if (pending && report.Health == RuntimeHealth.SignedOut)
                {
                    result += " You can sign in before restarting with /runtime login confirm.";
                }

                return result + recovery + (action == "status" && MaintenanceSummary != null ? " " + MaintenanceSummary : "");
            }

            if (action is not ("install confirm" or "upgrade confirm" or "repair confirm" or "rollback confirm" or "login confirm"))
            {
                return Help;
            }

            const string busy = "CLI change deferred. Finish active turns and leases. Upgrades also require an empty prompt queue.";
            if (!await idle())
            {
                return busy;
            }

            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(_root);
            }
            else
            {
                Directory.CreateDirectory(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            using FileStream lease = File.Open(Path.Combine(_root, "maintenance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (state != Read())
            {
                return "CLI selection changed. Use /runtime status.";
            }

            if (action == "rollback confirm")
            {
                if (!state.HasPrevious)
                {
                    return "No previous selection is available.";
                }

                RuntimeReport previous = await _probe.InspectAsync(Resolve(state.Previous), token);
                if (previous.Health is RuntimeHealth.Missing or RuntimeHealth.Broken)
                {
                    return "Previous CLI unavailable. Selection unchanged. Use /runtime repair confirm.";
                }

                if (!await idle())
                {
                    return busy;
                }

                await CommitAsync(new(state.Previous, state.Current, true), token);
                return "Previous CLI selected. " + restart;
            }

            RuntimeReport existing = await _probe.InspectAsync(path, token);
            if (action == "login confirm")
            {
                if (existing.Health == RuntimeHealth.Ready)
                {
                    terminalReady?.Invoke();
                }
                if (existing.Health != RuntimeHealth.SignedOut || path is null)
                {
                    return existing.Describe();
                }

                if (terminalReady != null)
                {
                    if (!await _probe.DeviceLoginAsync(path, token))
                    {
                        return "Device sign-in failed. Use an interactive private terminal and check that device login is enabled.";
                    }
                    if ((await _probe.InspectAsync(path, token)).Health != RuntimeHealth.Ready)
                    {
                        return "Sign-in could not be verified. Check /runtime status.";
                    }
                    terminalReady();
                    return "Sign-in complete. Use /runtime status in private chat.";
                }
                if (!await _probe.LoginAsync(path, token))
                {
                    return "Sign-in did not finish. Check the browser on the host and retry /runtime login confirm.";
                }

                RuntimeReport after = await _probe.InspectAsync(path, token);
                return after.Health == RuntimeHealth.Ready && pending ? "Sign-in complete. " + restart : after.Describe();
            }

            if (pending && existing.Health is RuntimeHealth.Ready or RuntimeHealth.SignedOut)
            {
                return restart + recovery;
            }

            if (action == "install confirm" && existing.Health != RuntimeHealth.Missing)
            {
                return existing.Describe() + " Use /runtime check to compare versions.";
            }

            if (action == "repair confirm" && existing.Health is RuntimeHealth.Ready or RuntimeHealth.SignedOut)
            {
                return "The CLI passed local checks. " + existing.Describe() + " Use /runtime check for upgrades.";
            }

            Version target = await _distribution.LatestAsync(token);
            if (existing.Version > target || (action != "repair confirm" && existing.Version == target))
            {
                return "No newer stable CLI available. " + existing.Describe();
            }

            Guid id = Guid.NewGuid();
            string directory = Slot(id);
            Directory.CreateDirectory(directory);
            bool committed = false;
            try
            {
                await _distribution.InstallAsync(target, directory, token);
                RuntimeReport candidate = await _probe.InspectAsync(Resolve(id), token);
                if (candidate.Version != target || candidate.Health is RuntimeHealth.Broken or RuntimeHealth.Missing
                    || (existing.Health == RuntimeHealth.Ready && candidate.Health != RuntimeHealth.Ready))
                {
                    return "CLI validation failed. Selection unchanged. Review local configuration and retry /runtime check.";
                }

                if (!await idle())
                {
                    return busy;
                }

                bool usable = existing.Health is RuntimeHealth.Ready or RuntimeHealth.SignedOut;
                await CommitAsync(new(id, usable ? state.Current : state.Previous, usable || state.HasPrevious), token);
                committed = true;
                return $"Verified CLI {target}. " + (candidate.Health == RuntimeHealth.SignedOut
                    ? "Use /runtime login confirm to sign in on the host. " : "") + restart;
            }
            finally
            {
                if (!committed)
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            return "CLI metadata is unreadable. Check registry access and the local selection file. See CLI maintenance in the operations guide.";
        }
        catch (HttpRequestException)
        {
            return "CLI download unavailable. Check access to registry.npmjs.org and retry /runtime check.";
        }
        catch (OperationCanceledException)
        {
            return "CLI operation timed out. Check /runtime status before trying again.";
        }
        catch (Exception)
        {
            return "CLI operation failed or timed out. Check local settings, disk permissions and registry access, then retry /runtime status.";
        }
        finally
        {
            _gate.Release();
        }
    }
}
