using Incursa.Codex.Telegram.Configuration;
using Incursa.Codex.Telegram.Options;
using Telegram.Bot.Types;

namespace Incursa.Codex.Telegram.Tests;

public sealed class TelegramCommandCatalogTests
{
    [Theory]
    [InlineData(CodexTelegramMode.GeneralPurpose, "projects")]
    [InlineData(CodexTelegramMode.Repository, "repo")]
    public void PickerLeadsWithNavigationAndOnlyShowsTheRelevantWorkspaceAction(CodexTelegramMode mode, string workspace)
    {
        IReadOnlyList<BotCommand> commands = TelegramCommandCatalog.CreateDefaultCommands(mode);

        Assert.Equal(["home", "status", "sessions", "new", workspace, "queue", "usage", "help"],
            commands.Select(command => command.Command));
        Assert.All(commands, command =>
        {
            Assert.Matches("^[a-z0-9_]{1,32}$", command.Command);
            Assert.InRange(command.Description.Length, 1, 24);
            Assert.Equal(TelegramCommandCatalog.GetDescription(command.Command), command.Description);
        });
    }

    [Fact]
    public void SetupGetsIndependentListsAndCommandObjects()
    {
        IReadOnlyList<BotCommand> first = TelegramCommandCatalog.CreateDefaultCommands();
        IReadOnlyList<BotCommand> second = TelegramCommandCatalog.CreateDefaultCommands();

        Assert.NotSame(first, second);
        Assert.Equal(first.Select(command => command.Command), second.Select(command => command.Command));
        Assert.NotSame(first[0], second[0]);
    }

    [Theory]
    [InlineData("runtime")]
    [InlineData("panel")]
    [InlineData("workers")]
    [InlineData("doctor")]
    [InlineData("resume")]
    [InlineData("topic")]
    [InlineData("output")]
    [InlineData("stop")]
    public void AdvancedCommandsStayInHelpWithoutTakingUpPickerSpace(string name)
    {
        TelegramCommandDefinition definition = Assert.Single(TelegramCommandCatalog.GetDefinitions(), entry => entry.Command == name);

        Assert.False(definition.IncludeInPicker);
        Assert.Equal(definition.Description, TelegramCommandCatalog.GetDescription(name.ToUpperInvariant()));
    }
}
