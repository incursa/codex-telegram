using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Services;

namespace Incursa.Codex.Telegram.Telegram;

internal sealed partial class TelegramCodexBotCommandHandler
{
    private readonly ICodexCoordinatorWorkerStore? _workerStore;
    private readonly CodexRemoteWorkerControlRelay? _workerRelay;
    private readonly CodexCoordinatorOptions? _coordinatorOptions;
    private sealed record Confirmation(long Owner, TelegramConversationScope Scope, string Action, string Target, string? Turn, DateTimeOffset Until);
    private readonly ConcurrentDictionary<string, Confirmation> _confirmations = new();

    private TelegramReplyButton Confirm(TelegramInboundMessage message, string label, string action, string target, string? turn = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (var pair in _confirmations.Where(pair => pair.Value.Until <= now))
        {
            _confirmations.TryRemove(pair.Key, out _);
        }
        string key = Guid.NewGuid().ToString("N");
        _confirmations[key] = new(message.UserId, message.ConversationScope, action, target, turn, now.AddMinutes(2));
        return new(label, $"confirm:{key}");
    }

    private async Task BringLiveCardHereAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken token)
    {
        if (!IsPrivateChat(message))
        {
            await ReplyAsync(sender, message, "Use /status here. Bring a live card forward in private chat with /live.", null, token);
            return;
        }
        if (_outputModeState.CurrentMode != TelegramOutputPresentationMode.LiveCard)
        {
            await ReplyAsync(sender, message, $"Reply style · {ReplyStyle(_outputModeState.CurrentMode)}\nUse Session to check progress without changing the reply style.",
                [[new("Session", "nav:status"), new("Settings", "nav:settings")]], token, includeNavigationButtons: false);
            return;
        }
        string? session = await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, token);
        if (session is null || _turnCoordinator.GetActiveTurnId(session) is not { } turn)
        {
            await ReplyAsync(sender, message, "Nothing is running here. Send a message to start work.", null, token);
            return;
        }
        if (!await _turnOutputRelay.RestoreLiveCardAsync(session, turn, message.ConversationScope, token))
        {
            await ReplyAsync(sender, message, "No live card available. Check Session for the latest activity.", null, token);
        }
    }

    private async Task OpenPanelAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken token)
    {
        if (!IsPrivateChat(message))
        {
            await ReplyAsync(sender, message, "Open /panel in private chat. Use /status here.", null, token);
            return;
        }

        try
        {
            if (await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, token) is not null)
            {
                await HandleStatusAsync(message, "", sender, token);
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await ReplyAsync(sender, message, "Session details unavailable. Check CLI readiness and review the queue before retrying.",
                HomeControls(message, false), token, includeNavigationButtons: false);
            return;
        }
        await ReplyAsync(sender, message, "No session selected. Choose a session or start one. Use Queue to review pending work.",
            HomeControls(message, true), token, includeNavigationButtons: false);
    }

    private async Task<TelegramSessionStatusCard> AddPanelControlsAsync(TelegramInboundMessage message, string id,
        TelegramSessionStatusCard card, CancellationToken token)
    {
        List<IReadOnlyList<TelegramReplyButton>> rows = [.. card.Buttons];
        string? activeTurn = _turnCoordinator.GetActiveTurnId(id);
        bool selected = await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, token) == id;
        bool question = IsPrivateChat(message) && _planInputCoordinator.Review(message.ConversationScope, id) != null;
        if (question)
        {
            rows.Insert(0, [new("Answer question", $"review:{id}")]);
        }
        if (activeTurn != null && selected && IsPrivateChat(message))
        {
            rows.Add([Confirm(message, "Interrupt and pause queue", "interrupt", id, activeTurn)]);
        }
        bool hasHistory = rows.SelectMany(row => row).Any(button => button.CallbackData == $"tail:{id}");
        List<TelegramReplyButton> tools = [hasHistory ? new("Model", $"model:{id}") : new("History", $"tail:{id}"), new("Queue", "panel:queue")];
        if (activeTurn != null && selected && IsPrivateChat(message) && _outputModeState.CurrentMode == TelegramOutputPresentationMode.LiveCard)
        {
            tools.Add(Confirm(message, "Live here", "restore", id, activeTurn));
        }
        rows.Add(tools);
        rows.Add([new("More", $"more:{id}"), new("Refresh", $"status:{id}"), new("Home", "nav:home")]);
        if (!IsPrivateChat(message))
        {
            return new(card.Text, rows);
        }
        StringBuilder text = new(card.Text);
        if (question)
        {
            text.AppendLine().Append("A question needs your answer.");
        }
        var task = await _supervisionLedger.GetTaskForSessionAsync(message.UserId, id, token);
        if (task?.LatestRun is { } run)
        {
            if (run.State is CodexSupervisionRunState.Unknown or CodexSupervisionRunState.Interrupted)
            {
                text.AppendLine().Append($"Last run · {run.State}. Check History and Queue before retrying.");
            }
        }
        var queue = await _stateStore.ListQueuedPromptsAsync(message.UserId, message.ConversationScope, token);
        if (queue.Any(item => item.SessionId == id && item.DispatchId != null && !item.Sending))
        {
            text.AppendLine().Append("Queue paused. Check History, then review the uncertain send in Queue.");
        }
        else if (await _stateStore.IsQueuePausedAsync(message.ConversationScope, token))
        {
            text.AppendLine().Append("Queue paused. Open Queue to resume.");
        }
        return new(text.ToString(), rows);
    }

    private async Task ShowSessionOptionsAsync(TelegramInboundMessage message, string value, ITelegramBotMessageSender sender, CancellationToken token)
    {
        var resolved = await ResolveSessionAsync(message.ConversationScope, value, token, message.UserId);
        if (resolved.Session is not { } session)
        {
            await ReplyAsync(sender, message, resolved.Message, BuildNoSessionButtons(IsRepositoryMode), token, includeNavigationButtons: false);
            return;
        }

        string id = session.Id;
        List<IReadOnlyList<TelegramReplyButton>> rows =
        [
            [new("Model", $"model:{id}"), new("Thinking", $"thinking:{id}")],
            [new("Updates", $"turn:updates|{id}"), new("Reply style", "output:mode")],
            [new("Usage", "nav:usage"), IsPrivateChat(message) ? new("Approvals", $"review:{id}") : new("History", $"tail:{id}")],
        ];
        var activeTurn = _turnCoordinator.GetActiveTurnId(id);
        bool selected = await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, token) == id;
        if (IsPrivateChat(message) && selected && activeTurn != null && _outputModeState.CurrentMode == TelegramOutputPresentationMode.LiveCard)
        {
            rows.Add([Confirm(message, "Restore live card", "restore", id, activeTurn)]);
        }
        rows.Add([new("Diagnostics", $"trace:{id}"), selected ? new("Stop session", $"stop:{id}") : new("Select session", $"use:{id}")]);
        rows.Add([new("Back", $"status:{id}"), new("Home", "nav:home")]);
        await ReplyAsync(sender, message, $"Session options · {CardLabel(session.Name)}\n\nSession ID · {GetShortSessionId(id)}", rows, token, includeNavigationButtons: false);
    }

    private async Task HandleControlAsync(TelegramInboundMessage message, string kind, string value,
        ITelegramBotMessageSender sender, CancellationToken token)
    {
        if (kind == "workers")
        {
            await HandleWorkersAsync(message, value, sender, token);
            return;
        }

        if (kind == "panel" && value == "queue")
        {
            await HandleQueueAsync(message, "", sender, token);
            return;
        }

        if (kind == "recover")
        {
            string[] parts = value.Split('|');
            if (parts is ["show", var id])
            {
                var queue = await _stateStore.ListQueuedPromptsAsync(message.UserId, message.ConversationScope, token);
                if (queue.SingleOrDefault(item => item.DispatchId == id && !item.Sending) is { } prompt)
                {
                    await ReplyAsync(sender, message,
                        $"Delivery uncertain for {GetShortQueuedPromptId(prompt.Id)} in {prompt.SessionName}. Check history first. Retry can repeat work. Remove leaves the original turn alone.",
                        [[new("History", $"tail:{prompt.SessionId}"), new("Back", "panel:queue")],
                         [Confirm(message, "Retry once", "retry", id), Confirm(message, "Remove", "remove", id)]], token, includeNavigationButtons: false);
                    return;
                }
            }
        }
        if (kind is "confirm" or "dismiss" && _confirmations.TryGetValue(value, out var pending)
            && pending.Owner == message.UserId && pending.Scope == message.ConversationScope
            && _confirmations.TryRemove(value, out _) && pending.Until > DateTimeOffset.UtcNow)
        {
            if (kind == "dismiss")
            {
                await ShowSettingsAsync(message, sender, token);
                return;
            }
            if (pending.Action == "sync-menu" && IsRuntimeOperator(message))
            {
                await SyncMenuAsync(message, sender, token);
                return;
            }
            if (pending.Action is "retry" or "remove" && await _stateStore.ResolveDispatchAsync(
                pending.Target, message.UserId, message.ConversationScope, pending.Action == "retry", token))
            {
                await ReplyWithQueueListAsync(message, sender, false, pending.Action == "retry" ? "Queued for retry." : "Removed from queue.", token);
                return;
            }
            if (pending.Action == "restore" && IsPrivateChat(message) && pending.Turn != null
                && _turnCoordinator.GetActiveTurnId(pending.Target) == pending.Turn
                && await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, token) == pending.Target)
            {
                bool restored = await _turnOutputRelay.RestoreLiveCardAsync(pending.Target, pending.Turn, message.ConversationScope, token);
                if (!restored)
                {
                    await ReplyAsync(sender, message, "Live card unavailable. Refresh /panel or check /tail.", null, token);
                }
                return;
            }
            if (pending.Action == "interrupt" && IsPrivateChat(message) && pending.Turn != null
                && _turnCoordinator.GetActiveTurnId(pending.Target) == pending.Turn
                && await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, token) == pending.Target)
            {
                await _stateStore.SetQueuePausedAsync(message.ConversationScope, true, token);
                try
                {
                    await _turnCoordinator.InterruptAsync(pending.Target, pending.Turn, token);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    await ReplyAsync(sender, message, "Interrupt unconfirmed. Your queue is paused. Check /panel before /queue resume.", null, token);
                    return;
                }
                await ReplyAsync(sender, message, "Interrupt requested. Your queue is paused. Check /panel before /queue resume.",
                    [[new("Panel", "panel:open"), new("Queue", "panel:queue")]], token, includeNavigationButtons: false);
                return;
            }
            if (pending.Action == "stop" && _turnCoordinator.GetActiveTurnId(pending.Target) == pending.Turn
                && await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, token) == pending.Target)
            {
                await HandleStopAsync(message, pending.Target, sender, token);
                return;
            }
            if (pending.Action is "drain" or "resume")
            {
                await HandleWorkersAsync(message, "list", sender, token, pending);
                return;
            }
        }
        if (kind == "stop" && await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, token) == value)
        {
            await ReplyAsync(sender, message, $"Stop session {GetShortSessionId(value)}? This also clears its queued messages.",
                [[Confirm(message, "Stop and clear", "stop", value, _turnCoordinator.GetActiveTurnId(value)), new("Cancel", $"status:{value}")]],
                token, includeNavigationButtons: false);
            return;
        }
        if (IsPrivateChat(message))
        {
            if (kind == "panel" && value is "pause" or "resume")
            {
                await HandleQueueAsync(message, value, sender, token);
                return;
            }
            if (kind == "panel" && value == "open")
            {
                await OpenPanelAsync(message, sender, token);
                return;
            }
            if (kind == "panel" && value == "usage")
            {
                await HandleUsageAsync(message, sender, token);
                return;
            }
            if (kind == "review")
            {
                var question = _planInputCoordinator.Review(message.ConversationScope, value);
                List<IReadOnlyList<TelegramReplyButton>> buttons = question is null ? [] : [.. question.Buttons];
                buttons.Add([new("Back", $"status:{value}")]);
                var task = await _supervisionLedger.GetTaskForSessionAsync(message.UserId, value, token);
                StringBuilder text = new(question?.Text ?? "No pending question. Command and file permissions follow host policy.");
                if (task?.LatestRun is { } run)
                {
                    var decisions = await _supervisionLedger.ListApprovalsAsync(message.UserId, token);
                    foreach (var item in decisions.Where(item => item.RunId == run.RunId).OrderByDescending(item => item.UpdatedAt).Take(5))
                    {
                        text.AppendLine().Append($"{item.ActionKind} · {item.State} · {FormatRelativeAge(item.UpdatedAt)}");
                    }
                }
                await ReplyAsync(sender, message, text.ToString(), buttons, token, includeNavigationButtons: false);
                return;
            }
        }
        await ReplyAsync(sender, message, "This control is unavailable or expired. Refresh /panel or /queue.", null, token);
    }

    private static string WorkerKey(CodexWorkerSnapshot worker)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{worker.IsRemote}|{worker.WorkerId}|{worker.RegisteredAtUtc.UtcTicks}|{worker.ControlPlaneUrl}")))[..32];

    private async Task HandleWorkersAsync(TelegramInboundMessage message, string action, ITelegramBotMessageSender sender,
        CancellationToken token, Confirmation? change = null)
    {
        if (!IsRuntimeOperator(message) || _workerRegistry is null)
        {
            await ReplyAsync(sender, message, "Machine controls require the designated operator in private chat.", null, token);
            return;
        }

        try
        {
            var local = await _workerRegistry.GetSnapshotAsync(token);
            List<CodexWorkerSnapshot> machines = [local];
            if (_coordinatorOptions is { Enabled: true } options && _workerStore != null)
            {
                machines.AddRange((await _workerStore.ListAsync(token)).Where(worker => worker.IsRemote && worker.WorkerId != local.WorkerId
                    && (options.AllowedWorkerIds.Count == 0 || options.AllowedWorkerIds.Contains(worker.WorkerId, StringComparer.Ordinal))));
            }

            StringBuilder text = new("Machines · active / capacity");
            List<IReadOnlyList<TelegramReplyButton>> rows = [];
            int page = int.TryParse(action, out int n) ? Math.Clamp(n, 0, (machines.Count - 1) / 8) : 0;
            if (change != null || action.StartsWith("pick|", StringComparison.Ordinal))
            {
                var worker = machines.SingleOrDefault(item => WorkerKey(item) == (change?.Target ?? action[5..]));
                if (worker == null || !CanControl(worker))
                {
                    throw new InvalidOperationException();
                }
                string operation = worker.State == CodexWorkerState.Draining ? "resume" : "drain";
                if (change == null)
                {
                    await ReplyAsync(sender, message, $"{operation} {worker.WorkerId}? Draining blocks new leases and lets active work finish.",
                        [[Confirm(message, $"Confirm {operation}", operation, WorkerKey(worker)), new("Cancel", "workers:list")]], token, includeNavigationButtons: false);
                    return;
                }
                if (operation != change.Action)
                {
                    throw new InvalidOperationException();
                }
                if (worker.IsRemote)
                {
                    await _workerRelay!.SetDrainingAsync(worker, operation == "drain", token);
                }
                else
                {
                    await _workerRegistry.SetDrainingAsync(operation == "drain", token);
                }
                await ReplyAsync(sender, message, $"Applied {operation} to {worker.WorkerId}.", [[new("Refresh machines", "workers:list")]], token, includeNavigationButtons: false);
                return;
            }

            foreach (var item in machines.Skip(page * 8).Take(8))
            {
                string state = item.Readiness == "unavailable" ? "unavailable" : item.State.ToString();
                text.AppendLine().Append($"{item.WorkerId} ({(item.IsRemote ? "remote" : "local")}) · {state} · {item.ActiveLeaseCount}/{item.MaximumConcurrentTasks}");
                if (CanControl(item))
                {
                    rows.Add([new($"{(item.State == CodexWorkerState.Draining ? "Resume" : "Drain")} {item.WorkerId}", $"workers:pick|{WorkerKey(item)}")]);
                }
            }
            if (machines.Count > 1)
            {
                text.AppendLine().Append("Start a task with /task remote <workerId> [name].");
            }
            if (machines.Count > 8)
            {
                rows.Add([new("Previous", $"workers:{page - 1}"), new("Next", $"workers:{page + 1}")]);
            }
            rows.Add([new("Refresh", $"workers:{page}"), new("Home", "nav:home")]);
            await ReplyAsync(sender, message, text.ToString(), rows, token, includeNavigationButtons: false);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            await ReplyAsync(sender, message, "Machine state unavailable or changed. Refresh /workers before retrying.", null, token);
        }

        bool CanControl(CodexWorkerSnapshot item) => !item.IsRemote || (_workerRelay != null
            && !string.IsNullOrWhiteSpace(item.ControlPlaneUrl) && !string.Equals(item.Readiness, "unavailable", StringComparison.OrdinalIgnoreCase));
    }
}
