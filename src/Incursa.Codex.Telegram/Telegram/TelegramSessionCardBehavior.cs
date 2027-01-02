using Incursa.Codex.Telegram.Models;
using Incursa.Codex.Telegram.Services;

namespace Incursa.Codex.Telegram.Telegram;

internal enum TelegramSessionUiState
{
    Idle,
    Starting,
    Working,
    Waiting,
    Draining,
    Completed,
    Interrupted,
    Failed,
    Unavailable,
    DeliveryDelayed,
    OutputCompacted,
}

internal sealed record TelegramSessionCardBehavior(
    TelegramSessionUiState State,
    string StateText,
    IReadOnlyList<IReadOnlyList<TelegramReplyButton>> Buttons)
{
    public static TelegramSessionCardBehavior Resolve(
        CodexSessionSummary session,
        string? activeTurnId,
        CodexActiveTurnStateVm? activeTurn,
        TelegramOutboundDestinationStatus? destination,
        TelegramTurnDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(diagnostics);

        TelegramSessionUiState state = ResolveState(session, activeTurnId, activeTurn, destination, diagnostics);
        return new TelegramSessionCardBehavior(state, FormatState(state), BuildButtons(session, state, activeTurnId));
    }

    private static TelegramSessionUiState ResolveState(
        CodexSessionSummary session,
        string? activeTurnId,
        CodexActiveTurnStateVm? activeTurn,
        TelegramOutboundDestinationStatus? destination,
        TelegramTurnDiagnostics diagnostics)
    {
        if (diagnostics.RateLimited || diagnostics.SendTimedOut || diagnostics.SendFailed)
        {
            return TelegramSessionUiState.DeliveryDelayed;
        }

        if (diagnostics.TerminalEventType?.Contains("failed", StringComparison.OrdinalIgnoreCase) == true
            || session.Status is CodexSessionStatus.Failed)
        {
            return TelegramSessionUiState.Failed;
        }

        bool telegramDrainPending = (destination is not null && (destination.PendingMessageCount > 0 || destination.PendingChunkCount > 0))
            || diagnostics.PendingChunks > 0;
        if (telegramDrainPending)
        {
            return diagnostics.TerminalEventSeen
                ? TelegramSessionUiState.Draining
                : TelegramSessionUiState.DeliveryDelayed;
        }

        if (diagnostics.Compacted)
        {
            return TelegramSessionUiState.OutputCompacted;
        }

        if (diagnostics.TerminalEventSeen)
        {
            if (diagnostics.TerminalEventType?.Contains("interrupted", StringComparison.OrdinalIgnoreCase) == true)
            {
                return TelegramSessionUiState.Interrupted;
            }

            return TelegramSessionUiState.Completed;
        }

        if (!string.IsNullOrWhiteSpace(activeTurnId))
        {
            return IsWaitingForUser(activeTurn)
                ? TelegramSessionUiState.Waiting
                : TelegramSessionUiState.Working;
        }

        return session.Status switch
        {
            CodexSessionStatus.Starting => TelegramSessionUiState.Starting,
            CodexSessionStatus.Running => TelegramSessionUiState.Working,
            CodexSessionStatus.Failed => TelegramSessionUiState.Failed,
            CodexSessionStatus.Stopped => TelegramSessionUiState.Unavailable,
            _ => TelegramSessionUiState.Idle,
        };
    }

    private static IReadOnlyList<IReadOnlyList<TelegramReplyButton>> BuildButtons(
        CodexSessionSummary session,
        TelegramSessionUiState state,
        string? activeTurnId)
    {
        if (!string.IsNullOrWhiteSpace(activeTurnId))
        {
            return [[new("Steer", $"input:{session.Id}|steer"), new("Queue next", $"input:{session.Id}|queue")]];
        }
        return state switch
        {
            TelegramSessionUiState.Starting or TelegramSessionUiState.Draining or TelegramSessionUiState.DeliveryDelayed
                => [[new("Queue next", $"input:{session.Id}|queue")]],
            TelegramSessionUiState.Unavailable or TelegramSessionUiState.Failed => [],
            _ => [[new("Add input", $"input:{session.Id}|send"), new("History", $"tail:{session.Id}")]],
        };
    }

    private static string FormatState(TelegramSessionUiState state)
        => state switch
        {
            TelegramSessionUiState.Idle => "Ready",
            TelegramSessionUiState.Starting => "Starting",
            TelegramSessionUiState.Working => "Working",
            TelegramSessionUiState.Waiting => "Waiting for you",
            TelegramSessionUiState.Draining => "Finished · Sending remaining replies",
            TelegramSessionUiState.Completed => "Delivered",
            TelegramSessionUiState.Interrupted => "Interrupted",
            TelegramSessionUiState.Failed => "Failed",
            TelegramSessionUiState.Unavailable => "Session unavailable",
            TelegramSessionUiState.DeliveryDelayed => "Telegram delivery delayed",
            TelegramSessionUiState.OutputCompacted => "Shortened output · Check History",
            _ => state.ToString(),
        };

    private static bool IsWaitingForUser(CodexActiveTurnStateVm? activeTurn)
        => activeTurn?.LastEvent is { } lastEvent
            && (lastEvent.Type.Contains("approval", StringComparison.OrdinalIgnoreCase)
                || lastEvent.Type.Contains("input", StringComparison.OrdinalIgnoreCase)
                || lastEvent.Title.Contains("approval", StringComparison.OrdinalIgnoreCase)
                || lastEvent.Title.Contains("waiting", StringComparison.OrdinalIgnoreCase));
}

internal sealed record TelegramSessionStatusCard(
    string Text,
    IReadOnlyList<IReadOnlyList<TelegramReplyButton>> Buttons);
