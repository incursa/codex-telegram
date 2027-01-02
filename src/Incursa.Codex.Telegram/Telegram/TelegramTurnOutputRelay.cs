using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Incursa.Codex.Telegram.Configuration;
using Incursa.Codex.Telegram.Models;
using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Incursa.Codex.Telegram.Telegram;

/// <summary>
/// Publishes Codex turn events to every Telegram conversation following the thread.
/// </summary>
internal interface ITelegramTurnOutputRelay
{
    /// <summary>
    /// Publishes the initial editable status card after Codex accepts a turn but before stream events arrive.
    /// </summary>
    /// <param name="threadId">Codex thread ID.</param>
    /// <param name="turnId">Codex turn ID.</param>
    /// <param name="cancellationToken">Cancellation token for request aborts.</param>
    /// <returns>A task that completes when the initial status card has been queued, sent, or ignored.</returns>
    Task PublishTurnAcceptedAsync(string threadId, string turnId, CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>
    /// Publishes one Codex timeline entry to Telegram followers.
    /// </summary>
    /// <param name="entry">Timeline entry to publish.</param>
    /// <param name="cancellationToken">Cancellation token for request aborts.</param>
    /// <returns>A task that completes when the entry has been queued or ignored.</returns>
    Task PublishTurnEventAsync(CodexTimelineEntryVm entry, CancellationToken cancellationToken);

    Task MonitorProgressAsync(string threadId, string turnId, TimeProvider clock, CancellationToken token)
        => Task.CompletedTask;

    Task<bool> RestoreLiveCardAsync(string threadId, string turnId, TelegramConversationScope conversation, CancellationToken token)
        => Task.FromResult(false);

    /// <summary>
    /// Reposts the current editable live card as a fresh message for a specific Telegram conversation.
    /// If the conversation does not yet have a live card, a fresh one is created and shown.
    /// </summary>
    /// <param name="threadId">Codex thread ID.</param>
    /// <param name="conversation">Telegram conversation that should receive the refreshed card.</param>
    /// <param name="activity">Short activity line to place on the live card.</param>
    /// <param name="cancellationToken">Cancellation token for request aborts.</param>
    /// <returns><see langword="true" /> when a live card was refreshed or newly created; otherwise <see langword="false" />.</returns>
    Task<bool> RepostLiveCardAsync(
        string threadId,
        TelegramConversationScope conversation,
        string activity,
        CancellationToken cancellationToken)
        => Task.FromResult(false);
}

/// <summary>
/// Converts Codex timeline entries into rate-limited Telegram outbound messages.
/// </summary>
internal sealed class TelegramTurnOutputRelay : ITelegramTurnOutputRelay
{
    private const int LiveCardRepostDelayMilliseconds = 500;
    private const string AgentMessageDeltaType = "item.agentMessage.delta";
    private const string TurnStartedType = "turn.started";
    private const string TurnCompletedType = "turn.completed";
    private const string TurnFailedType = "turn.failed";
    private const string TurnInterruptedType = "turn.interrupted";
    private const string TurnFinalResponseType = "turn.finalResponse";
    private const string TurnCompletionMarker = "~~ turn complete ~~";
    private const string LegacyTurnFinishedMarker = "~~ fin ~~";
    private const string NoReplyNotice = "Finished without a reply. Check /tail for details.";
    private const int InternalProgressMaxCharacters = 2000;
    private const long MaxTelegramPhotoBytes = 10L * 1024L * 1024L;
    private const long MaxTelegramDocumentBytes = 50L * 1024L * 1024L;
    private const string UnknownTurnId = "unknown";

    private readonly ConcurrentDictionary<string, AgentMessageProgressBuffer> _agentMessageBuffersByThreadId = new(StringComparer.Ordinal);
    private readonly IOutboundTelegramQueue _outboundQueue;
    private readonly ITelegramThreadFollowRegistry _followRegistry;
    private readonly ITelegramTurnReactionRegistry _reactionRegistry;
    private readonly ITelegramBotMessageSender _messageSender;
    private readonly TelegramOutboundOptions _options;
    private readonly TelegramOutputOptions _outputOptions;
    private readonly ITelegramOutputModeState _outputModeState;
    private readonly ICodexSessionEventLog _eventLog;
    private readonly ITelegramDebugTraceStore _traceStore;
    private readonly ITelegramBotStateStore? _stateStore;
    private readonly ITelegramMessageContextStore? _messageContext;
    private readonly ITelegramPlanInputCoordinator? _planInput;
    private readonly ILogger<TelegramTurnOutputRelay> _logger;
    private readonly string _tempRoot;
    private readonly ConcurrentDictionary<TelegramLiveTurnCardKey, TelegramLiveTurnCardState> _liveCards = new();
    private readonly ConcurrentDictionary<TelegramLiveTurnCardKey, TelegramCompactPulseState> _compactPulses = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="TelegramTurnOutputRelay"/> class.
    /// </summary>
    /// <param name="outboundQueue">Outbound Telegram queue.</param>
    /// <param name="followRegistry">Registry of Telegram conversations following Codex threads.</param>
    /// <param name="reactionRegistry">Registry that maps Codex turns back to their source Telegram messages for reactions.</param>
    /// <param name="messageSender">Telegram sender used for best-effort message reactions.</param>
    /// <param name="options">Outbound delivery options.</param>
    /// <param name="outputOptions">Turn-output presentation and history options.</param>
    /// <param name="outputModeState">Runtime output presentation mode state.</param>
    /// <param name="logger">Logger for enqueue failures.</param>
    /// <param name="eventLog">Session event projection updated when assistant text is actually queued to Telegram.</param>
    /// <param name="traceStore">Optional trace store for turn and delivery diagnostics.</param>
    /// <param name="stateStore">Optional persisted Telegram state used to recover output followers after restart or race windows.</param>
    /// <param name="codexOptions">Optional workspace options used to isolate temporary outbound artifacts per instance.</param>
    /// <param name="messageContext">Recent delivered messages used to detect a covered card.</param>
    /// <param name="planInput">Pending questions take priority over progress.</param>
    public TelegramTurnOutputRelay(
        IOutboundTelegramQueue outboundQueue,
        ITelegramThreadFollowRegistry followRegistry,
        ITelegramTurnReactionRegistry reactionRegistry,
        ITelegramBotMessageSender messageSender,
        IOptions<TelegramOutboundOptions> options,
        IOptions<TelegramOutputOptions> outputOptions,
        ITelegramOutputModeState outputModeState,
        ILogger<TelegramTurnOutputRelay> logger,
        ICodexSessionEventLog? eventLog = null,
        ITelegramDebugTraceStore? traceStore = null,
        ITelegramBotStateStore? stateStore = null,
        IOptions<CodexTelegramOptions>? codexOptions = null,
        ITelegramMessageContextStore? messageContext = null,
        ITelegramPlanInputCoordinator? planInput = null)
    {
        _messageContext = messageContext;
        _planInput = planInput;
        _outboundQueue = outboundQueue;
        _followRegistry = followRegistry;
        _reactionRegistry = reactionRegistry;
        _messageSender = messageSender;
        _options = options.Value;
        _outputOptions = outputOptions.Value;
        _outputModeState = outputModeState;
        _eventLog = eventLog ?? new CodexSessionEventLog(outputOptions);
        _traceStore = traceStore ?? NullTelegramDebugTraceStore.Instance;
        _stateStore = stateStore;
        _logger = logger;
        _tempRoot = codexOptions is null
            ? Path.Combine(Path.GetTempPath(), "codex-telegram")
            : CodexTelegramDataRoot.GetTempRoot(codexOptions.Value);
    }

    /// <inheritdoc />
    public async Task PublishTurnAcceptedAsync(string threadId, string turnId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(turnId))
        {
            return;
        }

        TelegramOutputPresentationMode presentationMode = _outputModeState.CurrentMode;
        if (presentationMode == TelegramOutputPresentationMode.Balanced && !_options.IncludeProgressMessages)
        {
            // The outbound scheduler suppresses raw progress by default. This
            // fixed acknowledgement contains no command, prompt or tool output.
            await PublishTextAsync(threadId, turnId, "turn.accepted", "Working on it.", CodexOutboundMessageKind.Update,
                OutboundPriority.Normal, cancellationToken);
            return;
        }
        if (presentationMode != TelegramOutputPresentationMode.LiveCard)
        {
            return;
        }

        CodexTimelineEntryVm entry = new(
            TurnStartedType,
            "Turn started",
            turnId,
            "Waiting for Codex events.",
            "info",
            DateTimeOffset.UtcNow,
            threadId,
            turnId,
            new Dictionary<string, string?>
            {
                ["status"] = "accepted",
                ["source"] = "coordinator",
            },
            true);

        await PublishLiveCardAsync(
            entry,
            CodexOutboundMessageKind.Progress,
            "Waiting for Codex events.",
            isTerminal: false,
            force: true,
            repost: false,
            presentationMode,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task PublishTurnEventAsync(CodexTimelineEntryVm entry, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entry.ThreadId))
        {
            return;
        }

        TelegramOutputPresentationMode presentationMode = _outputModeState.CurrentMode;
        if (IsAgentMessageDelta(entry))
        {
            bool publishUpdate = ShouldPublishDurableText(entry, CodexOutboundMessageKind.Update, presentationMode);
            string? updateText = AppendAgentMessageDelta(
                entry.ThreadId,
                entry.Body,
                _options.AgentMessageUpdateMinChars,
                _options.AgentMessageUpdateMaxChars,
                publishUpdate,
                out string? preview);
            await RecordCodexEventTraceAsync(entry, CodexOutboundMessageKind.Update, isTerminal: false, entry.Body, cancellationToken).ConfigureAwait(false);
            await PublishLiveCardAsync(
                entry,
                CodexOutboundMessageKind.Update,
                preview,
                isTerminal: false,
                force: false,
                repost: false,
                presentationMode,
                cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(updateText))
            {
                if (publishUpdate)
                {
                    await PublishTextAsync(entry.ThreadId, entry.TurnId, entry.Type, updateText, CodexOutboundMessageKind.Update, OutboundPriority.High, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await PublishCompactPulseAsync(entry, CodexOutboundMessageKind.Update, updateText, cancellationToken).ConfigureAwait(false);
                    await RecordSuppressedOutputAsync(entry, CodexOutboundMessageKind.Update, updateText, presentationMode, cancellationToken).ConfigureAwait(false);
                }
            }

            return;
        }

        AgentMessageFlush? bufferedAgentMessage = null;
        if (IsTerminalTurnEvent(entry) || IsFinalResponse(entry))
        {
            if (_agentMessageBuffersByThreadId.TryRemove(entry.ThreadId, out AgentMessageProgressBuffer? buffer))
            {
                // Terminal events are the only point where we know whether already-streamed assistant
                // text duplicates the final response or whether there is unpublished tail text to flush.
                bufferedAgentMessage = buffer.Flush();
            }
        }

        if (await TryPublishExplicitMediaAsync(entry, cancellationToken).ConfigureAwait(false))
        {
            await RecordCodexEventTraceAsync(entry, CodexOutboundMessageKind.Update, IsTerminalTurnEvent(entry), entry.Body, cancellationToken).ConfigureAwait(false);
            await PublishLiveCardAsync(
                entry,
                CodexOutboundMessageKind.Update,
                entry.Body ?? entry.Title,
                IsTerminalTurnEvent(entry),
                force: true,
                repost: true,
                presentationMode,
                cancellationToken).ConfigureAwait(false);
            if (presentationMode is TelegramOutputPresentationMode.Compact or TelegramOutputPresentationMode.Balanced)
            {
                await PublishCompactPulseAsync(entry, CodexOutboundMessageKind.Update, entry.Body ?? entry.Title, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        CodexOutboundMessageKind kind = Classify(entry);
        bool isTerminal = IsTerminalTurnEvent(entry);
        string? text = entry.IsInternal && kind == CodexOutboundMessageKind.Progress
            ? FormatInternalProgressEntry(entry)
            : FormatEntry(entry, bufferedAgentMessage);

        if (entry.IsInternal && kind == CodexOutboundMessageKind.Progress && presentationMode != TelegramOutputPresentationMode.Verbose)
        {
            text = ResolveActivitySummary(entry) ?? text;
        }

        // A final response and the following completion can carry the same answer.
        // Leave one durable reply and only send a notice if there was no text at all.
        if (string.Equals(entry.Type, TurnCompletedType, StringComparison.OrdinalIgnoreCase))
        {
            bool sent = !string.IsNullOrWhiteSpace(entry.TurnId) && _eventLog.HasVisibleAssistantOutput(entry.ThreadId, entry.TurnId);
            if (sent && text is not null && _eventLog.GetRecent(entry.ThreadId, 4).Any(item =>
                item.Type == "telegram.assistant.visible" && item.TurnId == entry.TurnId && item.Summary == text))
            {
                text = null;
            }

            if (!sent && text is null && bufferedAgentMessage?.PublishedAny != true)
            {
                await PublishTextAsync(entry.ThreadId, entry.TurnId, "turn.empty", NoReplyNotice,
                    CodexOutboundMessageKind.Completion, OutboundPriority.High, cancellationToken).ConfigureAwait(false);
            }
        }

        // With internal progress off, acceptance already acknowledged the turn.
        if (presentationMode == TelegramOutputPresentationMode.Balanced && !_options.IncludeProgressMessages
            && string.Equals(entry.Type, TurnStartedType, StringComparison.OrdinalIgnoreCase))
        {
            text = null;
        }

        bool hasText = !string.IsNullOrWhiteSpace(text);
        bool shouldPublishDurableText = hasText && ShouldPublishDurableText(entry, kind, presentationMode);
        bool publishDurableTextBeforeCard = shouldPublishDurableText && IsHighPriorityDurableEvent(entry, kind);
        await RecordCodexEventTraceAsync(entry, kind, isTerminal, text, cancellationToken).ConfigureAwait(false);
        if (publishDurableTextBeforeCard)
        {
            await PublishTextAsync(entry.ThreadId, entry.TurnId, entry.Type, text!, kind, ResolvePriority(entry, kind), cancellationToken).ConfigureAwait(false);
        }

        await PublishLiveCardAsync(
            entry,
            kind,
            text,
            isTerminal,
            force: isTerminal || IsHighPriorityDurableEvent(entry, kind),
            repost: publishDurableTextBeforeCard || isTerminal,
            presentationMode,
            cancellationToken).ConfigureAwait(false);

        if (entry.IsInternal && kind is not (CodexOutboundMessageKind.Error or CodexOutboundMessageKind.System or CodexOutboundMessageKind.Progress))
        {
            return;
        }

        if (hasText && !publishDurableTextBeforeCard)
        {
            if (shouldPublishDurableText)
            {
                await PublishTextAsync(entry.ThreadId, entry.TurnId, entry.Type, text!, kind, ResolvePriority(entry, kind), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await PublishCompactPulseAsync(entry, kind, entry.IsInternal ? text : entry.Body ?? text, cancellationToken).ConfigureAwait(false);
                await RecordSuppressedOutputAsync(entry, kind, text!, presentationMode, cancellationToken).ConfigureAwait(false);
            }
        }

        if (isTerminal)
        {
            ClearCompactPulseState(entry.ThreadId, entry.TurnId);
            await ReactToTerminalTurnAsync(entry, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<bool> RepostLiveCardAsync(
        string threadId,
        TelegramConversationScope conversation,
        string activity,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return false;
        }

        TelegramOutputPresentationMode presentationMode = _outputModeState.CurrentMode;
        if (presentationMode != TelegramOutputPresentationMode.LiveCard)
        {
            return false;
        }

        TelegramLiveTurnCardKey key = new(threadId, conversation);
        TelegramLiveTurnCardState state = _liveCards.GetOrAdd(
            key,
            _ => new TelegramLiveTurnCardState(threadId, UnknownTurnId, conversation));

        TelegramOutboundQueueStatus outboundStatus = await GetOutboundStatusAsync(cancellationToken).ConfigureAwait(false);
        TelegramLiveTurnCardSnapshot snapshot = state.RecordActivity(activity);
        return await PublishLiveCardSnapshotAsync(
            state,
            snapshot,
            outboundStatus,
            presentationMode,
            repost: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RestoreLiveCardAsync(string threadId, string turnId, TelegramConversationScope conversation, CancellationToken token)
    {
        if (_outputModeState.CurrentMode != TelegramOutputPresentationMode.LiveCard
            || !_liveCards.TryGetValue(new(threadId, conversation), out var state))
        {
            return false;
        }

        var snapshot = state.Current();
        if (snapshot.TurnId != turnId || snapshot.TerminalEventSeen)
        {
            return false;
        }

        return await PublishLiveCardSnapshotAsync(state, snapshot, await GetOutboundStatusAsync(token),
            TelegramOutputPresentationMode.LiveCard, false, token, replace: true);
    }

    private async Task<bool> TryPublishExplicitMediaAsync(
        CodexTimelineEntryVm entry,
        CancellationToken cancellationToken)
    {
        if (!TryGetMetadata(entry, "explicitMediaKind", out _))
        {
            return false;
        }

        if (!TryResolveExplicitMediaFile(entry, out string path, out string? contentType))
        {
            return false;
        }

        string fileName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        FileInfo? info = File.Exists(path) ? new FileInfo(path) : null;
        if (info is not null && info.Length > MaxTelegramDocumentBytes)
        {
            await PublishTextAsync(
                entry.ThreadId!,
                entry.TurnId,
                entry.Type,
                $"Codex produced {fileName}, but it is too large for Telegram file delivery.",
                CodexOutboundMessageKind.System,
                OutboundPriority.High,
                cancellationToken).ConfigureAwait(false);
            return true;
        }

        TelegramOutboundFileKind kind = IsTelegramPhotoCandidate(path, info)
            ? TelegramOutboundFileKind.Photo
            : TelegramOutboundFileKind.Document;
        await PublishFileAsync(
            entry.ThreadId!,
            entry.TurnId,
            entry.Type,
            new OutboundTelegramFile
            {
                Kind = kind,
                Path = path,
                FileName = fileName,
                Caption = fileName,
                ContentType = contentType ?? ResolveContentType(path),
            },
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task PublishLiveCardAsync(
        CodexTimelineEntryVm entry,
        CodexOutboundMessageKind kind,
        string? text,
        bool isTerminal,
        bool force,
        bool repost,
        TelegramOutputPresentationMode presentationMode,
        CancellationToken cancellationToken)
    {
        // Finishing an existing card after a style change is an edit only.
        // Quiet turns must never start or replace a card, even if an edit fails.
        bool finishExisting = presentationMode != TelegramOutputPresentationMode.LiveCard;
        if (string.IsNullOrWhiteSpace(entry.ThreadId) || (finishExisting && (!isTerminal || _liveCards.IsEmpty)))
        {
            return;
        }

        IReadOnlyCollection<TelegramConversationScope> targets = await ResolveTargetsAsync(entry.ThreadId, cancellationToken).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return;
        }

        TelegramOutboundQueueStatus? outboundStatus = null;
        foreach (TelegramConversationScope target in targets)
        {
            TelegramLiveTurnCardKey key = new(entry.ThreadId, target);
            if (!_liveCards.TryGetValue(key, out var state))
            {
                if (finishExisting)
                {
                    continue;
                }
                state = _liveCards.GetOrAdd(key, _ => new TelegramLiveTurnCardState(entry.ThreadId, ResolveLiveTurnId(entry), target));
            }
            if (state.Record(entry, kind, text, isTerminal, finishExisting) is not { } snapshot)
            {
                continue;
            }
            bool forceEdit = force || snapshot.TurnChanged || IsRetryNotice(entry);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (!forceEdit && snapshot.LastEditUtc is { } lastEdit && now - lastEdit < TimeSpan.FromSeconds(_outputOptions.LiveCardMinEditIntervalSeconds))
            {
                continue;
            }

            outboundStatus ??= await GetOutboundStatusAsync(cancellationToken).ConfigureAwait(false);
            await PublishLiveCardSnapshotAsync(state, snapshot, outboundStatus, presentationMode, repost, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<TelegramOutboundQueueStatus> GetOutboundStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _outboundQueue.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return new TelegramOutboundQueueStatus(0, 0, 0, 0, null, null, null, []);
        }
    }

    private static bool HasPendingOutboundForConversation(TelegramOutboundQueueStatus status, TelegramConversationScope conversation)
        => status.Destinations.Any(destination =>
            destination.ChatId == conversation.ChatId
            && destination.MessageThreadId == conversation.MessageThreadId
            && (destination.PendingMessageCount > 0 || destination.PendingChunkCount > 0));

    private async Task<bool> PublishLiveCardSnapshotAsync(
        TelegramLiveTurnCardState state,
        TelegramLiveTurnCardSnapshot snapshot,
        TelegramOutboundQueueStatus outboundStatus,
        TelegramOutputPresentationMode presentationMode,
        bool repost,
        CancellationToken cancellationToken,
        bool replace = false,
        TimeSpan? elapsed = null,
        DateTimeOffset? automaticMove = null)
    {
        // A client can hide a message while Telegram still accepts edits.
        // Serialize replacement with stream updates so later edits use the new ID.
        await state.Delivery.WaitAsync(cancellationToken);
        try
        {
            var current = state.Current();
            bool editOnly = presentationMode != TelegramOutputPresentationMode.LiveCard
                || _outputModeState.CurrentMode != TelegramOutputPresentationMode.LiveCard;
            if (snapshot.TurnId != current.TurnId
                || ((replace || elapsed.HasValue) && (current.TerminalEventSeen || current.FinalResponseCaptured))
                || (replace && current.MessageId != snapshot.MessageId)
                || (editOnly && (!snapshot.TerminalEventSeen || !current.MessageId.HasValue)))
            {
                return false;
            }

            if (automaticMove is { } now && (!_followRegistry.GetTargets(current.ThreadId).Contains(current.Conversation)
                || current.MessageId is not int id || _messageContext?.IsCardCovered(current.Conversation, id) != true
                || _planInput?.Review(current.Conversation, current.ThreadId) != null
                || !state.ReserveMove(current.TurnId, now)))
            {
                return false;
            }

            if (elapsed.HasValue)
            {
                current = current with { Elapsed = elapsed.Value };
            }

            return await DeliverLiveCardAsync(state, current, outboundStatus, presentationMode, repost && !editOnly, replace, automaticMove.HasValue, cancellationToken);
        }
        finally
        {
            state.Delivery.Release();
        }
    }

    private async Task<bool> DeliverLiveCardAsync(
        TelegramLiveTurnCardState state,
        TelegramLiveTurnCardSnapshot snapshot,
        TelegramOutboundQueueStatus outboundStatus,
        TelegramOutputPresentationMode presentationMode,
        bool repost,
        bool replace,
        bool silent,
        CancellationToken cancellationToken)
    {
        TelegramOutboundDestinationStatus? destination = outboundStatus.Destinations.FirstOrDefault(item =>
            item.ChatId == snapshot.Conversation.ChatId
            && item.MessageThreadId == snapshot.Conversation.MessageThreadId);
        if (repost && !snapshot.TerminalEventSeen && !snapshot.FinalResponseCaptured && HasPendingOutboundForConversation(outboundStatus, snapshot.Conversation))
        {
            // Give the queued durable message one flush window to land before we refresh the live card.
            await Task.Delay(TimeSpan.FromMilliseconds(LiveCardRepostDelayMilliseconds), cancellationToken).ConfigureAwait(false);
            outboundStatus = await GetOutboundStatusAsync(cancellationToken).ConfigureAwait(false);
            destination = outboundStatus.Destinations.FirstOrDefault(item =>
                item.ChatId == snapshot.Conversation.ChatId
                && item.MessageThreadId == snapshot.Conversation.MessageThreadId);
        }

        string cardText = BuildLiveCardText(snapshot, destination);
        if (!replace && snapshot.MessageId.HasValue && state.WasDelivered(cardText))
        {
            return true;
        }

        IReadOnlyList<IReadOnlyList<TelegramReplyButton>> buttons = BuildLiveCardButtons(snapshot);
        TelegramDebugMessageContext debugContext = new(
            "turn-live-card",
            snapshot.ThreadId,
            ResolveTraceTurnId(snapshot.TurnId),
            snapshot.TurnId,
            presentationMode.ToString(),
            TraceId: _traceStore.TryGetTraceIdForTurn(snapshot.ThreadId, ResolveTraceTurnId(snapshot.TurnId)));

        try
        {
            int? previousMessageId = snapshot.MessageId;
            int? messageId;
            if (previousMessageId.HasValue && !replace)
            {
                bool edited = await TryEditTextMessageAsync(
                    snapshot.Conversation,
                    previousMessageId.Value,
                    cardText,
                    buttons,
                    cancellationToken,
                    debugContext,
                    _outputOptions.TextFormat).ConfigureAwait(false);
                if (!edited)
                {
                    if (!repost || _outputModeState.CurrentMode != TelegramOutputPresentationMode.LiveCard)
                    {
                        state.MarkEdited(snapshot.TurnId, previousMessageId, DateTimeOffset.UtcNow);
                        await RecordLiveCardTraceAsync(snapshot, "telegram.live_card.edit_failed", previousMessageId, cancellationToken).ConfigureAwait(false);
                        return false;
                    }

                    messageId = await SendTextMessageAndGetIdAsync(
                        snapshot.Conversation,
                        cardText,
                        buttons,
                        cancellationToken,
                        debugContext,
                        _outputOptions.TextFormat).ConfigureAwait(false);
                }
                else
                {
                    messageId = previousMessageId;
                }
            }
            else
            {
                messageId = await SendTextMessageAndGetIdAsync(snapshot.Conversation, cardText, buttons, cancellationToken, debugContext, _outputOptions.TextFormat, silent).ConfigureAwait(false);
            }

            if (messageId.HasValue)
            {
                if (!state.MarkEdited(snapshot.TurnId, messageId.Value, DateTimeOffset.UtcNow, cardText))
                {
                    return false;
                }
                if (previousMessageId.HasValue && previousMessageId.Value != messageId.Value)
                {
                    if (replace)
                    {
                        // The old message may have disappeared. Never send a fallback for this edit.
                        await TryEditTextMessageAsync(snapshot.Conversation, previousMessageId.Value, "Progress continues below.",
                            [], cancellationToken, debugContext, TelegramTextFormat.PlainText).ConfigureAwait(false);
                    }
                    await RecordLiveCardTraceAsync(snapshot, "telegram.live_card.reposted", messageId.Value, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                state.MarkEdited(snapshot.TurnId, previousMessageId, DateTimeOffset.UtcNow);
                if (replace)
                {
                    return false;
                }
            }

            await RecordLiveCardTraceAsync(snapshot, "telegram.live_card.updated", messageId ?? previousMessageId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to update Telegram live turn card for thread {ThreadId} turn {TurnId}.", snapshot.ThreadId, snapshot.TurnId);
            await RecordLiveCardTraceAsync(snapshot, "telegram.live_card.failed", snapshot.MessageId, cancellationToken, exception.Message).ConfigureAwait(false);
            return false;
        }
    }

    private Task RecordLiveCardTraceAsync(
        TelegramLiveTurnCardSnapshot snapshot,
        string kind,
        int? messageId,
        CancellationToken cancellationToken,
        string? error = null)
    {
        string? traceId = _traceStore.TryGetTraceIdForTurn(snapshot.ThreadId, ResolveTraceTurnId(snapshot.TurnId));
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return Task.CompletedTask;
        }

        return _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                kind,
                SessionId: snapshot.ThreadId,
                TurnId: snapshot.TurnId,
                ChatId: snapshot.Conversation.ChatId,
                MessageThreadId: snapshot.Conversation.MessageThreadId,
                Direction: "telegram",
                Status: snapshot.StateText,
                Metadata: new Dictionary<string, string>
                {
                    ["messageId"] = messageId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                    ["updatesCaptured"] = snapshot.UpdateCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["progressSuppressed"] = snapshot.ProgressCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["finalResponseCaptured"] = snapshot.FinalResponseCaptured.ToString(),
                },
                Error: error,
                Source: "TelegramLiveCard"),
            cancellationToken);
    }

    private static string BuildLiveCardText(TelegramLiveTurnCardSnapshot snapshot, TelegramOutboundDestinationStatus? destination)
    {
        bool pending = destination is not null && (destination.PendingMessageCount > 0 || destination.PendingChunkCount > 0);
        string heading = snapshot switch
        {
            { Interrupted: true } => "Stopped",
            { Failed: true } => "Failed",
            { TerminalEventSeen: true } => "Done",
            { FinalResponseCaptured: true } => "Reply ready",
            _ => "Working",
        };
        string elapsed = snapshot.Elapsed.TotalSeconds < 1 && heading == "Working"
            ? "just started"
            : FormatDuration(snapshot.Elapsed);
        StringBuilder card = new($"{heading} · {elapsed}");
        if (snapshot.TerminalEventSeen)
        {
            if (pending)
            {
                card.AppendLine().Append("Messages may still be arriving.");
            }

            return card.ToString();
        }

        // The answer has its own message. Never repeat it in the progress card.
        if (!snapshot.FinalResponseCaptured)
        {
            if (!string.IsNullOrWhiteSpace(snapshot.Activity))
            {
                card.AppendLine().Append(snapshot.Activity);
            }

            if (!string.IsNullOrWhiteSpace(snapshot.Latest))
            {
                card.AppendLine().AppendLine().Append(snapshot.Latest);
            }
        }

        return card.ToString();
    }

    private static IReadOnlyList<IReadOnlyList<TelegramReplyButton>> BuildLiveCardButtons(TelegramLiveTurnCardSnapshot snapshot)
    {
        // Callback data is limited to 64 UTF-8 bytes. Long identifiers use
        // the same unambiguous prefix lookup as the session chooser.
        string id = Encoding.UTF8.GetByteCount(snapshot.ThreadId) <= 55
            ? snapshot.ThreadId
            : string.Concat(snapshot.ThreadId.EnumerateRunes().Take(13));
        return
        [
            [
                new TelegramReplyButton("Updates", $"updates:{id}"),
                new TelegramReplyButton("Controls", $"controls:{id}"),
            ],
        ];
    }

    private async Task PublishFileAsync(
        string threadId,
        string? turnId,
        string eventType,
        OutboundTelegramFile file,
        CancellationToken cancellationToken)
    {
        IReadOnlyCollection<TelegramConversationScope> targets = await ResolveTargetsAsync(threadId, cancellationToken).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return;
        }

        foreach (TelegramConversationScope target in targets)
        {
            try
            {
                await _outboundQueue.EnqueueAsync(
                    new OutboundTelegramMessage
                    {
                        MessageId = $"{threadId}:{eventType}:file:{Guid.NewGuid():n}",
                        ChatId = target.ChatId,
                        MessageThreadId = target.MessageThreadId,
                        SessionId = threadId,
                        TurnId = string.IsNullOrWhiteSpace(turnId) ? null : turnId,
                        Kind = CodexOutboundMessageKind.Update,
                        Text = file.Caption ?? file.FileName ?? "Codex artifact",
                        File = file,
                        CreatedUtc = DateTimeOffset.UtcNow,
                        Priority = OutboundPriority.High,
                        TraceId = _traceStore.TryGetTraceIdForTurn(threadId, turnId),
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to enqueue Codex media event {EventType} for thread {ThreadId} to Telegram destination {Destination}.", eventType, threadId, target);
            }
        }
    }

    private Task<int?> SendTextMessageAndGetIdAsync(
        TelegramConversationScope conversation,
        string text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
        CancellationToken cancellationToken,
        TelegramDebugMessageContext? debugContext,
        TelegramTextFormat textFormat,
        bool silent = false)
        => _messageSender is IFormattedTelegramBotMessageSender formatted
            ? formatted.SendTextMessageAndGetIdAsync(conversation, text, buttons, cancellationToken, debugContext, textFormat, silent)
            : _messageSender.SendTextMessageAndGetIdAsync(conversation, text, buttons, cancellationToken, debugContext);

    private Task<bool> TryEditTextMessageAsync(
        TelegramConversationScope conversation,
        int messageId,
        string text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
        CancellationToken cancellationToken,
        TelegramDebugMessageContext? debugContext,
        TelegramTextFormat textFormat)
        => _messageSender is IFormattedTelegramBotMessageSender formatted
            ? formatted.TryEditTextMessageAsync(conversation, messageId, text, buttons, cancellationToken, debugContext, textFormat)
            : _messageSender.TryEditTextMessageAsync(conversation, messageId, text, buttons, cancellationToken, debugContext);

    private async Task ReactToTerminalTurnAsync(CodexTimelineEntryVm entry, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entry.ThreadId) || string.IsNullOrWhiteSpace(entry.TurnId))
        {
            return;
        }

        TelegramTurnReactionTarget? target = _reactionRegistry.TryTake(entry.ThreadId, entry.TurnId);
        if (target is null)
        {
            return;
        }

        TelegramMessageReactionKind reactionKind = Classify(entry) == CodexOutboundMessageKind.Error
                ? TelegramMessageReactionKind.Failed
                : TelegramMessageReactionKind.Completed;
        await _messageSender.ReactToMessageAsync(
            new TelegramMessageReaction(target.Conversation, target.MessageId, reactionKind),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishTextAsync(
        string threadId,
        string? turnId,
        string eventType,
        string text,
        CodexOutboundMessageKind kind,
        OutboundPriority priority,
        CancellationToken cancellationToken)
    {
        IReadOnlyCollection<TelegramConversationScope> targets = await ResolveTargetsAsync(threadId, cancellationToken).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return;
        }

        bool enqueued = false;
        DateTimeOffset createdUtc = DateTimeOffset.UtcNow;
        foreach (TelegramConversationScope target in targets)
        {
            try
            {
                await _outboundQueue.EnqueueAsync(
                    new OutboundTelegramMessage
                    {
                        MessageId = $"{threadId}:{eventType}:{Guid.NewGuid():n}",
                        ChatId = target.ChatId,
                        MessageThreadId = target.MessageThreadId,
                        SessionId = threadId,
                        TurnId = string.IsNullOrWhiteSpace(turnId) ? null : turnId,
                        Kind = kind,
                        Text = text,
                        TextFormat = _outputOptions.TextFormat,
                        CreatedUtc = createdUtc,
                        Priority = priority,
                        TraceId = _traceStore.TryGetTraceIdForTurn(threadId, turnId),
                    },
                    cancellationToken).ConfigureAwait(false);
                enqueued = true;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to enqueue Codex turn event {EventType} for thread {ThreadId} to Telegram destination {Destination}.", eventType, threadId, target);
            }
        }

        if (enqueued && IsVisibleAssistantOutput(eventType, kind))
        {
            _eventLog.RecordVisibleAssistantOutput(threadId, turnId, createdUtc, text);
        }
    }

    public async Task MonitorProgressAsync(string threadId, string turnId, TimeProvider clock, CancellationToken token)
    {
        TimeSpan interval = TimeSpan.FromSeconds(Math.Max(TelegramOutputLimits.MinCompactPulseIntervalSeconds,
            _outputOptions.CompactPulseIntervalSeconds));
        DateTimeOffset started = clock.GetUtcNow();
        DateTimeOffset nextPulse = started + interval;
        bool watchPosition = _outputOptions.KeepLiveCardRecent && _messageContext != null;
        using PeriodicTimer timer = new(watchPosition ? TimeSpan.FromSeconds(5) : interval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                DateTimeOffset now = clock.GetUtcNow();
                if (watchPosition && _outputModeState.CurrentMode == TelegramOutputPresentationMode.LiveCard)
                {
                    await CheckCardPositionAsync(threadId, turnId, now, token);
                }
                if (now >= nextPulse)
                {
                    nextPulse = now + interval;
                    await PublishTimedPulseAsync(threadId, turnId, started, now, interval, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            _logger.LogWarning("Timed progress unavailable for the current turn.");
        }
    }

    internal async Task CheckCardPositionAsync(string threadId, string turnId, DateTimeOffset now, CancellationToken token)
    {
        if (!_outputOptions.KeepLiveCardRecent || _messageContext == null || _stateStore == null
            || _outputModeState.CurrentMode != TelegramOutputPresentationMode.LiveCard)
        {
            return;
        }

        foreach (var target in _followRegistry.GetTargets(threadId))
        {
            if (target.ChatId <= 0 || !_liveCards.TryGetValue(new(threadId, target), out var card))
            {
                continue;
            }
            var current = card.Current();
            if (current.TurnId != turnId || current.FinalResponseCaptured || current.TerminalEventSeen
                || current.MessageId is not int id || !_messageContext.IsCardCovered(target, id))
            {
                continue;
            }

            try
            {
                if (await _stateStore.GetActiveSessionIdAsync(target, token) != threadId)
                {
                    continue;
                }
                var outbound = await _outboundQueue.GetStatusAsync(token);
                if (outbound.GlobalBackoffUntilUtc > now || outbound.Destinations.Any(item => item.ChatId == target.ChatId && item.MessageThreadId == target.MessageThreadId
                    && (item.PendingMessageCount > 0 || item.PendingChunkCount > 0 || item.ChatBackoffUntilUtc > now)))
                {
                    continue;
                }
                await PublishLiveCardSnapshotAsync(card, current, outbound, TelegramOutputPresentationMode.LiveCard,
                    false, token, replace: true, automaticMove: now);
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                _logger.LogDebug(exception, "Could not check live card position. Keeping the current message.");
            }
        }
    }

    internal async Task PublishTimedPulseAsync(string threadId, string turnId, DateTimeOffset started,
        DateTimeOffset now, TimeSpan interval, CancellationToken token)
    {
        if (_outputModeState.CurrentMode == TelegramOutputPresentationMode.LiveCard)
        {
            // Keep a quiet turn visibly alive without adding a new chat message.
            foreach (var target in await ResolveTargetsAsync(threadId, token))
            {
                if (!_liveCards.TryGetValue(new(threadId, target), out var card))
                {
                    continue;
                }

                var current = card.Current();
                if (current.TurnId != turnId || current.TerminalEventSeen || current.FinalResponseCaptured
                    || current.LastEditUtc is { } last && now - last < TimeSpan.FromSeconds(_outputOptions.LiveCardMinEditIntervalSeconds))
                {
                    continue;
                }

                await PublishLiveCardSnapshotAsync(card, current, await GetOutboundStatusAsync(token),
                    TelegramOutputPresentationMode.LiveCard, false, token, elapsed: now - started);
            }

            return;
        }

        if (_outputModeState.CurrentMode is not (TelegramOutputPresentationMode.Compact or TelegramOutputPresentationMode.Balanced))
        {
            return;
        }

        foreach (var target in await ResolveTargetsAsync(threadId, token))
        {
            token.ThrowIfCancellationRequested();
            var state = _compactPulses.GetOrAdd(new(threadId, target), _ => new(turnId, started));
            if (!state.TryMarkPulse(turnId, now, interval, out _))
            {
                continue;
            }

            int queued = await CountQueuedPromptsAsync(target, token);
            string suffix = queued == 0 ? "" : $" · {queued} queued";
            await _outboundQueue.EnqueueAsync(new OutboundTelegramMessage
            {
                MessageId = $"{threadId}:heartbeat:{Guid.NewGuid():N}",
                ChatId = target.ChatId,
                MessageThreadId = target.MessageThreadId,
                SessionId = threadId,
                TurnId = turnId,
                Kind = CodexOutboundMessageKind.Update,
                Text = $"Still working · {FormatDuration(now - started)}{suffix}",
                TextFormat = _outputOptions.TextFormat,
                Priority = OutboundPriority.Low,
                CreatedUtc = now,
                TraceId = _traceStore.TryGetTraceIdForTurn(threadId, turnId),
            }, token);
        }
    }

    private async Task PublishCompactPulseAsync(
        CodexTimelineEntryVm entry,
        CodexOutboundMessageKind kind,
        string? text,
        CancellationToken cancellationToken)
    {
        if (_outputModeState.CurrentMode is not (TelegramOutputPresentationMode.Compact or TelegramOutputPresentationMode.Balanced)
            || !_options.IncludeProgressMessages
            || string.IsNullOrWhiteSpace(entry.ThreadId)
            || IsTerminalTurnEvent(entry)
            || IsHighPriorityDurableEvent(entry, kind)
            || kind is not (CodexOutboundMessageKind.Progress or CodexOutboundMessageKind.Update))
        {
            return;
        }

        IReadOnlyCollection<TelegramConversationScope> targets = await ResolveTargetsAsync(entry.ThreadId, cancellationToken).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan pulseInterval = TimeSpan.FromSeconds(_outputOptions.CompactPulseIntervalSeconds);
        string activity = FormatCompactActivity(text);
        foreach (TelegramConversationScope target in targets)
        {
            TelegramLiveTurnCardKey key = new(entry.ThreadId, target);
            TelegramCompactPulseState state = _compactPulses.GetOrAdd(key, _ => new TelegramCompactPulseState(entry.TurnId, now));
            if (!state.TryMarkPulse(entry.TurnId, now, pulseInterval, out TimeSpan activeFor))
            {
                continue;
            }

            int queuedPromptCount = await CountQueuedPromptsAsync(target, cancellationToken).ConfigureAwait(false);
            await EnqueueCompactPulseAsync(entry, target, activity, activeFor, queuedPromptCount, now, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnqueueCompactPulseAsync(
        CodexTimelineEntryVm entry,
        TelegramConversationScope target,
        string activity,
        TimeSpan activeFor,
        int queuedPromptCount,
        DateTimeOffset createdUtc,
        CancellationToken cancellationToken)
    {
        string threadId = entry.ThreadId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return;
        }

        string elapsed = activeFor.TotalSeconds >= 1 ? $" · {FormatDuration(activeFor)}" : "";
        string queued = queuedPromptCount > 0 ? $" · {queuedPromptCount} queued" : "";

        try
        {
            await _outboundQueue.EnqueueAsync(
                new OutboundTelegramMessage
                {
                    MessageId = $"{threadId}:compact-pulse:{Guid.NewGuid():n}",
                    ChatId = target.ChatId,
                    MessageThreadId = target.MessageThreadId,
                    SessionId = threadId,
                    TurnId = string.IsNullOrWhiteSpace(entry.TurnId) ? null : entry.TurnId,
                    Kind = CodexOutboundMessageKind.Progress,
                    Text = $"Still working{elapsed}{queued}{Environment.NewLine}{activity}",
                    TextFormat = _outputOptions.TextFormat,
                    CreatedUtc = createdUtc,
                    Priority = OutboundPriority.Low,
                    TraceId = _traceStore.TryGetTraceIdForTurn(threadId, entry.TurnId),
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to enqueue compact Codex progress pulse for thread {ThreadId} to Telegram destination {Destination}.", entry.ThreadId, target);
        }
    }

    private async Task<int> CountQueuedPromptsAsync(TelegramConversationScope conversation, CancellationToken cancellationToken)
    {
        if (_stateStore is null)
        {
            return 0;
        }

        IReadOnlyList<TelegramQueuedPrompt> queued = await _stateStore.ListQueuedPromptsAsync(null, conversation, cancellationToken).ConfigureAwait(false);
        return queued.Count;
    }

    private void ClearCompactPulseState(string? threadId, string? turnId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return;
        }

        foreach (TelegramLiveTurnCardKey key in _compactPulses.Keys.Where(key => string.Equals(key.ThreadId, threadId, StringComparison.Ordinal)).ToArray())
        {
            if (_compactPulses.TryGetValue(key, out TelegramCompactPulseState? state)
                && (string.IsNullOrWhiteSpace(turnId) || state.MatchesTurn(turnId)))
            {
                _compactPulses.TryRemove(key, out _);
            }
        }
    }

    private async Task<IReadOnlyCollection<TelegramConversationScope>> ResolveTargetsAsync(
        string threadId,
        CancellationToken cancellationToken)
    {
        IReadOnlyCollection<TelegramConversationScope> targets = _followRegistry.GetTargets(threadId);
        if (targets.Count > 0 || _stateStore is null)
        {
            return targets;
        }

        try
        {
            IReadOnlyCollection<TelegramConversationState> states = await _stateStore.ListConversationStatesAsync(cancellationToken).ConfigureAwait(false);
            TelegramConversationScope[] restoredTargets = states
                .Where(state => string.Equals(state.ActiveSessionId, threadId, StringComparison.OrdinalIgnoreCase))
                .Select(state => state.Scope)
                .Distinct()
                .ToArray();

            foreach (TelegramConversationScope restoredTarget in restoredTargets)
            {
                _followRegistry.FollowThread(restoredTarget, threadId);
            }

            if (restoredTargets.Length > 0)
            {
                _logger.LogDebug("Restored {TargetCount} Telegram output follower(s) for thread {ThreadId} from persisted state.", restoredTargets.Length, threadId);
                return restoredTargets;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to restore Telegram output followers for thread {ThreadId} from persisted state.", threadId);
        }

        return targets;
    }

    private static string ResolveLiveTurnId(CodexTimelineEntryVm entry)
        => string.IsNullOrWhiteSpace(entry.TurnId) ? UnknownTurnId : entry.TurnId;

    private static string? ResolveTraceTurnId(string? turnId)
        => string.IsNullOrWhiteSpace(turnId) || string.Equals(turnId, UnknownTurnId, StringComparison.Ordinal) ? null : turnId;

    private static string? FormatEntry(CodexTimelineEntryVm entry, string? bufferedAgentMessage)
        => FormatEntry(entry, bufferedAgentMessage is null ? null : new AgentMessageFlush(bufferedAgentMessage, null, bufferedAgentMessage, false));

    private Task RecordCodexEventTraceAsync(
        CodexTimelineEntryVm entry,
        CodexOutboundMessageKind kind,
        bool isTerminal,
        string? text,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entry.ThreadId) || string.IsNullOrWhiteSpace(entry.TurnId))
        {
            return Task.CompletedTask;
        }

        string? traceId = _traceStore.TryGetTraceIdForTurn(entry.ThreadId, entry.TurnId);
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return Task.CompletedTask;
        }

        return _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                entry.Timestamp == default ? DateTimeOffset.UtcNow : entry.Timestamp,
                isTerminal ? "codex.terminal" : "codex.event",
                SessionId: entry.ThreadId,
                TurnId: entry.TurnId,
                Direction: "codex",
                Status: isTerminal ? entry.Type : null,
                TextLength: text?.Length ?? 0,
                Metadata: new Dictionary<string, string>
                {
                    ["eventType"] = entry.Type,
                    ["severity"] = entry.Severity,
                    ["outboundKind"] = kind.ToString(),
                    ["title"] = entry.Title,
                    ["bodyLength"] = (entry.Body?.Length ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["visibleAssistantOutput"] = IsVisibleAssistantOutput(entry.Type, kind).ToString(),
                },
                TextBody: entry.Body ?? text,
                Source: "CodexNormalizedEvent"),
            cancellationToken);
    }

    private static string? FormatEntry(CodexTimelineEntryVm entry, AgentMessageFlush? bufferedAgentMessage)
    {
        if (IsInterruptedTurnEvent(entry))
        {
            return null;
        }

        if (string.Equals(entry.Type, TurnStartedType, StringComparison.OrdinalIgnoreCase))
        {
            return "Working on it.";
        }

        if (string.Equals(entry.Type, TurnFinalResponseType, StringComparison.OrdinalIgnoreCase))
        {
            return RemoveTurnFinishedMarker(ResolveFinalResponseText(entry, bufferedAgentMessage));
        }

        if (string.Equals(entry.Type, TurnCompletedType, StringComparison.OrdinalIgnoreCase))
        {
            string? finalResponse = RemoveTurnFinishedMarker(ResolveFinalResponseText(entry, bufferedAgentMessage));
            if (!string.IsNullOrWhiteSpace(finalResponse))
            {
                return finalResponse;
            }

            return null;
        }

        if (Classify(entry) == CodexOutboundMessageKind.Error)
        {
            return FormatError(entry);
        }

        if (entry.Type == "turn.closeout.warning")
        {
            return "The reply may be incomplete. Check /tail before continuing.";
        }

        List<string> lines = [entry.Title];

        if (!string.IsNullOrWhiteSpace(entry.Subtitle))
        {
            lines.Add(entry.Subtitle);
        }

        if (!string.IsNullOrWhiteSpace(entry.Body))
        {
            lines.Add(entry.Body);
        }

        if (lines.Count == 1 && entry.Metadata.Count > 0)
        {
            lines.Add(string.Join(
                Environment.NewLine,
                entry.Metadata
                    .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                    .Select(pair => $"{pair.Key}: {pair.Value}")));
        }

        string text = string.Join(Environment.NewLine, lines.Where(line => !string.IsNullOrWhiteSpace(line)));
        return IsTerminalTurnEvent(entry) ? RemoveTurnFinishedMarker(text) : text;
    }

    private static string? FormatInternalProgressEntry(CodexTimelineEntryVm entry)
    {
        if (string.Equals(entry.Type, TurnStartedType, StringComparison.OrdinalIgnoreCase))
        {
            return "Working on it.";
        }

        if (string.Equals(entry.Type, "turn.retry", StringComparison.OrdinalIgnoreCase))
        {
            return entry.Subtitle ?? entry.Body ?? "Retrying.";
        }

        if (TryGetMetadata(entry, "command", out string? command))
        {
            string status = GetMetadata(entry, "status") ?? string.Empty;
            string? exitCode = GetMetadata(entry, "exitCode");
            if (!string.IsNullOrWhiteSpace(exitCode) && !string.Equals(exitCode, "0", StringComparison.OrdinalIgnoreCase))
            {
                return $"Command failed ({exitCode}): {Truncate(command!)}";
            }

            if (status.Contains("completed", StringComparison.OrdinalIgnoreCase)
                || status.Contains("succeeded", StringComparison.OrdinalIgnoreCase))
            {
                return $"Command finished: {Truncate(command!)}";
            }

            if (status.Contains("failed", StringComparison.OrdinalIgnoreCase)
                || status.Contains("error", StringComparison.OrdinalIgnoreCase))
            {
                return $"Command failed: {Truncate(command!)}";
            }

            return $"Running command: {Truncate(command!)}";
        }

        if (TryGetMetadata(entry, "server", out string? server) && TryGetMetadata(entry, "tool", out string? mcpTool))
        {
            return $"Using MCP tool: {server}/{mcpTool}{FormatStatusSuffix(entry)}";
        }

        if (TryGetMetadata(entry, "tool", out string? tool))
        {
            return $"Using tool: {tool}{FormatStatusSuffix(entry)}";
        }

        if (TryGetMetadata(entry, "changeCount", out string? changeCount))
        {
            return $"File changes: {changeCount}{FormatStatusSuffix(entry)}";
        }

        if (TryGetMetadata(entry, "query", out string? query))
        {
            return $"Web search: {Truncate(query!)}";
        }

        if (IsItemProgressEntry(entry) && !string.IsNullOrWhiteSpace(entry.Subtitle))
        {
            string? summary = CleanInternalProgressSummary(entry.Subtitle);
            if (!string.IsNullOrWhiteSpace(summary))
            {
                return $"Progress: {summary}";
            }
        }

        if (string.Equals(entry.Severity, "danger", StringComparison.OrdinalIgnoreCase))
        {
            return FormatEntry(entry, (AgentMessageFlush?)null);
        }

        return null;
    }

    private static bool IsAgentMessageDelta(CodexTimelineEntryVm entry)
        => string.Equals(entry.Type, AgentMessageDeltaType, StringComparison.OrdinalIgnoreCase);

    private static bool IsTerminalTurnEvent(CodexTimelineEntryVm entry)
        => string.Equals(entry.Type, TurnCompletedType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Type, TurnFailedType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Type, TurnInterruptedType, StringComparison.OrdinalIgnoreCase);

    private static bool IsInterruptedTurnEvent(CodexTimelineEntryVm entry)
        => string.Equals(entry.Type, TurnInterruptedType, StringComparison.OrdinalIgnoreCase);

    private static bool IsFinalResponse(CodexTimelineEntryVm entry)
        => string.Equals(entry.Type, TurnFinalResponseType, StringComparison.OrdinalIgnoreCase);

    private static bool IsItemProgressEntry(CodexTimelineEntryVm entry)
        => entry.Type.StartsWith("item.", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveFinalResponseText(CodexTimelineEntryVm entry, AgentMessageFlush? bufferedAgentMessage)
    {
        string? entryBody = RemoveTurnFinishedMarker(entry.Body);
        if (!string.IsNullOrWhiteSpace(entryBody))
        {
            if (bufferedAgentMessage?.PublishedAny == true
                && !string.IsNullOrWhiteSpace(bufferedAgentMessage.PublishedText))
            {
                string normalizedEntryBody = NormalizeText(entryBody);
                string normalizedPublishedText = NormalizeText(bufferedAgentMessage.PublishedText);
                if (normalizedEntryBody.StartsWith(normalizedPublishedText, StringComparison.Ordinal))
                {
                    string remainder = normalizedEntryBody[normalizedPublishedText.Length..].TrimStart();
                    if (string.IsNullOrWhiteSpace(remainder))
                    {
                        return bufferedAgentMessage.UnpublishedText;
                    }

                    return remainder;
                }
            }

            return entryBody;
        }

        if (!string.IsNullOrWhiteSpace(bufferedAgentMessage?.UnpublishedText))
        {
            return bufferedAgentMessage.UnpublishedText;
        }

        return null;
    }

    private static string? RemoveTurnFinishedMarker(string? text)
    {
        string normalized = string.IsNullOrWhiteSpace(text) ? string.Empty : text.Trim();
        if (normalized.EndsWith(TurnCompletionMarker, StringComparison.Ordinal))
        {
            normalized = normalized[..^TurnCompletionMarker.Length].TrimEnd();
        }

        if (normalized.EndsWith(LegacyTurnFinishedMarker, StringComparison.Ordinal))
        {
            normalized = normalized[..^LegacyTurnFinishedMarker.Length].TrimEnd();
        }

        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string? FormatError(CodexTimelineEntryVm entry)
    {
        string heading = string.Equals(entry.Type, TurnFailedType, StringComparison.OrdinalIgnoreCase) ? "Turn failed" : "Codex error";
        string?[] parts = [heading, entry.Title, entry.Subtitle, entry.Body];
        var details = parts
            .Where(part => !string.IsNullOrWhiteSpace(part)
                && part != entry.TurnId
                && part != "Codex failure terminal event observed.")
            .Select(part => CodexTextFormatting.RuntimeError(part!.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return RemoveTurnFinishedMarker(string.Join(Environment.NewLine, details));
    }

    private string? AppendAgentMessageDelta(string threadId, string? delta, int minChars, int maxChars, bool publish, out string? preview)
    {
        preview = null;
        if (string.IsNullOrEmpty(delta))
        {
            return null;
        }

        AgentMessageProgressBuffer buffer = _agentMessageBuffersByThreadId.GetOrAdd(threadId, _ => new AgentMessageProgressBuffer());
        return buffer.Append(delta, minChars, maxChars, publish, out preview);
    }

    private static CodexOutboundMessageKind Classify(CodexTimelineEntryVm entry)
    {
        if (IsInterruptedTurnEvent(entry))
        {
            return CodexOutboundMessageKind.System;
        }

        if (string.Equals(entry.Type, TurnFailedType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Severity, "danger", StringComparison.OrdinalIgnoreCase))
        {
            return CodexOutboundMessageKind.Error;
        }

        if (string.Equals(entry.Type, TurnCompletedType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Type, TurnFinalResponseType, StringComparison.OrdinalIgnoreCase))
        {
            return CodexOutboundMessageKind.Completion;
        }

        if (entry.IsInternal)
        {
            return CodexOutboundMessageKind.Progress;
        }

        return CodexOutboundMessageKind.Update;
    }

    private static OutboundPriority ResolvePriority(CodexTimelineEntryVm entry, CodexOutboundMessageKind kind)
    {
        if (IsApprovalNeeded(entry))
        {
            return OutboundPriority.Critical;
        }

        return ResolvePriority(kind);
    }

    private static OutboundPriority ResolvePriority(CodexOutboundMessageKind kind)
        => kind switch
        {
            CodexOutboundMessageKind.Error => OutboundPriority.Critical,
            CodexOutboundMessageKind.Completion => OutboundPriority.High,
            CodexOutboundMessageKind.System => OutboundPriority.High,
            CodexOutboundMessageKind.Update => OutboundPriority.Normal,
            _ => OutboundPriority.Low,
        };

    private static bool ShouldPublishDurableText(
        CodexTimelineEntryVm entry,
        CodexOutboundMessageKind kind,
        TelegramOutputPresentationMode presentationMode)
    {
        if (presentationMode == TelegramOutputPresentationMode.Verbose)
        {
            return true;
        }

        // Balanced mode keeps only concise lifecycle/milestone summaries, while routine
        // updates remain quiet and are represented by the sparse still-working pulse.
        if (presentationMode == TelegramOutputPresentationMode.Balanced)
        {
            return IsBalancedMilestone(entry) || IsHighPriorityDurableEvent(entry, kind);
        }

        return IsHighPriorityDurableEvent(entry, kind);
    }

    private static bool IsBalancedMilestone(CodexTimelineEntryVm entry)
    {
        string type = entry.Type ?? string.Empty;
        if (string.Equals(type, TurnStartedType, StringComparison.OrdinalIgnoreCase)
            || IsRetryNotice(entry)
            || ContainsAny(type, "phase", "milestone")
            || IsApprovalNeeded(entry))
        {
            return true;
        }

        // Tool/command completion is useful as a milestone; the running/progress
        // updates leading to it are intentionally left to the sparse pulse.
        if (entry.IsInternal
            && (type.StartsWith("item.command", StringComparison.OrdinalIgnoreCase)
                || type.StartsWith("item.tool", StringComparison.OrdinalIgnoreCase)
                || type.StartsWith("item.file_change", StringComparison.OrdinalIgnoreCase)))
        {
            string status = GetMetadata(entry, "status") ?? string.Empty;
            string? exitCode = GetMetadata(entry, "exitCode");
            return status.Contains("completed", StringComparison.OrdinalIgnoreCase)
                || status.Contains("succeeded", StringComparison.OrdinalIgnoreCase)
                || status.Contains("failed", StringComparison.OrdinalIgnoreCase)
                || status.Contains("error", StringComparison.OrdinalIgnoreCase)
                || (int.TryParse(exitCode, out int code) && code != 0);
        }

        return false;
    }

    private static bool IsHighPriorityDurableEvent(CodexTimelineEntryVm entry, CodexOutboundMessageKind kind)
        => kind is CodexOutboundMessageKind.Completion or CodexOutboundMessageKind.Error or CodexOutboundMessageKind.System
            || IsApprovalNeeded(entry)
            || string.Equals(entry.Type, "turn.closeout.warning", StringComparison.OrdinalIgnoreCase);

    private static bool IsApprovalNeeded(CodexTimelineEntryVm entry)
        => ContainsAny(entry.Type, "approval", "plan.question", "plan_input", "input.request")
            || ContainsAny(entry.Title, "approval", "question", "waiting for input")
            || ContainsAny(entry.Subtitle, "approval", "question", "waiting for input");

    private static bool ContainsAny(string? value, params string[] needles)
        => !string.IsNullOrWhiteSpace(value)
            && needles.Any(needle => value.Contains(needle, StringComparison.OrdinalIgnoreCase));

    private async Task RecordSuppressedOutputAsync(
        CodexTimelineEntryVm entry,
        CodexOutboundMessageKind kind,
        string text,
        TelegramOutputPresentationMode presentationMode,
        CancellationToken cancellationToken)
    {
        string? traceId = _traceStore.TryGetTraceIdForTurn(entry.ThreadId!, entry.TurnId);
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return;
        }

        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                "telegram.output.suppressed",
                SessionId: entry.ThreadId,
                TurnId: entry.TurnId,
                Direction: "telegram",
                Status: presentationMode.ToString(),
                TextLength: text.Length,
                Metadata: new Dictionary<string, string>
                {
                    ["eventType"] = entry.Type,
                    ["outboundKind"] = kind.ToString(),
                    ["presentationMode"] = presentationMode.ToString(),
                },
                Source: "TelegramOutputProjection"),
            cancellationToken).ConfigureAwait(false);
    }

    private static bool IsVisibleAssistantOutput(string eventType, CodexOutboundMessageKind kind)
        => string.Equals(eventType, AgentMessageDeltaType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(eventType, "turn.assistant.recovered", StringComparison.OrdinalIgnoreCase)
            || string.Equals(eventType, TurnFinalResponseType, StringComparison.OrdinalIgnoreCase)
            || (string.Equals(eventType, TurnCompletedType, StringComparison.OrdinalIgnoreCase)
                && kind == CodexOutboundMessageKind.Completion);

    private static string? ResolveVisibleSummary(CodexTimelineEntryVm entry, string? text)
    {
        // Skip frame titles, tool arguments, UUIDs and transport metadata.
        string? content = IsAgentMessageDelta(entry) ? text : entry.Body;
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        return CompactLine(content, 160);
    }

    private static string? ResolveActivitySummary(CodexTimelineEntryVm entry)
    {
        if (IsRetryNotice(entry))
        {
            string reason = ContainsAny(entry.Title, "capacity") ? "Model busy." : "No reply yet.";
            string details = entry.Subtitle ?? "Retrying.";
            return $"{reason} {CompactLine(details, 72)}";
        }

        if (IsApprovalNeeded(entry))
        {
            return "Waiting for your input";
        }

        if (ContainsAny(entry.Type, "reasoning"))
        {
            return "Thinking";
        }

        string? status = GetMetadata(entry, "status");
        bool failed = ContainsAny(status, "failed", "error")
            || int.TryParse(GetMetadata(entry, "exitCode"), out int code) && code != 0;
        bool finished = ContainsAny(status, "completed", "succeeded") || GetMetadata(entry, "exitCode") == "0";
        if (ContainsAny(entry.Type, "command") || entry.Metadata.ContainsKey("command"))
        {
            return failed ? "Command failed" : finished ? "Command finished" : "Running a command";
        }

        if (ContainsAny(entry.Type, "file_change", "fileChange") || entry.Metadata.ContainsKey("changeCount"))
        {
            return failed ? "File update failed" : finished ? "Files updated" : "Editing files";
        }

        if (ContainsAny(entry.Type, "webSearch") || entry.Metadata.ContainsKey("query"))
        {
            return failed ? "Search failed" : finished ? "Search finished" : "Searching the web";
        }

        if (ContainsAny(entry.Type, "tool") || entry.Metadata.ContainsKey("tool"))
        {
            return failed ? "Tool failed" : finished ? "Tool finished" : "Using a tool";
        }

        return null;
    }

    private static string CompactLine(string text, int maxLength)
    {
        string normalized = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length <= maxLength)
        {
            return normalized;
        }

        int length = normalized.LastIndexOf(' ', maxLength - 1);
        if (length < maxLength / 2)
        {
            length = 0;
            while (length < maxLength - 1)
            {
                int next = length + StringInfo.GetNextTextElementLength(normalized, length);
                if (next >= maxLength)
                {
                    break;
                }

                length = next;
            }
        }

        return normalized[..length] + "…";
    }

    private static bool TryGetMetadata(CodexTimelineEntryVm entry, string key, out string? value)
        => entry.Metadata.TryGetValue(key, out value) && !string.IsNullOrWhiteSpace(value);

    private static string? GetMetadata(CodexTimelineEntryVm entry, string key)
        => entry.Metadata.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private bool TryResolveExplicitMediaFile(CodexTimelineEntryVm entry, out string path, out string? contentType)
    {
        if (TryResolveExplicitMediaPath(entry, out path, out contentType))
        {
            return true;
        }

        return TryMaterializeExplicitMediaData(entry, out path, out contentType);
    }

    private static bool TryResolveExplicitMediaPath(CodexTimelineEntryVm entry, out string path, out string? contentType)
    {
        string? candidate = GetMetadata(entry, "path") ?? GetMetadata(entry, "result");
        contentType = null;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            path = string.Empty;
            return false;
        }

        if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri))
        {
            if (!uri.IsFile)
            {
                path = string.Empty;
                return false;
            }

            candidate = uri.LocalPath;
        }
        else if (!Path.IsPathRooted(candidate))
        {
            path = string.Empty;
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidate);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            path = string.Empty;
            return false;
        }

        if (!IsSupportedExplicitMediaExtension(fullPath))
        {
            path = string.Empty;
            return false;
        }

        path = fullPath;
        contentType = NormalizeSupportedContentType(GetMetadata(entry, "contentType")) ?? ResolveContentType(fullPath);
        return true;
    }

    private bool TryMaterializeExplicitMediaData(CodexTimelineEntryVm entry, out string path, out string? contentType)
    {
        path = string.Empty;
        contentType = null;
        string? candidate = GetMetadata(entry, "result");
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        string encoded = candidate.Trim();
        string? declaredContentType = NormalizeSupportedContentType(GetMetadata(entry, "contentType"));
        const string dataPrefix = "data:";
        int commaIndex = encoded.IndexOf(',');
        if (encoded.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase) && commaIndex > dataPrefix.Length)
        {
            string header = encoded[dataPrefix.Length..commaIndex];
            if (!header.Contains(";base64", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string mediaType = header.Split(';', 2)[0];
            declaredContentType = NormalizeSupportedContentType(mediaType);
            encoded = encoded[(commaIndex + 1)..].Trim();
        }

        if (encoded.Length < 128)
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(RemoveBase64Whitespace(encoded));
        }
        catch (FormatException)
        {
            return false;
        }

        contentType = ResolveImageContentType(bytes) ?? declaredContentType;
        if (contentType is null)
        {
            return false;
        }

        string extension = ExtensionForContentType(contentType);
        string fileName = ResolveMaterializedFileName(entry, extension);
        string directory = Path.Combine(_tempRoot, "outbound-artifacts");
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, fileName);
        File.WriteAllBytes(path, bytes);
        return true;
    }

    private static bool IsTelegramPhotoCandidate(string path, FileInfo? info)
    {
        if (info is not null && info.Length > MaxTelegramPhotoBytes)
        {
            return false;
        }

        return Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp";
    }

    private static bool IsSupportedExplicitMediaExtension(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".gif" or ".jpg" or ".jpeg" or ".png" or ".webp";

    private static string ResolveContentType(string path)
        => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".gif" => "image/gif",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            _ => "application/octet-stream",
        };

    private static string? NormalizeSupportedContentType(string? contentType)
        => string.IsNullOrWhiteSpace(contentType)
            ? null
            : contentType.Trim().ToLowerInvariant() switch
            {
                "image/gif" => "image/gif",
                "image/jpeg" or "image/jpg" => "image/jpeg",
                "image/png" => "image/png",
                "image/webp" => "image/webp",
                _ => null,
            };

    private static string? ResolveImageContentType(byte[] bytes)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89
            && bytes[1] == 0x50
            && bytes[2] == 0x4e
            && bytes[3] == 0x47
            && bytes[4] == 0x0d
            && bytes[5] == 0x0a
            && bytes[6] == 0x1a
            && bytes[7] == 0x0a)
        {
            return "image/png";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff)
        {
            return "image/jpeg";
        }

        if (bytes.Length >= 3 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
        {
            return "image/gif";
        }

        if (bytes.Length >= 12
            && bytes[0] == 0x52
            && bytes[1] == 0x49
            && bytes[2] == 0x46
            && bytes[3] == 0x46
            && bytes[8] == 0x57
            && bytes[9] == 0x45
            && bytes[10] == 0x42
            && bytes[11] == 0x50)
        {
            return "image/webp";
        }

        return null;
    }

    private static string ExtensionForContentType(string contentType)
        => contentType switch
        {
            "image/gif" => ".gif",
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            _ => ".bin",
        };

    private static string ResolveMaterializedFileName(CodexTimelineEntryVm entry, string extension)
    {
        string rawId = GetMetadata(entry, "id")
            ?? entry.TurnId
            ?? Guid.NewGuid().ToString("n");
        string safeId = SanitizeFileName(rawId);
        return $"codex-image-{safeId}{extension}";
    }

    private static string SanitizeFileName(string value)
    {
        StringBuilder builder = new(value.Length);
        foreach (char ch in value)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
            {
                builder.Append(ch);
            }
        }

        return builder.Length == 0 ? Guid.NewGuid().ToString("n") : builder.ToString();
    }

    private static string RemoveBase64Whitespace(string value)
    {
        if (!value.Any(char.IsWhiteSpace))
        {
            return value;
        }

        StringBuilder builder = new(value.Length);
        foreach (char ch in value)
        {
            if (!char.IsWhiteSpace(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static string FormatStatusSuffix(CodexTimelineEntryVm entry)
        => GetMetadata(entry, "status") is { } status ? $" [{status}]" : string.Empty;

    private static string Truncate(string value)
        => value.Length <= InternalProgressMaxCharacters ? value : value[..(InternalProgressMaxCharacters - 1)] + "...";

    private static string? CleanInternalProgressSummary(string value)
    {
        string summary = NormalizeText(value);
        if (string.IsNullOrWhiteSpace(summary)
            || summary.StartsWith("Reasoning (", StringComparison.OrdinalIgnoreCase)
            || summary.Equals("Context compaction", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Truncate(summary);
    }

    private static string NormalizeText(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    private static string FormatCompactActivity(string? text)
        => string.IsNullOrWhiteSpace(text) ? "Waiting for an update" : CompactLine(text, 90);

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalSeconds < 1)
        {
            return "<1s";
        }

        if (duration < TimeSpan.FromMinutes(1))
        {
            return $"{duration.Seconds}s";
        }

        if (duration < TimeSpan.FromHours(1))
        {
            return duration.Seconds == 0 ? $"{duration.Minutes}m" : $"{duration.Minutes}m {duration.Seconds}s";
        }

        int hours = (int)duration.TotalHours;
        return duration.Minutes == 0 ? $"{hours}h" : $"{hours}h {duration.Minutes}m";
    }

    private sealed record TelegramLiveTurnCardKey(
        string ThreadId,
        TelegramConversationScope Conversation);

    private sealed class TelegramCompactPulseState
    {
        private readonly object _gate = new();
        private string? _turnId;
        private DateTimeOffset _startedUtc;
        private DateTimeOffset? _lastPulseUtc;

        public TelegramCompactPulseState(string? turnId, DateTimeOffset startedUtc)
        {
            _turnId = NormalizeTurnId(turnId);
            _startedUtc = startedUtc;
        }

        public bool MatchesTurn(string turnId)
        {
            lock (_gate)
            {
                return string.Equals(_turnId, NormalizeTurnId(turnId), StringComparison.Ordinal);
            }
        }

        public bool TryMarkPulse(string? turnId, DateTimeOffset now, TimeSpan interval, out TimeSpan activeFor)
        {
            lock (_gate)
            {
                string? normalizedTurnId = NormalizeTurnId(turnId);
                if (!string.Equals(_turnId, normalizedTurnId, StringComparison.Ordinal))
                {
                    _turnId = normalizedTurnId;
                    _startedUtc = now;
                    _lastPulseUtc = null;
                }

                activeFor = now - _startedUtc;
                if (_lastPulseUtc is { } lastPulse && now - lastPulse < interval)
                {
                    return false;
                }

                _lastPulseUtc = now;
                return true;
            }
        }

        private static string? NormalizeTurnId(string? turnId)
            => string.IsNullOrWhiteSpace(turnId) ? null : turnId.Trim();
    }

    private sealed record TelegramLiveTurnCardSnapshot(
        string ThreadId,
        string TurnId,
        TelegramConversationScope Conversation,
        int? MessageId,
        DateTimeOffset? LastEditUtc,
        string StateText,
        TimeSpan Elapsed,
        string? Latest,
        string? Activity,
        bool TurnChanged,
        int UpdateCount,
        int ProgressCount,
        int ArtifactCount,
        bool FinalResponseCaptured,
        bool TerminalEventSeen,
        bool Interrupted,
        bool Failed);

    private sealed class TelegramLiveTurnCardState
    {
        private readonly object _gate = new();
        private string TurnId { get; set; }
        private string? _latest;
        private string? _activity;
        private int? _messageId;
        private DateTimeOffset? _lastEditUtc;
        private DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
        private DateTimeOffset? _finishedUtc;
        private string? _lastCardText;
        private bool _waitingForInput;
        private DateTimeOffset _nextMoveUtc;
        private int _updateCount;
        private int _progressCount;
        private int _artifactCount;
        private bool _finalResponseCaptured;
        private bool _terminalEventSeen;
        private bool _interrupted;
        private bool _failed;

        public TelegramLiveTurnCardState(string threadId, string turnId, TelegramConversationScope conversation)
        {
            ThreadId = threadId;
            TurnId = turnId;
            Conversation = conversation;
        }

        private string ThreadId { get; }

        private TelegramConversationScope Conversation { get; }

        public TelegramLiveTurnCardSnapshot? Record(
            CodexTimelineEntryVm entry,
            CodexOutboundMessageKind kind,
            string? text,
            bool terminal,
            bool finishExisting)
        {
            lock (_gate)
            {
                string entryTurnId = ResolveLiveTurnId(entry);
                bool turnChanged = !string.Equals(TurnId, entryTurnId, StringComparison.Ordinal);
                if (finishExisting && (turnChanged || _terminalEventSeen))
                {
                    return null;
                }
                if (turnChanged)
                {
                    // A new request belongs next to the new prompt. Retries and
                    // internal restarts still edit the current card in place.
                    if (_terminalEventSeen)
                    {
                        _messageId = null;
                        _lastCardText = null;
                        _lastEditUtc = null;
                    }

                    _waitingForInput = false;
                    _startedUtc = DateTimeOffset.UtcNow;
                    _finishedUtc = null;
                    TurnId = entryTurnId;
                    _latest = null;
                    _activity = null;
                    _updateCount = 0;
                    _progressCount = 0;
                    _artifactCount = 0;
                    _finalResponseCaptured = false;
                    _terminalEventSeen = false;
                    _interrupted = false;
                    _failed = false;
                }

                _waitingForInput = IsApprovalNeeded(entry);
                if (kind == CodexOutboundMessageKind.Progress || entry.IsInternal || IsRetryNotice(entry))
                {
                    _progressCount++;
                }
                else if (kind == CodexOutboundMessageKind.Update)
                {
                    _updateCount++;
                }

                if (entry.Metadata.ContainsKey("explicitMediaKind"))
                {
                    _artifactCount++;
                }

                if (IsFinalResponse(entry) || (string.Equals(entry.Type, TurnCompletedType, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(text)))
                {
                    _finalResponseCaptured = true;
                }

                if (terminal)
                {
                    _terminalEventSeen = true;
                    _finishedUtc = DateTimeOffset.UtcNow;
                    _interrupted = IsInterruptedTurnEvent(entry);
                    _failed = !_interrupted && kind == CodexOutboundMessageKind.Error;
                    _activity = null;
                    _latest = null;
                }
                else if (entry.IsInternal || IsRetryNotice(entry) || IsApprovalNeeded(entry))
                {
                    _activity = ResolveActivitySummary(entry) ?? _activity;
                }
                else if (!IsFinalResponse(entry) && !string.Equals(entry.Type, TurnStartedType, StringComparison.OrdinalIgnoreCase))
                {
                    _activity = null;
                    _latest = ResolveVisibleSummary(entry, text) ?? _latest;
                }

                return Snapshot(turnChanged);
            }
        }

        public SemaphoreSlim Delivery { get; } = new(1, 1);

        public TelegramLiveTurnCardSnapshot Current()
        {
            lock (_gate)
            {
                return Snapshot(turnChanged: false);
            }
        }

        public TelegramLiveTurnCardSnapshot RecordActivity(string activity)
        {
            lock (_gate)
            {
                if (!string.IsNullOrWhiteSpace(activity))
                {
                    _activity = activity switch
                    {
                        "Queued operator input." => "Next message queued",
                        "Waiting for Plan mode events." => "Starting a plan",
                        _ => "Waiting for an update",
                    };
                }

                _progressCount++;
                return Snapshot(turnChanged: false);
            }
        }

        public bool WasDelivered(string text)
        {
            lock (_gate)
            {
                return _lastCardText == text;
            }
        }

        public bool ReserveMove(string turnId, DateTimeOffset now)
        {
            lock (_gate)
            {
                if (turnId != TurnId || _waitingForInput || _terminalEventSeen || _finalResponseCaptured || now < _nextMoveUtc)
                {
                    return false;
                }
                _nextMoveUtc = now.AddMinutes(1);
                return true;
            }
        }

        public bool MarkEdited(string turnId, int? messageId, DateTimeOffset editedUtc, string? text = null)
        {
            lock (_gate)
            {
                if (TurnId != turnId)
                {
                    return false;
                }
                if (messageId.HasValue && _messageId != messageId)
                {
                    // Stream edits must not reset this deadline or a busy card could never move.
                    DateTimeOffset next = _messageId == null ? editedUtc.AddSeconds(10) : editedUtc.AddMinutes(1);
                    if (_messageId == null || next > _nextMoveUtc)
                    {
                        _nextMoveUtc = next;
                    }
                }
                _messageId = messageId;
                _lastEditUtc = editedUtc;
                _lastCardText = text;
                return true;
            }
        }

        private TelegramLiveTurnCardSnapshot Snapshot(bool turnChanged)
            => new(
                ThreadId,
                TurnId,
                Conversation,
                _messageId,
                _lastEditUtc,
                _terminalEventSeen ? _failed ? "failed" : _interrupted ? "interrupted" : "completed" : "working",
                (_finishedUtc ?? DateTimeOffset.UtcNow) - _startedUtc,
                _latest,
                _activity,
                turnChanged,
                _updateCount,
                _progressCount,
                _artifactCount,
                _finalResponseCaptured,
                _terminalEventSeen,
                _interrupted,
                _failed);
    }

    private static bool IsRetryNotice(CodexTimelineEntryVm entry)
        => string.Equals(entry.Type, "turn.retry", StringComparison.OrdinalIgnoreCase);

    private sealed record AgentMessageFlush(string FullText, string? PublishedText, string? UnpublishedText, bool PublishedAny);

    private sealed class AgentMessageProgressBuffer
    {
        private readonly object _gate = new();
        private string _text = string.Empty;
        private string _publishedText = string.Empty;
        private int _lastBoundary;
        private int _publishedLength;

        public string? Append(string delta, int minChars, int maxChars, bool publish, out string? preview)
        {
            lock (_gate)
            {
                _text += NormalizeDeltaForAppend(_text, delta);

                // A card preview must represent a phrase, not the latest token.
                int boundary = FindPublishBoundary(_text, _lastBoundary, minChars, maxChars);
                preview = _lastBoundary > 0 && _text.Length - _lastBoundary < minChars ? null : _text[_lastBoundary..];
                if (boundary <= _lastBoundary)
                {
                    return null;
                }

                int start = _lastBoundary;
                _lastBoundary = boundary;
                string? update = FormatLiveAgentProgress(_text[start..boundary]);
                // Only a durable update can replace part of the final answer. If the
                // mode changed mid-turn, never skip a suppressed prefix.
                if (publish && _publishedLength == start && !string.IsNullOrWhiteSpace(update))
                {
                    _publishedLength = boundary;
                    _publishedText += update;
                }

                return update;
            }
        }

        private static string NormalizeDeltaForAppend(string existingText, string delta)
        {
            if (!ShouldInsertSentenceSeparator(existingText, delta))
            {
                return delta;
            }

            return " " + delta;
        }

        private static bool ShouldInsertSentenceSeparator(string existingText, string delta)
        {
            if (string.IsNullOrEmpty(existingText) || string.IsNullOrEmpty(delta))
            {
                return false;
            }

            if (char.IsWhiteSpace(existingText[^1]) || char.IsWhiteSpace(delta[0]))
            {
                return false;
            }

            if (existingText[^1] is not ('.' or '!' or '?'))
            {
                return false;
            }

            return StartsLikeSentence(delta);
        }

        private static bool StartsLikeSentence(string value)
        {
            int index = 0;
            while (index < value.Length && IsLeadingPunctuation(value[index]))
            {
                index++;
            }

            if (index >= value.Length)
            {
                return false;
            }

            if (!char.IsUpper(value[index]))
            {
                return false;
            }

            if (index + 1 >= value.Length)
            {
                return true;
            }

            char next = value[index + 1];
            return char.IsLower(next)
                || next is '\''
                || next is '\u2018'
                || next is '\u2019'
                || next is '\u201c'
                || next is '\u201d';
        }

        private static bool IsLeadingPunctuation(char ch)
            => ch is '\''
                or '"'
                or '\u2018'
                or '\u2019'
                or '\u201c'
                or '\u201d'
                or '('
                or '['
                or '{';

        public AgentMessageFlush Flush()
        {
            lock (_gate)
            {
                string unpublished = _publishedLength >= _text.Length
                    ? string.Empty
                    : _text[_publishedLength..];
                return new AgentMessageFlush(_text, _publishedText, _publishedLength > 0 ? CleanAgentProgress(unpublished) : unpublished, _publishedLength > 0);
            }
        }

        private static int FindPublishBoundary(string text, int startIndex, int minChars, int maxChars)
        {
            int safeMax = Math.Max(1, maxChars);
            int safeMin = Math.Clamp(minChars, 1, safeMax);
            int available = text.Length - startIndex;
            if (available < safeMin)
            {
                return -1;
            }

            int limit = Math.Min(text.Length, startIndex + safeMax);
            int minimumBoundary = startIndex + safeMin;

            // Prefer human-readable boundaries so live Telegram updates do not chop sentences
            // unless the assistant has already produced a very long uninterrupted segment.
            int boundary = FindPreferredBoundary(text, startIndex, minimumBoundary, limit, ch => ch == '\n', requireFollowingWhitespace: false);
            if (boundary > startIndex)
            {
                return boundary;
            }

            boundary = FindPreferredBoundary(text, startIndex, minimumBoundary, limit, ch => ch is '.' or '!' or '?', requireFollowingWhitespace: true);
            if (boundary > startIndex)
            {
                return boundary;
            }

            if (available < safeMax)
            {
                return -1;
            }

            boundary = FindWhitespaceBoundary(text, startIndex, minimumBoundary, limit);
            return boundary > startIndex ? boundary : limit;
        }

        private static int FindPreferredBoundary(string text, int startIndex, int minimumBoundary, int limit, Func<char, bool> isBoundary, bool requireFollowingWhitespace)
        {
            for (int index = limit - 1; index >= startIndex; index--)
            {
                if (!isBoundary(text[index]))
                {
                    continue;
                }

                int boundary = index + 1;
                if (boundary < minimumBoundary)
                {
                    continue;
                }

                if (!requireFollowingWhitespace)
                {
                    return boundary;
                }

                if (boundary < text.Length)
                {
                    if (char.IsWhiteSpace(text[boundary]))
                    {
                        return boundary;
                    }

                    continue;
                }

                char punctuation = text[boundary - 1];
                char preceding = boundary >= 2 ? text[boundary - 2] : '\0';
                if (char.IsWhiteSpace(preceding))
                {
                    continue;
                }

                if (punctuation == '.' && char.IsDigit(preceding))
                {
                    continue;
                }

                return boundary;
            }

            return -1;
        }

        private static int FindWhitespaceBoundary(string text, int startIndex, int minimumBoundary, int limit)
        {
            for (int index = limit - 1; index >= minimumBoundary; index--)
            {
                if (char.IsWhiteSpace(text[index]))
                {
                    return index + 1;
                }
            }

            return -1;
        }

        private static string? FormatLiveAgentProgress(string text)
        {
            string? cleaned = CleanAgentProgress(text);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                return null;
            }

            return cleaned;
        }

        private static string? CleanAgentProgress(string text)
        {
            string[] lines = NormalizeText(text)
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !string.Equals(line, "---", StringComparison.Ordinal))
                .Where(line => !line.StartsWith("```", StringComparison.Ordinal))
                .ToArray();

            if (lines.Length == 0)
            {
                return null;
            }

            return string.Join(Environment.NewLine, lines);
        }
    }
}
