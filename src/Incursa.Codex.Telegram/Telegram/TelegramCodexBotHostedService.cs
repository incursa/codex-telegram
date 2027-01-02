using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Incursa.Codex.Telegram.Configuration;
using Incursa.Codex.Telegram.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Incursa.Codex.Telegram.Telegram;

internal sealed class TelegramCodexBotHostedService : BackgroundService
{
    internal static IReadOnlyList<UpdateType> AllowedUpdates { get; } = [UpdateType.Message, UpdateType.BusinessMessage, UpdateType.CallbackQuery];

    private readonly ITelegramCodexBotUpdateHandler _handler;
    private readonly ITelegramBotMessageSender _sender;
    private readonly ITelegramBotStateStore _stateStore;
    private readonly ITelegramMessageContextStore _messageContextStore;
    private readonly ITelegramDebugTraceStore _traceStore;
    private readonly TelegramBotOptions _options;
    private readonly TelegramInputOptions _inputOptions;
    private readonly ILogger<TelegramCodexBotHostedService> _logger;
    private readonly IOpenAiCredentialSetupService _openAiCredentialSetup;
    private readonly string _tempRoot;
    private readonly ConcurrentDictionary<TelegramMediaGroupKey, PendingTelegramMediaGroup> _pendingMediaGroups = new();

    public TelegramCodexBotHostedService(
        ITelegramCodexBotUpdateHandler handler,
        ITelegramBotMessageSender sender,
        ITelegramBotStateStore stateStore,
        ITelegramMessageContextStore messageContextStore,
        ITelegramDebugTraceStore traceStore,
        IOptions<TelegramBotOptions> options,
        IOptions<TelegramInputOptions> inputOptions,
        ILogger<TelegramCodexBotHostedService> logger,
        IOptions<CodexTelegramOptions>? codexOptions = null,
        IOpenAiCredentialSetupService? openAiCredentialSetup = null)
    {
        _handler = handler;
        _sender = sender;
        _stateStore = stateStore;
        _messageContextStore = messageContextStore;
        _traceStore = traceStore;
        _options = options.Value;
        _inputOptions = inputOptions.Value;
        _logger = logger;
        _openAiCredentialSetup = openAiCredentialSetup ?? NullOpenAiCredentialSetupService.Instance;
        _tempRoot = codexOptions is null
            ? Path.Combine(Path.GetTempPath(), "codex-telegram")
            : CodexTelegramDataRoot.GetTempRoot(codexOptions.Value);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Telegram bot is disabled.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_options.Token))
        {
            _logger.LogWarning("Telegram bot is enabled but TelegramBot:Token is missing. Telegram integration will be disabled.");
            _options.Enabled = false;
            return;
        }

        string token = _options.Token.Trim();
        TelegramBotClient client;
        try
        {
            client = new TelegramBotClient(token);
        }
        catch (ArgumentException exception)
        {
            _logger.LogError(exception, "Telegram bot token is invalid. Telegram integration will be disabled.");
            _options.Enabled = false;
            return;
        }

        int pollingTimeoutSeconds = Math.Clamp(_options.PollingTimeoutSeconds, 1, 120);

        IDisposable receiverLease;
        try
        {
            receiverLease = TelegramUpdateReceiverLock.Acquire(token);
        }
        catch (InvalidOperationException exception)
        {
            _logger.LogError(exception, "Telegram polling could not start because another local receiver is already active for this bot token.");
            return;
        }

        using (receiverLease)
        {
            await PollUpdatesAsync(client, token, pollingTimeoutSeconds, stoppingToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Telegram bot long polling stopped.");
    }

    internal async Task PollUpdatesAsync(
        TelegramBotClient client,
        string token,
        int pollingTimeoutSeconds,
        CancellationToken stoppingToken)
    {
        int? offset = null;

        _logger.LogInformation(
            "Telegram bot long polling started with timeout {PollingTimeoutSeconds}s and {AllowedUserCount} allowed users.",
            pollingTimeoutSeconds,
            _options.AllowedUserIds.Length);

        TelegramUpdateFileClient files = new(client);
        IReadOnlyList<Update> buffered = TelegramSetupUpdateBuffer.Drain(token);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (buffered.Count > 0)
                {
                    // Setup stopped reading at the pairing code. Acknowledge only the buffered
                    // prefix after dispatch, leaving the code and any later messages for the poll.
                    offset = await ProcessBatchAsync(files, buffered, stoppingToken).ConfigureAwait(false) ?? offset;
                    buffered = [];
                }

                Update[] updates = await client.GetUpdates(
                    offset: offset,
                    timeout: pollingTimeoutSeconds,
                    allowedUpdates: AllowedUpdates,
                    cancellationToken: stoppingToken).ConfigureAwait(false);

                offset = await ProcessBatchAsync(files, updates, stoppingToken).ConfigureAwait(false) ?? offset;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (RequestException exception) when (stoppingToken.IsCancellationRequested && exception.InnerException is OperationCanceledException)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Telegram bot polling failed. Polling will retry.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

    }

    internal async Task<int?> ProcessBatchAsync(
        ITelegramUpdateFileClient client,
        IReadOnlyList<Update> updates,
        CancellationToken cancellationToken)
    {
        int? nextOffset = null;
        foreach (Update update in updates)
        {
            // The next poll acknowledges everything below its offset. Never step past a live lease.
            await HandleUpdateAsync(client, update, _sender, cancellationToken, polling: true).ConfigureAwait(false);
            nextOffset = update.Id + 1;
        }

        return nextOffset;
    }

    internal async Task HandleUpdateAsync(
        ITelegramUpdateFileClient client,
        Update update,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken,
        bool polling = false)
    {
        UpdateClaim claim = await _stateStore.ClaimUpdateAsync(update.Id, cancellationToken).ConfigureAwait(false);
        while (polling && claim == UpdateClaim.InFlight)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            claim = await _stateStore.ClaimUpdateAsync(update.Id, cancellationToken).ConfigureAwait(false);
        }

        if (claim != UpdateClaim.Acquired)
        {
            return;
        }

        int attempts = 0;
        bool dispatched = false;
        async Task MarkDispatchAsync()
        {
            if (!polling || dispatched)
            {
                return;
            }

            // Persist an uncertain outcome before an operation that can mutate state. Only a
            // confirmed return clears it, so a lost reply or shutdown cannot repeat the command.
            await _stateStore.CompleteUpdateAsync(update.Id, cancellationToken, attempts, failed: true).ConfigureAwait(false);
            dispatched = true;
        }

        try
        {
            while (true)
            {
                attempts++;
                try
                {
                    await HandleUpdateCoreAsync(client, update, sender, MarkDispatchAsync, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (Exception exception) when (polling && !cancellationToken.IsCancellationRequested)
                {
                    if (dispatched || attempts >= 3)
                    {
                        _logger.LogError(
                            "Telegram update {UpdateId} failed after {Attempts} attempts ({ErrorType}). Dispatch started: {Dispatched}. Check the session before resending.",
                            update.Id, attempts, exception.GetType().Name, dispatched);
                        if (!dispatched)
                        {
                            await _stateStore.CompleteUpdateAsync(update.Id, CancellationToken.None, attempts, failed: true).ConfigureAwait(false);
                        }

                        return;
                    }

                    _logger.LogWarning("Retrying Telegram update {UpdateId} after attempt {Attempts}.", update.Id, attempts);
                    await Task.Delay(TimeSpan.FromSeconds(attempts), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            if (!dispatched)
            {
                await _stateStore.AbandonUpdateAsync(update.Id, CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        await _stateStore.CompleteUpdateAsync(update.Id, CancellationToken.None, attempts).ConfigureAwait(false);
    }

    private async Task HandleUpdateCoreAsync(
        ITelegramUpdateFileClient client,
        Update update,
        ITelegramBotMessageSender sender,
        Func<Task> markDispatchAsync,
        CancellationToken cancellationToken)
    {
        Message? message = update.Message ?? update.BusinessMessage;
        // The first regular poll can redeliver the last pairing update.
        // Never trace or dispatch a private setup challenge as a prompt.
        if (message?.Chat.Type == ChatType.Private && message.Text is { } challengeText
            && System.Text.RegularExpressions.Regex.IsMatch(challengeText, @"(?i)^\s*(?:setup code\s+)?CT-[0-9A-F]{8}\s*$"))
        {
            return;
        }

        if (message is not null)
        {
            _logger.LogDebug(
                "Received Telegram message {MessageId} from sender {SenderId} ({SenderKind}) in chat {ChatId} ({ChatType}) topic {MessageThreadId}; type {MessageType}; has text: {HasText}; has audio: {HasAudio}; has voice: {HasVoice}; has attachments: {HasAttachments}.",
                message.MessageId,
                GetSenderId(message),
                GetSenderKind(message),
                message.Chat.Id,
                message.Chat.Type,
                message.MessageThreadId,
                message.Type,
                !string.IsNullOrWhiteSpace(message.Text ?? message.Caption),
                message.Audio is not null,
                message.Voice is not null,
                HasAttachments(message));
        }

        if (message is not null && TryGetAudioMessage(message, out TelegramAudioMessage audioMessage))
        {
            if (!await IsAuthorizedAsync(message, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogWarning(
                    "Ignoring unauthorized Telegram audio sender {SenderId} ({SenderKind}) in chat {ChatId}.",
                    GetSenderId(message),
                    GetSenderKind(message),
                    message.Chat.Id);
                return;
            }

            if (!await ValidateAutoRouteAsync(message, sender, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (!await ValidateAudioMessageAsync(message, audioMessage, sender, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await AcknowledgeMessageAsync(sender, message, cancellationToken).ConfigureAwait(false);
            await markDispatchAsync().ConfigureAwait(false);
            await HandleAudioMessageAsync(client, message, audioMessage.FileId, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (message is not null)
        {
            if (!await IsAuthorizedAsync(message, cancellationToken).ConfigureAwait(false))
            {
                if (CanForwardUnauthorizedSetupCommand(message))
                {
                    // `/whoami`, `/doctor`, and `/trust` are intentionally reachable before a
                    // shared chat is trusted so setup can be completed without manual ID copying.
                }
                else if (CanExplainUntrustedSharedChat(message))
                {
                    await sender.SendTextMessageAsync(
                        new TelegramConversationScope(message.Chat.Id, message.MessageThreadId),
                        "This chat is not trusted yet. Ask an allowlisted admin to send /trust here, or continue in a private chat.",
                        null,
                        cancellationToken).ConfigureAwait(false);
                    return;
                }
                else
                {
                    _logger.LogWarning(
                        "Ignoring unauthorized Telegram sender {SenderId} ({SenderKind}) in chat {ChatId}.",
                        GetSenderId(message),
                        GetSenderKind(message),
                        message.Chat.Id);
                    return;
                }
            }

            string? text = message.Text ?? message.Caption;
            if (text is not null && _openAiCredentialSetup.IsAwaitingApiKey(GetSenderId(message), message.Chat.Id))
            {
                await markDispatchAsync().ConfigureAwait(false);
            }

            if (text is not null
                && await _openAiCredentialSetup.TryHandlePendingMessageAsync(
                    GetSenderId(message),
                    message.Chat.Id,
                    message.Chat.Type.ToString(),
                    message.MessageId,
                    text,
                    sender,
                    cancellationToken).ConfigureAwait(false))
            {
                // Sensitive setup messages are deleted and handled before tracing, attachment
                // persistence, reply-context capture, or normal Codex routing.
                return;
            }

            IReadOnlyList<TelegramAttachmentDescriptor>? attachments = null;
            AttachmentHandlingDecision attachmentDecision = await ResolveAttachmentHandlingAsync(message, sender, cancellationToken).ConfigureAwait(false);
            if (attachmentDecision is AttachmentHandlingDecision.Reject)
            {
                return;
            }

            if (text is null && attachmentDecision is AttachmentHandlingDecision.Skip)
            {
                return;
            }

            await AcknowledgeMessageAsync(sender, message, cancellationToken).ConfigureAwait(false);

            if (attachmentDecision is AttachmentHandlingDecision.Download
                && TryStageMediaGroup(client, message, sender))
            {
                return;
            }

            if (attachmentDecision is AttachmentHandlingDecision.Download)
            {
                try
                {
                    attachments = await DownloadAttachmentsAsync(client, message, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Telegram attachment download failed for chat {ChatId}.", message.Chat.Id);
                    try
                    {
                        await sender.SendTextMessageAsync(
                            new TelegramConversationScope(message.Chat.Id, message.MessageThreadId),
                            $"Attachment could not be processed: {exception.Message}",
                            null,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception sendException) when (sendException is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        _logger.LogError(sendException, "Failed to notify chat {ChatId} about an attachment processing failure.", message.Chat.Id);
                    }

                    return;
                }
            }

            if (text is null && (attachments is null || attachments.Count == 0))
            {
                return;
            }

            (TelegramReplyContext? replyContext, bool replyContextWasOperationalBotCard) = await ResolveReplyContextAsync(message, cancellationToken).ConfigureAwait(false);
            string? traceId = _traceStore.IsFileTraceEnabled ? _traceStore.CreateTraceId() : null;
            await RecordInboundMessageTraceAsync(
                traceId,
                update,
                message,
                text,
                attachments,
                "telegram.inbound.message",
                cancellationToken).ConfigureAwait(false);
            TelegramInboundMessage inbound = new(
                GetSenderId(message),
                message.Chat.Id,
                message.Chat.Type.ToString(),
                text,
                message.MessageThreadId,
                SourceMessageId: message.MessageId,
                ReplyContext: replyContext,
                ReplyContextWasOperationalBotCard: replyContextWasOperationalBotCard,
                TraceId: traceId,
                UpdateId: update.Id,
                CommandId: BuildCommandId(update.Id));

            if (attachments is { Count: > 0 })
            {
                inbound = inbound with { Attachments = attachments };
            }

            await markDispatchAsync().ConfigureAwait(false);
            await _handler.HandleMessageAsync(inbound, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        CallbackQuery? callback = update.CallbackQuery;
        if (callback?.Data is null || callback.Message is null)
        {
            return;
        }

        _logger.LogDebug(
            "Received Telegram callback {CallbackQueryId} from user {UserId} in chat {ChatId} ({ChatType}) topic {MessageThreadId} with data prefix {CallbackDataPrefix}.",
            callback.Id,
            callback.From.Id,
            callback.Message.Chat.Id,
            callback.Message.Chat.Type,
            callback.Message.MessageThreadId,
            GetCallbackDataPrefix(callback.Data));

        string? callbackTraceId = _traceStore.IsFileTraceEnabled ? _traceStore.CreateTraceId() : null;
        await RecordInboundCallbackTraceAsync(callbackTraceId, update, callback, cancellationToken).ConfigureAwait(false);
        TelegramInboundCallback inboundCallback = new(
            callback.Id,
            callback.From.Id,
            callback.Message.Chat.Id,
            callback.Message.Chat.Type.ToString(),
            callback.Data,
            callback.Message.MessageThreadId,
            callback.Message.MessageId,
            callbackTraceId,
            update.Id,
            BuildCommandId(update.Id));

        await markDispatchAsync().ConfigureAwait(false);
        await _handler.HandleCallbackAsync(inboundCallback, sender, cancellationToken).ConfigureAwait(false);
    }

    private static string BuildCommandId(long updateId)
    {
        if (updateId <= 0)
        {
            return $"command:telegram:{Guid.NewGuid():N}";
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes($"telegram-update:{updateId}"));
        return $"command:telegram:{Convert.ToHexString(digest[..16]).ToLowerInvariant()}";
    }

    private bool TryStageMediaGroup(
        ITelegramUpdateFileClient client,
        Message message,
        ITelegramBotMessageSender sender)
    {
        if (string.IsNullOrWhiteSpace(message.MediaGroupId) || !HasAttachments(message))
        {
            return false;
        }

        long senderId = GetSenderId(message);
        TelegramMediaGroupKey key = new(message.Chat.Id, message.MessageThreadId, senderId, message.MediaGroupId);
        PendingTelegramMediaGroup group = _pendingMediaGroups.GetOrAdd(key, _ => new PendingTelegramMediaGroup());
        TimeSpan debounce = TimeSpan.FromMilliseconds(Math.Clamp(
            _inputOptions.MediaGroupDebounceMilliseconds,
            TelegramInputLimits.MinMediaGroupDebounceMilliseconds,
            TelegramInputLimits.MaxMediaGroupDebounceMilliseconds));
        group.Add(new PendingTelegramMediaGroupItem(client, sender, message), debounce, cts => StartMediaGroupFlush(key, group, cts));
        return true;
    }

    private void StartMediaGroupFlush(
        TelegramMediaGroupKey key,
        PendingTelegramMediaGroup group,
        CancellationTokenSource debounceCts)
    {
        _ = FlushMediaGroupAsync(key, group, debounceCts);
    }

    private async Task FlushMediaGroupAsync(
        TelegramMediaGroupKey key,
        PendingTelegramMediaGroup group,
        CancellationTokenSource debounceCts)
    {
        if (!group.TryBeginFlush(debounceCts))
        {
            return;
        }

        if (!_pendingMediaGroups.TryRemove(key, out PendingTelegramMediaGroup? pending)
            || !ReferenceEquals(group, pending))
        {
            return;
        }

        PendingTelegramMediaGroupItem[] items = pending.Drain();
        if (items.Length == 0)
        {
            return;
        }

        Array.Sort(items, static (left, right) => left.Message.MessageId.CompareTo(right.Message.MessageId));
        PendingTelegramMediaGroupItem firstItem = items[0];
        Message firstMessage = firstItem.Message;
        string? text = items
            .Select(item => item.Message.Text ?? item.Message.Caption)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        List<TelegramAttachmentDescriptor> attachments = [];

        try
        {
            foreach (PendingTelegramMediaGroupItem item in items)
            {
                attachments.AddRange(await DownloadAttachmentsAsync(item.Client, item.Message, CancellationToken.None).ConfigureAwait(false));
            }

            if (string.IsNullOrWhiteSpace(text) && attachments.Count == 0)
            {
                return;
            }

            string? traceId = _traceStore.IsFileTraceEnabled ? _traceStore.CreateTraceId() : null;
            (TelegramReplyContext? replyContext, bool replyContextWasOperationalBotCard) = await ResolveReplyContextAsync(firstMessage, CancellationToken.None).ConfigureAwait(false);
            await RecordMediaGroupTraceAsync(traceId, key, items, text, attachments).ConfigureAwait(false);
            TelegramInboundMessage inbound = new(
                key.UserId,
                key.ChatId,
                firstMessage.Chat.Type.ToString(),
                text,
                key.MessageThreadId,
                SourceMessageId: firstMessage.MessageId,
                ReplyContext: replyContext,
                ReplyContextWasOperationalBotCard: replyContextWasOperationalBotCard,
                TraceId: traceId,
                SourceMessageIds: items.Select(item => item.Message.MessageId).Where(id => id > 0).Distinct().ToArray());

            if (attachments.Count > 0)
            {
                inbound = inbound with { Attachments = attachments };
            }

            await _handler.HandleMessageAsync(inbound, firstItem.Sender, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            TryDeleteAttachments(attachments);
            _logger.LogError(
                exception,
                "Telegram media group {MediaGroupId} failed for chat {ChatId} topic {MessageThreadId}.",
                key.MediaGroupId,
                key.ChatId,
                key.MessageThreadId);

            try
            {
                await firstItem.Sender.SendTextMessageAsync(
                    new TelegramConversationScope(key.ChatId, key.MessageThreadId),
                    $"Media group could not be processed: {exception.Message}",
                    null,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception sendException)
            {
                _logger.LogError(sendException, "Failed to notify chat {ChatId} about a media-group processing failure.", key.ChatId);
            }
        }
    }

    private Task RecordInboundMessageTraceAsync(
        string? traceId,
        Update update,
        Message message,
        string? text,
        IReadOnlyList<TelegramAttachmentDescriptor>? attachments,
        string kind,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return Task.CompletedTask;
        }

        Dictionary<string, string> metadata = BuildInboundMessageMetadata(update, message);
        AddAttachmentMetadata(metadata, attachments);
        if (TryGetCommand(message, out string commandToken, out string arguments))
        {
            metadata["command"] = commandToken;
            metadata["commandArgumentLength"] = arguments.Length.ToString(CultureInfo.InvariantCulture);
        }

        return _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                kind,
                ChatId: message.Chat.Id,
                MessageThreadId: message.MessageThreadId,
                SourceMessageId: message.MessageId,
                UserId: GetSenderId(message),
                Direction: "inbound",
                Status: message.Type.ToString(),
                TextLength: text?.Length ?? 0,
                AttachmentCount: attachments?.Count ?? 0,
                Metadata: metadata,
                TextBody: text,
                Source: "TelegramInbound"),
            cancellationToken);
    }

    private Task RecordInboundAudioTraceAsync(
        string? traceId,
        Message message,
        TGFile telegramFile,
        string localPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return Task.CompletedTask;
        }

        Dictionary<string, string> metadata = BuildInboundMessageMetadata(null, message);
        metadata["telegramFilePath"] = telegramFile.FilePath ?? string.Empty;
        metadata["localPath"] = localPath;
        if (File.Exists(localPath))
        {
            metadata["localBytes"] = new FileInfo(localPath).Length.ToString(CultureInfo.InvariantCulture);
        }

        return _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                "telegram.inbound.audio",
                ChatId: message.Chat.Id,
                MessageThreadId: message.MessageThreadId,
                SourceMessageId: message.MessageId,
                UserId: GetSenderId(message),
                Direction: "inbound",
                Status: message.Type.ToString(),
                AttachmentCount: 1,
                Metadata: metadata,
                Source: "TelegramInbound"),
            cancellationToken);
    }

    private Task RecordMediaGroupTraceAsync(
        string? traceId,
        TelegramMediaGroupKey key,
        IReadOnlyList<PendingTelegramMediaGroupItem> items,
        string? text,
        IReadOnlyList<TelegramAttachmentDescriptor> attachments)
    {
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return Task.CompletedTask;
        }

        Dictionary<string, string> metadata = new(StringComparer.Ordinal)
        {
            ["mediaGroupId"] = key.MediaGroupId,
            ["sourceMessageIds"] = string.Join(",", items.Select(item => item.Message.MessageId.ToString(CultureInfo.InvariantCulture))),
            ["itemCount"] = items.Count.ToString(CultureInfo.InvariantCulture),
        };
        AddAttachmentMetadata(metadata, attachments);
        return _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                "telegram.inbound.media_group",
                ChatId: key.ChatId,
                MessageThreadId: key.MessageThreadId,
                SourceMessageId: items.FirstOrDefault()?.Message.MessageId,
                UserId: key.UserId,
                Direction: "inbound",
                Status: "media_group",
                TextLength: text?.Length ?? 0,
                AttachmentCount: attachments.Count,
                Metadata: metadata,
                TextBody: text,
                Source: "TelegramInbound"),
            CancellationToken.None);
    }

    private Task RecordInboundCallbackTraceAsync(
        string? traceId,
        Update update,
        CallbackQuery callback,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(traceId) || callback.Message is null)
        {
            return Task.CompletedTask;
        }

        Dictionary<string, string> metadata = new(StringComparer.Ordinal)
        {
            ["updateId"] = update.Id.ToString(CultureInfo.InvariantCulture),
            ["callbackQueryId"] = callback.Id,
            ["callbackPrefix"] = GetCallbackDataPrefix(callback.Data ?? string.Empty),
        };
        return _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                "telegram.inbound.callback",
                ChatId: callback.Message.Chat.Id,
                MessageThreadId: callback.Message.MessageThreadId,
                SourceMessageId: callback.Message.MessageId,
                UserId: callback.From.Id,
                Direction: "inbound",
                Status: "callback_query",
                TextLength: callback.Data?.Length ?? 0,
                Metadata: metadata,
                TextBody: callback.Data,
                Source: "TelegramInbound"),
            cancellationToken);
    }

    private static Dictionary<string, string> BuildInboundMessageMetadata(Update? update, Message message)
    {
        Dictionary<string, string> metadata = new(StringComparer.Ordinal)
        {
            ["messageType"] = message.Type.ToString(),
            ["chatType"] = message.Chat.Type.ToString(),
            ["senderKind"] = GetSenderKind(message),
            ["hasText"] = (!string.IsNullOrWhiteSpace(message.Text)).ToString(CultureInfo.InvariantCulture),
            ["hasCaption"] = (!string.IsNullOrWhiteSpace(message.Caption)).ToString(CultureInfo.InvariantCulture),
        };
        if (update is not null)
        {
            metadata["updateId"] = update.Id.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(message.MediaGroupId))
        {
            metadata["mediaGroupId"] = message.MediaGroupId;
        }

        return metadata;
    }

    private static void AddAttachmentMetadata(
        Dictionary<string, string> metadata,
        IReadOnlyList<TelegramAttachmentDescriptor>? attachments)
    {
        if (attachments is not { Count: > 0 })
        {
            return;
        }

        metadata["attachmentNames"] = string.Join(",", attachments.Select(attachment => attachment.FileName));
        metadata["attachmentTypes"] = string.Join(",", attachments.Select(attachment => attachment.IsImage ? "image" : attachment.ContentType ?? "file"));
        metadata["attachmentPaths"] = string.Join(",", attachments.Select(attachment => attachment.FilePath));
    }

    private static string GetCallbackDataPrefix(string data)
    {
        int separatorIndex = data.IndexOf(':', StringComparison.Ordinal);
        return separatorIndex < 0 ? data : data[..separatorIndex];
    }

    private async Task HandleAudioMessageAsync(
        ITelegramUpdateFileClient client,
        Message message,
        string audioFileId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramConversationScope conversation = new(message.Chat.Id, message.MessageThreadId);
        string? tempAudioPath = null;

        try
        {
            TGFile file = await client.GetFileAsync(audioFileId, cancellationToken).ConfigureAwait(false);
            tempAudioPath = CreateTemporaryAudioPath(file.FilePath);
            await using (FileStream stream = File.Create(tempAudioPath))
            {
                await client.DownloadFileAsync(file, stream, cancellationToken).ConfigureAwait(false);
            }

            string? traceId = _traceStore.IsFileTraceEnabled ? _traceStore.CreateTraceId() : null;
            await RecordInboundAudioTraceAsync(traceId, message, file, tempAudioPath, cancellationToken).ConfigureAwait(false);
            (TelegramReplyContext? replyContext, bool replyContextWasOperationalBotCard) = await ResolveReplyContextAsync(message, cancellationToken).ConfigureAwait(false);
            TelegramInboundMessage inbound = new(
                GetSenderId(message),
                message.Chat.Id,
                message.Chat.Type.ToString(),
                null,
                message.MessageThreadId,
                tempAudioPath,
                SourceMessageId: message.MessageId,
                ReplyContext: replyContext,
                ReplyContextWasOperationalBotCard: replyContextWasOperationalBotCard,
                TraceId: traceId);

            await _handler.HandleMessageAsync(inbound, sender, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Telegram audio download or forwarding failed for chat {ChatId}.", message.Chat.Id);
            try
            {
                await sender.SendTextMessageAsync(
                    conversation,
                    $"Audio message could not be processed: {exception.Message}",
                    null,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception sendException) when (sendException is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(sendException, "Failed to notify chat {ChatId} about an audio processing failure.", message.Chat.Id);
            }
        }
        finally
        {
            TryDelete(tempAudioPath);
        }
    }

    private async Task AcknowledgeMessageAsync(
        ITelegramBotMessageSender sender,
        Message message,
        CancellationToken cancellationToken)
    {
        await sender.AcknowledgeMessageAsync(
            new TelegramMessageAcknowledgement(
                new TelegramConversationScope(message.Chat.Id, message.MessageThreadId),
                message.MessageId,
                message.BusinessConnectionId),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<(TelegramReplyContext? ReplyContext, bool ReplyContextWasOperationalBotCard)> ResolveReplyContextAsync(
        Message message,
        CancellationToken cancellationToken)
    {
        if (message.ReplyToMessage is null)
        {
            return (null, false);
        }

        Message reply = message.ReplyToMessage;
        bool replyContextWasOperationalBotCard = reply.From?.IsBot is true
            && TelegramReplyContextTextClassifier.ShouldSuppressBotReplyContext(ExtractMessageSummary(reply));
        TelegramReplyContext? replyContext = await _messageContextStore.ResolveReplyContextAsync(
            new TelegramConversationScope(message.Chat.Id, message.MessageThreadId),
            reply.MessageId,
            reply.From?.IsBot is true ? TelegramMessageAuthor.Bot : TelegramMessageAuthor.User,
            ExtractMessageSummary(reply),
            cancellationToken).ConfigureAwait(false);
        return (replyContext, replyContextWasOperationalBotCard);
    }

    private static string? ExtractMessageSummary(Message message)
    {
        string? text = message.Text ?? message.Caption;
        if (!string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        return message.Type switch
        {
            MessageType.Photo => "[photo]",
            MessageType.Document => "[document]",
            MessageType.Audio => "[audio]",
            MessageType.Voice => "[voice message]",
            MessageType.Video => "[video]",
            MessageType.Animation => "[animation]",
            MessageType.Sticker => "[sticker]",
            MessageType.VideoNote => "[video note]",
            _ => null,
        };
    }

    private async Task<bool> ValidateAudioMessageAsync(
        Message message,
        TelegramAudioMessage audioMessage,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        string? rejection = BuildAudioRejectionMessage(audioMessage);
        if (rejection is null)
        {
            return true;
        }

        await sender.SendTextMessageAsync(
            new TelegramConversationScope(message.Chat.Id, message.MessageThreadId),
            rejection,
            null,
            cancellationToken).ConfigureAwait(false);
        return false;
    }

    private static async Task<bool> ValidateAutoRouteAsync(
        Message message,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        string chatType = message.Chat.Type.ToString();
        if (TelegramRoutingPolicy.CanAutoRoute(chatType, message.MessageThreadId))
        {
            return true;
        }

        await sender.SendTextMessageAsync(
            new TelegramConversationScope(message.Chat.Id, message.MessageThreadId),
            TelegramRoutingPolicy.BuildNotRoutedMessage(chatType),
            null,
            cancellationToken).ConfigureAwait(false);
        return false;
    }

    private static async Task<AttachmentHandlingDecision> ResolveAttachmentHandlingAsync(
        Message message,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (!HasAttachments(message))
        {
            return AttachmentHandlingDecision.Skip;
        }

        if (IsSendCommandWithArguments(message))
        {
            return AttachmentHandlingDecision.Download;
        }

        if (IsCommandMessage(message))
        {
            return AttachmentHandlingDecision.Skip;
        }

        string chatType = message.Chat.Type.ToString();
        if (TelegramRoutingPolicy.CanAutoRoute(chatType, message.MessageThreadId))
        {
            return AttachmentHandlingDecision.Download;
        }

        await sender.SendTextMessageAsync(
            new TelegramConversationScope(message.Chat.Id, message.MessageThreadId),
            TelegramRoutingPolicy.BuildNotRoutedMessage(chatType),
            null,
            cancellationToken).ConfigureAwait(false);
        return AttachmentHandlingDecision.Reject;
    }

    private string? BuildAudioRejectionMessage(TelegramAudioMessage audioMessage)
    {
        if (audioMessage.DurationSeconds < _options.MinAudioDurationSeconds)
        {
            return $"Audio message is too short to transcribe. Record at least {FormatSeconds(_options.MinAudioDurationSeconds)}.";
        }

        if (audioMessage.DurationSeconds > _options.MaxAudioDurationSeconds)
        {
            return $"Audio message is too long to transcribe. Keep audio at or below {FormatSeconds(_options.MaxAudioDurationSeconds)}.";
        }

        return null;
    }

    private static bool TryGetAudioMessage(Message message, out TelegramAudioMessage audioMessage)
    {
        if (message.Voice is not null)
        {
            audioMessage = new TelegramAudioMessage(message.Voice.FileId, message.Voice.Duration);
            return true;
        }

        if (message.Audio is not null)
        {
            audioMessage = new TelegramAudioMessage(message.Audio.FileId, message.Audio.Duration);
            return true;
        }

        audioMessage = default;
        return false;
    }

    private static string FormatSeconds(int seconds)
        => seconds == 1 ? "1 second" : $"{seconds.ToString(CultureInfo.InvariantCulture)} seconds";

    private static bool HasAttachments(Message message)
        => message.Photo is { Length: > 0 }
            || message.Document is not null
            || message.Video is not null
            || message.Animation is not null
            || message.Sticker is not null
            || message.VideoNote is not null;

    private async Task<IReadOnlyList<TelegramAttachmentDescriptor>> DownloadAttachmentsAsync(
        ITelegramUpdateFileClient client,
        Message message,
        CancellationToken cancellationToken)
    {
        List<AttachmentDownloadRequest> requests = BuildAttachmentRequests(message);
        List<TelegramAttachmentDescriptor> attachments = new(requests.Count);

        try
        {
            foreach (AttachmentDownloadRequest request in requests)
            {
                attachments.Add(await DownloadAttachmentAsync(client, request, cancellationToken).ConfigureAwait(false));
            }
        }
        catch
        {
            TryDeleteAttachments(attachments);
            throw;
        }

        return attachments;
    }

    private static List<AttachmentDownloadRequest> BuildAttachmentRequests(Message message)
    {
        List<AttachmentDownloadRequest> requests = new();

        if (message.Photo is { Length: > 0 } photos)
        {
            PhotoSize photo = photos[^1];
            requests.Add(new AttachmentDownloadRequest(
                photo.FileId,
                "telegram-photo.jpg",
                "image/jpeg",
                true));
        }

        if (message.Document is not null)
        {
            requests.Add(new AttachmentDownloadRequest(
                message.Document.FileId,
                ResolveDisplayName(message.Document.FileName, "telegram-document", message.Document.MimeType, false),
                message.Document.MimeType,
                IsImageMimeType(message.Document.MimeType)));
        }

        if (message.Video is not null)
        {
            requests.Add(new AttachmentDownloadRequest(
                message.Video.FileId,
                ResolveDisplayName(message.Video.FileName, "telegram-video", message.Video.MimeType, false),
                message.Video.MimeType,
                false));
        }

        if (message.Animation is not null)
        {
            requests.Add(new AttachmentDownloadRequest(
                message.Animation.FileId,
                ResolveDisplayName(message.Animation.FileName, "telegram-animation", message.Animation.MimeType, false),
                message.Animation.MimeType,
                false));
        }

        if (message.Sticker is not null)
        {
            bool isImageSticker = !message.Sticker.IsAnimated && !message.Sticker.IsVideo;
            requests.Add(new AttachmentDownloadRequest(
                message.Sticker.FileId,
                isImageSticker ? "telegram-sticker.webp" : "telegram-sticker.bin",
                isImageSticker ? "image/webp" : null,
                isImageSticker));
        }

        if (message.VideoNote is not null)
        {
            requests.Add(new AttachmentDownloadRequest(
                message.VideoNote.FileId,
                "telegram-video-note.mp4",
                "video/mp4",
                false));
        }

        return requests;
    }

    private async Task<TelegramAttachmentDescriptor> DownloadAttachmentAsync(
        ITelegramUpdateFileClient client,
        AttachmentDownloadRequest request,
        CancellationToken cancellationToken)
    {
        TGFile file = await client.GetFileAsync(request.FileId, cancellationToken).ConfigureAwait(false);
        string tempPath = CreateTemporaryAttachmentPath(file.FilePath, request.FileName, request.ContentType);
        await using (FileStream stream = File.Create(tempPath))
        {
            await client.DownloadFileAsync(file, stream, cancellationToken).ConfigureAwait(false);
        }

        return new TelegramAttachmentDescriptor(
            tempPath,
            request.FileName,
            request.ContentType,
            request.IsImage);
    }

    private string CreateTemporaryAudioPath(string? telegramFilePath)
    {
        string extension = string.IsNullOrWhiteSpace(telegramFilePath)
            ? ".ogg"
            : Path.GetExtension(telegramFilePath);

        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".ogg";
        }

        string directory = Path.Combine(_tempRoot, "telegram-audio");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{Guid.NewGuid():n}{extension}");
    }

    private string CreateTemporaryAttachmentPath(string? telegramFilePath, string? fileName, string? contentType)
    {
        string extension = Path.GetExtension(fileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = Path.GetExtension(telegramFilePath ?? string.Empty);
        }

        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = GuessExtensionFromContentType(contentType);
        }

        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".bin";
        }

        string directory = Path.Combine(_tempRoot, "telegram-attachments");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{Guid.NewGuid():n}{extension}");
    }

    private static string ResolveDisplayName(string? candidate, string fallbackBaseName, string? contentType, bool isImage)
    {
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            return candidate;
        }

        string extension = GuessExtensionFromContentType(contentType);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = isImage ? ".jpg" : ".bin";
        }

        return $"{fallbackBaseName}{extension}";
    }

    private static string GuessExtensionFromContentType(string? contentType)
        => contentType?.ToLowerInvariant() switch
        {
            "image/jpeg" => ".jpg",
            "image/jpg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "application/pdf" => ".pdf",
            "video/mp4" => ".mp4",
            "video/webm" => ".webm",
            "application/octet-stream" => ".bin",
            _ => string.Empty,
        };

    private static bool IsImageMimeType(string? contentType)
        => !string.IsNullOrWhiteSpace(contentType) && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            File.Delete(filePath);
        }
        catch
        {
        }
    }

    private static void TryDeleteAttachments(IReadOnlyList<TelegramAttachmentDescriptor> attachments)
    {
        foreach (TelegramAttachmentDescriptor attachment in attachments)
        {
            TryDelete(attachment.FilePath);
        }
    }

    private async Task<bool> IsAuthorizedAsync(Message message, CancellationToken cancellationToken)
    {
        if (message.From is null)
        {
            return false;
        }

        IReadOnlyCollection<long> trustedChatIds = await _stateStore.GetTrustedChatIdsAsync(cancellationToken).ConfigureAwait(false);
        return TelegramAuthorization.IsAuthorized(
            message.From.Id,
            message.Chat.Id,
            message.Chat.Type.ToString(),
            _options.AllowedUserIds,
            _options.AllowedChatIds,
            trustedChatIds);
    }

    private bool CanForwardUnauthorizedSetupCommand(Message message)
        => IsWhoAmIMessage(message)
            || (IsAllowedUser(message)
                && !IsPrivateChat(message.Chat.Type.ToString())
                && (IsTrustMessage(message) || IsDoctorMessage(message)));

    private bool CanExplainUntrustedSharedChat(Message message)
        => IsAllowedUser(message)
            && !IsPrivateChat(message.Chat.Type.ToString())
            && IsCommandMessage(message);

    private bool IsAllowedUser(Message message)
        => message.From is not null && _options.AllowedUserIds.Contains(message.From.Id);

    private static bool IsWhoAmIMessage(Message message)
        => TryGetCommand(message, out string commandToken, out _)
            && commandToken.Equals("whoami", StringComparison.OrdinalIgnoreCase);

    private static bool IsTrustMessage(Message message)
        => TryGetCommand(message, out string commandToken, out _)
            && commandToken.Equals("trust", StringComparison.OrdinalIgnoreCase);

    private static bool IsDoctorMessage(Message message)
        => TryGetCommand(message, out string commandToken, out _)
            && (commandToken.Equals("doctor", StringComparison.OrdinalIgnoreCase)
                || commandToken.Equals("diag", StringComparison.OrdinalIgnoreCase)
                || commandToken.Equals("diagnostics", StringComparison.OrdinalIgnoreCase));

    private static bool IsCommandMessage(Message message)
        => TryGetCommand(message, out _, out _);

    private static bool IsPrivateChat(string chatType)
        => chatType.Equals("private", StringComparison.OrdinalIgnoreCase);

    private static bool IsSendCommandWithArguments(Message message)
        => TryGetCommand(message, out string commandToken, out string arguments)
            && commandToken.Equals("send", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(arguments);

    private static bool TryGetCommand(Message message, out string commandToken, out string arguments)
    {
        string? text = message.Text ?? message.Caption;
        if (string.IsNullOrWhiteSpace(text))
        {
            commandToken = string.Empty;
            arguments = string.Empty;
            return false;
        }

        string normalized = text.Trim();
        if (!normalized.StartsWith("/", StringComparison.Ordinal))
        {
            commandToken = string.Empty;
            arguments = string.Empty;
            return false;
        }

        int separatorIndex = normalized.IndexOfAny([' ', '\t', '\r', '\n']);
        commandToken = separatorIndex < 0 ? normalized[1..] : normalized[1..separatorIndex];
        arguments = separatorIndex < 0 ? string.Empty : normalized[(separatorIndex + 1)..].Trim();
        int mentionIndex = commandToken.IndexOf('@', StringComparison.Ordinal);
        if (mentionIndex >= 0)
        {
            commandToken = commandToken[..mentionIndex];
        }

        return true;
    }

    private static long GetSenderId(Message message)
        => message.From?.Id
            ?? message.SenderChat?.Id
            ?? message.Chat.Id;

    private static string GetSenderKind(Message message)
        => message.From is not null
            ? "user"
            : message.SenderChat is not null
                ? "sender-chat"
                : "chat";

    private sealed record AttachmentDownloadRequest(string FileId, string FileName, string? ContentType, bool IsImage);

    private readonly record struct TelegramMediaGroupKey(
        long ChatId,
        int? MessageThreadId,
        long UserId,
        string MediaGroupId);

    private sealed record PendingTelegramMediaGroupItem(
        ITelegramUpdateFileClient Client,
        ITelegramBotMessageSender Sender,
        Message Message);

    private sealed class PendingTelegramMediaGroup
    {
        private readonly object _gate = new();
        private readonly List<PendingTelegramMediaGroupItem> _items = [];
        private CancellationTokenSource? _debounceCts;

        public void Add(
            PendingTelegramMediaGroupItem item,
            TimeSpan debounce,
            Action<CancellationTokenSource> flush)
        {
            CancellationTokenSource cts = new();
            CancellationTokenSource? previous;
            lock (_gate)
            {
                _items.Add(item);
                previous = _debounceCts;
                _debounceCts = cts;
            }

            previous?.Cancel();
            _ = DebounceAsync(debounce, cts, flush);
        }

        public bool TryBeginFlush(CancellationTokenSource cts)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_debounceCts, cts))
                {
                    return false;
                }

                _debounceCts = null;
                return true;
            }
        }

        public PendingTelegramMediaGroupItem[] Drain()
        {
            lock (_gate)
            {
                PendingTelegramMediaGroupItem[] items = _items.ToArray();
                _items.Clear();
                return items;
            }
        }

        private static async Task DebounceAsync(
            TimeSpan debounce,
            CancellationTokenSource cts,
            Action<CancellationTokenSource> flush)
        {
            try
            {
                await Task.Delay(debounce, cts.Token).ConfigureAwait(false);
                flush(cts);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    private readonly record struct TelegramAudioMessage(string FileId, int DurationSeconds);

    private enum AttachmentHandlingDecision
    {
        Skip,
        Download,
        Reject,
    }
}

internal interface ITelegramUpdateFileClient
{
    Task<TGFile> GetFileAsync(string fileId, CancellationToken cancellationToken);

    Task DownloadFileAsync(TGFile file, Stream destination, CancellationToken cancellationToken);
}

internal sealed class TelegramUpdateFileClient : ITelegramUpdateFileClient
{
    private readonly ITelegramBotClient _client;

    public TelegramUpdateFileClient(ITelegramBotClient client)
    {
        _client = client;
    }

    public Task<TGFile> GetFileAsync(string fileId, CancellationToken cancellationToken)
        => _client.GetFile(fileId, cancellationToken);

    public Task DownloadFileAsync(TGFile file, Stream destination, CancellationToken cancellationToken)
        => _client.DownloadFile(file, destination, cancellationToken);
}
