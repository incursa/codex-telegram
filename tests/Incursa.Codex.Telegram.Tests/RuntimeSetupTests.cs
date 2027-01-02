using System.Net;
using System.Text.Json;
using Incursa.Codex.Telegram.Services;
using Incursa.OpenAI.Codex;

namespace Incursa.Codex.Telegram.Tests;

public sealed class RuntimeSetupTests
{
    [Theory]
    [InlineData("configWarning", CodexTurnEventKind.Error)]
    [InlineData("deprecationNotice", CodexTurnEventKind.Activity)]
    [InlineData("warning", CodexTurnEventKind.Error)]
    public void StartupWarningsDropDetailsBeforeHistory(string type, CodexTurnEventKind kind)
    {
        var evt = new CodexTurnEvent
        {
            Kind = kind,
            RawEventType = type,
            Title = "private-setting",
            Text = "private-setting",
            Metadata = new Dictionary<string, string?> { ["path"] = "private-setting", ["details"] = "private-setting" },
        };
        var entry = CodexViewModelMapper.ToTimelineEntryVm(evt);
        Assert.Equal("warning", entry.Severity);
        Assert.DoesNotContain("private-setting", JsonSerializer.Serialize(entry));

        var error = CodexViewModelMapper.ToTimelineEntryVm(evt with
        {
            Kind = CodexTurnEventKind.Error,
            RawEventType = "thread.error",
            Text = "Turn failed",
        });
        Assert.Equal("danger", error.Severity);
        Assert.Equal("Turn failed", error.Body);
    }

    [Fact]
    public void ConfigurationFailuresRemainErrorsWithoutLocalPaths()
    {
        var entry = CodexViewModelMapper.ToTimelineEntryVm(new CodexTurnEvent
        {
            Kind = CodexTurnEventKind.Error,
            RawEventType = "thread.error",
            Text = "Could not load /private-test/config.toml",
            Metadata = new Dictionary<string, string?> { ["path"] = "/private-test" },
        });
        Assert.Equal("danger", entry.Severity);
        Assert.Contains("configuration error", entry.Body);
        Assert.DoesNotContain("private-test", JsonSerializer.Serialize(entry));
    }

    [Fact]
    public void BotEnvironmentIsExcludedFromRuntimeProcesses()
    {
        var values = RuntimeProbe.ChildEnvironment(new Dictionary<string, string>
        {
            ["TELEGRAM_BOT_TOKEN"] = "synthetic",
            ["CODEX_TELEGRAM_TelegramBot__Token"] = "synthetic",
            ["CODEX_HOME"] = "isolated",
        });
        Assert.Empty(values["TELEGRAM_BOT_TOKEN"]);
        Assert.Empty(values["CODEX_TELEGRAM_TelegramBot__Token"]);
        Assert.Equal("isolated", values["CODEX_HOME"]);
    }

    [Fact]
    public async Task MaintenanceDoesNotBlockOrQueueAnotherOperation()
    {
        using var queue = new RuntimeOperationQueue(Microsoft.Extensions.Logging.Abstractions.NullLogger<RuntimeOperationQueue>.Instance);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await queue.StartAsync(default);
        Assert.True(queue.TryStart(async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        }));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(queue.TryStart(_ => Task.CompletedTask));
        await queue.StopAsync(default);
    }

    [Fact]
    public async Task FreshInstallLoginRestartUpgradeAndRollback()
    {
        using var temp = TemporaryDirectory.Create();
        FakeRuntime runtime = new();
        RuntimeSetup NewHost() => new(temp.Path, Path.Combine(temp.Path, "missing.exe"), runtime, runtime);
        RuntimeSetup host = NewHost();
        Assert.Contains("install confirm", await Run(host, "status"));
        Assert.Contains("login confirm", await Run(host, "install confirm"));
        Assert.Contains("restart", await Run(host, "login confirm"));
        Assert.Contains("Next start", await Run(host, "status"));
        host = NewHost();
        string? first = host.Executable;
        Assert.Contains("Credentials present", await Run(host, "status"));
        runtime.Latest = new Version(1, 2, 4);
        Assert.Contains("upgrade confirm", await Run(host, "check"));
        Assert.Contains("Verified", await Run(host, "upgrade confirm"));
        Assert.Equal(first, host.Executable);
        host = NewHost();
        Assert.NotEqual(first, host.Executable);
        Assert.Contains("Previous CLI selected", await Run(host, "rollback confirm"));
        Assert.Equal(first, NewHost().Executable);
        Assert.True(File.Exists(first));
    }

    [Fact]
    public async Task FailureBusyWorkAndInvalidInputLeaveSelectionUntouched()
    {
        using var temp = TemporaryDirectory.Create();
        FakeRuntime runtime = new();
        RuntimeSetup host = new(temp.Path, Path.Combine(temp.Path, "missing.exe"), runtime, runtime);
        Assert.Contains("deferred", await host.ExecuteAsync("install confirm", () => Task.FromResult(false), default));
        Assert.Equal(RuntimeSetup.Help, await Run(host, "install confirm --source https://example.invalid"));
        Assert.Equal(RuntimeSetup.Help, await Run(host, "upgrade confirm && echo"));
        Assert.Equal(0, runtime.Downloads);
        await Run(host, "install confirm");
        string selector = Path.Combine(temp.Path, "runtime", "selection.json");
        byte[] original = File.ReadAllBytes(selector);
        host = new(temp.Path, null, runtime, runtime);
        runtime.Latest = new Version(1, 2, 4);
        runtime.BadVersion = true;
        Assert.Contains("validation failed", await Run(host, "upgrade confirm"));
        runtime.BadVersion = false;
        int checks = 0;
        Assert.Contains("deferred", await host.ExecuteAsync("upgrade confirm", () => Task.FromResult(++checks == 1), default));
        runtime.Fail = true;
        string failure = await Run(host, "upgrade confirm");
        Assert.Contains("failed", failure);
        Assert.DoesNotContain("sensitive", failure);
        Assert.Equal(original, File.ReadAllBytes(selector));
        Assert.Single(Directory.GetDirectories(Path.Combine(temp.Path, "runtime")));
    }

    [Theory]
    [InlineData("codex-cli 1.2.3", true)]
    [InlineData("codex-cli 1.2.3-beta", false)]
    [InlineData("codex-cli 1.2.3\ncredential", false)]
    [InlineData("", false)]
    public void VersionOutputIsStrict(string text, bool valid)
        => Assert.Equal(valid, RuntimeProbe.TryVersion(text, out _));

    [Fact]
    public async Task DigestMismatchRejectsArchiveAndIgnoresUntrustedTarballUrl()
    {
        using var temp = TemporaryDirectory.Create();
        using HttpClient http = new(new BadDigestHandler());
        RuntimeDistribution distribution = new(http);
        await Assert.ThrowsAsync<InvalidDataException>(() => distribution.InstallAsync(new Version(1, 2, 3), temp.Path, default));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
    }

    private sealed class BadDigestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri url = request.RequestUri!;
            Assert.Equal("https", url.Scheme);
            Assert.Equal("registry.npmjs.org", url.Host);
            string version = url.Segments.Last();
            string data = version.EndsWith(".tgz", StringComparison.Ordinal) ? "bad" : JsonSerializer.Serialize(new
            {
                name = "@openai/codex",
                version,
                dist = new { integrity = "sha512-AA==", tarball = "https://example.invalid" },
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(data) });
        }
    }

    [Fact]
    public async Task DeviceLoginUsesOnlyLocalTerminalAndSelectedInstallation()
    {
        var args = ApplicationCommandLine.Parse(["--device-login", "--config", "settings.json"]);
        Assert.True(args.DeviceLogin);
        Assert.Equal("settings.json", args.ConfigPath);
        Assert.Throws<ArgumentException>(() => ApplicationCommandLine.Parse(["--device-login", "--run"]));
        var launch = new RuntimeProbe(new Dictionary<string, string> { ["TELEGRAM_BOT_TOKEN"] = "synthetic" }).DeviceStartInfo("cli");
        Assert.Equal(["login", "--device-auth"], launch.ArgumentList);
        Assert.False(launch.UseShellExecute);
        Assert.False(launch.RedirectStandardOutput);
        Assert.Equal("", launch.Environment["TELEGRAM_BOT_TOKEN"]);
        using var temp = TemporaryDirectory.Create();
        FakeRuntime runtime = new();
        RuntimeSetup setup = new(temp.Path, Path.Combine(temp.Path, "absent.exe"), runtime, runtime);
        await Run(setup, "install confirm");
        Assert.Contains("--device-login", await Run(setup, "device"));
        Assert.False(runtime.DeviceRequested);
        Assert.False(RuntimeProbe.CanUseTerminal(true, false, false));
        Assert.False(RuntimeProbe.CanUseTerminal(false, true, false));
        Assert.False(RuntimeProbe.CanUseTerminal(false, false, true));
        Assert.True(RuntimeProbe.CanUseTerminal(false, false, false));
        var result = await setup.SignInAtTerminalAsync(default);
        Assert.True(result.Ready);
        Assert.Contains("Sign-in complete", result.Message);
        Assert.True(runtime.DeviceRequested);
    }

    [Fact]
    public async Task DailyMaintenanceReadsOnlyMetadataAndReportsUnavailability()
    {
        using var temp = TemporaryDirectory.Create();
        FakeRuntime runtime = new();
        RuntimeSetup setup = new(temp.Path, Path.Combine(temp.Path, "absent.exe"), runtime, runtime);
        Assert.Null(setup.MaintenanceSummary);
        await setup.CheckStableAsync(default);
        Assert.Contains("stable CLI 1.2.3", await Run(setup, "status"));
        runtime.MetadataUnavailable = true;
        await setup.CheckStableAsync(default);
        Assert.Contains("unavailable", setup.MaintenanceSummary);
        Assert.Equal(0, runtime.Downloads);
        Assert.Null(RuntimeSetup.SelectedExecutable(temp.Path));
    }

    private static Task<string> Run(RuntimeSetup setup, string action)
        => setup.ExecuteAsync(action, () => Task.FromResult(true), default);

    internal sealed class FakeRuntime : IRuntimeProbe, IRuntimeDistribution
    {
        public int Downloads { get; private set; }
        public Version Latest { get; set; } = new(1, 2, 3);
        public bool BadVersion { get; set; }
        public bool Fail { get; set; }
        private bool _login;

        public bool DeviceRequested { get; private set; }
        public Task<bool> DeviceLoginAsync(string executable, CancellationToken token)
        {
            DeviceRequested = true;
            return LoginAsync(executable, token);
        }

        public bool MetadataUnavailable { get; set; }
        public Task<Version> LatestAsync(CancellationToken token)
            => MetadataUnavailable ? throw new HttpRequestException() : Task.FromResult(Latest);

        public Task InstallAsync(Version version, string directory, CancellationToken token)
        {
            Downloads++;
            if (Fail)
            {
                throw new IOException("sensitive");
            }

            string bin = Path.Combine(directory, "package", "vendor", "test", "bin");
            Directory.CreateDirectory(bin);
            File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "codex.exe" : "codex"),
                BadVersion ? "1.0.0" : version.ToString());
            return Task.CompletedTask;
        }

        public Task<RuntimeReport> InspectAsync(string? executable, CancellationToken token)
            => Task.FromResult(File.Exists(executable)
                ? new RuntimeReport(_login ? RuntimeHealth.Ready : RuntimeHealth.SignedOut, Version.Parse(File.ReadAllText(executable)))
                : new RuntimeReport(RuntimeHealth.Missing));

        public Task<bool> LoginAsync(string executable, CancellationToken token)
        {
            _login = true;
            return Task.FromResult(true);
        }
    }
}
