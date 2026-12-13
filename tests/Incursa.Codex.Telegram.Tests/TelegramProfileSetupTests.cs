using Incursa.Codex.Telegram.Configuration;
using Incursa.Codex.Telegram.Options;
using Telegram.Bot.Types;

namespace Incursa.Codex.Telegram.Tests;

public sealed class TelegramProfileSetupTests
{
    [Fact]
    public void CommandCatalogIsAppOwnedAndReturnsFreshLists()
    {
        IReadOnlyList<BotCommand> first = TelegramCommandCatalog.CreateDefaultCommands();
        IReadOnlyList<BotCommand> second = TelegramCommandCatalog.CreateDefaultCommands();

        Assert.Equal(first.Select(command => command.Command), second.Select(command => command.Command));
        Assert.Contains(first, command => command.Command == "doctor");
        Assert.Contains(first, command => command.Command == "topic");
        Assert.Contains(first, command => command.Command == "home");
        Assert.Contains(first, command => command.Command == "resume");
        Assert.DoesNotContain(first, command => command.Command is "model" or "thinking" or "debug" or "outbound");
        Assert.DoesNotContain(first, command => command.Command.StartsWith('/'));
        Assert.NotSame(first, second);
    }

    [Fact]
    public void RepositoryCommandCatalogOmitsProjectSwitchingAndAddsRepositorySummary()
    {
        IReadOnlyList<BotCommand> commands = TelegramCommandCatalog.CreateDefaultCommands(CodexTelegramMode.Repository);

        Assert.Contains(commands, command => command.Command == "repo");
        Assert.DoesNotContain(commands, command => command.Command is "project" or "projects");
    }

    [Fact]
    public async Task ApplyRunsAppOwnedOperationsIncludingOptedInProfileFields()
    {
        FakeProfileClient client = new();
        TelegramProfileSetup setup = new(client);

        TelegramProfileSetupResult result = await setup.ApplyAsync(
            "123456:token-value",
            new TelegramProfileSetupOptions
            {
                Name = "A name",
                Description = "A description",
                ShortDescription = "A short description",
            });

        Assert.True(result.Succeeded);
        Assert.Equal(["setMyCommands", "setChatMenuButton", "setMyName", "setMyDescription", "setMyShortDescription"], client.Operations);
        Assert.All(result.Operations.Take(2), operation => Assert.Equal(TelegramSetupOperationStatus.Succeeded, operation.Status));
        Assert.All(result.Operations, operation => Assert.Equal(TelegramSetupOperationStatus.Succeeded, operation.Status));
    }

    [Fact]
    public async Task ExplicitManualOwnershipLeavesProfileFieldUntouched()
    {
        FakeProfileClient client = new();
        TelegramProfileSetupResult result = await new TelegramProfileSetup(client).ApplyAsync(
            "123456:token-value",
            new TelegramProfileSetupOptions
            {
                Name = "BotFather name",
                NameOwnership = TelegramSetupOwnership.Manual,
            });

        TelegramSetupOperationResult name = Assert.Single(result.Operations, operation => operation.Operation == "setMyName");
        Assert.Equal(TelegramSetupOperationStatus.Skipped, name.Status);
        Assert.DoesNotContain("setMyName", client.Operations);
    }

    [Fact]
    public async Task OneFailureDoesNotHideOtherOperationResultsOrToken()
    {
        FakeProfileClient client = new()
        {
            Failure = new InvalidOperationException("request included 123456:token-value"),
            FailureOperation = "setMyCommands",
        };
        TelegramProfileSetup setup = new(client);

        TelegramProfileSetupResult result = await setup.ApplyAsync("123456:token-value");

        Assert.True(result.HasFailures);
        Assert.Equal(2, result.Operations.Count);
        Assert.Contains("[redacted]", result.Operations[0].FailureReason);
        Assert.DoesNotContain("123456:token-value", result.Operations[0].FailureReason);
        Assert.Equal(TelegramSetupOperationStatus.Failed, result.Operations[0].Status);
        Assert.Equal(TelegramSetupOperationStatus.Succeeded, result.Operations[1].Status);
    }

    [Fact]
    public async Task FailedProfilePhotoIncludesBotFatherFallbackWithoutLeakingPath()
    {
        FakeProfileClient client = new()
        {
            Failure = new InvalidOperationException("photo failed"),
            FailureOperation = "setMyProfilePhoto",
        };
        TelegramProfileSetup setup = new(client);

        TelegramProfileSetupResult result = await setup.ApplyAsync(
            "123456:token-value",
            new TelegramProfileSetupOptions
            {
                ProfilePhotoPath = "C:\\private\\photo.jpg",
                ProfilePhotoOwnership = TelegramSetupOwnership.AppManaged,
            });

        TelegramSetupOperationResult photo = Assert.Single(result.Operations, operation => operation.Operation == "setMyProfilePhoto");
        Assert.Equal(TelegramSetupOperationStatus.Failed, photo.Status);
        Assert.Contains("@BotFather", photo.BotFatherFallback);
        Assert.DoesNotContain("C:\\private", photo.BotFatherFallback);
    }

    [Fact]
    public async Task PreviewIsOfflineAndModeAwareEvenWithoutAToken()
    {
        var client = new FakeProfileClient();
        var sync = CreateSync(client, new(), new(), mode: CodexTelegramMode.Repository);
        using var output = new StringWriter();
        Assert.Equal(0, await sync.RunAsync(TelegramProfileAction.Preview, output, CancellationToken.None));
        Assert.Contains("/drafts", output.ToString());
        Assert.Contains("/repo", output.ToString());
        Assert.DoesNotContain("/projects", output.ToString());
        Assert.Empty(client.Operations);
        Assert.Equal(2, await sync.RunAsync(TelegramProfileAction.Apply, output, CancellationToken.None));
        Assert.Empty(client.Operations);
    }

    [Fact]
    public async Task StartupSyncRequiresBothEnabledBotAndExplicitOptIn()
    {
        foreach (bool enabled in new[] { false, true })
        {
            foreach (bool optedIn in new[] { false, true })
            {
                var client = new FakeProfileClient();
                using var sync = CreateSync(client, new() { SyncOnStartup = optedIn },
                    new() { Enabled = enabled, Token = "123456:test-token" });
                await sync.StartAsync(CancellationToken.None);
                await sync.ExecuteTask!;
                if (enabled && optedIn)
                {
                    Assert.Equal(["setMyCommands"], client.Operations);
                }
                else
                {
                    Assert.Empty(client.Operations);
                }
            }
        }
    }

    [Fact]
    public async Task InvalidMiniAppOrProfileTextPreventsPartialUpdates()
    {
        var client = new FakeProfileClient();
        var settings = new TelegramProfileOptions { MenuButton = TelegramMenuChoice.MiniApp };
        var miniApp = new TelegramMiniAppOptions { Enabled = true, PublicUrl = "http://example.com" };
        using var sync = CreateSync(client, settings, new() { Token = "123456:test-token" }, miniApp);
        Assert.Equal(2, await sync.RunAsync(TelegramProfileAction.Apply, TextWriter.Null, CancellationToken.None));
        miniApp.PublicUrl = "https://example.com/app";
        settings.ShortDescription = new string('a', 121);
        Assert.Equal(2, await sync.RunAsync(TelegramProfileAction.Apply, TextWriter.Null, CancellationToken.None));
        Assert.Empty(client.Operations);
        settings.ShortDescription = "Private assistant";
        settings.ManageCommands = false;
        Assert.Equal(0, await sync.RunAsync(TelegramProfileAction.Apply, TextWriter.Null, CancellationToken.None));
        Assert.Equal(["setChatMenuButton", "setMyShortDescription"], client.Operations);
        Assert.Equal(miniApp.PublicUrl, Assert.IsType<MenuButtonWebApp>(client.Menu).WebApp.Url);
    }

    [Fact]
    public async Task ProfileSyncReportsPartialFailureWithoutEchoingRawTelegramErrors()
    {
        var client = new FakeProfileClient
        {
            FailureOperation = "setMyCommands",
            Failure = new InvalidOperationException("123456:test-token and private path"),
        };
        var settings = new TelegramProfileOptions { Name = "Example", Description = "Sample", MenuButton = TelegramMenuChoice.Commands };
        using var sync = CreateSync(client, settings, new() { Token = "123456:test-token" });
        using var output = new StringWriter();
        Assert.Equal(1, await sync.RunAsync(TelegramProfileAction.Apply, output, CancellationToken.None));
        Assert.Equal(["setMyCommands", "setChatMenuButton", "setMyName", "setMyDescription"], client.Operations);
        Assert.IsType<MenuButtonCommands>(client.Menu);
        Assert.Contains("setMyCommands: Failed", output.ToString());
        Assert.DoesNotContain("test-token", output.ToString());
        Assert.DoesNotContain("private path", output.ToString());
    }

    [Fact]
    public void ProfileCommandsDoNotStartTheHostOrSwallowConfigOptions()
    {
        var preview = ApplicationCommandLine.Parse(["--preview-telegram-profile", "--config", "settings.json", "--TelegramProfile:MenuButton=Keep"]);
        Assert.Equal(TelegramProfileAction.Preview, preview.ProfileAction);
        Assert.Equal("settings.json", preview.ConfigPath);
        Assert.Equal(["--TelegramProfile:MenuButton=Keep"], preview.ConfigurationArgs);
        Assert.Equal(TelegramProfileAction.Apply, ApplicationCommandLine.Parse(["--sync-telegram-profile"]).ProfileAction);
        Assert.Throws<ArgumentException>(() => ApplicationCommandLine.Parse(["--sync-telegram-profile", "--preview-telegram-profile"]));
        Assert.Throws<ArgumentException>(() => ApplicationCommandLine.Parse(["--run", "--sync-telegram-profile"]));
        Assert.Throws<ArgumentException>(() => ApplicationCommandLine.Parse(["--menu", "--preview-telegram-profile"]));
    }

    private static TelegramProfileSync CreateSync(FakeProfileClient client, TelegramProfileOptions settings, TelegramBotOptions bot,
        TelegramMiniAppOptions? miniApp = null, CodexTelegramMode mode = CodexTelegramMode.GeneralPurpose)
        => new(client,
            Microsoft.Extensions.Options.Options.Create(settings),
            Microsoft.Extensions.Options.Options.Create(bot),
            Microsoft.Extensions.Options.Options.Create(new CodexTelegramOptions { Mode = mode }),
            Microsoft.Extensions.Options.Options.Create(miniApp ?? new TelegramMiniAppOptions()));

    private sealed class FakeProfileClient : ITelegramProfileSetupClient
    {
        public List<string> Operations { get; } = [];

        public MenuButton? Menu { get; private set; }

        public Exception? Failure { get; init; }

        public string? FailureOperation { get; init; }

        public Task SetMyCommandsAsync(string token, IEnumerable<BotCommand> commands, string? languageCode, CancellationToken cancellationToken)
            => RunAsync("setMyCommands");

        public Task SetChatMenuButtonAsync(string token, long? chatId, MenuButton menuButton, CancellationToken cancellationToken)
        {
            Menu = menuButton;
            return RunAsync("setChatMenuButton");
        }

        public Task SetMyNameAsync(string token, string name, string? languageCode, CancellationToken cancellationToken)
            => RunAsync("setMyName");

        public Task SetMyDescriptionAsync(string token, string description, string? languageCode, CancellationToken cancellationToken)
            => RunAsync("setMyDescription");

        public Task SetMyShortDescriptionAsync(string token, string shortDescription, string? languageCode, CancellationToken cancellationToken)
            => RunAsync("setMyShortDescription");

        public Task SetMyProfilePhotoAsync(string token, string profilePhotoPath, CancellationToken cancellationToken)
            => RunAsync("setMyProfilePhoto");

        private Task RunAsync(string operation)
        {
            Operations.Add(operation);
            return Failure is not null && (FailureOperation is null || FailureOperation == operation)
                ? Task.FromException(Failure)
                : Task.CompletedTask;
        }
    }
}
