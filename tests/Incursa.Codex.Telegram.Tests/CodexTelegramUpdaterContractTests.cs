using System.Text.Json;
using System.Text.Json.Serialization;
using Incursa.Codex.Telegram.Updater;

namespace Incursa.Codex.Telegram.Tests;

public sealed class CodexTelegramUpdaterContractTests
{
    [Theory]
    [InlineData("codex-telegram\t1.0.61\tamd64\n", true)]
    [InlineData("codex-telegram\t1.0.61\tall\n", true)]
    [InlineData("codex-telegram\t1.0.61\tarm64\n", false)]
    [InlineData("codex-telegram\t1.0.60\tamd64\n", false)]
    [InlineData("another\t1.0.61\tamd64\n", false)]
    [InlineData("Package: codex-telegram\nVersion: 1.0.61\n", false)]
    public void ArchiveSelectionRequiresExactIdentity(string output, bool matches)
        => Assert.Equal(matches, HostUpdateUpdater.MatchesArchive(output, "codex-telegram", "1.0.61", "amd64"));

    [Theory]
    [InlineData("Rollback", null, "RollbackFailed", "rollback_manifest_missing")]
    [InlineData("Rollback", "{", "RollbackFailed", "rollback_failed")]
    [InlineData("Update", null, "Failed", "update_failed_before_rollback")]
    public async Task PreflightFailureRetiresRequestAndLeavesServiceRunning(
        string action,
        string? manifest,
        string expectedState,
        string expectedOutcome)
    {
        using TemporaryDirectory root = TemporaryDirectory.Create();
        UpdaterOptions options = new() { DataRoot = root.Path, RollbackRoot = root.Path, StartNotificationTimeoutSeconds = 1 };
        if (manifest is not null)
        {
            await File.WriteAllTextAsync(options.RollbackManifestPath, manifest);
        }

        await File.WriteAllTextAsync(options.RequestPath, $$"""
        {
          "schemaVersion": 1, "requestId": "request1", "action": "{{action}}",
          "requestedAtUtc": "2026-09-18T18:00:00Z", "requestedByUserId": 42,
          "conversationKey": "123:7", "currentVersion": "1.0.61"
        }
        """);
        FailedVersionLookup commands = new();
        HostUpdateUpdater updater = new(options, commands);
        Assert.Equal(1, await updater.RunOnceAsync(CancellationToken.None));
        Assert.False(File.Exists(options.RequestPath));
        using JsonDocument state = JsonDocument.Parse(await File.ReadAllTextAsync(options.StatePath));
        Assert.Equal("request1", state.RootElement.GetProperty("requestId").GetString());
        Assert.Equal(expectedState, state.RootElement.GetProperty("state").GetString());
        Assert.Equal(expectedOutcome, state.RootElement.GetProperty("outcomeCode").GetString());
        Assert.True(state.RootElement.GetProperty("notificationPending").GetBoolean());
        Assert.Equal(0, await updater.RunOnceAsync(CancellationToken.None));
        Assert.Equal(action == "Update" ? new[] { "/usr/bin/dpkg-query" } : [], commands.Invocations);
    }

    private sealed class FailedVersionLookup : ProcessRunner
    {
        public List<string> Invocations { get; } = [];

        public override Task<ProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            Invocations.Add(fileName);
            return Task.FromResult(new ProcessResult(1, "", "package not installed"));
        }
    }

    [Fact]
    public async Task UpdaterConfigurationDerivesTheApplicationHandoffPaths()
    {
        using TemporaryDirectory root = TemporaryDirectory.Create();
        string configPath = Path.Combine(root.Path, "updater.json");
        await File.WriteAllTextAsync(configPath, $$"""
        {
          "packageName": "codex-telegram",
          "serviceName": "codex-telegram.service",
          "dataRoot": "{{root.Path.Replace("\\", "\\\\")}}/data",
          "rollbackRoot": "{{root.Path.Replace("\\", "\\\\")}}/rollback",
          "healthCheckUrl": "",
          "healthCheckTimeoutSeconds": 30,
          "healthCheckIntervalSeconds": 1,
          "healthRequestTimeoutSeconds": 2,
          "aptTimeoutMinutes": 1,
          "startNotificationTimeoutSeconds": 3
        }
        """);

        UpdaterOptions options = await UpdaterOptions.LoadAsync(configPath, CancellationToken.None);

        Assert.Equal(Path.Combine(root.Path, "data", "codex-host-update-request.json"), options.RequestPath);
        Assert.Equal(Path.Combine(root.Path, "data", "codex-host-update-state.json"), options.StatePath);
        Assert.Equal(Path.Combine(root.Path, "rollback", "last-known-good.json"), options.RollbackManifestPath);
        Assert.Equal(3, options.StartNotificationTimeoutSeconds);
    }

    [Fact]
    public void UpdaterReadsTheApplicationJsonShapeWithoutAcceptingCommandsOrPathsFromIt()
    {
        JsonSerializerOptions jsonOptions = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        };
        HostUpdateRequest request = JsonSerializer.Deserialize<HostUpdateRequest>("""
        {
          "schemaVersion": 1,
          "requestId": "abc123",
          "action": "Update",
          "requestedAtUtc": "2026-09-18T18:00:00Z",
          "requestedByUserId": 42,
          "conversationKey": "123:7",
          "currentVersion": "1.0.56",
          "targetVersion": "1.0.57",
          "expectedSha256": ""
        }
        """, jsonOptions)!;

        Assert.Equal(HostUpdateAction.Update, request.Action);
        Assert.Equal("1.0.57", request.TargetVersion);
        Assert.DoesNotContain("/", request.RequestId, StringComparison.Ordinal);
        Assert.DoesNotContain("/", request.TargetVersion, StringComparison.Ordinal);
    }
}
