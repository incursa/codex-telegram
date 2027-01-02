using System.Collections.Concurrent;
using System.Text;
using Incursa.Codex.Telegram.Configuration;
using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Services;

namespace Incursa.Codex.Telegram.Telegram;

internal sealed partial class TelegramCodexBotCommandHandler
{
    private readonly Func<string?, CodexTelegramMode, CancellationToken, Task<string>> _menuSync;
    private readonly ConcurrentDictionary<TelegramConversationScope, TelegramInputCaptureMode> _inputModes = new();

    private static string CardLabel(string value, int limit = 42)
    {
        string text = SingleLine(value).Trim();
        if (text.Length <= limit)
        {
            return text;
        }

        int end = limit - 1;
        if (char.IsHighSurrogate(text[end - 1]))
        {
            end--;
        }
        return text[..end].TrimEnd() + "…";
    }

    private async Task HandleHomeAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken token)
    {
        var scope = message.ConversationScope;
        CodexSessionSummary? session;
        bool hadSelection = await _stateStore.GetActiveSessionIdAsync(scope, token) != null;
        try
        {
            session = hadSelection ? (await ResolveActiveSessionAsync(scope, token, message.UserId)).Session : null;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            await ReplyAsync(sender, message, "Session unavailable\n\nCheck the CLI and your queue before sending another message.",
                HomeControls(message, true), token, includeNavigationButtons: false);
            return;
        }

        var queue = await _stateStore.ListQueuedPromptsAsync(message.UserId, scope, token);
        bool paused = await _stateStore.IsQueuePausedAsync(scope, token);
        bool uncertain = queue.Any(item => item.DispatchId != null && !item.Sending);
        StringBuilder text = new(session is null ? "Get started" : $"Home · {CardLabel(session.Name)}");
        if (IsRepositoryMode)
        {
            text.AppendLine().Append($"Repository · {CardLabel(_repositoryDisplayLabel ?? CodexTextFormatting.ResolveProjectName(_configuredRepositoryPath))}");
        }
        else if (await _stateStore.GetActiveProjectWorkingDirectoryAsync(scope, token) is { } directory)
        {
            text.AppendLine().Append($"New sessions · {CardLabel(CodexTextFormatting.ResolveProjectName(directory))}");
        }

        else if (IsRuntimeOperator(message) && ValidatedDefaultDirectory() is { } fallback
            && (await ListProjectChoicesAsync(token)).Count == 0)
        {
            text.AppendLine().Append($"New sessions · {CardLabel(CodexTextFormatting.ResolveProjectName(fallback))}");
        }

        if (session is null)
        {
            text.AppendLine().AppendLine();
            if (hadSelection)
            {
                text.AppendLine("The previous session is unavailable.");
            }
            text.Append("Choose a session or send a message to start one.");
            if (IsRuntimeOperator(message))
            {
                text.AppendLine().Append("First time here? Open CLI setup to install or sign in.");
            }
        }
        else
        {
            text.AppendLine().Append(_turnCoordinator.GetActiveTurnId(session.Id) is not null
                ? IsPrivateChat(message) && _outputModeState.CurrentMode == TelegramOutputPresentationMode.LiveCard
                    ? "Working · Use /live to bring progress here."
                    : "Working · Open Session for progress."
                : "Send a message to continue.");
        }

        if (uncertain || paused || queue.Count > 0)
        {
            text.AppendLine().Append(uncertain ? "Check Queue before sending again."
                : paused ? $"Queue paused · {queue.Count} pending" : $"Queue · {queue.Count} pending");
        }
        if (IsRuntimeOperator(message) && _runtimeSetup?.MaintenanceSummary is { } advisory)
        {
            text.AppendLine().Append(advisory);
        }

        await ReplyAsync(sender, message, text.ToString(), HomeControls(message, session is null), token, includeNavigationButtons: false);
    }

    private IReadOnlyList<IReadOnlyList<TelegramReplyButton>> HomeControls(TelegramInboundMessage message, bool empty)
    {
        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        if (!empty)
        {
            rows.Add([new("Session", "nav:status"), new("Queue", "panel:queue")]);
        }
        else if (IsRuntimeOperator(message))
        {
            rows.Add([new("CLI setup", "runtime:status"), new("Bot menu", "nav:sync")]);
        }
        rows.Add([new("New session", "new:_"), new("Sessions", "nav:sessions")]);
        rows.Add([IsRepositoryMode ? new("Repository", "nav:repository") : new("Projects", "nav:projects"),
            empty ? new("Queue", "panel:queue") : new("Usage", "nav:usage")]);
        rows.Add([new("Settings", "nav:settings"), new("Help", "nav:help")]);
        return rows;
    }

    private async Task ShowSettingsAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken token)
    {
        bool canConfigure = IsRuntimeOperator(message);
        TelegramReplyButton usage = new("Usage", "nav:usage");
        List<IReadOnlyList<TelegramReplyButton>> rows = [
            [new("Reply style", "output:mode"), canConfigure ? new("Text input", "inputmode:show") : usage],
        ];
        StringBuilder text = new($"Settings\n\nReplies · {ReplyStyle(_outputModeState.CurrentMode)}");
        if (canConfigure)
        {
            text.AppendLine().Append($"Text · {InputModeLabel(InputMode(message))}");
        }
        if (await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, token) is { } id)
        {
            rows.Add([new("Model", $"model:{id}"), new("Thinking", $"thinking:{id}")]);
            text.AppendLine().Append("Model and thinking apply to this session.");
        }
        if (canConfigure)
        {
            text.AppendLine().AppendLine().Append($"Bot · {GetApplicationVersion()}\nCLI setup manages Codex separately.");
            rows.Add([new("CLI setup", "runtime:status"), new("Machines", "workers:list")]);
            rows.Add([usage, new("Update bot menu", "nav:sync")]);
        }
        rows.Add([new("Home", "nav:home"), new("Help", "nav:help")]);
        await ReplyAsync(sender, message, text.ToString(), rows, token, includeNavigationButtons: false);
    }

    private TelegramInputCaptureMode InputMode(TelegramInboundMessage message)
        => IsRuntimeOperator(message) && _inputModes.TryGetValue(message.ConversationScope, out var mode)
            ? mode : _inputOptions.DefaultCaptureMode;

    private static string InputModeLabel(TelegramInputCaptureMode mode) => mode switch
    {
        TelegramInputCaptureMode.BundleAlways => "Draft first",
        TelegramInputCaptureMode.BundleWhenActiveOrMedia => "Send directly",
        _ => "Immediate input",
    };

    private Task HandleInputModeAsync(TelegramInboundMessage message, string choice, ITelegramBotMessageSender sender, CancellationToken token)
    {
        if (!IsRuntimeOperator(message))
        {
            return ReplyAsync(sender, message, "Only the operator can change text input in private chat.", null, token, includeNavigationButtons: false);
        }

        var scope = message.ConversationScope;
        switch (choice)
        {
            case "quick":
                _inputModes[scope] = TelegramInputCaptureMode.BundleWhenActiveOrMedia;
                break;
            case "draft":
                _inputModes[scope] = TelegramInputCaptureMode.BundleAlways;
                break;
            case "reset":
                _inputModes.TryRemove(scope, out _);
                break;
        }

        var current = InputMode(message);
        string source = _inputModes.ContainsKey(scope) ? "until restart" : "default";
        TelegramReplyButton Choice(TelegramInputCaptureMode mode, string value)
            => new((current == mode ? "✓ " : "") + InputModeLabel(mode), $"inputmode:{value}");
        return ReplyAsync(sender, message,
            $"Text input · {InputModeLabel(current)} ({source})\n\n" +
            "Send directly · Short text starts work when idle. Busy sessions, files, voice and long pastes use drafts.\n\n" +
            "Draft first · Review a message or add more before sending.\n\n" +
            "Applies here only. Any open draft stays open.",
            [
                [Choice(TelegramInputCaptureMode.BundleWhenActiveOrMedia, "quick"), Choice(TelegramInputCaptureMode.BundleAlways, "draft")],
                [new("Use default", "inputmode:reset"), new("Reply style", "output:mode")],
                [new("Settings", "nav:settings"), new("Home", "nav:home")],
            ], token, includeNavigationButtons: false);
    }

    private Task PreviewMenuSyncAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken token)
    {
        var apply = Confirm(message, "Apply menu", "sync-menu", "");
        string commands = string.Join("  ", TelegramCommandCatalog.CreateDefaultCommands(_workspaceMode).Select(item => "/" + item.Command));
        return ReplyAsync(sender, message,
            $"Update Telegram menu?\n\n{commands}\n\nThis replaces the bot’s default commands for everyone and enables the Menu button. Existing Mini App buttons stay in place.\n\nThe bot and CLI versions stay the same.",
            [[apply, new("Cancel", $"dismiss:{apply.CallbackData["confirm:".Length..]}")]], token, includeNavigationButtons: false);
    }

    private async Task SyncMenuAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken token)
    {
        string result;
        try
        {
            result = await _menuSync(_options.Token, _workspaceMode, token);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            result = "Couldn’t verify the Telegram menu. Check the connection and try again from Settings.";
        }
        await ReplyAsync(sender, message, result, [[new("Settings", "nav:settings"), new("Home", "nav:home")]], token, includeNavigationButtons: false);
    }

    private Task ShowHelpAsync(TelegramInboundMessage message, string section, ITelegramBotMessageSender sender, CancellationToken token)
    {
        string topic = section.Trim().ToLowerInvariant();
        string? text = topic switch
        {
            "work" => "Send a request\n\nType a message or attach a file. Send a voice note if transcription is set up.\n\n/plan followed by a request asks for a plan first.\n/answer replies to an open question.\n/steer changes direction while work runs.\n/queue shows what’s next.",
            "sessions" => "Sessions\n\n/new starts a fresh conversation.\n/sessions switches between sessions.\n/sessions all shows older work.\n/status opens the current session.\n/tail shows recent output.\n\n" +
                (IsRepositoryMode ? "/repo shows the configured repository." : "/projects chooses where new sessions start."),
            "recover" => "Check a stalled request\n\n1. Open Session to check progress. Use /live in private chat to bring a live card here.\n2. Check /tail for the last reply.\n3. Review /queue before sending again.\n\nUse /doctor for routing problems. In groups, try /send followed by your request if plain text gets no response.",
            "setup" when IsRuntimeOperator(message) => "Bot and CLI setup\n\n/runtime checks Codex and sign-in.\n/runtime check looks for CLI upgrades.\n/version shows the bot version.\n\nUse Settings to update the Telegram menu. Never paste a token or sign-in code here.",
            "all" => "Commands\n\n" + string.Join('\n', TelegramCommandCatalog.GetDefinitions()
                .Where(item => item.Mode is null || item.Mode == _workspaceMode)
                .Where(item => item.Command is not ("workers" or "runtime") || IsRuntimeOperator(message))
                .Where(item => item.Command is not ("panel" or "setup" or "live") || IsPrivateChat(message))
                .Select(item => $"/{item.Command} · {item.Description}")),
            _ => null,
        };
        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        if (text is null)
        {
            text = "Help\n\nSend a message to start or continue work. Open /home for the menu or /status to see what’s running.\n\nWhat do you need help with?";
            rows.Add([new("Sending work", "guide:work"), new("Sessions", "guide:sessions")]);
            rows.Add([new("Troubleshooting", "guide:recover"), new("Commands", "guide:all")]);
            if (IsRuntimeOperator(message))
            {
                rows.Add([new("Bot and CLI setup", "guide:setup")]);
            }
            rows.Add([new("Home", "nav:home")]);
        }
        else
        {
            if (topic == "setup")
            {
                rows.Add([new("CLI setup", "runtime:status"), new("Settings", "nav:settings")]);
            }
            else if (topic != "all")
            {
                rows.Add([new("Session", "nav:status"), topic == "sessions" ? new("Sessions", "nav:sessions") : new("Queue", "panel:queue")]);
            }
            rows.Add([new("Back to help", "nav:help"), new("Home", "nav:home")]);
        }
        return ReplyAsync(sender, message, text, rows, token, includeNavigationButtons: false);
    }
}
