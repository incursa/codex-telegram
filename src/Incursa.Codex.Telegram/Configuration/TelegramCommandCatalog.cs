using Incursa.Codex.Telegram.Options;
using Telegram.Bot.Types;

namespace Incursa.Codex.Telegram.Configuration;

/// <summary>Canonical app-owned Telegram command definitions.</summary>
internal sealed record TelegramCommandDefinition(
    string Command,
    string Description,
    bool IncludeInPicker = false,
    CodexTelegramMode? Mode = null);

/// <summary>
/// Owns the command definitions used by setup registration and the command
/// help surface. The picker intentionally includes only the everyday subset.
/// </summary>
internal static class TelegramCommandCatalog
{
    private static readonly IReadOnlyList<TelegramCommandDefinition> Definitions =
    [
        // Telegram shows these in order. Each works without arguments in private and trusted group chats.
        new("home", "Open the main menu", IncludeInPicker: true),
        new("status", "Check session progress", IncludeInPicker: true),
        new("sessions", "Switch sessions", IncludeInPicker: true),
        new("new", "Start a new session", IncludeInPicker: true),
        new("projects", "Choose a project", IncludeInPicker: true, Mode: CodexTelegramMode.GeneralPurpose),
        new("repo", "Check repository status", IncludeInPicker: true, Mode: CodexTelegramMode.Repository),
        new("queue", "Review queued prompts", IncludeInPicker: true),
        new("usage", "Check limits and resets", IncludeInPicker: true),
        new("help", "Find more commands", IncludeInPicker: true),

        new("panel", "Open private session controls"),
        new("live", "Bring the current progress card here"),
        new("project", "Select or add a project", Mode: CodexTelegramMode.GeneralPurpose),
        new("use", "Select a session by ID"),
        new("resume", "Resume a session by ID"),
        new("send", "Send a prompt now"),
        new("plan", "Ask for a plan"),
        new("answer", "Answer a planning question"),
        new("steer", "Guide work in progress"),
        new("model", "Choose a model"),
        new("thinking", "Change thinking effort"),
        new("goal", "Manage the session goal"),
        new("output", "Choose which updates to see"),
        new("tail", "Read recent messages"),
        new("turn", "Review progress or the final reply"),
        new("stop", "Stop a session and clear its queue"),
        new("kill", "Force a session to stop"),
        new("rename", "Rename a session"),
        new("forget", "Hide a stopped session"),
        new("task", "Manage an isolated task workspace"),
        new("recipe", "Browse task recipes"),
        new("handoff", "Summarize a task for review"),
        new("topic", "Manage forum sessions"),
        new("topics", "List topics and their sessions"),
        new("whoami", "Show your user, chat and topic IDs"),
        new("trust", "Allow this group or forum"),
        new("setup", "Set up voice transcription privately"),
        new("pair", "Manage read-only browser access"),
        new("runtime", "Set up, sign in or update the CLI privately"),
        new("workers", "Manage machines privately"),
        new("worker", "Inspect or manage this machine"),
        new("version", "Check the bot version"),
        new("update", "Manage bot updates"),
        new("restart", "See how to restart the bot"),
        new("doctor", "Check access and session setup"),
        new("debug", "Toggle diagnostic details"),
        new("trace", "Inspect message delivery"),
        new("outbound", "Check pending Telegram messages"),
    ];

    /// <summary>Gets the canonical definitions, including advanced slash commands.</summary>
    internal static IReadOnlyList<TelegramCommandDefinition> GetDefinitions() => Definitions;

    /// <summary>Gets a canonical description for one parser/help command.</summary>
    internal static string GetDescription(string command)
        => Definitions.FirstOrDefault(definition => definition.Command.Equals(command, StringComparison.OrdinalIgnoreCase))?.Description
            ?? "Run this command";

    /// <summary>Gets a fresh app-owned command list for one setup pass.</summary>
    internal static IReadOnlyList<BotCommand> Commands => CreateDefaultCommands();

    /// <summary>Creates a fresh compact command list for the selected mode.</summary>
    internal static IReadOnlyList<BotCommand> CreateDefaultCommands(CodexTelegramMode mode = CodexTelegramMode.GeneralPurpose)
        => Definitions
            .Where(definition => definition.IncludeInPicker && (definition.Mode is null || definition.Mode == mode))
            .Select(definition => new BotCommand { Command = definition.Command, Description = definition.Description })
            .ToArray();

    /// <summary>Alias retained for setup callers that prefer a catalog verb.</summary>
    internal static IReadOnlyList<BotCommand> GetCommands() => CreateDefaultCommands();
}
