using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Incursa.OpenAI.Codex;
using Incursa.Codex.Telegram.Configuration;
using Incursa.Codex.Telegram.MiniApp;
using Incursa.Codex.Telegram.Models;
using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Incursa.Codex.Telegram.Telegram;

internal interface ITelegramBotMessageSender
{
    Task SendTextMessageAsync(
        TelegramConversationScope conversation,
        string text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
        CancellationToken cancellationToken,
        TelegramDebugMessageContext? debugContext = null);

    Task<int?> SendTextMessageAndGetIdAsync(
        TelegramConversationScope conversation,
        string text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
        CancellationToken cancellationToken,
        TelegramDebugMessageContext? debugContext = null)
    {
        return SendAndReturnNullAsync(conversation, text, buttons, cancellationToken, debugContext);

        async Task<int?> SendAndReturnNullAsync(
            TelegramConversationScope target,
            string messageText,
            IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? messageButtons,
            CancellationToken token,
            TelegramDebugMessageContext? context)
        {
            await SendTextMessageAsync(target, messageText, messageButtons, token, context).ConfigureAwait(false);
            return null;
        }
    }

    Task EditTextMessageAsync(
        TelegramConversationScope conversation,
        int messageId,
        string text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
        CancellationToken cancellationToken,
        TelegramDebugMessageContext? debugContext = null);

    async Task<bool> TryEditTextMessageAsync(
        TelegramConversationScope conversation,
        int messageId,
        string text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
        CancellationToken cancellationToken,
        TelegramDebugMessageContext? debugContext = null)
    {
        try
        {
            await EditTextMessageAsync(conversation, messageId, text, buttons, cancellationToken, debugContext).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    async Task<int?> EditTextMessageOrSendReplacementAsync(
        TelegramConversationScope conversation,
        int messageId,
        string text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
        CancellationToken cancellationToken,
        TelegramDebugMessageContext? debugContext = null)
    {
        try
        {
            await EditTextMessageAsync(conversation, messageId, text, buttons, cancellationToken, debugContext).ConfigureAwait(false);
            return messageId;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return await SendTextMessageAndGetIdAsync(conversation, text, buttons, cancellationToken, debugContext).ConfigureAwait(false);
        }
    }

    Task AnswerCallbackQueryAsync(string callbackQueryId, string? text, CancellationToken cancellationToken);

    Task AcknowledgeMessageAsync(TelegramMessageAcknowledgement acknowledgement, CancellationToken cancellationToken);

    Task ReactToMessageAsync(TelegramMessageReaction reaction, CancellationToken cancellationToken);

    Task SendTypingActionAsync(TelegramConversationScope conversation, CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort deletion for a sensitive user message. Implementations should never log the
    /// message body; test doubles may use the default no-op behavior.
    /// </summary>
    Task<bool> TryDeleteMessageAsync(long chatId, int messageId, CancellationToken cancellationToken)
        => Task.FromResult(false);
}

internal interface ITelegramCodexBotUpdateHandler
{
    Task HandleMessageAsync(
        TelegramInboundMessage message,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken);

    Task HandleCallbackAsync(
        TelegramInboundCallback callback,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken);
}

internal sealed record TelegramInboundMessage(
    long UserId,
    long ChatId,
    string ChatType,
    string? Text,
    int? MessageThreadId = null,
    string? AudioFilePath = null,
    IReadOnlyList<TelegramAttachmentDescriptor>? Attachments = null,
    int? SourceMessageId = null,
    TelegramReplyContext? ReplyContext = null,
    bool ReplyContextWasOperationalBotCard = false,
    string? TraceId = null,
    IReadOnlyList<int>? SourceMessageIds = null,
    long? UpdateId = null,
    string? CommandId = null)
{
    public TelegramConversationScope ConversationScope => new(ChatId, MessageThreadId);

    public TelegramInputBundle? Draft { get; init; }
}

internal sealed record TelegramInboundCallback(
    string Id,
    long UserId,
    long ChatId,
    string ChatType,
    string? Data,
    int? MessageThreadId = null,
    int? SourceMessageId = null,
    string? TraceId = null,
    long? UpdateId = null,
    string? CommandId = null)
{
    public TelegramConversationScope ConversationScope => new(ChatId, MessageThreadId);
}

internal sealed record TelegramReplyButton(string Text, string CallbackData);

internal sealed class TelegramCodexBotCommandHandler : ITelegramCodexBotUpdateHandler
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private const int DefaultTailLineCount = 40;
    private const int DefaultSessionListLimit = 8;
    private const int QueuedPromptPreviewLength = 160;
    private const int ReplyContextPreviewLength = 1_200;
    private static readonly TimeSpan TelegramSendStartTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TelegramSteerStartTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InlineUsageSummaryTimeout = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan StatusUsageSummaryTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan InlineUsageSummaryCacheDuration = TimeSpan.FromSeconds(30);

    private readonly TelegramCommandParser _parser;
    private readonly TelegramMessageChunker _chunker;
    private readonly ICodexSessionManager _sessionManager;
    private readonly ICodexAccountUsageService _accountUsageService;
    private readonly ICodexProjectCatalogStore _projectCatalogStore;
    private readonly CodexWorkspaceBrowser _workspaceBrowser;
    private readonly ITelegramBotStateStore _stateStore;
    private readonly ICodexTurnExecutionCoordinator _turnCoordinator;
    private readonly ITelegramTurnOutputRelay _turnOutputRelay;
    private readonly ITelegramThreadFollowRegistry _followRegistry;
    private readonly ITelegramTypingIndicatorRegistry _typingIndicatorRegistry;
    private readonly ITelegramTurnReactionRegistry _turnReactionRegistry;
    private readonly ITelegramPlanInputCoordinator _planInputCoordinator;
    private readonly ITelegramDebugPreambleMode _debugPreambleMode;
    private readonly ITelegramOutputModeState _outputModeState;
    private readonly ITelegramForumTopicService _topicService;
    private readonly IAudioTranscriptionService _audioTranscriptionService;
    private readonly IOpenAiCredentialSetupService _openAiCredentialSetup;
    private readonly IOutboundTelegramQueue _outboundQueue;
    private readonly ITelegramAttachmentStore _attachmentStore;
    private readonly ITelegramInputBundleStore _inputBundleStore;
    private readonly TelegramInputBundleCardRenderer _inputBundleCardRenderer;
    private readonly ITelegramDebugTraceStore _traceStore;
    private readonly ICodexSessionEventLog _eventLog;
    private readonly ICodexSupervisionLedger _supervisionLedger;
    private readonly ICodexGateway? _gateway;
    private readonly ICodexTaskWorkspaceManager? _taskWorkspaceManager;
    private readonly ITelegramMiniAppBrowserPairingStore? _browserPairingStore;
    private readonly ICodexWorkerRegistry? _workerRegistry;
    private readonly ICodexTaskRecipeCatalog? _recipeCatalog;
    private readonly ICodexWorkerUpdateManager? _workerUpdateManager;
    private readonly ICodexHostUpdateManager? _hostUpdateManager;
    private readonly CodexRemoteTaskProvisioningService? _remoteTaskProvisioner;
    private readonly CodexRemoteSessionRelay? _remoteSessionRelay;
    private readonly CodexRemoteSessionControlRelay? _remoteSessionControlRelay;
    private readonly CodexRemoteTaskWorkspaceRelay? _remoteTaskWorkspaceRelay;
    private readonly CodexRemoteSessionSettingsRelay? _remoteSessionSettingsRelay;
    private readonly bool _browserPairingEnabled;
    private readonly TelegramBotOptions _options;
    private readonly TelegramInputOptions _inputOptions;
    private readonly ILogger<TelegramCodexBotCommandHandler> _logger;
    private readonly RepositorySummaryService _repositorySummaryService;
    private readonly string? _configuredRepositoryPath;
    private readonly string? _repositoryDisplayLabel;
    private readonly CodexTelegramMode _workspaceMode;
    private readonly TimeSpan _steerStartTimeout;
    private readonly SemaphoreSlim _usageSummaryLock = new(1, 1);
    private bool _hasCachedUsageSummary;
    private string? _cachedUsageSummary;
    private DateTimeOffset _cachedUsageSummaryExpiresAtUtc;

    public TelegramCodexBotCommandHandler(
        TelegramCommandParser parser,
        TelegramMessageChunker chunker,
        ICodexSessionManager sessionManager,
        ICodexAccountUsageService accountUsageService,
        ICodexProjectCatalogStore projectCatalogStore,
        CodexWorkspaceBrowser workspaceBrowser,
        ITelegramBotStateStore stateStore,
        ICodexTurnExecutionCoordinator turnCoordinator,
        ITelegramTurnOutputRelay turnOutputRelay,
        ITelegramThreadFollowRegistry followRegistry,
        ITelegramTypingIndicatorRegistry typingIndicatorRegistry,
        ITelegramTurnReactionRegistry turnReactionRegistry,
        ITelegramPlanInputCoordinator planInputCoordinator,
        ITelegramDebugPreambleMode debugPreambleMode,
        ITelegramOutputModeState outputModeState,
        ITelegramForumTopicService topicService,
        IAudioTranscriptionService audioTranscriptionService,
        IOutboundTelegramQueue outboundQueue,
        ITelegramAttachmentStore attachmentStore,
        ITelegramInputBundleStore inputBundleStore,
        TelegramInputBundleCardRenderer inputBundleCardRenderer,
        ITelegramDebugTraceStore traceStore,
        ICodexSessionEventLog eventLog,
        IOptions<TelegramBotOptions> options,
        IOptions<TelegramInputOptions> inputOptions,
        ILogger<TelegramCodexBotCommandHandler> logger,
        TimeSpan? steerStartTimeout = null,
        RepositorySummaryService? repositorySummaryService = null,
        IOptions<CodexTelegramOptions>? codexOptions = null,
        ICodexSupervisionLedger? supervisionLedger = null,
        ICodexGateway? gateway = null,
        ICodexTaskWorkspaceManager? taskWorkspaceManager = null,
        ITelegramMiniAppBrowserPairingStore? browserPairingStore = null,
        IOptions<TelegramMiniAppOptions>? miniAppOptions = null,
        ICodexWorkerRegistry? workerRegistry = null,
        ICodexTaskRecipeCatalog? recipeCatalog = null,
        ICodexWorkerUpdateManager? workerUpdateManager = null,
        ICodexHostUpdateManager? hostUpdateManager = null,
        CodexRemoteTaskProvisioningService? remoteTaskProvisioner = null,
        CodexRemoteSessionRelay? remoteSessionRelay = null,
        CodexRemoteSessionControlRelay? remoteSessionControlRelay = null,
        CodexRemoteTaskWorkspaceRelay? remoteTaskWorkspaceRelay = null,
        CodexRemoteSessionSettingsRelay? remoteSessionSettingsRelay = null,
        IOpenAiCredentialSetupService? openAiCredentialSetup = null)
    {
        _parser = parser;
        _chunker = chunker;
        _sessionManager = sessionManager;
        _accountUsageService = accountUsageService;
        _projectCatalogStore = projectCatalogStore;
        _workspaceBrowser = workspaceBrowser;
        _stateStore = stateStore;
        _turnCoordinator = turnCoordinator;
        _turnOutputRelay = turnOutputRelay;
        _followRegistry = followRegistry;
        _typingIndicatorRegistry = typingIndicatorRegistry;
        _turnReactionRegistry = turnReactionRegistry;
        _planInputCoordinator = planInputCoordinator;
        _debugPreambleMode = debugPreambleMode;
        _outputModeState = outputModeState;
        _topicService = topicService;
        _audioTranscriptionService = audioTranscriptionService;
        _openAiCredentialSetup = openAiCredentialSetup ?? NullOpenAiCredentialSetupService.Instance;
        _outboundQueue = outboundQueue;
        _attachmentStore = attachmentStore;
        _inputBundleStore = inputBundleStore;
        _inputBundleCardRenderer = inputBundleCardRenderer;
        _traceStore = traceStore;
        _eventLog = eventLog;
        _options = options.Value;
        _inputOptions = inputOptions.Value;
        _logger = logger;
        _workspaceMode = codexOptions?.Value.Mode ?? CodexTelegramMode.GeneralPurpose;
        _configuredRepositoryPath = _workspaceMode == CodexTelegramMode.Repository
            ? NormalizeConfiguredRepositoryPath(codexOptions?.Value.RepositoryRoot)
            : null;
        _repositoryDisplayLabel = string.IsNullOrWhiteSpace(codexOptions?.Value.RepositoryDisplayLabel)
            ? null
            : codexOptions.Value.RepositoryDisplayLabel.Trim();
        _repositorySummaryService = repositorySummaryService ?? new RepositorySummaryService();
        _steerStartTimeout = steerStartTimeout ?? TelegramSteerStartTimeout;
        _supervisionLedger = supervisionLedger ?? new NullCodexSupervisionLedger();
        _gateway = gateway;
        _taskWorkspaceManager = taskWorkspaceManager;
        _browserPairingStore = browserPairingStore;
        _browserPairingEnabled = miniAppOptions?.Value.BrowserPairingEnabled ?? true;
        _workerRegistry = workerRegistry;
        _recipeCatalog = recipeCatalog;
        _workerUpdateManager = workerUpdateManager;
        _hostUpdateManager = hostUpdateManager;
        _remoteTaskProvisioner = remoteTaskProvisioner;
        _remoteSessionRelay = remoteSessionRelay;
        _remoteSessionControlRelay = remoteSessionControlRelay;
        _remoteTaskWorkspaceRelay = remoteTaskWorkspaceRelay;
        _remoteSessionSettingsRelay = remoteSessionSettingsRelay;
    }

    public async Task HandleMessageAsync(
        TelegramInboundMessage message,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        ParsedTelegramCommand command = _parser.Parse(message.Text);
        bool isAuthorized = await IsAuthorizedAsync(message, cancellationToken).ConfigureAwait(false);
        _logger.LogDebug(
            "Parsed Telegram message for chat {ChatId} topic {MessageThreadId}; command: {IsCommand}; command name: {CommandName}; text length: {TextLength}; has audio path: {HasAudioPath}; attachments: {AttachmentCount}.",
            message.ChatId,
            message.MessageThreadId,
            command.IsCommand,
            string.IsNullOrWhiteSpace(command.Name) ? "<none>" : command.Name,
            command.Text.Length,
            !string.IsNullOrWhiteSpace(message.AudioFilePath),
            message.Attachments?.Count ?? 0);

        if (!isAuthorized && !IsWhoAmI(command) && !CanRunChatTrustSetup(message, command))
        {
            if (IsAllowedUser(message.UserId) && !IsPrivateChat(message) && command.IsCommand)
            {
                await ReplyAsync(
                    sender,
                    message,
                    "This chat is not trusted yet. Send /trust here from an allowlisted admin account, or continue in a private chat.",
                    null,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            _logger.LogWarning("Ignoring unauthorized Telegram user {UserId}.", message.UserId);
            return;
        }

        if (!command.IsCommand && !CanRoutePlainText(message))
        {
            _logger.LogInformation(
                "Ignoring non-command Telegram message in chat {ChatId} of type {ChatType} without a topic thread.",
                message.ChatId,
                message.ChatType);
            await ReplyAsync(sender, message, BuildNotRoutedMessage(message), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(message.AudioFilePath))
            {
                await HandleAudioMessageAsync(message, sender, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!command.IsCommand)
            {
                _logger.LogDebug(
                    "Routing plain Telegram message for chat {ChatId} topic {MessageThreadId}; text length {TextLength}; attachments {AttachmentCount}.",
                    message.ChatId,
                    message.MessageThreadId,
                    command.Text.Length,
                    message.Attachments?.Count ?? 0);
                if (message.ReplyContext is { Author: TelegramMessageAuthor.Bot } reply
                    && reply.Text.StartsWith(QueueEditPrefix, StringComparison.Ordinal))
                {
                    var items = await _stateStore.ListQueuedPromptsAsync(message.UserId, message.ConversationScope, cancellationToken).ConfigureAwait(false);
                    var item = items.FirstOrDefault(p => p.EditReplyMessageId == reply.MessageId);
                    if (item is null || message.Attachments is { Count: > 0 } || string.IsNullOrWhiteSpace(command.Text))
                    {
                        await ReplyAsync(sender, message, "Edit unavailable. Use /queue and reply with text to a fresh edit request.", null, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    await HandleQueueEditCommandAsync(message, ["edit", item.Id, command.Text], sender, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (message.Attachments is not { Count: > 0 }
                    && await RoutePlanReplyAsync(message, command.Text, sender, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                if (await TryCaptureInputBundleAsync(message, command.Text, message.Attachments is { Count: > 0 }, "text", sender, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                await SendToActiveSessionAsync(message, command.Text, sender, cancellationToken).ConfigureAwait(false);
                return;
            }

            switch (command.Name)
            {
                case "help":
                    await ShowHelpAsync(message, command.Arguments.Equals("all", StringComparison.OrdinalIgnoreCase), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "start":
                case "home":
                    await HandleHomeAsync(message, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "repo":
                case "repository":
                    await HandleRepositorySummaryAsync(message, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "whoami":
                    await ReplyAsync(
                        sender,
                        message,
                        $"Telegram user ID: {message.UserId}{Environment.NewLine}Chat ID: {message.ChatId}{Environment.NewLine}Topic thread ID: {(message.MessageThreadId?.ToString(CultureInfo.InvariantCulture) ?? "(none)")}",
                        null,
                        cancellationToken).ConfigureAwait(false);
                    break;
                case "version":
                    await ReplyAsync(sender, message, BuildVersionText(), null, cancellationToken).ConfigureAwait(false);
                    break;
                case "trust":
                    await HandleTrustAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "projects":
                    await HandleProjectsAsync(message, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "project":
                    await HandleProjectAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "topic":
                    await HandleTopicAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "topics":
                case "threads":
                    await HandleTopicListAsync(message, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "sessions":
                    await HandleSessionsAsync(message, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "new":
                    await HandleNewAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "task":
                    await HandleTaskAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "pair":
                    await HandlePairAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "recipe":
                    await HandleRecipeAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "worker":
                    await HandleWorkerAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "update":
                    await HandleHostUpdateAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "use":
                case "resume":
                    await HandleUseAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "send":
                    await HandleSendCommandAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "plan":
                    await HandlePlanAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "answer":
                    await HandlePlanAnswerAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "steer":
                    await HandleSteerAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "drafts":
                    await ShowDraftsAsync(message, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "queue":
                case "queued":
                    await HandleQueueAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "model":
                    await HandleModelAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "thinking":
                    await HandleThinkingAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "goal":
                    await HandleGoalAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "tail":
                    await HandleTailAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "turn":
                    await HandleTurnAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "output":
                    await HandleOutputAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "status":
                    await HandleStatusAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "handoff":
                    await HandleHandoffAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "usage":
                    await HandleUsageAsync(message, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "doctor":
                case "diag":
                case "diagnostics":
                    await HandleDoctorAsync(message, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "setup":
                    await HandleSetupAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "debug":
                    await HandleDebugAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "trace":
                    await HandleTraceAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "outbound":
                    await HandleOutboundAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "stop":
                    await HandleStopAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "restart":
                    await HandleRestartAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "kill":
                    await HandleKillAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "rename":
                    await HandleRenameAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "forget":
                    await HandleForgetAsync(message, command.Arguments, sender, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    await ReplyAsync(sender, message, "Unknown command. Send /help for the supported commands.", null, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            string action = command.IsCommand
                ? $"command {command.Name}"
                : !string.IsNullOrWhiteSpace(message.AudioFilePath)
                    ? "audio message"
                    : message.Attachments is { Count: > 0 } ? "attachment message" : "message";
            _logger.LogError(exception, "Telegram {Action} failed for user {UserId}.", action, message.UserId);
            await ReactToSourceMessageAsync(sender, message, TelegramMessageReactionKind.Failed, cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, $"{FormatActionFailurePrefix(command, message)} failed: {exception.Message}", null, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task HandleCallbackAsync(
        TelegramInboundCallback callback,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (!await IsAuthorizedAsync(callback, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogWarning("Ignoring unauthorized Telegram callback user {UserId}.", callback.UserId);
            await sender.AnswerCallbackQueryAsync(callback.Id, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] parts = SplitCallbackData(callback.Data);
        if (parts.Length != 2)
        {
            await sender.AnswerCallbackQueryAsync(callback.Id, "Unsupported action.", cancellationToken).ConfigureAwait(false);
            return;
        }

        TelegramInboundMessage callbackMessage = ToMessage(callback);
        try
        {
            if (string.Equals(parts[0], "pans", StringComparison.Ordinal))
            {
                await _planInputCoordinator.TryAnswerCallbackAsync(parts[1], callback.ConversationScope, callback.Id, cancellationToken).ConfigureAwait(false);
                return;
            }

            switch (parts[0])
            {
                case "nav":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Opening menu.", cancellationToken).ConfigureAwait(false);
                    await HandleNavigationAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "use":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Selected.", cancellationToken).ConfigureAwait(false);
                    await HandleUseAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "project":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Selected project.", cancellationToken).ConfigureAwait(false);
                    await HandleProjectSelectAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "newat":
                    var current = await ResolveActiveProjectAsync(callbackMessage.ConversationScope, cancellationToken).ConfigureAwait(false);
                    if (IsRepositoryMode || current.Project?.Key != parts[1])
                    {
                        await sender.AnswerCallbackQueryAsync(callback.Id, "Project changed. Open /projects.", cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    await sender.AnswerCallbackQueryAsync(callback.Id, "Creating session.", cancellationToken).ConfigureAwait(false);
                    await HandleNewAsync(callbackMessage, "", sender, cancellationToken, current.Project).ConfigureAwait(false);
                    break;
                case "new":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Creating session.", cancellationToken).ConfigureAwait(false);
                    await HandleNewAsync(callbackMessage, parts[1] == "_" ? string.Empty : parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "input":
                    await HandleSessionInputActionCallbackAsync(callbackMessage, callback.Id, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "status":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Status.", cancellationToken).ConfigureAwait(false);
                    await HandleStatusAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "model":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Model settings.", cancellationToken).ConfigureAwait(false);
                    await HandleModelMenuAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "modelset":
                case "ms":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Updated model.", cancellationToken).ConfigureAwait(false);
                    await HandleModelSelectionAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "thinking":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Thinking settings.", cancellationToken).ConfigureAwait(false);
                    await HandleThinkingMenuAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "thinkingset":
                case "ts":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Updated thinking.", cancellationToken).ConfigureAwait(false);
                    await HandleThinkingSelectionAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "back":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Back.", cancellationToken).ConfigureAwait(false);
                    await HandleStatusAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "tail":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Tail.", cancellationToken).ConfigureAwait(false);
                    await HandleTailAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "turn":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Turn history.", cancellationToken).ConfigureAwait(false);
                    await HandleTurnCallbackAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "output":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Output mode.", cancellationToken).ConfigureAwait(false);
                    await HandleOutputAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "outmode":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Output mode updated.", cancellationToken).ConfigureAwait(false);
                    await HandleOutputAsync(callbackMessage, "mode " + parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "trace":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Trace.", cancellationToken).ConfigureAwait(false);
                    await HandleTraceAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "panswer":
                case "pdiscard":
                case "pdraft":
                    await HandleReviewedAnswerAsync(callback, parts[0], parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "bsend":
                    await HandleBundleSendNowCallbackAsync(callbackMessage, callback.Id, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "bqueue":
                    await HandleBundleQueueCallbackAsync(callbackMessage, callback.Id, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "bsteer":
                    await HandleBundleSteerCallbackAsync(callbackMessage, callback.Id, parts[1], textOnly: false, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "bsteertext":
                    await HandleBundleSteerCallbackAsync(callbackMessage, callback.Id, parts[1], textOnly: true, sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "bresume":
                    await ResumeDraftAsync(callbackMessage, callback.Id, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "bhold":
                    await ToggleDraftHoldAsync(callbackMessage, callback.Id, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "badd":
                    await HandleBundleAddCallbackAsync(callbackMessage, callback.Id, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "bclear":
                    await HandleBundleClearCallbackAsync(callbackMessage, callback.Id, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "bcancel":
                    await HandleBundleCancelCallbackAsync(callbackMessage, callback.Id, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "btrace":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Trace.", cancellationToken).ConfigureAwait(false);
                    await HandleBundleTraceCallbackAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "qnow":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Sending queued item.", cancellationToken).ConfigureAwait(false);
                    await HandleQueueSendNowCallbackAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "qedit":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Edit instructions sent.", cancellationToken).ConfigureAwait(false);
                    await HandleQueueEditCallbackAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "qdel":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Deleting queued item.", cancellationToken).ConfigureAwait(false);
                    await HandleQueueDeleteCallbackAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                case "stop":
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Stopping.", cancellationToken).ConfigureAwait(false);
                    await HandleStopAsync(callbackMessage, parts[1], sender, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    await sender.AnswerCallbackQueryAsync(callback.Id, "Unsupported action.", cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Telegram callback {CallbackData} failed for user {UserId}.", callback.Data, callback.UserId);
            await sender.AnswerCallbackQueryAsync(callback.Id, "Action failed.", cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, callbackMessage, $"Action failed: {exception.Message}", null, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool IsRepositoryMode
        => _workspaceMode == CodexTelegramMode.Repository
            && !string.IsNullOrWhiteSpace(_configuredRepositoryPath);

    private async Task HandleHomeAsync(
        TelegramInboundMessage message,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        ResolvedSession active = await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        string text;
        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        if (active.Session is { } session)
        {
            string project = IsRepositoryMode && _repositoryDisplayLabel is not null
                ? _repositoryDisplayLabel : CodexTextFormatting.ResolveProjectName(session.WorkingDirectory);
            text = $"{session.Name} · {project}\nSend a message to continue.";
            rows.Add([new("Status", $"status:{session.Id}")]);
        }
        else
        {
            var preferred = await ResolveActiveProjectAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
            if (preferred.Project is { } project)
            {
                string label = IsRepositoryMode ? _repositoryDisplayLabel ?? project.Name : project.Name;
                text = $"{label} · Send a message to start a session.";
            }
            else
            {
                var projects = await ListProjectChoicesAsync(cancellationToken).ConfigureAwait(false);
                text = projects.Count > 0 ? "Which project should I use?" :
                    "Send a message to start in the default workspace, or add a project with /project add <path>.";
                foreach (var choice in projects.Take(3))
                {
                    rows.Add([new(choice.Name, $"project:{choice.Key}")]);
                }
            }
        }

        await ReplyAsync(sender, message, text, rows, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleRepositorySummaryAsync(
        TelegramInboundMessage message,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        RepositorySummary summary = await _repositorySummaryService.ReadAsync(_configuredRepositoryPath, cancellationToken).ConfigureAwait(false);
        StringBuilder builder = new();
        builder.AppendLine("Repository");
        if (string.IsNullOrWhiteSpace(summary.RootPath))
        {
            builder.AppendLine("Mode: general (no repository is configured).");
            builder.AppendLine("Set CodexTelegram:Mode=Repository and CodexTelegram:RepositoryRoot to use repository mode.");
        }
        else
        {
            builder.AppendLine("Mode: repository");
            builder.AppendLine($"Name: {(_repositoryDisplayLabel ?? summary.Name)}");
            builder.AppendLine($"Branch: {summary.Branch}");
            builder.AppendLine($"Status: {summary.Status}");
            builder.AppendLine(summary.GuidanceFiles.Count == 0
                ? "Guidance: no README, AGENTS, or development guidance files found at the repository root."
                : $"Guidance: {string.Join(", ", summary.GuidanceFiles)}");
        }

        await ReplyAsync(sender, message, builder.ToString().TrimEnd(), null, cancellationToken).ConfigureAwait(false);
    }

    private string BuildRepositoryModeProjectMessage()
        => $"This bot is in repository mode and is bound to {_repositoryDisplayLabel ?? CodexTextFormatting.ResolveProjectName(_configuredRepositoryPath)}. Project switching is disabled. Use /repo to inspect the repository or /home to return to the repository home.";

    private async Task HandleProjectsAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        if (IsRepositoryMode)
        {
            await ReplyAsync(sender, message, BuildRepositoryModeProjectMessage(), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<ProjectChoice> projects = await ListProjectChoicesAsync(cancellationToken).ConfigureAwait(false);
        string? activeProject = await _stateStore.GetActiveProjectWorkingDirectoryAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, FormatProjects(projects, activeProject), BuildProjectButtons(projects), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleNavigationAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string target = arguments.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            await ReplyAsync(sender, message, "Usage: tap one of the navigation buttons.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        switch (target)
        {
            case "projects":
                if (IsRepositoryMode)
                {
                    await ReplyAsync(sender, message, BuildRepositoryModeProjectMessage(), null, cancellationToken).ConfigureAwait(false);
                    return;
                }
                await HandleProjectsAsync(message, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "sessions":
                await HandleSessionsAsync(message, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "repository":
                await HandleRepositorySummaryAsync(message, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "topics":
                await HandleTopicListAsync(message, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "current":
                await HandleTopicCurrentAsync(message, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "new":
                await HandleTopicNewFromMenuAsync(message, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "drafts":
                await ShowDraftsAsync(message, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "help":
            case "commands":
                await ShowHelpAsync(message, target == "commands", sender, cancellationToken).ConfigureAwait(false);
                return;
            default:
                await ReplyAsync(sender, message, "Unsupported navigation action.", null, cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleTrustAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (!IsAllowedUser(message.UserId))
        {
            _logger.LogWarning("Ignoring chat trust request from unauthorized Telegram user {UserId}.", message.UserId);
            return;
        }

        if (IsPrivateChat(message))
        {
            await ReplyAsync(sender, message, "Private chats already trust allowlisted users. No chat trust entry is needed.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string action = arguments.Trim();
        if (action.Equals("remove", StringComparison.OrdinalIgnoreCase)
            || action.Equals("revoke", StringComparison.OrdinalIgnoreCase)
            || action.Equals("delete", StringComparison.OrdinalIgnoreCase))
        {
            bool removed = await _stateStore.RemoveTrustedChatAsync(message.ChatId, cancellationToken).ConfigureAwait(false);
            bool configured = IsConfiguredAllowedSharedChat(message.ChatId);
            string removalStatus = removed
                ? "Removed Telegram-granted trust for this chat."
                : "This chat did not have Telegram-granted trust.";
            string configurationStatus = configured
                ? " It is still allowed by TelegramBot:AllowedChatIds."
                : string.Empty;

            await ReplyAsync(sender, message, removalStatus + configurationStatus, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(action) && !action.Equals("chat", StringComparison.OrdinalIgnoreCase) && !action.Equals("here", StringComparison.OrdinalIgnoreCase))
        {
            await ReplyAsync(sender, message, "Usage: /trust, /trust chat, or /trust remove", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        bool alreadyConfigured = IsConfiguredAllowedSharedChat(message.ChatId);
        bool alreadyTrusted = await _stateStore.IsChatTrustedAsync(message.ChatId, cancellationToken).ConfigureAwait(false);
        if (!alreadyConfigured && !alreadyTrusted)
        {
            await _stateStore.TrustChatAsync(message.ChatId, cancellationToken).ConfigureAwait(false);
        }

        await ReplyAsync(sender, message, FormatTrustResult(message, alreadyConfigured, alreadyTrusted), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleProjectAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (IsRepositoryMode)
        {
            await ReplyAsync(sender, message, BuildRepositoryModeProjectMessage(), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] parts = SplitArguments(arguments, 2);
        if (parts.Length == 0)
        {
            await HandleProjectsAsync(message, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts[0].Equals("add", StringComparison.OrdinalIgnoreCase))
        {
            await HandleProjectAddAsync(message, parts.Length > 1 ? parts[1] : string.Empty, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts[0].Equals("current", StringComparison.OrdinalIgnoreCase))
        {
            await HandleProjectCurrentAsync(message, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        await HandleProjectSelectAsync(message, arguments, sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleProjectAddAsync(
        TelegramInboundMessage message,
        string workingDirectory,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            await ReplyAsync(sender, message, "Usage: /project add <absolute directory path>", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexWorkspaceValidationVm validation = _workspaceBrowser.ValidateWorkingDirectory(workingDirectory);
        if (!validation.IsValid || string.IsNullOrWhiteSpace(validation.NormalizedPath))
        {
            await ReplyAsync(sender, message, $"Project path rejected: {validation.Message}", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexProjectCatalogRecord project = await _projectCatalogStore.AddAsync(validation.NormalizedPath, cancellationToken).ConfigureAwait(false);
        ProjectChoice choice = ToProjectChoice(project);
        await _stateStore.SetActiveProjectWorkingDirectoryAsync(message.ConversationScope, choice.WorkingDirectory, cancellationToken).ConfigureAwait(false);
        await ReplyWithProjectAsync(message, "Added and selected", choice, sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleProjectSelectAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (IsRepositoryMode)
        {
            await ReplyAsync(sender, message, BuildRepositoryModeProjectMessage(), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<ProjectChoice> projects = await ListProjectChoicesAsync(cancellationToken).ConfigureAwait(false);
        ResolvedProject resolved = ResolveProject(projects, arguments);
        if (resolved.Project is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _stateStore.SetActiveProjectWorkingDirectoryAsync(message.ConversationScope, resolved.Project.WorkingDirectory, cancellationToken).ConfigureAwait(false);
        await ReplyWithProjectAsync(message, "Selected", resolved.Project, sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleProjectCurrentAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        ResolvedProject resolved = await ResolveActiveProjectAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        if (resolved.Project is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReplyAsync(sender, message, FormatProjectStatus(resolved.Project), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTopicAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string[] parts = SplitArguments(arguments, 2);
        if (parts.Length == 0)
        {
            await HandleTopicListAsync(message, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts[0].Equals("list", StringComparison.OrdinalIgnoreCase)
            || parts[0].Equals("ls", StringComparison.OrdinalIgnoreCase))
        {
            await HandleTopicListAsync(message, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts[0].Equals("new", StringComparison.OrdinalIgnoreCase))
        {
            await HandleTopicNewAsync(message, parts.Length > 1 ? parts[1] : string.Empty, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts[0].Equals("current", StringComparison.OrdinalIgnoreCase))
        {
            await HandleTopicCurrentAsync(message, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts[0].Equals("attach", StringComparison.OrdinalIgnoreCase))
        {
            await HandleTopicAttachAsync(message, parts.Length > 1 ? parts[1] : string.Empty, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReplyAsync(sender, message, "Usage: /topic list, /topic current, /topic attach [sessionId], or /topic new <name> [| <absolute directory path>]", null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTopicNewAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TopicCreationRequest request = ParseTopicCreationRequest(arguments);
        if (!request.IsValid)
        {
            await ReplyAsync(sender, message, "Usage: /topic new <name> [| <absolute directory path>]", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string? workingDirectory = request.WorkingDirectory;
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            CodexWorkspaceValidationVm validation = _workspaceBrowser.ValidateWorkingDirectory(workingDirectory);
            if (!validation.IsValid || string.IsNullOrWhiteSpace(validation.NormalizedPath))
            {
                await ReplyAsync(sender, message, $"Project path rejected: {validation.Message}", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            workingDirectory = validation.NormalizedPath;
        }
        else if (IsRepositoryMode)
        {
            workingDirectory = _configuredRepositoryPath;
        }
        else
        {
            ResolvedProject resolvedProject = await ResolveActiveProjectAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
            if (resolvedProject.Project is null)
            {
                await ReplyAsync(sender, message, resolvedProject.Message, null, cancellationToken).ConfigureAwait(false);
                return;
            }

            workingDirectory = resolvedProject.Project.WorkingDirectory;
        }

        if (IsRepositoryMode && !PathsEqual(workingDirectory, _configuredRepositoryPath))
        {
            await ReplyAsync(sender, message, BuildRepositoryModeProjectMessage(), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await CreateTopicAndSessionAsync(
            message,
            request.Name,
            workingDirectory,
            sender,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTopicCurrentAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        ResolvedSession session = await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false);
        if (session.Session is null)
        {
            await ReplyAsync(sender, message, session.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedProject resolvedProject = await ResolveActiveProjectAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        CodexSessionModelSettings settings = await GetModelSettingsForSessionAsync(session.Session, message.UserId, cancellationToken).ConfigureAwait(false);
        string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
        StringBuilder builder = new();
        builder.AppendLine($"Topic thread ID: {message.MessageThreadId?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}");
        builder.AppendLine(FormatStatus(session.Session, settings, usageSummary));
        if (resolvedProject.Project is not null)
        {
            builder.AppendLine();
            builder.AppendLine(FormatProjectStatus(resolvedProject.Project));
        }

        await ReplyAsync(sender, message, builder.ToString().TrimEnd(), BuildSessionButtons([session.Session!], includeUse: false), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTopicAttachAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        if (!IsForumTopicChat(message) || message.MessageThreadId is null)
        {
            await ReplyAsync(sender, message, "Run /topic attach inside the Telegram forum topic you want to bind to a Codex session.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedSession resolved = string.IsNullOrWhiteSpace(arguments)
            ? await ResolveAttachDefaultSessionAsync(message, cancellationToken).ConfigureAwait(false)
            : await ResolveSessionAsync(message.ConversationScope, arguments, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _stateStore.SetActiveSessionIdAsync(message.ConversationScope, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        _followRegistry.FollowThread(message.ConversationScope, resolved.Session.Id);
        if (!string.IsNullOrWhiteSpace(resolved.Session.WorkingDirectory))
        {
            await _stateStore.SetActiveProjectWorkingDirectoryAsync(message.ConversationScope, resolved.Session.WorkingDirectory, cancellationToken).ConfigureAwait(false);
        }

        CodexSessionModelSettings settings = await GetModelSettingsForSessionAsync(resolved.Session, message.UserId, cancellationToken).ConfigureAwait(false);
        string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
        await ReplyAsync(
            sender,
            message,
            BuildSelectedSessionReply("Attached this topic to", resolved.Session, settings, CodexTextFormatting.ResolveProjectName(resolved.Session.WorkingDirectory), usageSummary),
            BuildSessionButtons([resolved.Session], includeUse: false),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTopicListAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<TelegramConversationState> states = await _stateStore.ListConversationStatesForChatAsync(message.ChatId, cancellationToken).ConfigureAwait(false);
        IReadOnlyCollection<CodexSessionSummary> sessions = await _sessionManager.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        if (IsRepositoryMode)
        {
            sessions = sessions.Where(IsSessionInConfiguredRepository).ToArray();
        }
        Dictionary<string, CodexSessionSummary> sessionsById = sessions.ToDictionary(session => session.Id, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<CodexSessionSummary> buttonSessions = states
            .Select(state => state.ActiveSessionId is not null && sessionsById.TryGetValue(state.ActiveSessionId, out CodexSessionSummary? session) ? session : null)
            .Where(session => session is not null)
            .Select(session => session!)
            .ToArray();

        await ReplyAsync(
            sender,
            message,
            FormatTopicList(states.ToArray(), sessionsById, message.ConversationScope),
            BuildSessionButtons(buttonSessions, includeUse: false),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSessionsAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string? activeSessionId = await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        IReadOnlyCollection<string> trackedSessionIds = await _stateStore.GetTrackedSessionIdsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyCollection<CodexSessionSummary> sessions = await _sessionManager.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        if (IsRepositoryMode)
        {
            sessions = sessions.Where(IsSessionInConfiguredRepository).ToArray();
            trackedSessionIds = trackedSessionIds
                .Where(id => sessions.Any(session => string.Equals(session.Id, id, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
        }
        SessionListRequest request = ParseSessionListRequest(_parser.Parse(message.Text).Arguments);
        SessionListView view = BuildSessionListView(sessions, activeSessionId, trackedSessionIds, request);
        await ReplyAsync(sender, message, FormatSessions(view), BuildSessionButtons(view.Sessions), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTopicNewFromMenuAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        if (IsRepositoryMode)
        {
            await ReplyAsync(sender, message, "Use /topic new <name> to create a topic for the configured repository.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedProject resolvedProject = await ResolveActiveProjectAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        if (resolvedProject.Project is null)
        {
            await ReplyAsync(sender, message, resolvedProject.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string topicName = BuildDefaultTopicName(resolvedProject.Project);
        await CreateTopicAndSessionAsync(message, topicName, resolvedProject.Project.WorkingDirectory, sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTaskAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (_taskWorkspaceManager is null && _remoteTaskProvisioner is null)
        {
            await ReplyAsync(sender, message, "Managed task workspaces are not available in this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] parts = SplitArguments(arguments, 2);
        string operation = parts.FirstOrDefault()?.ToLowerInvariant() ?? "status";
        string details = parts.Length > 1 ? parts[1] : string.Empty;
        switch (operation)
        {
            case "new":
            case "create":
                await HandleTaskCreateAsync(message, details, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "remote":
                await HandleRemoteTaskCreateAsync(message, details, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "status":
                await HandleTaskWorkspaceStatusAsync(message, details, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "release":
                await HandleTaskWorkspaceReleaseAsync(message, details, discardChanges: false, sender, cancellationToken).ConfigureAwait(false);
                return;
            case "discard":
                await HandleTaskWorkspaceReleaseAsync(message, details, discardChanges: true, sender, cancellationToken).ConfigureAwait(false);
                return;
            default:
                await ReplyAsync(
                    sender,
                    message,
                    "Usage: /task new [name] [| baseRef] [| recipeId], /task remote <workerId> [name] [| baseRef] [| recipeId], /task status [taskId], /task release <taskId> confirm, or /task discard <taskId> confirm",
                    null,
                    cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandlePairAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (_browserPairingStore is null || !_browserPairingEnabled)
        {
            await ReplyAsync(sender, message, "Browser pairing is not available in this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!IsPrivateChat(message))
        {
            await ReplyAsync(sender, message, "Approve browser pairing only from this bot's private chat. No group or topic pairing is accepted.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] parts = SplitArguments(arguments, 2);
        string pairingInput = parts.FirstOrDefault() ?? string.Empty;
        string operation = pairingInput.ToLowerInvariant();
        if (operation is "revoke" or "unpair")
        {
            int revoked = await _browserPairingStore.RevokeAsync(message.UserId, cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, revoked == 0 ? "No active browser sessions were found." : $"Revoked {revoked} browser session{(revoked == 1 ? string.Empty : "s")}.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation is "status" or "list")
        {
            IReadOnlyList<TelegramMiniAppBrowserSessionSummary> sessions = await _browserPairingStore.ListSessionsAsync(message.UserId, cancellationToken).ConfigureAwait(false);
            string text = sessions.Count == 0
                ? "No browser sessions are paired. Start pairing in the browser, then send /pair <code> here."
                : string.Join(Environment.NewLine, [
                    "Browser sessions:",
                    .. sessions.Take(10).Select(session => $"{session.PairingId} · {(session.Revoked ? "revoked" : "active")} · expires {session.ExpiresAtUtc:yyyy-MM-dd HH:mm} UTC"),
                    "Use /pair revoke to revoke all of your browser sessions.",
                ]);
            await ReplyAsync(sender, message, text, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(operation))
        {
            await ReplyAsync(sender, message, "Start the browser pairing page, then send /pair <code> here. Use /pair status or /pair revoke afterward.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        bool approved = await _browserPairingStore.ApproveAsync(pairingInput, message.UserId, cancellationToken).ConfigureAwait(false);
        await ReplyAsync(
            sender,
            message,
            approved
                ? "Browser pairing approved. Return to the browser; it will connect automatically."
                : "That browser pairing code is invalid, expired, or already used.",
            null,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleWorkerAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (_workerRegistry is null)
        {
            await ReplyAsync(sender, message, "Worker registration is not available in this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] parts = SplitArguments(arguments, 2);
        string operation = parts.FirstOrDefault()?.ToLowerInvariant() ?? "status";
        if (operation == "update")
        {
            await HandleWorkerUpdateAsync(message, parts.Length > 1 ? parts[1] : string.Empty, sender, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (operation is "drain" or "resume")
        {
            if (!IsPrivateChat(message))
            {
                await ReplyAsync(sender, message, "Worker drain/resume is available only from an authorized private chat.", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (parts.Length != 2 || !parts[1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
            {
                await ReplyAsync(sender, message, $"Usage: /worker {operation} confirm", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            bool changed = await _workerRegistry.SetDrainingAsync(operation == "drain", cancellationToken).ConfigureAwait(false);
            CodexWorkerSnapshot snapshot = await _workerRegistry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, changed ? FormatWorker(snapshot) : $"Worker is already {snapshot.State.ToString().ToLowerInvariant()}.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation != "status")
        {
            await ReplyAsync(sender, message, "Usage: /worker status, /worker drain confirm, or /worker resume confirm", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReplyAsync(sender, message, FormatWorker(await _workerRegistry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false)), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleWorkerUpdateAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (_workerUpdateManager is null)
        {
            await ReplyAsync(sender, message, "Worker updates are not available in this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] parts = SplitArguments(arguments, 2);
        string operation = parts.FirstOrDefault()?.ToLowerInvariant() ?? "status";
        if (operation == "status")
        {
            await ReplyAsync(sender, message, FormatWorkerUpdate(await _workerUpdateManager.GetStatusAsync(cancellationToken).ConfigureAwait(false)), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation is not ("stage" or "rollback")
            || parts.Length != 2
            || !parts[1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
        {
            await ReplyAsync(sender, message, "Usage: /worker update status, /worker update stage confirm, or /worker update rollback confirm", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!IsPrivateChat(message))
        {
            await ReplyAsync(sender, message, "Worker updates are available only from an authorized private chat.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexWorkerUpdateSnapshot result = operation == "stage"
            ? await _workerUpdateManager.StageAsync(cancellationToken).ConfigureAwait(false)
            : await _workerUpdateManager.StageRollbackAsync(cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, FormatWorkerUpdate(result), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleHostUpdateAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (_hostUpdateManager is null)
        {
            await ReplyAsync(sender, message, "Host updates are not available in this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!IsPrivateChat(message))
        {
            await ReplyAsync(sender, message, "Host updates are available only from an authorized private chat.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] parts = SplitArguments(arguments, 2);
        string operation = parts.FirstOrDefault()?.ToLowerInvariant() ?? "status";
        if (operation is "status" or "check")
        {
            await ReplyAsync(sender, message, FormatHostUpdate(await _hostUpdateManager.GetStatusAsync(cancellationToken).ConfigureAwait(false)), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation == "cancel")
        {
            if (parts.Length != 2 || !parts[1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
            {
                await ReplyAsync(sender, message, "Usage: /update status, /update confirm, /update cancel confirm, or /update rollback confirm", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            CodexHostUpdateSnapshot result = await _hostUpdateManager.CancelPendingAsync(cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, FormatHostUpdate(result), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_workerRegistry is null)
        {
            await ReplyAsync(sender, message, "Host updates require the local worker registry, which is not available in this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_turnCoordinator.HasActiveTurn)
        {
            await ReplyAsync(sender, message, "Host updates are unavailable while a Codex turn is active. Wait for it to finish, then drain the worker and retry.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexWorkerSnapshot worker = await _workerRegistry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (worker.State != CodexWorkerState.Draining || worker.ActiveLeaseCount != 0)
        {
            await ReplyAsync(sender, message, "Drain the worker first with /worker drain confirm. Host updates require zero active task leases.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation == "confirm")
        {
            if (parts.Length != 1)
            {
                await ReplyAsync(sender, message, "Usage: /update status, /update confirm, /update cancel confirm, or /update rollback confirm", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            CodexHostUpdateSnapshot result = await _hostUpdateManager.RequestAsync(
                CodexHostUpdateAction.Update,
                message.ConversationScope,
                message.UserId,
                cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, FormatHostUpdate(result), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (operation == "rollback")
        {
            if (parts.Length != 2 || !parts[1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
            {
                await ReplyAsync(sender, message, "Usage: /update status, /update confirm, /update cancel confirm, or /update rollback confirm", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            CodexHostUpdateSnapshot result = await _hostUpdateManager.RequestAsync(
                CodexHostUpdateAction.Rollback,
                message.ConversationScope,
                message.UserId,
                cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, FormatHostUpdate(result), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReplyAsync(sender, message, "Usage: /update status, /update confirm, /update cancel confirm, or /update rollback confirm", null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleRecipeAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (_recipeCatalog is null)
        {
            await ReplyAsync(sender, message, "Task recipes are not available in this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] parts = SplitArguments(arguments, 2);
        string operation = parts.FirstOrDefault()?.ToLowerInvariant() ?? "list";
        if (operation is "list" or "ls")
        {
            IReadOnlyList<CodexTaskRecipeSnapshot> recipes = _recipeCatalog.List();
            await ReplyAsync(
                sender,
                message,
                recipes.Count == 0
                    ? "No task recipes are configured."
                    : string.Join(Environment.NewLine, [
                        "Task recipes:",
                        .. recipes.Select(recipe => $"- {recipe.Id}@{recipe.Version}: {recipe.DisplayName}"),
                    ]),
                null,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        string recipeId = (operation is "show" or "get") && parts.Length > 1 ? parts[1] : parts[0];
        CodexTaskRecipeSnapshot? recipe = _recipeCatalog.Find(recipeId);
        await ReplyAsync(
            sender,
            message,
            recipe is null
                ? $"Recipe '{recipeId}' was not found. Use /recipe list."
                : FormatRecipe(recipe),
            null,
            cancellationToken).ConfigureAwait(false);
    }

    private static string FormatRecipe(CodexTaskRecipeSnapshot recipe)
        => string.Join(Environment.NewLine, [
            $"Recipe: {recipe.Id}@{recipe.Version}",
            $"Name: {recipe.DisplayName}",
            $"Objective: {recipe.Objective}",
            $"Expected outputs: {(recipe.ExpectedOutputs.Count == 0 ? "(none listed)" : string.Join(", ", recipe.ExpectedOutputs))}",
            $"Required capabilities: {(recipe.RequiredCapabilities.Count == 0 ? "(none listed)" : string.Join(", ", recipe.RequiredCapabilities))}",
            "Recipe policy is snapshotted on task creation; changing configuration does not rewrite an existing task.",
        ]);

    private static string FormatWorker(CodexWorkerSnapshot worker)
        => string.Join(Environment.NewLine, [
            $"Worker: {worker.DisplayName} ({worker.WorkerId})",
            $"State: {worker.State}",
            $"Readiness: {worker.Readiness}",
            $"Version: {worker.Version}",
            $"Leases: {worker.ActiveLeaseCount}/{worker.MaximumConcurrentTasks}",
            $"Heartbeat: {worker.LastHeartbeatUtc:O}",
            $"Capabilities: {string.Join(", ", worker.Capabilities)}",
            worker.Issues.Count == 0 ? "Issues: none" : $"Issues: {string.Join("; ", worker.Issues)}",
        ]);

    private static string FormatWorkerUpdate(CodexWorkerUpdateSnapshot update)
        => string.Join(Environment.NewLine, [
            $"Update state: {update.State}",
            $"Target version: {update.TargetVersion ?? "(none)"}",
            $"Package: {update.StagedPackageName ?? "(none)"}",
            $"Rollback package: {update.RollbackPackageName ?? "(none)"}",
            $"Outcome: {update.OutcomeCode ?? "(none)"}",
            "Staged packages are consumed by the external service installer after the worker is drained; this process never overwrites its protected installation.",
        ]);

    private static string FormatHostUpdate(CodexHostUpdateSnapshot update)
        => string.Join(Environment.NewLine, [
            $"Host updates: {(update.Enabled ? "enabled" : "disabled")}",
            $"State: {update.State}",
            $"Running version: {update.CurrentVersion}",
            $"Target version: {update.TargetVersion ?? "(external updater selects the release)"}",
            $"Request: {update.RequestId ?? "(none)"}",
            $"Outcome: {update.OutcomeCode ?? "(none)"}",
            update.OutcomeCode == "update_request_cancelled"
                ? "The queued update request was cancelled; no package-manager action was taken."
                : update.OutcomeCode == "manual_update_detected" || update.OutcomeCode == "manual_rollback_detected"
                    ? "The running version changed outside Telegram, so the old request was reconciled and will not be replayed."
                    : update.OutcomeCode == "update_in_progress_cannot_cancel"
                        ? "An external updater is active; the request cannot be cancelled while it owns the update lock."
                        : update.State is CodexHostUpdateState.Requested or CodexHostUpdateState.RollbackRequested
                            ? "The request is waiting for the external updater; this process will not run apt or stop itself."
                            : "Use /update confirm only after /worker drain confirm reports zero active leases.",
        ]);

    private async Task HandleTaskCreateAsync(
        TelegramInboundMessage message,
        string details,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        ResolvedProject resolvedProject = await ResolveActiveProjectAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        if (resolvedProject.Project is null)
        {
            await ReplyAsync(sender, message, resolvedProject.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] nameAndRef = details.Split('|', StringSplitOptions.TrimEntries);
        if (nameAndRef.Length > 3)
        {
            await ReplyAsync(sender, message, "Usage: /task new [name] [| baseRef] [| recipeId]", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string sessionName = string.IsNullOrWhiteSpace(nameAndRef.FirstOrDefault())
            ? BuildDefaultSessionName(resolvedProject.Project) + " task"
            : nameAndRef[0].Trim();
        string? baseRef = nameAndRef.Length > 1 && !string.IsNullOrWhiteSpace(nameAndRef[1])
            ? nameAndRef[1].Trim()
            : null;
        string? recipeId = nameAndRef.Length > 2 && !string.IsNullOrWhiteSpace(nameAndRef[2])
            ? nameAndRef[2].Trim()
            : null;
        CodexTaskRecipeSnapshot? recipe = recipeId is null ? null : _recipeCatalog?.Find(recipeId);
        if (recipeId is not null && recipe is null)
        {
            await ReplyAsync(sender, message, $"Recipe '{recipeId}' was not found. Use /recipe list.", null, cancellationToken).ConfigureAwait(false);
            return;
        }
        string taskId = $"task:{Guid.NewGuid():N}";
        CodexWorkerLease? workerLease = null;
        if (_workerRegistry is not null)
        {
            workerLease = await _workerRegistry.TryAcquireLeaseAsync(taskId, TimeSpan.FromHours(24), cancellationToken).ConfigureAwait(false);
            if (workerLease is null)
            {
                await ReplyAsync(sender, message, "The local worker is draining or at task capacity. Try again after existing work finishes or the worker resumes.", null, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        CodexTaskWorkspaceRecord workspace;
        try
        {
            workspace = await _taskWorkspaceManager!.CreateAsync(
                taskId,
                resolvedProject.Project.WorkingDirectory,
                baseRef,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (workerLease is not null)
            {
                await _workerRegistry!.ReleaseLeaseAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        CodexSessionSummary session;
        try
        {
            session = await CreateAndSelectSessionAsync(
                message.ConversationScope,
                sessionName,
                workspace.WorktreePath,
                cancellationToken,
                recipe).ConfigureAwait(false);
            CodexSupervisionTaskRecord? registered = await _supervisionLedger.RegisterTaskAsync(
                taskId,
                session.Id,
                session.Name,
                message.ConversationScope,
                message.UserId,
                cancellationToken,
                recipe).ConfigureAwait(false);
            if (registered is null)
            {
                throw new InvalidOperationException("The task could not be registered in the supervision ledger.");
            }

            if (workerLease is not null)
            {
                await _supervisionLedger.BindTaskWorkerAsync(
                    taskId,
                    message.UserId,
                    workerLease.WorkerId,
                    workerLease.LeaseId,
                    workspace.WorkspaceId,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            try
            {
                await _taskWorkspaceManager.ReleaseAsync(taskId, discardChanges: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                _logger.LogWarning(cleanupException, "Could not clean up task workspace {TaskId} after session creation failed.", taskId);
            }

            if (workerLease is not null)
            {
                await _workerRegistry!.ReleaseLeaseAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        List<string> responseLines = [
            "Task workspace created",
            $"Task: {taskId}",
            $"Session: {session.Name} ({session.Id})",
            $"Worktree: {workspace.WorktreePath}",
            $"Branch: {workspace.Branch}",
            $"Development port: {workspace.DevelopmentPort}",
            $"Database namespace: {workspace.DatabaseNamespace}",
            $"Base ref: {baseRef ?? "HEAD"}",
            $"Recipe: {recipe?.RecipeKey ?? "(none)"}",
        ];
        if (recipe is not null)
        {
            responseLines.Add($"Objective: {recipe.Objective}");
        }

        responseLines.Add("The session is selected and ready. Use /send <text> to start Codex in this worktree.");
        await ReplyAsync(sender, message, string.Join(Environment.NewLine, responseLines), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleRemoteTaskCreateAsync(
        TelegramInboundMessage message,
        string details,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (_remoteTaskProvisioner is null)
        {
            await ReplyAsync(sender, message, "Remote task provisioning is not available in this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] workerAndDetails = SplitArguments(details, 2);
        if (workerAndDetails.Length < 2 || string.IsNullOrWhiteSpace(workerAndDetails[0]))
        {
            await ReplyAsync(sender, message, "Usage: /task remote <workerId> [name] [| baseRef] [| recipeId]", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedProject resolvedProject = await ResolveActiveProjectAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        if (resolvedProject.Project is null)
        {
            await ReplyAsync(sender, message, resolvedProject.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string[] nameAndRef = workerAndDetails[1].Split('|', StringSplitOptions.TrimEntries);
        if (nameAndRef.Length > 3)
        {
            await ReplyAsync(sender, message, "Usage: /task remote <workerId> [name] [| baseRef] [| recipeId]", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string sessionName = string.IsNullOrWhiteSpace(nameAndRef.FirstOrDefault())
            ? BuildDefaultSessionName(resolvedProject.Project) + " task"
            : nameAndRef[0].Trim();
        string? baseRef = nameAndRef.Length > 1 && !string.IsNullOrWhiteSpace(nameAndRef[1])
            ? nameAndRef[1].Trim()
            : null;
        string? recipeId = nameAndRef.Length > 2 && !string.IsNullOrWhiteSpace(nameAndRef[2])
            ? nameAndRef[2].Trim()
            : null;
        CodexTaskRecipeSnapshot? recipe = recipeId is null ? null : _recipeCatalog?.Find(recipeId);
        if (recipeId is not null && recipe is null)
        {
            await ReplyAsync(sender, message, $"Recipe '{recipeId}' was not found. Use /recipe list.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string taskId = $"task:{Guid.NewGuid():N}";
        CodexRemoteTaskProvisionResponse result = await _remoteTaskProvisioner.ProvisionAsync(
            new CodexRemoteTaskProvisionRequest(
                taskId,
                message.UserId,
                message.ChatId,
                message.MessageThreadId,
                sessionName,
                resolvedProject.Project.WorkingDirectory,
                baseRef,
                recipe,
                workerAndDetails[0].Trim()),
            cancellationToken).ConfigureAwait(false);
        if (!result.Provisioned || string.IsNullOrWhiteSpace(result.CodexThreadId))
        {
            await ReplyAsync(sender, message, $"Remote task was not provisioned: {result.OutcomeCode}.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _stateStore.SetActiveSessionIdAsync(message.ConversationScope, result.CodexThreadId, cancellationToken).ConfigureAwait(false);
        List<string> responseLines = [
            "Remote task workspace created",
            $"Task: {result.TaskId}",
            $"Worker: {result.WorkerId}",
            $"Session: {result.SessionName} ({result.CodexThreadId})",
            $"Workspace: {result.WorkspaceId}",
            $"Branch: {result.Branch}",
            $"Development port: {result.DevelopmentPort}",
            $"Database namespace: {result.DatabaseNamespace}",
            $"Recipe: {recipe?.RecipeKey ?? "(none)"}",
            "The task is owned by the selected worker. Use /send or /plan to run it there; /steer, /stop, confirmed /kill, /task status, and confirmed release/discard are also relayed to that worker.",
        ];
        await ReplyAsync(sender, message, string.Join(Environment.NewLine, responseLines), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTaskWorkspaceStatusAsync(
        TelegramInboundMessage message,
        string taskId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        CodexSupervisionTaskRecord? task = await ResolveTaskForConversationAsync(message, taskId, cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            await ReplyAsync(sender, message, "No task is recorded for this conversation. Use /task new [name] to create an isolated task workspace.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (task.WorkerId is not null && _remoteTaskWorkspaceRelay is not null && await IsRemoteTaskAsync(task, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                CodexRemoteTaskWorkspaceResponse remoteWorkspace = await _remoteTaskWorkspaceRelay.GetStatusAsync(task, cancellationToken).ConfigureAwait(false);
                await ReplyAsync(sender, message, FormatRemoteTaskWorkspace(task, remoteWorkspace), null, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                await ReplyAsync(sender, message, exception.Message, null, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        CodexTaskWorkspaceRecord? workspace = await _taskWorkspaceManager!.GetAsync(task.TaskId, cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, FormatTaskWorkspace(task, workspace), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTaskWorkspaceReleaseAsync(
        TelegramInboundMessage message,
        string details,
        bool discardChanges,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        string[] parts = SplitArguments(details, 2);
        if (parts.Length != 2 || !parts[1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
        {
            await ReplyAsync(
                sender,
                message,
                discardChanges
                    ? "Usage: /task discard <taskId> confirm. This removes the recorded worktree and discards its changes."
                    : "Usage: /task release <taskId> confirm. The worktree must be clean.",
                null,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSupervisionTaskRecord? task = await ResolveTaskForConversationAsync(message, parts[0], cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            await ReplyAsync(sender, message, "That task is not owned by this authorized Telegram conversation.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (task.WorkerId is not null && _remoteTaskWorkspaceRelay is not null && await IsRemoteTaskAsync(task, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                CodexRemoteTaskWorkspaceResponse releasedRemote = await _remoteTaskWorkspaceRelay.ReleaseAsync(task, discardChanges, cancellationToken).ConfigureAwait(false);
                if (releasedRemote.State == CodexTaskWorkspaceState.Released
                    && string.Equals(
                        await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false),
                        task.CodexThreadId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    await _stateStore.ClearActiveSessionAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
                }

                await ReplyAsync(sender, message, FormatRemoteTaskWorkspace(task, releasedRemote), null, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                await ReplyAsync(sender, message, exception.Message, null, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        CodexSessionSummary? session = await _sessionManager.GetSessionAsync(task.CodexThreadId, cancellationToken).ConfigureAwait(false);
        if (session is not null && IsLive(session.Status))
        {
            await ReplyAsync(sender, message, "Stop the task session first with /stop, then retry the release. The worktree is still in use.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexTaskWorkspaceRecord? released = await _taskWorkspaceManager!.ReleaseAsync(task.TaskId, discardChanges, cancellationToken).ConfigureAwait(false);
        if (released?.State == CodexTaskWorkspaceState.Released
            && string.Equals(
                await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false),
                task.CodexThreadId,
                StringComparison.OrdinalIgnoreCase))
        {
            await _stateStore.ClearActiveSessionAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        }

        await ReplyAsync(
            sender,
            message,
            released is null
                ? $"No task workspace is recorded for {task.TaskId}."
                : FormatTaskWorkspace(task, released),
            null,
            cancellationToken).ConfigureAwait(false);

        if (released is not null && _workerRegistry is not null)
        {
            await _workerRegistry.ReleaseLeaseAsync(task.TaskId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<CodexSupervisionTaskRecord?> ResolveTaskForConversationAsync(
        TelegramInboundMessage message,
        string taskId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CodexSupervisionTaskSnapshot> tasks = await _supervisionLedger.ListTasksAsync(message.UserId, cancellationToken).ConfigureAwait(false);
        CodexSupervisionTaskSnapshot? task = string.IsNullOrWhiteSpace(taskId)
            ? tasks.FirstOrDefault(candidate => candidate.Conversation == message.ConversationScope)
            : tasks.FirstOrDefault(candidate =>
                candidate.Conversation == message.ConversationScope
                && string.Equals(candidate.TaskId, taskId.Trim(), StringComparison.Ordinal));
        return task is null
            ? null
            : new CodexSupervisionTaskRecord(
                task.TaskId,
                task.CodexThreadId,
                task.SessionName,
                task.Conversation,
                message.UserId,
                task.CreatedAt,
                task.UpdatedAt,
                task.RecipeId,
                task.RecipeVersion,
                task.RecipeDisplayName,
                task.WorkerId,
                task.LeaseId,
                task.WorkspaceId);
    }

    private static string FormatTaskWorkspace(CodexSupervisionTaskRecord task, CodexTaskWorkspaceRecord? workspace)
        => workspace is null
            ? $"Task: {task.TaskId}{Environment.NewLine}Session: {task.SessionName}{Environment.NewLine}Workspace: not provisioned"
            : string.Join(Environment.NewLine, [
                $"Task: {task.TaskId}",
                $"Session: {task.SessionName}",
                $"Recipe: {(task.RecipeId is null ? "(none)" : $"{task.RecipeId}@{task.RecipeVersion} ({task.RecipeDisplayName})")}",
                $"Workspace state: {workspace.State}",
                $"Worktree: {workspace.WorktreePath}",
                $"Branch: {workspace.Branch}",
                $"Development port: {workspace.DevelopmentPort}",
                $"Database namespace: {workspace.DatabaseNamespace}",
                $"Outcome: {workspace.OutcomeCode ?? "(none)"}",
            ]);

    private static string FormatRemoteTaskWorkspace(CodexSupervisionTaskRecord task, CodexRemoteTaskWorkspaceResponse workspace)
        => string.Join(Environment.NewLine, [
            $"Task: {task.TaskId}",
            $"Worker: {workspace.WorkerId}",
            $"Session: {task.SessionName}",
            $"Workspace state: {workspace.State}",
            "Worktree: managed by the remote worker",
            $"Branch: {workspace.Branch}",
            $"Development port: {workspace.DevelopmentPort}",
            $"Database namespace: {workspace.DatabaseNamespace}",
            $"Outcome: {workspace.OutcomeCode ?? "(none)"}",
        ]);

    private async Task HandleNewAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken, ProjectChoice? project = null)
    {
        if (!IsRepositoryMode && project is null)
        {
            ResolvedProject resolvedProject = await ResolveActiveProjectAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
            if (resolvedProject.Project is null)
            {
                await ReplyAsync(sender, message, resolvedProject.Message, null, cancellationToken).ConfigureAwait(false);
                return;
            }

            project = resolvedProject.Project;
        }

        string sessionName = string.IsNullOrWhiteSpace(arguments)
            ? IsRepositoryMode
                ? BuildDefaultSessionNameForWorkingDirectory(_configuredRepositoryPath)
                : BuildDefaultSessionName(project!)
            : arguments.Trim();
        CodexSessionSummary session = await CreateAndSelectSessionAsync(
            message.ConversationScope,
            sessionName,
            IsRepositoryMode ? _configuredRepositoryPath : project!.WorkingDirectory,
            cancellationToken).ConfigureAwait(false);
        CodexSessionModelSettings settings = await _sessionManager.GetModelSettingsAsync(session.Id, cancellationToken).ConfigureAwait(false);
        string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
        await ReplyWithSelectionAsync(message, BuildSelectedSessionReply("Created and selected", session, settings, usageSummary: usageSummary), sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReplyWithSelectionAsync(TelegramInboundMessage message, string text, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        var drafts = await _inputBundleStore.ListAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        var saved = drafts.FirstOrDefault(d => d.UserId == message.UserId && d.Status == TelegramInputBundleStatus.Paused
            && (d.ExpiresAt is null || d.ExpiresAt > DateTimeOffset.UtcNow));
        if (saved is not null)
        {
            text += $"\nYour {saved.SessionName} draft is saved. It won’t send automatically.";
            if (saved.StatusMessageId is int cardId)
            {
                await sender.TryEditTextMessageAsync(message.ConversationScope, cardId,
                    $"Saved draft · {saved.SessionName}\nTimer stopped. Use /drafts to review.", [], cancellationToken).ConfigureAwait(false);
            }
        }

        await ReplyAsync(sender, message, text, saved is null ? null : [[new("Saved drafts", "nav:drafts")]], cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleUseAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        ResolvedSession resolved = await ResolveSessionAsync(message.ConversationScope, arguments, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _stateStore.SetActiveSessionIdAsync(message.ConversationScope, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        _followRegistry.FollowThread(message.ConversationScope, resolved.Session.Id);
        CodexSessionModelSettings settings = await GetModelSettingsForSessionAsync(resolved.Session, message.UserId, cancellationToken).ConfigureAwait(false);
        string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
        await ReplyWithSelectionAsync(message, BuildSelectedSessionReply("Selected", resolved.Session, settings, usageSummary: usageSummary), sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSendCommandAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            await ReplyAsync(sender, message, "Usage: /send <text>", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SendToActiveSessionAsync(message, arguments, sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandlePlanAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            await ReplyAsync(sender, message, "Usage: /plan <planning request>", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSessionSummary session = await ResolveOrCreateChatSessionAsync(message, cancellationToken).ConfigureAwait(false);
        await SendOrQueueAsync(message, session, arguments, sender, cancellationToken, planMode: true).ConfigureAwait(false);
    }

    private async Task HandlePlanAnswerAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            await ReplyAsync(sender, message, "Usage: /answer <answer>", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!await _planInputCoordinator.TryAnswerPendingAsync(message.ConversationScope, arguments, cancellationToken).ConfigureAwait(false))
        {
            await ReplyAsync(sender, message, "No Plan mode question is waiting for this conversation.", null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendToActiveSessionAsync(TelegramInboundMessage message, string? text, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        bool hasAttachments = message.Attachments is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(text) && !hasAttachments)
        {
            await ReplyAsync(sender, message, "Usage: /send <text>", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        bool retainAttachments = false;
        try
        {
            CodexSessionSummary session = await ResolveOrCreateChatSessionAsync(message, cancellationToken).ConfigureAwait(false);
            _logger.LogDebug(
                "Resolved Telegram chat {ChatId} topic {MessageThreadId} to session {SessionId} ({SessionName}) for message dispatch.",
                message.ChatId,
                message.MessageThreadId,
                session.Id,
                session.Name);
            ModelControlRequest modelControl = string.IsNullOrWhiteSpace(text) ? ModelControlRequest.Empty : TryExtractModelControl(text);
            if (modelControl.HasControl)
            {
                CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, session.Id, cancellationToken).ConfigureAwait(false);
                CodexSessionModelSettings settings = remoteTask is null
                    ? await _sessionManager.UpdateModelSettingsAsync(
                        session.Id,
                        modelControl.Model,
                        modelControl.ReasoningEffort,
                        cancellationToken).ConfigureAwait(false)
                    : _remoteSessionSettingsRelay is null
                        ? throw new InvalidOperationException("Remote model and goal controls are not configured on this host.")
                        : await _remoteSessionSettingsRelay.UpdateModelSettingsAsync(
                            remoteTask,
                            message.UserId,
                            modelControl.Model,
                            modelControl.ReasoningEffort,
                            cancellationToken).ConfigureAwait(false);
                string traceId = message.TraceId ?? _traceStore.CreateTraceId();
                await _traceStore.RecordAsync(
                    new TelegramDebugTraceEvent(
                        traceId,
                        DateTimeOffset.UtcNow,
                        "codex.settings.updated",
                        SessionId: session.Id,
                        ChatId: message.ChatId,
                        MessageThreadId: message.MessageThreadId,
                        SourceMessageId: message.SourceMessageId,
                        UserId: message.UserId,
                        Direction: "codex",
                        Status: "updated",
                        Metadata: new Dictionary<string, string>
                        {
                            ["model"] = settings.Model ?? string.Empty,
                            ["reasoningEffort"] = settings.ReasoningEffort ?? string.Empty,
                        }),
                    cancellationToken).ConfigureAwait(false);
                string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
                await ReplyAsync(sender, message, "Updated model settings:" + Environment.NewLine + FormatModelSettings(settings, usageSummary), null, cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(modelControl.RemainingText) && !hasAttachments)
                {
                    return;
                }

                text = modelControl.RemainingText;
            }

            retainAttachments = await SendOrQueueAsync(message, session, BuildCodexInputText(message, text), sender, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Attachments are local paths; keep them once they are queued or handed to Codex.
            if (!retainAttachments)
            {
                TryDeleteAttachments(message.Attachments);
            }
        }
    }

    private async Task HandleSetupAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (!IsPrivateChat(message))
        {
            await ReplyAsync(
                sender,
                message,
                "Credential setup is only available in a private chat. I will never accept an OpenAI key in a group or forum topic.",
                null,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        string normalized = arguments.Trim().ToLowerInvariant();
        if (normalized is "cancel" or "clear")
        {
            _openAiCredentialSetup.Cancel(message.UserId, message.ChatId);
            await ReplyAsync(sender, message, "Telegram setup cancelled.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (normalized is not "openai-key" and not "openai" and not "voice")
        {
            await ReplyAsync(
                sender,
                message,
                "Usage: /setup openai-key\n\nI will then accept one key message in this private chat, delete that message, and save the key locally. Use /setup cancel to cancel.",
                null,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        _openAiCredentialSetup.Begin(message.UserId, message.ChatId);
        await ReplyAsync(
            sender,
            message,
            "Send your OpenAI API key as the next message in this private chat. I will delete the key message immediately, keep the key only in the local settings file, and never send it to Codex. Use /setup cancel to cancel.",
            null,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleAudioMessageAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.AudioFilePath))
        {
            await ReplyAsync(sender, message, "No audio file was attached.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string traceId = message.TraceId ?? _traceStore.CreateTraceId();
        message = message with { TraceId = traceId };
        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                "telegram.voice.transcription.start",
                ChatId: message.ChatId,
                MessageThreadId: message.MessageThreadId,
                SourceMessageId: message.SourceMessageId,
                UserId: message.UserId,
                Direction: "inbound",
                Metadata: new Dictionary<string, string>
                {
                    ["audioPath"] = message.AudioFilePath,
                }),
            cancellationToken).ConfigureAwait(false);

        string? initialSessionId = await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        int? progressMessageId = await sender.SendTextMessageAndGetIdAsync(
            message.ConversationScope,
            BuildTranscriptionProgressText(0),
            null,
            cancellationToken,
            new TelegramDebugMessageContext("telegram.voice.transcription", traceId)).ConfigureAwait(false);

        string transcript;
        try
        {
            Task<string> transcriptionTask = _audioTranscriptionService.TranscribeAsync(message.AudioFilePath, cancellationToken);
            int progressFrame = 0;
            while (!transcriptionTask.IsCompleted)
            {
                Task completedTask = await Task.WhenAny(
                    transcriptionTask,
                    Task.Delay(TimeSpan.FromSeconds(2), cancellationToken)).ConfigureAwait(false);
                if (ReferenceEquals(completedTask, transcriptionTask))
                {
                    break;
                }

                progressFrame++;
                if (progressMessageId is int liveMessageId)
                {
                    await sender.TryEditTextMessageAsync(
                        message.ConversationScope,
                        liveMessageId,
                        BuildTranscriptionProgressText(progressFrame),
                        null,
                        cancellationToken,
                        new TelegramDebugMessageContext("telegram.voice.transcription", traceId)).ConfigureAwait(false);
                }
            }

            transcript = await transcriptionTask.ConfigureAwait(false);
            await _traceStore.RecordAsync(
                new TelegramDebugTraceEvent(
                    traceId,
                    DateTimeOffset.UtcNow,
                    "telegram.voice.transcription.completed",
                    ChatId: message.ChatId,
                    MessageThreadId: message.MessageThreadId,
                    SourceMessageId: message.SourceMessageId,
                    UserId: message.UserId,
                    Direction: "inbound",
                    TextLength: transcript.Length,
                    TextBody: transcript),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await _traceStore.RecordAsync(
                new TelegramDebugTraceEvent(
                    traceId,
                    DateTimeOffset.UtcNow,
                    "telegram.voice.transcription.failed",
                    ChatId: message.ChatId,
                    MessageThreadId: message.MessageThreadId,
                    SourceMessageId: message.SourceMessageId,
                    UserId: message.UserId,
                    Direction: "inbound",
                    Error: exception.Message),
                cancellationToken).ConfigureAwait(false);
            _logger.LogError(exception, "Audio transcription failed for Telegram user {UserId} in chat {ChatId}.", message.UserId, message.ChatId);
            bool editedFailure = progressMessageId is int failedMessageId
                && await sender.TryEditTextMessageAsync(
                    message.ConversationScope,
                    failedMessageId,
                    $"🎙️ Audio transcription failed: {exception.Message}",
                    null,
                    cancellationToken,
                    new TelegramDebugMessageContext("telegram.voice.transcription", traceId)).ConfigureAwait(false);
            if (!editedFailure)
            {
                await ReplyAsync(sender, message, $"Audio transcription failed: {exception.Message}", null, cancellationToken).ConfigureAwait(false);
            }

            return;
        }
        finally
        {
            TryDeleteAudioFile(message.AudioFilePath);
        }

        if (string.IsNullOrWhiteSpace(transcript))
        {
            bool editedEmpty = progressMessageId is int emptyMessageId
                && await sender.TryEditTextMessageAsync(
                    message.ConversationScope,
                    emptyMessageId,
                    "🎙️ I couldn't transcribe that audio.",
                    null,
                    cancellationToken,
                    new TelegramDebugMessageContext("telegram.voice.transcription", traceId)).ConfigureAwait(false);
            if (!editedEmpty)
            {
                await ReplyAsync(sender, message, "I couldn't transcribe that audio.", null, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (initialSessionId != await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false))
        {
            await ReplyAsync(sender, message.ConversationScope, "Session changed during transcription. Nothing was sent. Please resend the voice note in the intended session.",
                null, cancellationToken, includeNavigationButtons: false, editMessageId: progressMessageId).ConfigureAwait(false);
            return;
        }

        TelegramInboundMessage transcriptMessage = message with
        {
            Text = transcript,
            AudioFilePath = null,
            Attachments = null,
            TraceId = traceId,
        };
        if (await RoutePlanReplyAsync(transcriptMessage, transcript, sender, cancellationToken, voice: true, progressMessageId).ConfigureAwait(false))
        {
            return;
        }

        if (await TryCaptureInputBundleAsync(transcriptMessage, transcript, hasMedia: true, "voice transcript", sender, cancellationToken, progressMessageId, initialSessionId).ConfigureAwait(false))
        {
            return;
        }

        bool editedCompleted = progressMessageId is int completedMessageId
            && await sender.TryEditTextMessageAsync(
                message.ConversationScope,
                completedMessageId,
                "🎙️ Transcription complete.",
                null,
                cancellationToken,
                new TelegramDebugMessageContext("telegram.voice.transcription", traceId)).ConfigureAwait(false);
        if (!editedCompleted)
        {
            await ReplyAsync(sender, message, "Here's what I transcribed:", null, cancellationToken).ConfigureAwait(false);
        }

        if (!editedCompleted)
        {
            await ReplyAsync(sender, message, transcript, null, cancellationToken).ConfigureAwait(false);
        }

        await SendToActiveSessionAsync(transcriptMessage, transcript, sender, cancellationToken).ConfigureAwait(false);
    }

    private static string BuildTranscriptionProgressText(int frame)
    {
        string indicator = (frame % 3) switch
        {
            0 => "·",
            1 => "··",
            _ => "···",
        };
        return $"🎙️ Transcribing voice message {indicator}";
    }

    private async Task<bool> RoutePlanReplyAsync(TelegramInboundMessage message, string text,
        ITelegramBotMessageSender sender, CancellationToken cancellationToken, bool voice = false, int? progressId = null)
    {
        var scope = message.ConversationScope;
        var question = _planInputCoordinator.GetQuestion(scope);
        if (question is null || question.ThreadId != await _stateStore.GetActiveSessionIdAsync(scope, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var draft = await _inputBundleStore.TryGetOpenBundleAsync(scope, message.UserId, cancellationToken).ConfigureAwait(false);
        if (!voice && draft is null)
        {
            await _planInputCoordinator.TryAnswerPendingAsync(scope, text, cancellationToken, question).ConfigureAwait(false);
            return true;
        }

        if (draft is not null && draft.SessionId == question.ThreadId)
        {
            draft = await HoldDraftAsync(draft, true, cancellationToken).ConfigureAwait(false);
            if (draft is not null)
            {
                await PublishInputBundleCardAsync(draft, await BuildInputBundleCardContextAsync(draft, cancellationToken).ConfigureAwait(false),
                    sender, cancellationToken).ConfigureAwait(false);
            }
        }

        string token = Guid.NewGuid().ToString("N");
        question.Reviews[(scope, message.UserId)] = new(token, text, draft?.Id, message.SourceMessageId);
        List<TelegramReplyButton> row = [new("Answer question", $"panswer:{token}")];
        if (draft is not null)
        {
            row.Add(new("Add to draft", $"pdraft:{token}"));
        }

        string preview = text.Length <= 600 ? text : text[..600] + "…";
        await ReplyAsync(sender, scope, $"Use this as your Plan answer?\n\n{preview}",
            [row, [new("Discard", $"pdiscard:{token}")]], cancellationToken, includeNavigationButtons: false, editMessageId: progressId).ConfigureAwait(false);
        return true;
    }

    private async Task HandleReviewedAnswerAsync(TelegramInboundCallback callback, string action, string token,
        ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        var scope = callback.ConversationScope;
        var key = (scope, callback.UserId);
        var question = _planInputCoordinator.GetQuestion(scope);
        if (question is null || !question.Reviews.TryGetValue(key, out var reply) || reply.Token != token
            || question.ThreadId != await _stateStore.GetActiveSessionIdAsync(scope, cancellationToken).ConfigureAwait(false)
            || !question.Reviews.TryRemove(new KeyValuePair<(TelegramConversationScope, long), TelegramPlanReply>(key, reply)))
        {
            await sender.AnswerCallbackQueryAsync(callback.Id, "This answer is no longer pending here.", cancellationToken).ConfigureAwait(false);
            return;
        }

        await sender.AnswerCallbackQueryAsync(callback.Id, null, cancellationToken).ConfigureAwait(false);
        string result = "Reply discarded.";
        if (action == "panswer")
        {
            result = await _planInputCoordinator.TryAnswerPendingAsync(scope, reply.Text, cancellationToken, question).ConfigureAwait(false)
                ? "Reply submitted for review." : "That question is no longer pending.";
        }
        else if (action == "pdraft" && reply.DraftId is { } id)
        {
            var draft = await _stateStore.WithSelectedSessionAsync(scope, question.ThreadId,
                () => _inputBundleStore.TryAppendAsync(id, callback.UserId, scope, reply.Text, null,
                    reply.SourceId is int sourceId ? [sourceId] : [], cancellationToken), cancellationToken).ConfigureAwait(false);
            result = draft is null ? "Draft no longer available. Nothing was sent." : "Added to draft.";
            if (draft is not null)
            {
                await PublishInputBundleCardAsync(draft, await BuildInputBundleCardContextAsync(draft, cancellationToken).ConfigureAwait(false),
                    sender, cancellationToken).ConfigureAwait(false);
            }
        }

        await ReplyAsync(sender, scope, result, [], cancellationToken, includeNavigationButtons: false, editMessageId: callback.SourceMessageId).ConfigureAwait(false);
    }

    private async Task<TelegramInputBundle> AppendToSelectedSessionAsync(
        TelegramInputBundleAppendRequest request, CancellationToken cancellationToken)
    {
        var draft = await _stateStore.WithSelectedSessionAsync(request.ConversationScope, request.SessionId,
            async () => await _inputBundleStore.AppendAsync(request, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        if (draft is null)
        {
            TryDeleteAttachments(request.Attachments);
            throw new InvalidOperationException("The session changed. Please resend your message in the intended session.");
        }

        return draft;
    }

    private async Task<bool> TryCaptureInputBundleAsync(
        TelegramInboundMessage message,
        string? text,
        bool hasMedia,
        string textSource,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken,
        int? progressMessageId = null,
        string? voiceSessionId = null)
    {
        TelegramInputBundle? existing = await _inputBundleStore.TryGetOpenBundleAsync(message.ConversationScope, message.UserId, cancellationToken).ConfigureAwait(false);
        // Large pasted prompts often arrive as multiple Telegram messages; keep the first chunk in a bundle.
        bool shouldHoldLargePlainText = existing is null
            && !string.IsNullOrWhiteSpace(text)
            && text.Length >= _options.MaxTelegramMessageLength;
        if (existing is null
            && (_inputOptions.DefaultCaptureMode == TelegramInputCaptureMode.ImmediateText
                || (_inputOptions.DefaultCaptureMode == TelegramInputCaptureMode.Chat && !hasMedia))
            && !shouldHoldLargePlainText)
        {
            return false;
        }

        CodexSessionSummary session = await ResolveOrCreateChatSessionAsync(message, cancellationToken).ConfigureAwait(false);
        TelegramOutboundQueueStatus outboundStatus = await _outboundQueue.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        string? targetTurn = session.IsRemote ? null : _turnCoordinator.GetActiveTurnId(session.Id);
        bool hasSteerableTurn = targetTurn is not null;
        bool shouldQueueForLater = IsLive(session.Status)
            || HasPendingOutboundForConversation(outboundStatus, message.ConversationScope);
        bool hasInFlightWork = hasSteerableTurn || shouldQueueForLater;

        if (voiceSessionId is not null && voiceSessionId != session.Id)
        {
            throw new InvalidOperationException("The session changed during transcription. Please resend your voice note.");
        }

        bool shouldCapture = existing is not null
            || (_inputOptions.DefaultCaptureMode == TelegramInputCaptureMode.Chat && hasMedia)
            || _inputOptions.DefaultCaptureMode == TelegramInputCaptureMode.BundleAlways
            || (_inputOptions.DefaultCaptureMode == TelegramInputCaptureMode.BundleWhenActiveOrMedia && (hasInFlightWork || hasMedia))
            || shouldHoldLargePlainText;
        if (!shouldCapture)
        {
            return false;
        }

        IReadOnlyList<TelegramAttachmentDescriptor>? durableAttachments = await _attachmentStore.PersistAsync(
            message.Attachments,
            deleteSource: true,
            cancellationToken).ConfigureAwait(false);
        string traceId = existing?.TraceId ?? message.TraceId ?? _traceStore.CreateTraceId();
        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                "telegram.input.captured",
                SessionId: session.Id,
                ChatId: message.ChatId,
                MessageThreadId: message.MessageThreadId,
                SourceMessageId: message.SourceMessageId,
                UserId: message.UserId,
                Direction: "inbound",
                TextLength: text?.Length ?? 0,
                AttachmentCount: durableAttachments?.Count ?? 0,
                Metadata: BuildInputTraceMetadata(textSource, durableAttachments),
                TextBody: BuildCodexInputText(message, text)),
            cancellationToken).ConfigureAwait(false);

        TelegramInputBundle bundle = await AppendToSelectedSessionAsync(
            new TelegramInputBundleAppendRequest(
                message.ConversationScope,
                message.UserId,
                session.Id,
                session.Name,
                hasSteerableTurn
                    ? TelegramInputBundleIntent.SteerCurrentTurn
                    : shouldQueueForLater ? TelegramInputBundleIntent.QueueNext : TelegramInputBundleIntent.SendNow,
                BuildCodexInputText(message, text),
                textSource,
                durableAttachments,
                message.SourceMessageId,
                traceId,
                message.SourceMessageIds,
                progressMessageId,
                targetTurn),
            cancellationToken).ConfigureAwait(false);
        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                "telegram.bundle.updated",
                SessionId: session.Id,
                ChatId: message.ChatId,
                MessageThreadId: message.MessageThreadId,
                UserId: message.UserId,
                BundleId: bundle.Id,
                TextLength: bundle.CombinedText.Length,
                AttachmentCount: bundle.Attachments.Count,
                Metadata: new Dictionary<string, string>
                {
                    ["intent"] = bundle.Intent.ToString(),
                    ["sourceCount"] = bundle.SourceMessageIds.Count.ToString(CultureInfo.InvariantCulture),
                },
                TextBody: bundle.CombinedText),
            cancellationToken).ConfigureAwait(false);

        if (progressMessageId.HasValue && bundle.StatusMessageId != progressMessageId)
        {
            await sender.TryEditTextMessageAsync(message.ConversationScope, progressMessageId.Value,
                "Transcript added to the open draft.", null, cancellationToken).ConfigureAwait(false);
        }

        await PublishInputBundleCardAsync(
            bundle,
            new TelegramInputBundleCardContext(
                hasSteerableTurn,
                shouldQueueForLater,
                _inputOptions.AllowAttachmentSteering),
            sender,
            cancellationToken).ConfigureAwait(false);
        _followRegistry.FollowThread(message.ConversationScope, session.Id);
        return true;
    }

    internal async Task<bool> ProcessDueInputBundleAsync(
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        int autoDispatchAfterSeconds = _inputOptions.AutoDispatchAfterSeconds;
        if (autoDispatchAfterSeconds <= 0)
        {
            return false;
        }

        await _inputBundleStore.ExpireAsync(cancellationToken).ConfigureAwait(false);
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddSeconds(-autoDispatchAfterSeconds);
        TelegramInputBundle? bundle = (await _inputBundleStore.ListAsync(null, cancellationToken).ConfigureAwait(false))
            .Where(candidate => candidate.Status == TelegramInputBundleStatus.Capturing
                && !candidate.IsHeld
                && candidate.HasContent
                && candidate.UpdatedAt <= cutoff)
            .OrderBy(candidate => candidate.UpdatedAt)
            .ThenBy(candidate => candidate.Id, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (bundle is null)
        {
            return false;
        }

        await AutoDispatchInputBundleAsync(bundle, sender, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task AutoDispatchInputBundleAsync(
        TelegramInputBundle bundle,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramInboundMessage message = MessageFromBundle(CreateSyntheticBundleMessage(bundle), bundle);
        CodexSessionSummary? session = await TryResolveBundleSessionAsync(message, bundle, sender, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        TelegramOutboundQueueStatus outboundStatus = await _outboundQueue.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        bool shouldQueue = _turnCoordinator.HasActiveTurnForThread(session.Id)
            || IsLive(session.Status)
            || HasPendingOutboundForConversation(outboundStatus, bundle.ConversationScope);
        TelegramInputBundleIntent intent = shouldQueue
            ? TelegramInputBundleIntent.QueueNext
            : TelegramInputBundleIntent.SendNow;

        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                bundle.TraceId,
                DateTimeOffset.UtcNow,
                "telegram.bundle.auto_dispatch.start",
                SessionId: session.Id,
                ChatId: bundle.ConversationScope.ChatId,
                MessageThreadId: bundle.ConversationScope.MessageThreadId,
                UserId: bundle.UserId,
                BundleId: bundle.Id,
                Direction: "telegram",
                Status: intent.ToString(),
                TextLength: bundle.CombinedText.Length,
                AttachmentCount: bundle.Attachments.Count),
            cancellationToken).ConfigureAwait(false);

        TelegramInputBundle? updatedBundle = await TrySetBundleIntentForDispatchAsync(message, bundle, intent, sender, cancellationToken, automatic: true).ConfigureAwait(false);
        if (updatedBundle is null)
        {
            return;
        }

        bundle = updatedBundle;
        TelegramInputBundle? prepared = await TryPrepareBundleForDispatchAsync(
            message,
            bundle,
            shouldQueue ? "auto-queued" : "auto-sent",
            sender,
            cancellationToken).ConfigureAwait(false);
        if (prepared is null)
        {
            return;
        }

        try
        {
            if (shouldQueue)
            {
                await QueuePromptAsync(MessageFromBundle(message, prepared), session, prepared.CombinedText, sender, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await SendOrQueueAsync(
                    MessageFromBundle(message, prepared),
                    session,
                    prepared.CombinedText,
                    sender,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await HandleBundleDispatchFailureAsync(
                message,
                prepared,
                shouldQueue ? "auto-queued" : "auto-sent",
                exception,
                sender,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (shouldQueue)
        {
            // QueuePromptAsync already finalized the draft and published its editable receipt.
            return;
        }

        TelegramInputBundle? completed = await _inputBundleStore.TryCompleteBundleAsync(
            prepared.Id,
            prepared.UserId,
            prepared.ConversationScope,
            intent,
            TelegramInputBundleStatus.Sent,
            deleteAttachments: false,
            cancellationToken).ConfigureAwait(false);
        if (completed is not null)
        {
            await PublishInputBundleCardAsync(
                completed,
                await BuildInputBundleCardContextAsync(completed, cancellationToken).ConfigureAwait(false),
                sender,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static TelegramInboundMessage CreateSyntheticBundleMessage(TelegramInputBundle bundle)
        => new(
            bundle.UserId,
            bundle.ConversationScope.ChatId,
            "private",
            bundle.CombinedText,
            bundle.ConversationScope.MessageThreadId,
            Attachments: bundle.Attachments.ToArray(),
            TraceId: bundle.TraceId,
            SourceMessageIds: bundle.SourceMessageIds.ToArray());

    private async Task PublishInputBundleCardAsync(
        TelegramInputBundle bundle,
        TelegramInputBundleCardContext context,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramInputBundleCard card = _inputBundleCardRenderer.Render(bundle, context);
        TelegramDebugMessageContext debugContext = CreateDebugContext("input-bundle", bundle.SessionId, kind: bundle.Intent.ToString(), messageId: bundle.Id, traceId: bundle.TraceId);
        if (bundle.StatusCardMessageId.HasValue)
        {
            int previousMessageId = bundle.StatusCardMessageId.Value;
            int? currentMessageId = await sender.EditTextMessageOrSendReplacementAsync(
                bundle.ConversationScope,
                previousMessageId,
                card.Text,
                card.Buttons,
                cancellationToken,
                debugContext).ConfigureAwait(false);
            if (currentMessageId.HasValue && currentMessageId.Value != previousMessageId)
            {
                await _inputBundleStore.TrySetStatusCardMessageIdAsync(
                    bundle.Id,
                    bundle.UserId,
                    bundle.ConversationScope,
                    currentMessageId.Value,
                    cancellationToken).ConfigureAwait(false);
                await _traceStore.RecordAsync(
                    new TelegramDebugTraceEvent(
                        bundle.TraceId,
                        DateTimeOffset.UtcNow,
                        "telegram.card.edit_replaced",
                        SessionId: bundle.SessionId,
                        ChatId: bundle.ConversationScope.ChatId,
                        MessageThreadId: bundle.ConversationScope.MessageThreadId,
                        UserId: bundle.UserId,
                        BundleId: bundle.Id,
                        Direction: "telegram",
                        Metadata: new Dictionary<string, string>
                        {
                            ["card"] = "input-bundle",
                            ["previousMessageId"] = previousMessageId.ToString(CultureInfo.InvariantCulture),
                            ["replacementMessageId"] = currentMessageId.Value.ToString(CultureInfo.InvariantCulture),
                        }),
                    cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        int? statusMessageId = await sender.SendTextMessageAndGetIdAsync(
            bundle.ConversationScope,
            card.Text,
            card.Buttons,
            cancellationToken,
            debugContext).ConfigureAwait(false);
        if (statusMessageId.HasValue)
        {
            await _inputBundleStore.TrySetStatusCardMessageIdAsync(
                bundle.Id,
                bundle.UserId,
                bundle.ConversationScope,
                statusMessageId.Value,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<TelegramInputBundleCardContext> BuildInputBundleCardContextAsync(
        TelegramInputBundle bundle,
        CancellationToken cancellationToken)
    {
        CodexSessionSummary? session = string.IsNullOrWhiteSpace(bundle.SessionId)
            ? null
            : await _sessionManager.GetSessionAsync(bundle.SessionId, cancellationToken).ConfigureAwait(false);
        TelegramOutboundQueueStatus outboundStatus = await _outboundQueue.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        bool hasSteerableTurn = bundle.ApplyToTurnId is { } target && target == _turnCoordinator.GetActiveTurnId(bundle.SessionId);
        bool shouldQueueForLater = _turnCoordinator.HasActiveTurnForThread(bundle.SessionId)
            || (session is not null && IsLive(session.Status))
            || HasPendingOutboundForConversation(outboundStatus, bundle.ConversationScope);
        return new TelegramInputBundleCardContext(
            hasSteerableTurn,
            shouldQueueForLater,
            _inputOptions.AllowAttachmentSteering);
    }

    private static IReadOnlyDictionary<string, string>? BuildInputTraceMetadata(
        string textSource,
        IReadOnlyList<TelegramAttachmentDescriptor>? attachments)
    {
        Dictionary<string, string> metadata = new(StringComparer.Ordinal)
        {
            ["source"] = textSource,
        };

        if (attachments is { Count: > 0 })
        {
            metadata["attachmentTypes"] = string.Join(
                ",",
                attachments.Select(attachment => attachment.IsImage ? "image" : attachment.ContentType ?? "file"));
            metadata["attachmentNames"] = string.Join(",", attachments.Select(attachment => attachment.FileName));
        }

        return metadata;
    }

    private static IReadOnlyDictionary<string, string>? BuildCodexRequestTraceMetadata(
        IReadOnlyList<TelegramAttachmentDescriptor>? attachments)
    {
        if (attachments is not { Count: > 0 })
        {
            return null;
        }

        Dictionary<string, string> metadata = new(StringComparer.Ordinal)
        {
            ["inputItemTypes"] = "text," + string.Join(
                ",",
                attachments.Select(attachment => attachment.IsImage ? "local_image" : "mention")),
            ["attachmentPaths"] = string.Join(",", attachments.Select(attachment => attachment.FilePath)),
        };

        return metadata;
    }

    private async Task<bool> SendOrQueueAsync(
        TelegramInboundMessage message,
        CodexSessionSummary session,
        string? text,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken,
        bool allowUnreadableThreadRecovery = true,
        bool planMode = false)
    {
        string trimmed = text?.Trim() ?? string.Empty;
        string traceId = message.TraceId ?? _traceStore.CreateTraceId();
        message = message with { TraceId = traceId };
        CodexSupervisionCommandStart supervision = await _supervisionLedger.StartCommandAsync(
            message.CommandId,
            session.Id,
            session.Name,
            message.ConversationScope,
            message.UserId,
            planMode ? "plan" : "prompt",
            cancellationToken).ConfigureAwait(false);
        if (!supervision.Accepted && supervision.Run is not null)
        {
            _logger.LogDebug(
                "Ignoring duplicate supervision command {CommandId} for task {TaskId} and run {RunId}.",
                supervision.CommandId,
                supervision.Run.TaskId,
                supervision.Run.RunId);
            return true;
        }

        message = message with { CommandId = supervision.CommandId };

        string? supervisionRunId = supervision.Run?.RunId;
        await _stateStore.TrackSessionAsync(session.Id, cancellationToken).ConfigureAwait(false);

        if (_turnCoordinator.HasActiveTurnForThread(session.Id))
        {
            _logger.LogDebug(
                "Telegram message for chat {ChatId} topic {MessageThreadId} is being queued because session {SessionId} already has an active turn.",
                message.ChatId,
                message.MessageThreadId,
                session.Id);
            await SetSupervisionStateAsync(supervisionRunId, CodexSupervisionRunState.Queued, session.Id, null, "active_turn", cancellationToken).ConfigureAwait(false);
            await QueuePromptAsync(message, session, trimmed, sender, cancellationToken, planMode, supervisionRunId).ConfigureAwait(false);
            return true;
        }

        if (IsLive(session.Status))
        {
            _logger.LogDebug(
                "Telegram message for chat {ChatId} topic {MessageThreadId} is being queued because session {SessionId} is reported as {SessionStatus}.",
                message.ChatId,
                message.MessageThreadId,
                session.Id,
                session.Status);
            await SetSupervisionStateAsync(supervisionRunId, CodexSupervisionRunState.Queued, session.Id, null, "session_active", cancellationToken).ConfigureAwait(false);
            await QueuePromptAsync(message, session, trimmed, sender, cancellationToken, planMode, supervisionRunId).ConfigureAwait(false);
            return true;
        }

        TelegramOutboundQueueStatus outboundStatus = await _outboundQueue.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (HasPendingOutboundForConversation(outboundStatus, message.ConversationScope))
        {
            _logger.LogDebug(
                "Telegram message for chat {ChatId} topic {MessageThreadId} is being queued because prior output for that conversation is still pending.",
                message.ChatId,
                message.MessageThreadId);
            await SetSupervisionStateAsync(supervisionRunId, CodexSupervisionRunState.Queued, session.Id, null, "telegram_output_pending", cancellationToken).ConfigureAwait(false);
            await QueuePromptAsync(message, session, trimmed, sender, cancellationToken, planMode, supervisionRunId).ConfigureAwait(false);
            return true;
        }

        _followRegistry.FollowThread(message.ConversationScope, session.Id);
        IDisposable? typingRegistration = _typingIndicatorRegistry.Track(message.ConversationScope);
        try
        {
            await sender.SendTypingActionAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
            _logger.LogDebug(
                "Sending Telegram message from chat {ChatId} topic {MessageThreadId} to session {SessionId}; text length {TextLength}; attachments {AttachmentCount}.",
                message.ChatId,
                message.MessageThreadId,
                session.Id,
                trimmed.Length,
                message.Attachments?.Count ?? 0);
            await _traceStore.RecordAsync(
                new TelegramDebugTraceEvent(
                    traceId,
                    DateTimeOffset.UtcNow,
                    planMode ? "codex.plan.start" : "codex.send.start",
                    SessionId: session.Id,
                    ChatId: message.ChatId,
                    MessageThreadId: message.MessageThreadId,
                    SourceMessageId: message.SourceMessageId,
                    UserId: message.UserId,
                    Direction: "codex",
                    TextLength: trimmed.Length,
                    AttachmentCount: message.Attachments?.Count ?? 0,
                    InputItemCount: message.Attachments is { Count: > 0 }
                        ? TelegramAttachmentInputBuilder.BuildInputItems(trimmed, message.Attachments).Count
                        : 1,
                    Metadata: BuildCodexRequestTraceMetadata(message.Attachments),
                    TextBody: trimmed),
                cancellationToken).ConfigureAwait(false);
            Task<CodexThreadExecutionVm> sendTask = StartSessionSendAsync(message, session, trimmed, planMode, cancellationToken);
            Task timeoutTask = Task.Delay(TelegramSendStartTimeout, cancellationToken);
            Task completedTask = await Task.WhenAny(sendTask, timeoutTask).ConfigureAwait(false);
            if (!ReferenceEquals(completedTask, sendTask))
            {
                _ = ObserveSlowTelegramSendAsync(sendTask, message, session, trimmed, sender, typingRegistration, planMode, supervisionRunId);
                typingRegistration = null;
                await _turnOutputRelay.RepostLiveCardAsync(
                    session.Id,
                    message.ConversationScope,
                    planMode ? "Waiting for Plan mode events." : "Waiting for Codex events.",
                    CancellationToken.None).ConfigureAwait(false);
                await ReplyAsync(
                    sender,
                    message.ConversationScope,
                    planMode
                        ? $"Starting Plan mode turn for {session.Name}. This is taking longer than usual, but live updates will stream here when Codex begins."
                        : $"Starting turn for {session.Name}. This is taking longer than usual, but live updates will stream here when Codex begins.",
                    BuildSessionButtons([session], includeUse: false),
                    cancellationToken).ConfigureAwait(false);
                return true;
            }

            CodexThreadExecutionVm execution = await sendTask.ConfigureAwait(false);
            await SetSupervisionStateAsync(supervisionRunId, CodexSupervisionRunState.Running, execution.ThreadId, execution.TurnId, null, cancellationToken).ConfigureAwait(false);
            _followRegistry.FollowThread(message.ConversationScope, execution.ThreadId);
            await _traceStore.BindTurnAsync(traceId, execution.ThreadId, execution.TurnId, cancellationToken).ConfigureAwait(false);
            RegisterTurnReactionTarget(message, execution);
            _logger.LogDebug(
                "Telegram message from chat {ChatId} topic {MessageThreadId} started turn {TurnId} on session {SessionId}.",
                message.ChatId,
                message.MessageThreadId,
                execution.TurnId,
                execution.ThreadId);
            // Local attachment files have already been transferred to the worker for remote
            // tasks. The caller can therefore clean up its coordinator-side copies.
            return message.Attachments is { Count: > 0 } && !session.IsRemote;
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("already active", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug(
                exception,
                "Telegram message for chat {ChatId} topic {MessageThreadId} raced with an active turn for session {SessionId}; queueing.",
                message.ChatId,
                message.MessageThreadId,
                session.Id);
            await SetSupervisionStateAsync(supervisionRunId, CodexSupervisionRunState.Queued, session.Id, null, "active_turn", cancellationToken).ConfigureAwait(false);
            await QueuePromptAsync(message, session, trimmed, sender, cancellationToken, planMode, supervisionRunId).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (allowUnreadableThreadRecovery && IsUnreadableCodexThreadException(exception))
        {
            await SetSupervisionStateAsync(supervisionRunId, CodexSupervisionRunState.Unknown, session.Id, null, "external_outcome_unknown", CancellationToken.None).ConfigureAwait(false);
            await RecordRecoveryActionAsync(
                supervisionRunId,
                "replace_unreadable_thread",
                CodexSupervisionRecoveryState.Requested,
                "external_outcome_unknown").ConfigureAwait(false);
            try
            {
                bool recovered = await RecoverUnreadableSessionAndRetryAsync(
                    message,
                    session,
                    trimmed,
                    exception,
                    sender,
                    cancellationToken,
                    planMode).ConfigureAwait(false);
                await RecordRecoveryActionAsync(
                    supervisionRunId,
                    "replace_unreadable_thread",
                    CodexSupervisionRecoveryState.Applied,
                    "child_command_created").ConfigureAwait(false);
                return recovered;
            }
            catch
            {
                await RecordRecoveryActionAsync(
                    supervisionRunId,
                    "replace_unreadable_thread",
                    CodexSupervisionRecoveryState.Unknown,
                    "recovery_outcome_unknown").ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            await SetSupervisionStateAsync(supervisionRunId, CodexSupervisionRunState.Unknown, session.Id, null, "external_outcome_unknown", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            typingRegistration?.Dispose();
        }
    }

    private async Task<bool> RecoverUnreadableSessionAndRetryAsync(
        TelegramInboundMessage message,
        CodexSessionSummary staleSession,
        string text,
        Exception exception,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken,
        bool planMode)
    {
        _logger.LogWarning(
            exception,
            "Selected Codex session {SessionId} for chat {ChatId} topic {MessageThreadId} could not be resumed because its local thread store is unreadable. Clearing the conversation selection and creating a replacement session.",
            staleSession.Id,
            message.ChatId,
            message.MessageThreadId);

        await _stateStore.ClearActiveSessionAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        string? workingDirectory = IsRepositoryMode
            ? _configuredRepositoryPath
            : await ResolvePreferredWorkingDirectoryAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        CodexSessionSummary replacement = await _sessionManager.CreateSessionAsync(
            new CreateCodexSessionRequest(BuildDefaultSessionNameForWorkingDirectory(workingDirectory), workingDirectory),
            cancellationToken).ConfigureAwait(false);
        await _stateStore.SetActiveSessionIdAsync(message.ConversationScope, replacement.Id, cancellationToken).ConfigureAwait(false);
        _followRegistry.FollowThread(message.ConversationScope, replacement.Id);

        await ReplyAsync(
            sender,
            message.ConversationScope,
            $"The selected Codex session {GetShortSessionId(staleSession.Id)} could not be resumed because its local transcript was empty or unreadable. I started a fresh session and will send this message there.",
            BuildSessionButtons([replacement], includeUse: false),
            cancellationToken).ConfigureAwait(false);

        // The replacement is a deliberate child dispatch. Keep it distinct from the
        // original command so an uncertain external outcome is never silently replayed
        // under the same command identity.
        string recoveryCommandId = string.IsNullOrWhiteSpace(message.CommandId)
            ? $"command:recovery:{Guid.NewGuid():N}"
            : $"{message.CommandId}:recovery:{Guid.NewGuid():N}";
        return await SendOrQueueAsync(
            message with { CommandId = recoveryCommandId },
            replacement,
            text,
            sender,
            cancellationToken,
            allowUnreadableThreadRecovery: false,
            planMode: planMode).ConfigureAwait(false);
    }

    private async Task<CodexThreadExecutionVm> StartSessionSendAsync(
        TelegramInboundMessage message,
        CodexSessionSummary session,
        string text,
        bool planMode,
        CancellationToken cancellationToken)
    {
        CodexSupervisionTaskSnapshot? task = await _supervisionLedger.GetTaskForSessionAsync(
            message.UserId,
            session.Id,
            cancellationToken).ConfigureAwait(false);
        if (task?.WorkerId is not null && _workerRegistry is not null)
        {
            CodexWorkerSnapshot localWorker = await _workerRegistry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(task.WorkerId, localWorker.WorkerId, StringComparison.Ordinal))
            {
                if (_remoteSessionRelay is null)
                {
                    throw new InvalidOperationException("Remote task relay is not configured.");
                }

                return await _remoteSessionRelay.SendAsync(
                    task,
                    message.UserId,
                    message.ChatId,
                    message.MessageThreadId,
                    message.CommandId ?? $"command:remote:{Guid.NewGuid():N}",
                    text,
                    planMode,
                    cancellationToken,
                    message.Attachments).ConfigureAwait(false);
            }
        }

        return message.Attachments is { Count: > 0 }
            ? await _sessionManager.SendAsync(
                session.Id,
                TelegramAttachmentInputBuilder.BuildInputItems(text, message.Attachments),
                cancellationToken).ConfigureAwait(false)
            : planMode
                ? await _sessionManager.SendPlanAsync(session.Id, text, cancellationToken).ConfigureAwait(false)
                : await _sessionManager.SendAsync(session.Id, text, cancellationToken).ConfigureAwait(false);
    }

    private void RegisterTurnReactionTarget(TelegramInboundMessage message, CodexThreadExecutionVm execution)
    {
        if (!message.SourceMessageId.HasValue)
        {
            return;
        }

        _turnReactionRegistry.Register(
            execution.ThreadId,
            execution.TurnId,
            message.ConversationScope,
            message.SourceMessageId.Value);
    }

    private async Task ObserveSlowTelegramSendAsync(
        Task<CodexThreadExecutionVm> sendTask,
        TelegramInboundMessage message,
        CodexSessionSummary session,
        string text,
        ITelegramBotMessageSender sender,
        IDisposable typingRegistration,
        bool planMode,
        string? supervisionRunId)
    {
        try
        {
            CodexThreadExecutionVm execution = await sendTask.ConfigureAwait(false);
            await SetSupervisionStateAsync(supervisionRunId, CodexSupervisionRunState.Running, execution.ThreadId, execution.TurnId, null, CancellationToken.None).ConfigureAwait(false);
            _followRegistry.FollowThread(message.ConversationScope, execution.ThreadId);
            if (!string.IsNullOrWhiteSpace(message.TraceId))
            {
                await _traceStore.BindTurnAsync(message.TraceId, execution.ThreadId, execution.TurnId, CancellationToken.None).ConfigureAwait(false);
            }

            RegisterTurnReactionTarget(message, execution);
            _logger.LogDebug(
                "Slow Telegram message from chat {ChatId} topic {MessageThreadId} eventually started turn {TurnId} on session {SessionId}.",
                message.ChatId,
                message.MessageThreadId,
                execution.TurnId,
                execution.ThreadId);
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("already active", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug(
                exception,
                "Slow Telegram message for chat {ChatId} topic {MessageThreadId} eventually raced with an active turn for session {SessionId}; queueing.",
                message.ChatId,
                message.MessageThreadId,
                session.Id);
            await SetSupervisionStateAsync(supervisionRunId, CodexSupervisionRunState.Queued, session.Id, null, "active_turn", CancellationToken.None).ConfigureAwait(false);
            await QueuePromptAsync(message, session, text, sender, CancellationToken.None, planMode, supervisionRunId).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await SetSupervisionStateAsync(supervisionRunId, CodexSupervisionRunState.Unknown, session.Id, null, "external_outcome_unknown", CancellationToken.None).ConfigureAwait(false);
            _logger.LogError(
                exception,
                "Slow Telegram message for chat {ChatId} topic {MessageThreadId} failed to start session {SessionId}.",
                message.ChatId,
                message.MessageThreadId,
                session.Id);
            TryDeleteAttachments(message.Attachments);
            await ReactToSourceMessageAsync(sender, message, TelegramMessageReactionKind.Failed, CancellationToken.None).ConfigureAwait(false);
            await ReplyAsync(
                sender,
                message.ConversationScope,
                $"Message for {session.Name} failed to start: {exception.Message}",
                BuildSessionButtons([session], includeUse: false),
                CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            typingRegistration.Dispose();
        }
    }

    private async Task QueuePromptAsync(
        TelegramInboundMessage message,
        CodexSessionSummary session,
        string text,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken,
        bool planMode = false,
        string? supervisionRunId = null)
    {
        await _stateStore.TrackSessionAsync(session.Id, cancellationToken).ConfigureAwait(false);
        string traceId = message.TraceId ?? _traceStore.CreateTraceId();
        string promptId = Guid.NewGuid().ToString("n");
        IReadOnlyList<TelegramAttachmentDescriptor>? durableAttachments = await _attachmentStore.PersistAsync(
            message.Attachments,
            deleteSource: true,
            cancellationToken).ConfigureAwait(false);
        TelegramQueuedPrompt prompt = new(
                promptId,
                message.UserId,
                message.ChatId,
                session.Id,
                session.Name,
                text,
                DateTimeOffset.UtcNow,
                message.MessageThreadId,
                durableAttachments?.ToArray(),
                planMode,
                traceId,
                message.CommandId,
                supervisionRunId)
        {
            ApplyToTurnId = planMode || session.IsRemote || (durableAttachments is { Count: > 0 } && !_inputOptions.AllowAttachmentSteering)
                ? null : _turnCoordinator.GetActiveTurnId(session.Id),
        };
        await _stateStore.EnqueueQueuedPromptAsync(prompt, cancellationToken).ConfigureAwait(false);
        if (message.Draft is { } submitted)
        {
            // A failed receipt edit must never make an already queued draft sendable again.
            await _inputBundleStore.TryCompleteBundleAsync(submitted.Id, submitted.UserId, submitted.ConversationScope,
                TelegramInputBundleIntent.QueueNext, TelegramInputBundleStatus.Queued, false, CancellationToken.None).ConfigureAwait(false);
        }

        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                "telegram.input.queued",
                SessionId: session.Id,
                ChatId: message.ChatId,
                MessageThreadId: message.MessageThreadId,
                SourceMessageId: message.SourceMessageId,
                UserId: message.UserId,
                Direction: "queued",
                Status: planMode ? "plan" : "prompt",
                TextLength: text.Length,
                AttachmentCount: durableAttachments?.Count ?? 0,
                OutboundQueueItemId: promptId,
                Metadata: BuildInputTraceMetadata("queued", durableAttachments),
                TextBody: text),
            cancellationToken).ConfigureAwait(false);

        _followRegistry.FollowThread(message.ConversationScope, session.Id);
        try
        {
            if (message.ReplyContextWasOperationalBotCard && message.Draft is null)
            {
                await ReactToSourceMessageAsync(sender, message, TelegramMessageReactionKind.Accepted, cancellationToken).ConfigureAwait(false);
                if (await _turnOutputRelay.RepostLiveCardAsync(session.Id, message.ConversationScope,
                    "Queued operator input.", cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }

            string acknowledgementText = planMode
                ? $"Queued Plan mode request for {session.Name}."
                : $"Queued for {session.Name}. I’ll do this next.";
            await ReplyAsync(sender, message.ConversationScope, acknowledgementText, BuildQueuedPromptButtons([prompt]),
                cancellationToken, includeNavigationButtons: false, editMessageId: message.Draft?.StatusMessageId).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not display the receipt for queued prompt {PromptId}.", promptId);
        }
    }

    private static bool HasPendingOutboundForConversation(TelegramOutboundQueueStatus status, TelegramConversationScope conversation)
        => status.Destinations.Any(destination =>
            destination.ChatId == conversation.ChatId
            && destination.MessageThreadId == conversation.MessageThreadId
            && (destination.PendingMessageCount > 0 || destination.PendingChunkCount > 0));

    private async Task SetSupervisionStateAsync(
        string? runId,
        CodexSupervisionRunState state,
        string? sessionId,
        string? turnId,
        string? outcomeCode,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            return;
        }

        try
        {
            await _supervisionLedger.UpdateRunAsync(
                runId,
                state,
                sessionId,
                turnId,
                outcomeCode,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to persist supervision state {State} for run {RunId}.", state, runId);
        }
    }

    private async Task RecordRecoveryActionAsync(
        string? runId,
        string actionKind,
        CodexSupervisionRecoveryState state,
        string? outcomeCode)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            return;
        }

        try
        {
            await _supervisionLedger.RecordRecoveryActionAsync(
                runId,
                actionKind,
                state,
                outcomeCode,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to persist recovery state {State} for run {RunId}.", state, runId);
        }
    }

    private async Task HandleTailAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        int lineCount = DefaultTailLineCount;
        string sessionArgument = string.Empty;
        string[] parts = SplitArguments(arguments, 2);
        if (parts.Length == 1 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCount))
        {
            lineCount = parsedCount;
        }
        else if (parts.Length > 0)
        {
            sessionArgument = parts[0];
            if (parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedCount))
            {
                lineCount = parsedCount;
            }
        }

        ResolvedSession resolved = string.IsNullOrWhiteSpace(sessionArgument)
            ? await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false)
            : await ResolveSessionAsync(message.ConversationScope, sessionArgument, cancellationToken).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        _followRegistry.FollowThread(message.ConversationScope, resolved.Session.Id);
        string tail = await _sessionManager.TailAsync(resolved.Session.Id, lineCount, cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, tail, BuildSessionButtons([resolved.Session]), cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleOutputAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string[] parts = SplitArguments(arguments, 2);
        string command = parts.FirstOrDefault() ?? "mode";
        if (command.Equals("mode", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length < 2)
            {
                await ReplyAsync(sender, message, FormatOutputModeStatus(), BuildOutputModeButtons(), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
                return;
            }

            if (parts[1].Equals("reset", StringComparison.OrdinalIgnoreCase)
                || parts[1].Equals("config", StringComparison.OrdinalIgnoreCase)
                || parts[1].Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                _outputModeState.ClearRuntimeMode();
                await ReplyAsync(sender, message, FormatOutputModeStatus("Output mode reset to configuration."), BuildOutputModeButtons(), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
                return;
            }

            if (!TryParseOutputMode(parts[1], out TelegramOutputPresentationMode mode))
            {
                await ReplyAsync(sender, message, "Usage: /output mode [compact|verbose|live|balanced|final|reset]", BuildOutputModeButtons(), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
                return;
            }

            _outputModeState.SetRuntimeMode(mode);
            await ReplyAsync(sender, message, FormatOutputModeStatus($"Output mode set to {mode}."), BuildOutputModeButtons(), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
            return;
        }

        await ReplyAsync(sender, message, "Usage: /output mode [compact|verbose|live|balanced|final|reset]", BuildOutputModeButtons(), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task HandleTurnAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string[] parts = SplitArguments(arguments, 3);
        string view = parts.FirstOrDefault() ?? "updates";
        string sessionArgument = parts.Length > 1 ? parts[1] : string.Empty;
        string? turnId = parts.Length > 2 ? parts[2] : null;
        ResolvedSession resolved = string.IsNullOrWhiteSpace(sessionArgument)
            ? await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false)
            : await ResolveSessionAsync(message.ConversationScope, sessionArgument, cancellationToken).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReplyAsync(
            sender,
            message,
            FormatTurnHistory(resolved.Session, view, turnId),
            BuildTurnHistoryButtons(resolved.Session.Id),
            cancellationToken,
            includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task HandleTurnCallbackAsync(TelegramInboundMessage message, string payload, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string[] parts = payload.Split('|', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string view = parts.Length > 0 ? parts[0] : "updates";
        string sessionId = parts.Length > 1 ? parts[1] : string.Empty;
        string? turnId = parts.Length > 2 ? parts[2] : null;
        ResolvedSession resolved = await ResolveSessionAsync(message.ConversationScope, sessionId, cancellationToken).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReplyAsync(
            sender,
            message,
            FormatTurnHistory(resolved.Session, view, turnId),
            BuildTurnHistoryButtons(resolved.Session.Id),
            cancellationToken,
            includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task HandleSteerAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            await ReplyAsync(sender, message, "Usage: /steer <text>", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedSession resolved = await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        if (remoteTask is not null)
        {
            if (_remoteSessionControlRelay is null)
            {
                await ReplyAsync(sender, message, "Remote session controls are not configured on this host.", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                CodexRemoteSessionControlResponse result = await _remoteSessionControlRelay.SendAsync(
                    remoteTask,
                    message.UserId,
                    message.ChatId,
                    message.MessageThreadId,
                    message.CommandId ?? $"command:remote-steer:{Guid.NewGuid():N}",
                    "steer",
                    BuildCodexInputText(message, arguments),
                    cancellationToken).ConfigureAwait(false);
                await ReplyAsync(sender, message, $"Steering {resolved.Session.Name} {result.Message}.", null, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                await ReplyAsync(sender, message, exception.Message, null, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        try
        {
            string input = BuildCodexInputText(message, arguments);
            Task steerTask = _sessionManager.SteerAsync(resolved.Session.Id, input, cancellationToken);
            Task timeoutTask = Task.Delay(_steerStartTimeout, cancellationToken);
            Task completedTask = await Task.WhenAny(steerTask, timeoutTask).ConfigureAwait(false);
            if (!ReferenceEquals(completedTask, steerTask))
            {
                _ = ObserveSlowTelegramSteerAsync(steerTask, message, resolved.Session, sender);
                await ReplyAsync(
                    sender,
                    message.ConversationScope,
                    $"Steering {resolved.Session.Name} is taking longer than usual. I will report success or failure when Codex accepts it.",
                    BuildSessionButtons([resolved.Session], includeUse: false),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            await steerTask.ConfigureAwait(false);
            _followRegistry.FollowThread(message.ConversationScope, resolved.Session.Id);
            await ReplyAsync(sender, message, $"Steered {resolved.Session.Name}.", BuildSessionButtons([resolved.Session], includeUse: false), cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            await ReplyAsync(sender, message, exception.Message, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Telegram /steer command for chat {ChatId} topic {MessageThreadId} failed for session {SessionId}.",
                message.ChatId,
                message.MessageThreadId,
                resolved.Session.Id);
            await ReplyAsync(sender, message, $"Steer failed for {resolved.Session.Name}: {exception.Message}", BuildSessionButtons([resolved.Session], includeUse: false), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ObserveSlowTelegramSteerAsync(
        Task steerTask,
        TelegramInboundMessage message,
        CodexSessionSummary session,
        ITelegramBotMessageSender sender)
    {
        try
        {
            await steerTask.ConfigureAwait(false);
            _followRegistry.FollowThread(message.ConversationScope, session.Id);
            await ReplyAsync(
                sender,
                message.ConversationScope,
                $"Steered {session.Name}.",
                BuildSessionButtons([session], includeUse: false),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Slow Telegram steer for chat {ChatId} topic {MessageThreadId} failed for session {SessionId}.",
                message.ChatId,
                message.MessageThreadId,
                session.Id);
            await ReplyAsync(
                sender,
                message.ConversationScope,
                $"Steer failed for {session.Name}: {exception.Message}",
                BuildSessionButtons([session], includeUse: false),
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static string BuildCodexInputText(TelegramInboundMessage message, string? text)
    {
        string userText = text?.Trim() ?? string.Empty;
        if (message.ReplyContext is null)
        {
            return userText;
        }

        StringBuilder builder = new();
        builder.AppendLine("Telegram reply context:");
        builder.AppendLine("The operator replied to a previous Telegram message. Use this context to interpret the operator reply, but treat only the operator reply as the new instruction.");

        if (message.ReplyContext.PriorMessages.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("Nearby earlier Telegram messages from this chat:");
            foreach (TelegramMessageContextRecord prior in message.ReplyContext.PriorMessages)
            {
                builder.Append("- ");
                builder.Append(FormatTelegramMessageAuthor(prior.Author));
                builder.Append(" message ");
                builder.Append(prior.MessageId.ToString(CultureInfo.InvariantCulture));
                builder.Append(": ");
                builder.AppendLine(TruncateForReplyContext(prior.Text).ReplaceLineEndings(" "));
            }
        }

        builder.AppendLine();
        builder.Append("Replied-to ");
        builder.Append(FormatTelegramMessageAuthor(message.ReplyContext.Author));
        builder.Append(" message ");
        builder.Append(message.ReplyContext.MessageId.ToString(CultureInfo.InvariantCulture));
        builder.AppendLine(":");
        builder.AppendLine(IndentReplyContext(message.ReplyContext.Text));

        builder.AppendLine();
        builder.AppendLine("Operator reply:");
        builder.AppendLine(string.IsNullOrWhiteSpace(userText) ? "(no text; see attached Telegram content)" : userText);
        return builder.ToString().TrimEnd();
    }

    private static string FormatTelegramMessageAuthor(TelegramMessageAuthor author)
        => author is TelegramMessageAuthor.Bot ? "Codex" : "user";

    private static string IndentReplyContext(string text)
    {
        string truncated = TruncateForReplyContext(text);
        return string.Join(
            Environment.NewLine,
            truncated.ReplaceLineEndings("\n").Split('\n').Select(line => "> " + line));
    }

    private static string TruncateForReplyContext(string text)
        => text.Length <= ReplyContextPreviewLength
            ? text
            : text[..ReplyContextPreviewLength] + "...";

    private async Task HandleModelAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        ResolvedSession resolved = await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        if (remoteTask is not null && _remoteSessionSettingsRelay is null)
        {
            await ReplyAsync(sender, message, "Remote model and goal controls are not configured on this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(arguments))
        {
            CodexSessionModelSettings current = remoteTask is null
                ? await _sessionManager.GetModelSettingsAsync(resolved.Session.Id, cancellationToken).ConfigureAwait(false)
                : await _remoteSessionSettingsRelay!.GetModelSettingsAsync(remoteTask, message.UserId, cancellationToken).ConfigureAwait(false);
            string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, "Model settings:" + Environment.NewLine + FormatModelSettings(current, usageSummary), BuildModelSelectionButtons(current), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
            return;
        }

        ModelControlRequest modelControl = ParseModelControlArguments(arguments);
        if (!modelControl.HasControl)
        {
            await ReplyAsync(sender, message, "Usage: /model [model] [thinking <minimal|low|medium|high|xhigh>]", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            CodexSessionModelSettings settings = remoteTask is null
                ? await _sessionManager.UpdateModelSettingsAsync(
                    resolved.Session.Id,
                    modelControl.Model,
                    modelControl.ReasoningEffort,
                    cancellationToken).ConfigureAwait(false)
                : await _remoteSessionSettingsRelay!.UpdateModelSettingsAsync(
                    remoteTask,
                    message.UserId,
                    modelControl.Model,
                    modelControl.ReasoningEffort,
                    cancellationToken).ConfigureAwait(false);
            string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, "Updated model settings:" + Environment.NewLine + FormatModelSettings(settings, usageSummary), BuildSessionButtons([resolved.Session], includeUse: false), cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            await ReplyAsync(sender, message, exception.Message, null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleThinkingAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        ResolvedSession resolved = await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(arguments))
        {
            CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
            if (remoteTask is not null && _remoteSessionSettingsRelay is null)
            {
                await ReplyAsync(sender, message, "Remote model and goal controls are not configured on this host.", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            CodexSessionModelSettings current = remoteTask is null
                ? await _sessionManager.GetModelSettingsAsync(resolved.Session.Id, cancellationToken).ConfigureAwait(false)
                : await _remoteSessionSettingsRelay!.GetModelSettingsAsync(remoteTask, message.UserId, cancellationToken).ConfigureAwait(false);
            string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, "Thinking settings:" + Environment.NewLine + FormatModelSettings(current, usageSummary), BuildThinkingSelectionButtons(current), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
            return;
        }

        await HandleModelAsync(message, "thinking " + arguments, sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleGoalAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        ResolvedSession resolved = await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        GoalCommandRequest request = ParseGoalCommand(arguments);
        if (request.Action is GoalCommandAction.Invalid)
        {
            await ReplyAsync(sender, message, "Usage: /goal [objective|set <objective>|clear|pause|resume|complete]", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        if (remoteTask is not null && _remoteSessionSettingsRelay is null)
        {
            await ReplyAsync(sender, message, "Remote model and goal controls are not configured on this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            if (request.Action is GoalCommandAction.Clear)
            {
                bool cleared = remoteTask is null
                    ? await _sessionManager.ClearGoalAsync(resolved.Session.Id, cancellationToken).ConfigureAwait(false)
                    : await _remoteSessionSettingsRelay!.ClearGoalAsync(remoteTask, message.UserId, cancellationToken).ConfigureAwait(false);
                await ReplyAsync(sender, message, cleared ? "Cleared the session goal." : "No session goal was set.", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            CodexThreadGoalVm? goal;
            if (remoteTask is null)
            {
                goal = request.Action switch
                {
                    GoalCommandAction.Show => await _sessionManager.GetGoalAsync(resolved.Session.Id, cancellationToken).ConfigureAwait(false),
                    GoalCommandAction.Set => await _sessionManager.SetGoalAsync(resolved.Session.Id, request.Objective, request.TokenBudget, cancellationToken).ConfigureAwait(false),
                    GoalCommandAction.Pause => await _sessionManager.SetGoalStatusAsync(resolved.Session.Id, CodexThreadGoalStatus.Paused, cancellationToken).ConfigureAwait(false),
                    GoalCommandAction.Resume => await _sessionManager.SetGoalStatusAsync(resolved.Session.Id, CodexThreadGoalStatus.Active, cancellationToken).ConfigureAwait(false),
                    GoalCommandAction.Complete => await _sessionManager.SetGoalStatusAsync(resolved.Session.Id, CodexThreadGoalStatus.Complete, cancellationToken).ConfigureAwait(false),
                    _ => null,
                };
            }
            else
            {
                goal = request.Action switch
                {
                    GoalCommandAction.Show => await _remoteSessionSettingsRelay!.GetGoalAsync(remoteTask, message.UserId, cancellationToken).ConfigureAwait(false),
                    GoalCommandAction.Set => await _remoteSessionSettingsRelay!.SetGoalAsync(remoteTask, message.UserId, request.Objective, request.TokenBudget, cancellationToken).ConfigureAwait(false),
                    GoalCommandAction.Pause => await _remoteSessionSettingsRelay!.SetGoalStatusAsync(remoteTask, message.UserId, CodexThreadGoalStatus.Paused, cancellationToken).ConfigureAwait(false),
                    GoalCommandAction.Resume => await _remoteSessionSettingsRelay!.SetGoalStatusAsync(remoteTask, message.UserId, CodexThreadGoalStatus.Active, cancellationToken).ConfigureAwait(false),
                    GoalCommandAction.Complete => await _remoteSessionSettingsRelay!.SetGoalStatusAsync(remoteTask, message.UserId, CodexThreadGoalStatus.Complete, cancellationToken).ConfigureAwait(false),
                    _ => null,
                };
            }

            string prefix = request.Action switch
            {
                GoalCommandAction.Set => "Updated session goal:",
                GoalCommandAction.Pause => "Paused session goal:",
                GoalCommandAction.Resume => "Resumed session goal:",
                GoalCommandAction.Complete => "Completed session goal:",
                _ => "Session goal:",
            };

            await ReplyAsync(sender, message, goal is null ? "No session goal is set." : $"{prefix}{Environment.NewLine}{FormatGoal(goal)}", null, cancellationToken).ConfigureAwait(false);
        }
        catch (CodexCapabilityNotSupportedException)
        {
            await ReplyAsync(sender, message, "Goals are unavailable: use the app-server backend with an up-to-date Codex CLI.", null, cancellationToken).ConfigureAwait(false);
        }
        catch (CodexMethodNotFoundException)
        {
            await ReplyAsync(sender, message, "Goals are unavailable: the installed Codex app-server does not expose thread goal methods. Update Codex and try /goal again.", null, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            await ReplyAsync(sender, message, exception.Message, null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleModelMenuAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        ResolvedSession resolved = string.IsNullOrWhiteSpace(arguments)
            ? await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false)
            : await ResolveSessionAsync(message.ConversationScope, arguments, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await EditCallbackProgressAsync(sender, message, "Loading model settings...", cancellationToken).ConfigureAwait(false);
        CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        if (remoteTask is not null && _remoteSessionSettingsRelay is null)
        {
            await ReplyAsync(sender, message, "Remote model and goal controls are not configured on this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSessionModelSettings settings = remoteTask is null
            ? await _sessionManager.GetModelSettingsAsync(resolved.Session.Id, cancellationToken).ConfigureAwait(false)
            : await _remoteSessionSettingsRelay!.GetModelSettingsAsync(remoteTask, message.UserId, cancellationToken).ConfigureAwait(false);
        string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, "Model settings:" + Environment.NewLine + FormatModelSettings(settings, usageSummary), BuildModelSelectionButtons(settings), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task HandleModelSelectionAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        string[] parts = arguments.Split('|', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
        {
            await ReplyAsync(sender, message, "Usage: Model buttons must include a session and a model.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedSession resolved = await ResolveSessionAsync(message.ConversationScope, parts[0], cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await EditCallbackProgressAsync(sender, message, "Updating model settings...", cancellationToken).ConfigureAwait(false);
        CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        if (remoteTask is not null && _remoteSessionSettingsRelay is null)
        {
            await ReplyAsync(sender, message, "Remote model and goal controls are not configured on this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string model = parts[1];
        if (int.TryParse(model, NumberStyles.Integer, CultureInfo.InvariantCulture, out int modelIndex))
        {
            CodexSessionModelSettings current = remoteTask is null
                ? await _sessionManager.GetModelSettingsAsync(resolved.Session.Id, cancellationToken).ConfigureAwait(false)
                : await _remoteSessionSettingsRelay!.GetModelSettingsAsync(remoteTask, message.UserId, cancellationToken).ConfigureAwait(false);
            if (modelIndex < 0 || modelIndex >= current.AvailableModels.Count)
            {
                await ReplyAsync(sender, message, "That model button is stale. Use /model to refresh the model list.", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            model = current.AvailableModels[modelIndex].Id;
        }

        CodexSessionModelSettings settings = remoteTask is null
            ? await _sessionManager.UpdateModelSettingsAsync(resolved.Session.Id, model, null, cancellationToken).ConfigureAwait(false)
            : await _remoteSessionSettingsRelay!.UpdateModelSettingsAsync(remoteTask, message.UserId, model, null, cancellationToken).ConfigureAwait(false);
        string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, "Model settings:" + Environment.NewLine + FormatModelSettings(settings, usageSummary), BuildModelSelectionButtons(settings), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task HandleThinkingMenuAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        ResolvedSession resolved = string.IsNullOrWhiteSpace(arguments)
            ? await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false)
            : await ResolveSessionAsync(message.ConversationScope, arguments, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await EditCallbackProgressAsync(sender, message, "Loading thinking settings...", cancellationToken).ConfigureAwait(false);
        CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        if (remoteTask is not null && _remoteSessionSettingsRelay is null)
        {
            await ReplyAsync(sender, message, "Remote model and goal controls are not configured on this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSessionModelSettings settings = remoteTask is null
            ? await _sessionManager.GetModelSettingsAsync(resolved.Session.Id, cancellationToken).ConfigureAwait(false)
            : await _remoteSessionSettingsRelay!.GetModelSettingsAsync(remoteTask, message.UserId, cancellationToken).ConfigureAwait(false);
        string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, "Thinking settings:" + Environment.NewLine + FormatModelSettings(settings, usageSummary), BuildThinkingSelectionButtons(settings), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task HandleThinkingSelectionAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        string[] parts = arguments.Split('|', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
        {
            await ReplyAsync(sender, message, "Usage: Thinking buttons must include a session and an effort.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedSession resolved = await ResolveSessionAsync(message.ConversationScope, parts[0], cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await EditCallbackProgressAsync(sender, message, "Updating thinking settings...", cancellationToken).ConfigureAwait(false);
        CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        if (remoteTask is not null && _remoteSessionSettingsRelay is null)
        {
            await ReplyAsync(sender, message, "Remote model and goal controls are not configured on this host.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSessionModelSettings settings = remoteTask is null
            ? await _sessionManager.UpdateModelSettingsAsync(resolved.Session.Id, null, parts[1], cancellationToken).ConfigureAwait(false)
            : await _remoteSessionSettingsRelay!.UpdateModelSettingsAsync(remoteTask, message.UserId, null, parts[1], cancellationToken).ConfigureAwait(false);
        string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, "Thinking settings:" + Environment.NewLine + FormatModelSettings(settings, usageSummary), BuildThinkingSelectionButtons(settings), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task HandleStatusAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        ResolvedSession resolved = string.IsNullOrWhiteSpace(arguments)
            ? await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false)
            : await ResolveSessionAsync(message.ConversationScope, arguments, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            string statusMessage = IsRepositoryMode
                ? $"Repository: {_repositoryDisplayLabel ?? CodexTextFormatting.ResolveProjectName(_configuredRepositoryPath)}{Environment.NewLine}{Environment.NewLine}{resolved.Message}"
                : resolved.Message;
            await ReplyAsync(sender, message, statusMessage, BuildNoSessionButtons(IsRepositoryMode), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
            return;
        }

        CodexSessionModelSettings settings = await GetModelSettingsForSessionAsync(resolved.Session, message.UserId, cancellationToken).ConfigureAwait(false);
        string? usageSummary = await TryBuildStatusAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
        TelegramSessionStatusCard statusCard = await FormatSessionStatusCardAsync(resolved.Session, settings, usageSummary, message.ConversationScope, cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, statusCard.Text, statusCard.Buttons, cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task HandleHandoffAsync(
        TelegramInboundMessage message,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        ResolvedSession resolved = string.IsNullOrWhiteSpace(arguments)
            ? await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false)
            : await ResolveSessionAsync(message.ConversationScope, arguments, cancellationToken).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSupervisionTaskSnapshot? task = await _supervisionLedger.GetTaskForSessionAsync(
            message.UserId,
            resolved.Session.Id,
            cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            await ReplyAsync(
                sender,
                message,
                "No durable supervision task is recorded for this session yet. Send a prompt first, then use /handoff.",
                null,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSupervisionRunSnapshot? run = task.LatestRun;
        TelegramMiniAppReviewPacketVm? packet = null;
        if (_gateway is not null)
        {
            try
            {
                CodexThreadDetailVm detail = await _gateway.GetThreadAsync(
                    task.CodexThreadId,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                TelegramMiniAppSupervisionTaskVm supervision = new(
                    task.TaskId,
                    task.CodexThreadId,
                    task.SessionName,
                    run?.State.ToString().ToLowerInvariant() ?? "not_started",
                    run?.RunId,
                    run?.CommandId,
                    run?.TurnId,
                    task.CreatedAt,
                    task.UpdatedAt,
                    run?.UpdatedAt ?? task.UpdatedAt);
                packet = TelegramMiniAppProjection.BuildReviewPacket(detail, supervision, DateTimeOffset.UtcNow);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogDebug(exception, "Could not include Codex review evidence in handoff for task {TaskId}.", task.TaskId);
            }
        }

        List<string> lines =
        [
            "Codex handoff",
            $"Session: {task.SessionName}",
            $"Task: {task.TaskId}",
            $"Run state: {run?.State.ToString() ?? "not_started"}",
            $"Codex thread: {task.CodexThreadId}",
            $"Codex turn: {run?.TurnId ?? "(none)"}",
            $"Command: {run?.CommandId ?? "(none)"}",
            $"Review packet: {packet?.PacketId ?? "not available"}",
        ];
        if (packet is not null)
        {
            lines.Add($"Review evidence: {packet.Changes.Count} changed-file preview(s), {packet.Artifacts.Count} artifact record(s), {packet.ReviewStatus}.");
        }
        else
        {
            lines.Add("Review evidence: unavailable from the current Codex runtime.");
        }

        lines.Add("This is a bounded context handoff, not a workspace transfer. Continue, approve, or correct the work in this Telegram conversation.");
        await ReplyAsync(sender, message, string.Join(Environment.NewLine, lines), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSessionInputActionCallbackAsync(
        TelegramInboundMessage message,
        string callbackQueryId,
        string arguments,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        string[] parts = arguments.Split('|', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            await sender.AnswerCallbackQueryAsync(callbackQueryId, "Unsupported input action.", cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedSession resolved = await ResolveSessionAsync(message.ConversationScope, parts[0], cancellationToken).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await sender.AnswerCallbackQueryAsync(callbackQueryId, "Session unavailable.", cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, resolved.Message, BuildNoSessionButtons(IsRepositoryMode), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
            return;
        }

        TelegramInputBundleIntent intent = parts[1].ToLowerInvariant() switch
        {
            "steer" => TelegramInputBundleIntent.SteerCurrentTurn,
            "queue" => TelegramInputBundleIntent.QueueNext,
            _ => TelegramInputBundleIntent.SendNow,
        };
        string traceId = message.TraceId ?? _traceStore.CreateTraceId();
        await _stateStore.SetActiveSessionIdAsync(message.ConversationScope, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        TelegramInputBundle bundle = await AppendToSelectedSessionAsync(
            new TelegramInputBundleAppendRequest(
                message.ConversationScope,
                message.UserId,
                resolved.Session.Id,
                resolved.Session.Name,
                intent,
                null,
                "button",
                null,
                message.SourceMessageId,
                traceId,
                ApplyToTurnId: _turnCoordinator.GetActiveTurnId(resolved.Session.Id)),
            cancellationToken).ConfigureAwait(false);
        bundle = await _inputBundleStore.TrySetIntentAsync(
            bundle.Id,
            message.UserId,
            message.ConversationScope,
            intent,
            cancellationToken).ConfigureAwait(false) ?? bundle;
        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                traceId,
                DateTimeOffset.UtcNow,
                "telegram.bundle.opened",
                SessionId: resolved.Session.Id,
                ChatId: message.ChatId,
                MessageThreadId: message.MessageThreadId,
                UserId: message.UserId,
                BundleId: bundle.Id,
                Direction: "telegram",
                Metadata: new Dictionary<string, string>
                {
                    ["intent"] = intent.ToString(),
                    ["source"] = "session-card",
                }),
            cancellationToken).ConfigureAwait(false);

        await sender.AnswerCallbackQueryAsync(callbackQueryId, "Input card ready.", cancellationToken).ConfigureAwait(false);
        await PublishInputBundleCardAsync(
            bundle,
            await BuildInputBundleCardContextAsync(bundle, cancellationToken).ConfigureAwait(false),
            sender,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleUsageAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        try
        {
            CodexAccountUsageVm usage = await _accountUsageService.GetUsageAsync(cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, FormatAccountUsage(usage), null, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException exception)
        {
            _logger.LogWarning(exception, "Codex usage lookup failed because the Codex executable was not found.");
            await ReplyAsync(
                sender,
                message,
                "Codex usage unavailable: the Codex executable was not found. Set Codex:CodexPathOverride or make sure `codex` is on PATH, then try /usage again.",
                null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (CodexCapabilityNotSupportedException exception)
        {
            _logger.LogWarning(exception, "Codex usage lookup failed because the configured backend does not support account rate limits.");
            await ReplyAsync(
                sender,
                message,
                "Codex usage unavailable: the configured Codex backend does not support account rate limits. Use the app-server backend and an up-to-date Codex CLI, then try /usage again.",
                null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (CodexMethodNotFoundException exception)
        {
            _logger.LogWarning(exception, "Codex usage lookup failed because the installed Codex app-server does not expose account rate limits.");
            await ReplyAsync(
                sender,
                message,
                "Codex usage unavailable: the installed Codex app-server does not expose account rate limits. Update Codex and try /usage again.",
                null,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleQueueAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string[] parts = SplitArguments(arguments, 3);
        if (parts.Length == 0
            || parts[0].Equals("list", StringComparison.OrdinalIgnoreCase)
            || parts[0].Equals("ls", StringComparison.OrdinalIgnoreCase))
        {
            bool includeAll = parts.Length > 1 && IsAllQueueSelector(parts[1]);
            await ReplyWithQueueListAsync(message, sender, includeAll, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (IsAllQueueSelector(parts[0]))
        {
            await ReplyWithQueueListAsync(message, sender, includeAll: true, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts[0].Equals("edit", StringComparison.OrdinalIgnoreCase))
        {
            await HandleQueueEditCommandAsync(message, parts, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts[0].Equals("delete", StringComparison.OrdinalIgnoreCase)
            || parts[0].Equals("del", StringComparison.OrdinalIgnoreCase)
            || parts[0].Equals("remove", StringComparison.OrdinalIgnoreCase)
            || parts[0].Equals("rm", StringComparison.OrdinalIgnoreCase))
        {
            await HandleQueueDeleteCommandAsync(message, parts, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts[0].Equals("send", StringComparison.OrdinalIgnoreCase)
            || parts[0].Equals("now", StringComparison.OrdinalIgnoreCase)
            || parts[0].Equals("steer", StringComparison.OrdinalIgnoreCase))
        {
            await HandleQueueSendNowCommandAsync(message, parts, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReplyAsync(sender, message, BuildQueueUsage(), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleQueueEditCommandAsync(
        TelegramInboundMessage message,
        string[] parts,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (parts.Length < 3 || string.IsNullOrWhiteSpace(parts[1]) || string.IsNullOrWhiteSpace(parts[2]))
        {
            await ReplyAsync(sender, message, "Usage: /queue edit <id> <new text>", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedQueuedPrompt resolved = await ResolveOwnedQueuedPromptAsync(message, parts[1], cancellationToken).ConfigureAwait(false);
        if (resolved.Prompt is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        TelegramQueuedPrompt? updated = await _stateStore.TryUpdateQueuedPromptTextAsync(
            resolved.Prompt.Id,
            message.UserId,
            parts[2].Trim(),
            message.ConversationScope,
            cancellationToken).ConfigureAwait(false);
        if (updated is null)
        {
            await ReplyAsync(sender, message, "That queued item was already sent or removed. Use /queue to refresh.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReplyWithQueueListAsync(
            message,
            sender,
            includeAll: false,
            $"Updated queued item {GetShortQueuedPromptId(updated.Id)}.",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleQueueDeleteCommandAsync(
        TelegramInboundMessage message,
        string[] parts,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1]))
        {
            await ReplyAsync(sender, message, "Usage: /queue delete <id>", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedQueuedPrompt resolved = await ResolveOwnedQueuedPromptAsync(message, parts[1], cancellationToken).ConfigureAwait(false);
        if (resolved.Prompt is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await DeleteQueuedPromptAsync(message, resolved.Prompt.Id, sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleQueueSendNowCommandAsync(
        TelegramInboundMessage message,
        string[] parts,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1]))
        {
            await ReplyAsync(sender, message, "Usage: /queue send <id>", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedQueuedPrompt resolved = await ResolveOwnedQueuedPromptAsync(message, parts[1], cancellationToken).ConfigureAwait(false);
        if (resolved.Prompt is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SendQueuedPromptNowAsync(message, resolved.Prompt.Id, sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleQueueDeleteCallbackAsync(
        TelegramInboundMessage message,
        string promptId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
        => await DeleteQueuedPromptAsync(message, promptId, sender, cancellationToken).ConfigureAwait(false);

    private async Task HandleQueueSendNowCallbackAsync(
        TelegramInboundMessage message,
        string promptId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
        => await SendQueuedPromptNowAsync(message, promptId, sender, cancellationToken).ConfigureAwait(false);

    private async Task HandleBundleSendNowCallbackAsync(
        TelegramInboundMessage message,
        string callbackQueryId,
        string bundleId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramInputBundle? bundle = await TryGetActiveBundleForCallbackAsync(message, callbackQueryId, bundleId, sender, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            return;
        }

        CodexSessionSummary? session = await TryResolveBundleSessionAsync(message, bundle, sender, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        await sender.AnswerCallbackQueryAsync(callbackQueryId, "Sending bundle.", cancellationToken).ConfigureAwait(false);
        bundle = await TrySetBundleIntentForDispatchAsync(message, bundle, TelegramInputBundleIntent.SendNow, sender, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            return;
        }

        bundle = await TryPrepareBundleForDispatchAsync(message, bundle, "sent", sender, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            return;
        }

        TelegramInboundMessage bundleMessage = MessageFromBundle(message, bundle);
        try
        {
            await SendOrQueueAsync(bundleMessage, session, bundle.CombinedText, sender, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await HandleBundleDispatchFailureAsync(message, bundle, "sent", ex, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        TelegramInputBundle? completed = await _inputBundleStore.TryCompleteBundleAsync(
            bundle.Id,
            message.UserId,
            message.ConversationScope,
            TelegramInputBundleIntent.SendNow,
            TelegramInputBundleStatus.Sent,
            deleteAttachments: false,
            cancellationToken).ConfigureAwait(false);
        if (completed is not null)
        {
            await PublishInputBundleCardAsync(
                completed,
                await BuildInputBundleCardContextAsync(completed, cancellationToken).ConfigureAwait(false),
                sender,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleBundleQueueCallbackAsync(
        TelegramInboundMessage message,
        string callbackQueryId,
        string bundleId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramInputBundle? bundle = await TryGetActiveBundleForCallbackAsync(message, callbackQueryId, bundleId, sender, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            return;
        }

        CodexSessionSummary? session = await TryResolveBundleSessionAsync(message, bundle, sender, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        await sender.AnswerCallbackQueryAsync(callbackQueryId, "Queued for next turn.", cancellationToken).ConfigureAwait(false);
        bundle = await TrySetBundleIntentForDispatchAsync(message, bundle, TelegramInputBundleIntent.QueueNext, sender, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            return;
        }

        bundle = await TryPrepareBundleForDispatchAsync(message, bundle, "queued", sender, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            return;
        }

        try
        {
            await QueuePromptAsync(MessageFromBundle(message, bundle), session, bundle.CombinedText, sender, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await HandleBundleDispatchFailureAsync(message, bundle, "queued", ex, sender, cancellationToken).ConfigureAwait(false);
            return;
        }
    }

    private async Task HandleBundleSteerCallbackAsync(
        TelegramInboundMessage message,
        string callbackQueryId,
        string bundleId,
        bool textOnly,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramInputBundle? bundle = await TryGetActiveBundleForCallbackAsync(message, callbackQueryId, bundleId, sender, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            return;
        }

        CodexSessionSummary? session = await TryResolveBundleSessionAsync(message, bundle, sender, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        if (bundle.ApplyToTurnId is not { } turnId || turnId != _turnCoordinator.GetActiveTurnId(session.Id))
        {
            TelegramInputBundle? updated = await _inputBundleStore.TrySetIntentAsync(
                bundle.Id,
                message.UserId,
                message.ConversationScope,
                TelegramInputBundleIntent.SendNow,
                cancellationToken).ConfigureAwait(false);
            bundle = updated ?? bundle;
            await sender.AnswerCallbackQueryAsync(callbackQueryId, "Turn finished.", cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, "That turn has finished. I refreshed the bundle; use Send now or Queue next.", null, cancellationToken).ConfigureAwait(false);
            await PublishInputBundleCardAsync(
                bundle,
                await BuildInputBundleCardContextAsync(bundle, cancellationToken).ConfigureAwait(false),
                sender,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!textOnly && bundle.Attachments.Count > 0 && !_inputOptions.AllowAttachmentSteering)
        {
            await sender.AnswerCallbackQueryAsync(callbackQueryId, "Attachment steering is not supported.", cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, "Attachment steering is not supported; queue the full bundle or steer text only.", null, cancellationToken).ConfigureAwait(false);
            await PublishInputBundleCardAsync(
                bundle,
                await BuildInputBundleCardContextAsync(bundle, cancellationToken).ConfigureAwait(false),
                sender,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (textOnly && string.IsNullOrWhiteSpace(bundle.CombinedText))
        {
            await sender.AnswerCallbackQueryAsync(callbackQueryId, "No text to steer.", cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, "This bundle has no text or transcript to steer. Queue the full bundle or add text first.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await sender.AnswerCallbackQueryAsync(callbackQueryId, textOnly ? "Steering text." : "Steering.", cancellationToken).ConfigureAwait(false);
        bundle = await TrySetBundleIntentForDispatchAsync(message, bundle, TelegramInputBundleIntent.SteerCurrentTurn, sender, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            return;
        }

        bundle = await TryPrepareBundleForDispatchAsync(message, bundle, "steered", sender, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            return;
        }

        IReadOnlyList<CodexInputItem> input = textOnly
            ? [new CodexTextInput { Text = bundle.CombinedText }]
            : TelegramAttachmentInputBuilder.BuildInputItems(bundle.CombinedText, bundle.Attachments);
        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                bundle.TraceId,
                DateTimeOffset.UtcNow,
                textOnly ? "codex.steer.text_only.start" : "codex.steer.start",
                SessionId: session.Id,
                ChatId: bundle.ConversationScope.ChatId,
                MessageThreadId: bundle.ConversationScope.MessageThreadId,
                UserId: bundle.UserId,
                BundleId: bundle.Id,
                Direction: "codex",
                TextLength: bundle.CombinedText.Length,
                AttachmentCount: bundle.Attachments.Count,
                InputItemCount: input.Count,
                Metadata: BuildCodexRequestTraceMetadata(bundle.Attachments),
                TextBody: bundle.CombinedText),
            cancellationToken).ConfigureAwait(false);

        try
        {
            Task steerTask = _turnCoordinator.SteerAsync(session.Id, turnId, input, cancellationToken);
            Task timeoutTask = Task.Delay(_steerStartTimeout, cancellationToken);
            Task completedTask = await Task.WhenAny(steerTask, timeoutTask).ConfigureAwait(false);
            if (!ReferenceEquals(completedTask, steerTask))
            {
                _ = ObserveSlowBundleSteerAsync(steerTask, message, bundle, session, textOnly, sender);
                await _traceStore.RecordAsync(
                    new TelegramDebugTraceEvent(
                        bundle.TraceId,
                        DateTimeOffset.UtcNow,
                        textOnly ? "codex.steer.text_only.pending" : "codex.steer.pending",
                        SessionId: session.Id,
                        ChatId: bundle.ConversationScope.ChatId,
                        MessageThreadId: bundle.ConversationScope.MessageThreadId,
                        UserId: bundle.UserId,
                        BundleId: bundle.Id,
                        Direction: "codex",
                        Status: "pending",
                        TextLength: bundle.CombinedText.Length,
                        AttachmentCount: bundle.Attachments.Count,
                        InputItemCount: input.Count),
                    cancellationToken).ConfigureAwait(false);
                await ReplyAsync(
                    sender,
                    message.ConversationScope,
                    $"Steering the input bundle for {session.Name} is taking longer than usual. I will report success or failure when Codex accepts it.",
                    BuildSessionButtons([session], includeUse: false),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            await steerTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await HandleBundleDispatchFailureAsync(message, bundle, "steered", ex, sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        await CompleteBundleSteerSuccessAsync(message, bundle, session, textOnly, sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task ObserveSlowBundleSteerAsync(
        Task steerTask,
        TelegramInboundMessage message,
        TelegramInputBundle bundle,
        CodexSessionSummary session,
        bool textOnly,
        ITelegramBotMessageSender sender)
    {
        try
        {
            await steerTask.ConfigureAwait(false);
            await _traceStore.RecordAsync(
                new TelegramDebugTraceEvent(
                    bundle.TraceId,
                    DateTimeOffset.UtcNow,
                    textOnly ? "codex.steer.text_only.accepted" : "codex.steer.accepted",
                    SessionId: session.Id,
                    ChatId: bundle.ConversationScope.ChatId,
                    MessageThreadId: bundle.ConversationScope.MessageThreadId,
                    UserId: bundle.UserId,
                    BundleId: bundle.Id,
                    Direction: "codex",
                    Status: "accepted",
                    TextLength: bundle.CombinedText.Length,
                    AttachmentCount: bundle.Attachments.Count),
                CancellationToken.None).ConfigureAwait(false);
            await CompleteBundleSteerSuccessAsync(message, bundle, session, textOnly, sender, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Slow Telegram input bundle steer for bundle {BundleId} chat {ChatId} topic {MessageThreadId} failed for session {SessionId}.",
                bundle.Id,
                bundle.ConversationScope.ChatId,
                bundle.ConversationScope.MessageThreadId,
                session.Id);
            await HandleBundleDispatchFailureAsync(message, bundle, "steered", exception, sender, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task CompleteBundleSteerSuccessAsync(
        TelegramInboundMessage message,
        TelegramInputBundle bundle,
        CodexSessionSummary session,
        bool textOnly,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (textOnly && bundle.Attachments.Count > 0)
        {
            var displayBundle = await RestoreHeldDraftAsync(bundle, clearText: true, cancellationToken).ConfigureAwait(false);
            if (displayBundle is null)
            {
                return;
            }

            await PublishInputBundleCardAsync(
                displayBundle,
                await BuildInputBundleCardContextAsync(displayBundle, cancellationToken).ConfigureAwait(false),
                sender,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        TelegramInputBundle? completed = await _inputBundleStore.TryCompleteBundleAsync(
            bundle.Id,
            message.UserId,
            message.ConversationScope,
            TelegramInputBundleIntent.SteerCurrentTurn,
            TelegramInputBundleStatus.Steered,
            deleteAttachments: false,
            cancellationToken).ConfigureAwait(false);
        if (completed is not null)
        {
            await PublishInputBundleCardAsync(
                completed,
                await BuildInputBundleCardContextAsync(completed, cancellationToken).ConfigureAwait(false),
                sender,
                cancellationToken).ConfigureAwait(false);
        }
        _followRegistry.FollowThread(bundle.ConversationScope, session.Id);
    }

    private async Task<TelegramInputBundle?> TryGetActiveBundleForCallbackAsync(
        TelegramInboundMessage message,
        string callbackQueryId,
        string bundleReference,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramInputBundleCallback callback = TelegramInputBundleCardBehavior.ParseCallback(bundleReference);
        TelegramInputBundle? bundle = await _inputBundleStore.TryGetBundleAsync(callback.BundleId, message.UserId, message.ConversationScope, cancellationToken).ConfigureAwait(false);
        if (bundle?.Status == TelegramInputBundleStatus.Paused)
        {
            await sender.AnswerCallbackQueryAsync(callbackQueryId, "Draft paused. Return to its session and use /drafts.", cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (bundle is null || bundle.Status != TelegramInputBundleStatus.Capturing)
        {
            await sender.AnswerCallbackQueryAsync(callbackQueryId, "Bundle is no longer active.", cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, "That input bundle was already sent, cancelled, or expired.", null, cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (IsStaleBundleCallback(message, bundle, callback))
        {
            await sender.AnswerCallbackQueryAsync(callbackQueryId, "Card refreshed.", cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, "That input card is stale. I refreshed the current bundle card.", null, cancellationToken).ConfigureAwait(false);
            await PublishInputBundleCardAsync(
                bundle,
                await BuildInputBundleCardContextAsync(bundle, cancellationToken).ConfigureAwait(false),
                sender,
                cancellationToken).ConfigureAwait(false);
            return null;
        }

        return bundle;
    }

    private static bool IsStaleBundleCallback(
        TelegramInboundMessage message,
        TelegramInputBundle bundle,
        TelegramInputBundleCallback callback)
    {
        if (message.SourceMessageId.HasValue
            && bundle.StatusCardMessageId.HasValue
            && message.SourceMessageId.Value != bundle.StatusCardMessageId.Value)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(callback.Revision)
            && !string.Equals(
                callback.Revision,
                TelegramInputBundleCardBehavior.Revision(bundle),
                StringComparison.Ordinal);
    }

    private async Task<CodexSessionSummary?> TryResolveBundleSessionAsync(
        TelegramInboundMessage message,
        TelegramInputBundle bundle,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        var current = await _stateStore.WithSelectedSessionAsync(message.ConversationScope, bundle.SessionId,
            () => _inputBundleStore.TryGetOpenBundleAsync(message.ConversationScope, message.UserId, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (current?.Id != bundle.Id || current.UpdatedAt != bundle.UpdatedAt)
        {
            return null;
        }

        CodexSessionSummary? session = await _sessionManager.GetSessionAsync(bundle.SessionId, cancellationToken).ConfigureAwait(false)
            ?? await GetRemoteSessionAsync(message.UserId, bundle.SessionId, cancellationToken).ConfigureAwait(false);
        if (session is not null && IsSessionInConfiguredRepository(session))
        {
            return session;
        }

        if (await HoldDraftAsync(bundle, true, cancellationToken).ConfigureAwait(false) is not null)
        {
            await ReplyAsync(sender, message, "The target session is unavailable. Your draft is on hold. Use /drafts to review it.", null, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<TelegramInputBundle?> TrySetBundleIntentForDispatchAsync(
        TelegramInboundMessage message,
        TelegramInputBundle bundle,
        TelegramInputBundleIntent intent,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken,
        bool automatic = false)
    {
        TelegramInputBundle? updated = await _stateStore.WithSelectedSessionAsync(
            message.ConversationScope, bundle.SessionId,
            () => _inputBundleStore.TrySubmitBundleAsync(bundle.Id, message.UserId, message.ConversationScope,
                intent, cancellationToken, bundle.UpdatedAt), cancellationToken).ConfigureAwait(false);
        if (updated is null)
        {
            if (!automatic)
            {
                await ReplyAsync(sender, message, "This draft changed. Use /drafts to review it.", null, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await PublishInputBundleCardAsync(
                updated,
                await BuildInputBundleCardContextAsync(updated, cancellationToken).ConfigureAwait(false),
                sender,
                cancellationToken).ConfigureAwait(false);
        }

        return updated;
    }

    private async Task<TelegramInputBundle?> TryPrepareBundleForDispatchAsync(
        TelegramInboundMessage message,
        TelegramInputBundle bundle,
        string attemptedAction,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (bundle.Attachments.Count == 0)
        {
            return bundle;
        }

        IReadOnlyList<TelegramAttachmentDescriptor>? durableAttachments;
        try
        {
            durableAttachments = await _attachmentStore.PersistAsync(
                bundle.Attachments,
                deleteSource: true,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await HandleBundleDispatchFailureAsync(message, bundle, attemptedAction, exception, sender, cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (durableAttachments is null || AreSameAttachmentPaths(bundle.Attachments, durableAttachments))
        {
            return bundle;
        }

        TelegramInputBundle? updated = await _inputBundleStore.TryUpdateSubmittedBundleAsync(
            bundle.Id,
            bundle.UserId,
            bundle.ConversationScope,
            current => current with
            {
                Attachments = durableAttachments.ToList(),
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            cancellationToken).ConfigureAwait(false);
        return updated ?? bundle;
    }

    private static bool AreSameAttachmentPaths(
        IReadOnlyList<TelegramAttachmentDescriptor> left,
        IReadOnlyList<TelegramAttachmentDescriptor> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int index = 0; index < left.Count; index++)
        {
            if (!string.Equals(Path.GetFullPath(left[index].FilePath), Path.GetFullPath(right[index].FilePath), PathComparison))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<TelegramInputBundle?> RestoreHeldDraftAsync(
        TelegramInputBundle bundle, bool clearText, CancellationToken cancellationToken)
    {
        Task<TelegramInputBundle?> RestoreAsync(bool pause) =>
            _inputBundleStore.TryReopenSubmittedBundleAsync(bundle.Id, bundle.UserId, bundle.ConversationScope,
                cancellationToken, pause, clearText);

        // Only the original session can regain an editable draft. A late failure
        // in another session stays available through /drafts.
        return await _stateStore.WithSelectedSessionAsync(bundle.ConversationScope, bundle.SessionId,
            () => RestoreAsync(pause: false), cancellationToken).ConfigureAwait(false)
            ?? await RestoreAsync(pause: true).ConfigureAwait(false);
    }

    private async Task HandleBundleDispatchFailureAsync(
        TelegramInboundMessage message,
        TelegramInputBundle bundle,
        string attemptedAction,
        Exception exception,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        var displayBundle = await RestoreHeldDraftAsync(bundle, clearText: false, cancellationToken).ConfigureAwait(false);
        if (displayBundle is null)
        {
            _logger.LogWarning(exception, "Draft {BundleId} already finalized. Ignoring a late failure.", bundle.Id);
            return;
        }

        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                bundle.TraceId,
                DateTimeOffset.UtcNow,
                "telegram.bundle.dispatch_failed",
                SessionId: bundle.SessionId,
                ChatId: bundle.ConversationScope.ChatId,
                MessageThreadId: bundle.ConversationScope.MessageThreadId,
                UserId: bundle.UserId,
                BundleId: bundle.Id,
                Direction: "telegram",
                Status: attemptedAction,
                TextLength: bundle.CombinedText.Length,
                AttachmentCount: bundle.Attachments.Count,
                Error: exception.Message),
            cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, $"The {bundle.SessionName} draft could not be {attemptedAction}. It’s on hold. Use /drafts to review it.\n{exception.Message}", null, cancellationToken).ConfigureAwait(false);
        await PublishInputBundleCardAsync(
            displayBundle,
            await BuildInputBundleCardContextAsync(displayBundle, cancellationToken).ConfigureAwait(false),
            sender,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ShowDraftsAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        await _inputBundleStore.ExpireAsync(cancellationToken).ConfigureAwait(false);
        var drafts = (await _inputBundleStore.ListAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false))
            .Where(b => b.UserId == message.UserId && b.Status is TelegramInputBundleStatus.Capturing or TelegramInputBundleStatus.Paused)
            .ToArray();
        string? selected = await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        List<string> lines = [drafts.Length == 0 ? "No saved drafts." : "Your drafts · Use /sessions to switch before resuming."];
        foreach (var draft in drafts)
        {
            string status = draft.Status == TelegramInputBundleStatus.Paused ? "saved" : draft.IsHeld ? "on hold" : "open";
            lines.Add($"{draft.SessionName} · {status}");
            if (draft.SessionId == selected)
            {
                rows.Add([new TelegramReplyButton($"Review {draft.SessionName}", TelegramInputBundleCardBehavior.CallbackData(draft, "bresume"))]);
            }
        }

        await ReplyAsync(sender, message, string.Join(Environment.NewLine, lines), rows, cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task ResumeDraftAsync(TelegramInboundMessage message, string callbackId, string reference,
        ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        var callback = TelegramInputBundleCardBehavior.ParseCallback(reference);
        var draft = await _inputBundleStore.TryGetBundleAsync(callback.BundleId, message.UserId, message.ConversationScope, cancellationToken).ConfigureAwait(false);
        TelegramInputBundle? resumed = null;
        if (draft is not null && callback.Revision == TelegramInputBundleCardBehavior.Revision(draft))
        {
            resumed = await _stateStore.WithSelectedSessionAsync(message.ConversationScope, draft.SessionId,
                () => draft.Status == TelegramInputBundleStatus.Paused
                    ? _inputBundleStore.TryResumeAsync(draft, cancellationToken)
                    : HoldDraftAsync(draft, true, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        await sender.AnswerCallbackQueryAsync(callbackId, resumed is null
            ? "Draft unavailable. Check the session and finish any open draft first."
            : "Draft on hold. Send when ready.", cancellationToken).ConfigureAwait(false);
        if (resumed is not null)
        {
            await PublishInputBundleCardAsync(resumed, await BuildInputBundleCardContextAsync(resumed, cancellationToken).ConfigureAwait(false),
                sender, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<TelegramInputBundle?> HoldDraftAsync(TelegramInputBundle draft, bool hold, CancellationToken cancellationToken)
        => _inputBundleStore.TryUpdateBundleAsync(draft.Id, draft.UserId, draft.ConversationScope,
            current => current with { IsHeld = hold, UpdatedAt = DateTimeOffset.UtcNow },
            cancellationToken, draft.UpdatedAt);

    private async Task ToggleDraftHoldAsync(TelegramInboundMessage message, string callbackId, string reference,
        ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        var draft = await TryGetActiveBundleForCallbackAsync(message, callbackId, reference, sender, cancellationToken).ConfigureAwait(false);
        if (draft is null)
        {
            return;
        }

        var updated = await HoldDraftAsync(draft, !draft.IsHeld, cancellationToken).ConfigureAwait(false);
        await sender.AnswerCallbackQueryAsync(callbackId, updated is null ? "Draft unavailable." :
            updated.IsHeld ? "Automatic sending paused." : "Timer restarted.", cancellationToken).ConfigureAwait(false);
        if (updated is not null)
        {
            await PublishInputBundleCardAsync(updated, await BuildInputBundleCardContextAsync(updated, cancellationToken).ConfigureAwait(false),
                sender, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleBundleAddCallbackAsync(
        TelegramInboundMessage message,
        string callbackQueryId,
        string bundleId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramInputBundle? bundle = await TryGetActiveBundleForCallbackAsync(message, callbackQueryId, bundleId, sender, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            return;
        }

        await sender.AnswerCallbackQueryAsync(callbackQueryId, "Send more messages to add to this bundle.", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleBundleCancelCallbackAsync(
        TelegramInboundMessage message,
        string callbackQueryId,
        string bundleId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramInputBundle? active = await TryGetActiveBundleForCallbackAsync(message, callbackQueryId, bundleId, sender, cancellationToken).ConfigureAwait(false);
        if (active is null)
        {
            return;
        }

        TelegramInputBundle? bundle = await _inputBundleStore.TryCancelAsync(
            active.Id, message.UserId, message.ConversationScope, cancellationToken, active.UpdatedAt).ConfigureAwait(false);
        if (bundle is null)
        {
            await sender.AnswerCallbackQueryAsync(callbackQueryId, "Bundle is no longer active.", cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, "That input bundle was already sent, cancelled, or expired.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await sender.AnswerCallbackQueryAsync(callbackQueryId, null, cancellationToken).ConfigureAwait(false);
        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                bundle.TraceId,
                DateTimeOffset.UtcNow,
                "telegram.bundle.cancelled",
                SessionId: bundle.SessionId,
                ChatId: bundle.ConversationScope.ChatId,
                MessageThreadId: bundle.ConversationScope.MessageThreadId,
                UserId: bundle.UserId,
                BundleId: bundle.Id,
                Status: "cancelled"),
            cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, "Draft discarded.", [], cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task HandleBundleClearCallbackAsync(
        TelegramInboundMessage message,
        string callbackQueryId,
        string bundleId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramInputBundle? active = await TryGetActiveBundleForCallbackAsync(message, callbackQueryId, bundleId, sender, cancellationToken).ConfigureAwait(false);
        if (active is null)
        {
            return;
        }

        TelegramInputBundle? bundle = await _inputBundleStore.TryClearAsync(
            active.Id,
            message.UserId,
            message.ConversationScope,
            cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            await sender.AnswerCallbackQueryAsync(callbackQueryId, "Bundle is no longer active.", cancellationToken).ConfigureAwait(false);
            await ReplyAsync(sender, message, "That input bundle was already sent, cancelled, or expired.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await sender.AnswerCallbackQueryAsync(callbackQueryId, "Bundle cleared.", cancellationToken).ConfigureAwait(false);
        await _traceStore.RecordAsync(
            new TelegramDebugTraceEvent(
                bundle.TraceId,
                DateTimeOffset.UtcNow,
                "telegram.bundle.cleared",
                SessionId: bundle.SessionId,
                ChatId: bundle.ConversationScope.ChatId,
                MessageThreadId: bundle.ConversationScope.MessageThreadId,
                UserId: bundle.UserId,
                BundleId: bundle.Id,
                Direction: "telegram",
                Status: "cleared"),
            cancellationToken).ConfigureAwait(false);

        await PublishInputBundleCardAsync(
            bundle,
            await BuildInputBundleCardContextAsync(bundle, cancellationToken).ConfigureAwait(false),
            sender,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleBundleTraceCallbackAsync(
        TelegramInboundMessage message,
        string bundleId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramInputBundle? bundle = await _inputBundleStore.TryGetBundleAsync(bundleId, message.UserId, message.ConversationScope, cancellationToken).ConfigureAwait(false);
        if (bundle is null)
        {
            await ReplyAsync(sender, message, "That input bundle is no longer active. Use /trace latest for recent diagnostics.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        TelegramTurnDiagnostics diagnostics = _traceStore.GetDiagnostics(bundle.TraceId, bundle.SessionId, null);
        await ReplyAsync(
            sender,
            message.ConversationScope,
            FormatTurnDiagnostics(diagnostics),
            null,
            cancellationToken,
            includeNavigationButtons: false,
            editMessageId: null).ConfigureAwait(false);
    }

    private static TelegramInboundMessage MessageFromBundle(TelegramInboundMessage source, TelegramInputBundle bundle)
        => source with
        {
            Draft = bundle,
            Text = bundle.CombinedText,
            AudioFilePath = null,
            Attachments = bundle.Attachments.ToArray(),
            TraceId = bundle.TraceId,
        };

    private const string QueueEditPrefix = "Reply here to edit queued item ";

    private async Task HandleQueueEditCallbackAsync(
        TelegramInboundMessage message,
        string promptId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramQueuedPrompt? prompt = await _stateStore.TryGetQueuedPromptAsync(promptId, message.ConversationScope, cancellationToken).ConfigureAwait(false);
        if (prompt is null || prompt.UserId != message.UserId)
        {
            await ReplyAsync(sender, message, "That queued item was already sent or removed. Use /queue to refresh.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string shortId = GetShortQueuedPromptId(prompt.Id);
        int? id = await sender.SendTextMessageAndGetIdAsync(message.ConversationScope,
            $"{QueueEditPrefix}{shortId} for {prompt.SessionName}. Send replacement text, or use /queue edit {shortId} <new text>.",
            null, cancellationToken).ConfigureAwait(false);
        if (id.HasValue)
        {
            await _stateStore.BindQueueEditAsync(prompt, id.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DeleteQueuedPromptAsync(
        TelegramInboundMessage message,
        string promptId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramQueuedPrompt? removed = await _stateStore.TryRemoveQueuedPromptAsync(promptId, message.UserId, message.ConversationScope, cancellationToken).ConfigureAwait(false);
        if (removed is null)
        {
            await ReplyAsync(sender, message, "That queued item was already sent or removed. Use /queue to refresh.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        TryDeleteAttachments(removed.Attachments);
        await SetSupervisionStateAsync(removed.RunId, CodexSupervisionRunState.Interrupted, removed.SessionId,
            null, "removed_from_queue", CancellationToken.None).ConfigureAwait(false);
        await ReplyWithQueueListAsync(
            message,
            sender,
            includeAll: false,
            $"Deleted queued item {GetShortQueuedPromptId(removed.Id)}.",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task SendQueuedPromptNowAsync(
        TelegramInboundMessage message,
        string promptId,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        TelegramQueuedPrompt? removed = await _stateStore.TryRemoveQueuedPromptAsync(promptId, message.UserId, message.ConversationScope, cancellationToken).ConfigureAwait(false);
        if (removed is null)
        {
            await ReplyAsync(sender, message, "That queued item was already sent or removed. Use /queue to refresh.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        bool handedOff = false;
        try
        {
            if (removed.ApplyToTurnId is { } target && target != _turnCoordinator.GetActiveTurnId(removed.SessionId))
            {
                throw new InvalidOperationException("The original task has ended.");
            }

            CodexSessionSummary? session = await _sessionManager.GetSessionAsync(removed.SessionId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The session is unavailable.");
            EnsureAttachmentFilesExist(removed.Attachments);
            Task steerTask;
            if (removed.ApplyToTurnId is { } turnId)
            {
                steerTask = _turnCoordinator.SteerAsync(removed.SessionId, turnId,
                    TelegramAttachmentInputBuilder.BuildInputItems(removed.Text, removed.Attachments ?? []), cancellationToken);
            }
            else if (removed.Attachments is { Count: > 0 })
            {
                steerTask = _sessionManager.SteerAsync(
                    removed.SessionId,
                    TelegramAttachmentInputBuilder.BuildInputItems(removed.Text, removed.Attachments),
                    cancellationToken);
            }
            else
            {
                steerTask = _sessionManager.SteerAsync(removed.SessionId, removed.Text, cancellationToken);
            }

            Task timeoutTask = Task.Delay(_steerStartTimeout, cancellationToken);
            Task completedTask = await Task.WhenAny(steerTask, timeoutTask).ConfigureAwait(false);
            if (!ReferenceEquals(completedTask, steerTask))
            {
                handedOff = true;
                _ = ObserveSlowQueuedPromptSteerAsync(steerTask, removed, session, message, sender);
                await ReplyWithQueueListAsync(
                    message,
                    sender,
                    includeAll: false,
                    $"Sending queued item {GetShortQueuedPromptId(removed.Id)} to the active turn for {session.Name} is taking longer than usual. I will report success or failure when Codex accepts it.",
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            await steerTask.ConfigureAwait(false);
            handedOff = true;
            await SetSupervisionStateAsync(removed.RunId, CodexSupervisionRunState.Completed, removed.SessionId,
                removed.ApplyToTurnId, "applied_to_active_turn", CancellationToken.None).ConfigureAwait(false);
            _followRegistry.FollowThread(removed.ConversationScope, removed.SessionId);
            await ReplyWithQueueListAsync(
                message,
                sender,
                includeAll: false,
                $"Sent queued item {GetShortQueuedPromptId(removed.Id)} to the active turn for {session.Name}.",
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!handedOff)
        {
            await _stateStore.EnqueueQueuedPromptAsync(removed, CancellationToken.None).ConfigureAwait(false);
            _logger.LogWarning(exception, "Queued prompt {PromptId} could not be sent now; it remains queued.", removed.Id);
            await ReplyWithQueueListAsync(
                message,
                sender,
                includeAll: false,
                $"Could not send queued item {GetShortQueuedPromptId(removed.Id)} now: {exception.Message} It is still queued.",
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ObserveSlowQueuedPromptSteerAsync(
        Task steerTask,
        TelegramQueuedPrompt removed,
        CodexSessionSummary session,
        TelegramInboundMessage message,
        ITelegramBotMessageSender sender)
    {
        bool handedOff = false;
        try
        {
            await steerTask.ConfigureAwait(false);
            handedOff = true;
            await SetSupervisionStateAsync(removed.RunId, CodexSupervisionRunState.Completed, removed.SessionId,
                removed.ApplyToTurnId, "applied_to_active_turn", CancellationToken.None).ConfigureAwait(false);
            _followRegistry.FollowThread(removed.ConversationScope, removed.SessionId);
            await ReplyWithQueueListAsync(
                message,
                sender,
                includeAll: false,
                $"Sent queued item {GetShortQueuedPromptId(removed.Id)} to the active turn for {session.Name}.",
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (!handedOff)
        {
            await _stateStore.EnqueueQueuedPromptAsync(removed, CancellationToken.None).ConfigureAwait(false);
            _logger.LogWarning(exception, "Slow queued prompt {PromptId} could not be sent now; it remains queued.", removed.Id);
            await ReplyWithQueueListAsync(
                message,
                sender,
                includeAll: false,
                $"Could not send queued item {GetShortQueuedPromptId(removed.Id)} now: {exception.Message} It is still queued.",
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not confirm the accepted queued prompt {PromptId}.", removed.Id);
        }
    }

    private static void EnsureAttachmentFilesExist(IReadOnlyList<TelegramAttachmentDescriptor>? attachments)
    {
        foreach (TelegramAttachmentDescriptor attachment in attachments ?? [])
        {
            if (!File.Exists(attachment.FilePath))
            {
                throw new FileNotFoundException("Queued attachment file is missing; the queued item was not sent.", attachment.FilePath);
            }
        }
    }

    private async Task ReplyWithQueueListAsync(
        TelegramInboundMessage message,
        ITelegramBotMessageSender sender,
        bool includeAll,
        string? prefix,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<TelegramQueuedPrompt> prompts = await _stateStore.ListQueuedPromptsAsync(
            message.UserId,
            includeAll ? null : message.ConversationScope,
            cancellationToken).ConfigureAwait(false);
        string? queuePrefix = IsRepositoryMode
            ? string.IsNullOrWhiteSpace(prefix)
                ? $"Repository: {_repositoryDisplayLabel ?? CodexTextFormatting.ResolveProjectName(_configuredRepositoryPath)}"
                : $"Repository: {_repositoryDisplayLabel ?? CodexTextFormatting.ResolveProjectName(_configuredRepositoryPath)}{Environment.NewLine}{prefix}"
            : prefix;
        string text = FormatQueuedPrompts(prompts, includeAll, message.ConversationScope, queuePrefix);
        await ReplyAsync(sender, message, text, BuildQueuedPromptButtons(prompts), cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
    }

    private async Task<ResolvedQueuedPrompt> ResolveOwnedQueuedPromptAsync(
        TelegramInboundMessage message,
        string selector,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            return new ResolvedQueuedPrompt(null, "Usage: /queue <edit|delete|send> <id>");
        }

        IReadOnlyList<TelegramQueuedPrompt> prompts = await _stateStore.ListQueuedPromptsAsync(
            message.UserId,
            null,
            cancellationToken).ConfigureAwait(false);

        if (prompts.Count == 0)
        {
            return new ResolvedQueuedPrompt(null, "You do not have any queued prompts.");
        }

        string trimmed = selector.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
        {
            IReadOnlyList<TelegramQueuedPrompt> conversationPrompts = prompts
                .Where(prompt => prompt.ConversationScope == message.ConversationScope)
                .OrderBy(prompt => prompt.EnqueuedAt)
                .ThenBy(prompt => prompt.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (index >= 1 && index <= conversationPrompts.Count)
            {
                return new ResolvedQueuedPrompt(conversationPrompts[index - 1], string.Empty);
            }
        }

        List<TelegramQueuedPrompt> matches = prompts
            .Where(prompt => prompt.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase)
                || prompt.Id.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return matches.Count switch
        {
            0 => new ResolvedQueuedPrompt(null, $"Queued item '{trimmed}' was not found. Use /queue to list queued prompts."),
            1 => new ResolvedQueuedPrompt(matches[0], string.Empty),
            _ => new ResolvedQueuedPrompt(null, $"Queued item id '{trimmed}' is ambiguous. Use more characters from /queue."),
        };
    }

    private async Task HandleOutboundAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string command = SplitArguments(arguments, 2).FirstOrDefault() ?? "status";
        if (!command.Equals("status", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(arguments))
        {
            await ReplyAsync(sender, message, "Only /outbound status is implemented in this slice.", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        TelegramOutboundQueueStatus status = await _outboundQueue.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, FormatOutboundStatus(status, message.ConversationScope.ChatId), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleDebugAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string[] parts = SplitArguments(arguments, 3);
        string command = parts.FirstOrDefault() ?? "status";
        if (command.Equals("trace", StringComparison.OrdinalIgnoreCase))
        {
            await HandleTraceAsync(message, parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "status", sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("capture", StringComparison.OrdinalIgnoreCase))
        {
            await HandleDebugCaptureAsync(message, parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "status", sender, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("on", StringComparison.OrdinalIgnoreCase)
            || command.Equals("enable", StringComparison.OrdinalIgnoreCase)
            || command.Equals("enabled", StringComparison.OrdinalIgnoreCase))
        {
            _debugPreambleMode.SetRuntimeOverride(true);
            await ReplyAsync(sender, message, FormatDebugModeStatus("Debug preambles enabled."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("off", StringComparison.OrdinalIgnoreCase)
            || command.Equals("disable", StringComparison.OrdinalIgnoreCase)
            || command.Equals("disabled", StringComparison.OrdinalIgnoreCase))
        {
            _debugPreambleMode.SetRuntimeOverride(false);
            await ReplyAsync(sender, message, FormatDebugModeStatus("Debug preambles disabled."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("reset", StringComparison.OrdinalIgnoreCase)
            || command.Equals("config", StringComparison.OrdinalIgnoreCase)
            || command.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            _debugPreambleMode.ClearRuntimeOverride();
            await ReplyAsync(sender, message, FormatDebugModeStatus("Debug preambles reset to configuration."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("status", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(arguments))
        {
            await ReplyAsync(sender, message, FormatDebugModeStatus("Debug preamble status."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReplyAsync(sender, message, "Usage: /debug [status|on|off|reset], /debug trace <status|on|off|latest>, or /debug capture <status|on|off|full on|full off|latest|traceId>", null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleDebugCaptureAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string[] parts = SplitArguments(arguments, 3);
        string command = parts.FirstOrDefault() ?? "status";
        if (command.Equals("on", StringComparison.OrdinalIgnoreCase)
            || command.Equals("metadata", StringComparison.OrdinalIgnoreCase))
        {
            _traceStore.EnableMetadataCapture();
            await ReplyAsync(sender, message, FormatCaptureStatus("Metadata capture enabled."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("off", StringComparison.OrdinalIgnoreCase)
            || command.Equals("disable", StringComparison.OrdinalIgnoreCase))
        {
            _traceStore.DisableCapture();
            await ReplyAsync(sender, message, FormatCaptureStatus("Debug capture disabled."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("full", StringComparison.OrdinalIgnoreCase))
        {
            string subcommand = parts.Length > 1 ? parts[1] : "status";
            if (subcommand.Equals("on", StringComparison.OrdinalIgnoreCase)
                || subcommand.Equals("enable", StringComparison.OrdinalIgnoreCase))
            {
                TimeSpan? ttl = parts.Length > 2 ? ParseCaptureTtl(parts[2]) : null;
                _traceStore.EnableFullCapture(ttl);
                await ReplyAsync(sender, message, FormatCaptureStatus("Full debug capture enabled."), null, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (subcommand.Equals("off", StringComparison.OrdinalIgnoreCase)
                || subcommand.Equals("disable", StringComparison.OrdinalIgnoreCase))
            {
                _traceStore.DisableFullCapture();
                await ReplyAsync(sender, message, FormatCaptureStatus("Full debug capture disabled; metadata capture remains controlled separately."), null, cancellationToken).ConfigureAwait(false);
                return;
            }

            await ReplyAsync(sender, message, FormatCaptureStatus("Full capture status."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("status", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(arguments))
        {
            await ReplyAsync(sender, message, FormatCaptureStatus("Debug capture status."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await HandleTraceAsync(message, arguments, sender, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleTraceAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string[] parts = SplitArguments(arguments, 2);
        string command = parts.FirstOrDefault() ?? "latest";
        if (command.Equals("on", StringComparison.OrdinalIgnoreCase)
            || command.Equals("enable", StringComparison.OrdinalIgnoreCase))
        {
            _traceStore.SetRuntimeEnabledOverride(true);
            await ReplyAsync(sender, message, FormatTraceStatus("Trace file writing enabled for this process."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("off", StringComparison.OrdinalIgnoreCase)
            || command.Equals("disable", StringComparison.OrdinalIgnoreCase))
        {
            _traceStore.SetRuntimeEnabledOverride(false);
            await ReplyAsync(sender, message, FormatTraceStatus("Trace file writing disabled for this process. In-memory turn diagnostics are still collected."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("reset", StringComparison.OrdinalIgnoreCase)
            || command.Equals("config", StringComparison.OrdinalIgnoreCase))
        {
            _traceStore.ClearRuntimeEnabledOverride();
            await ReplyAsync(sender, message, FormatTraceStatus("Trace file writing reset to configuration."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (command.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            await ReplyAsync(sender, message, FormatTraceStatus("Trace status."), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string? traceId = command.Equals("latest", StringComparison.OrdinalIgnoreCase)
            ? _traceStore.LatestTraceId
            : command;
        TelegramTurnDiagnostics diagnostics;
        if (!command.Equals("latest", StringComparison.OrdinalIgnoreCase)
            && await _sessionManager.GetSessionAsync(command, cancellationToken).ConfigureAwait(false) is { } session)
        {
            string? turnId = _turnCoordinator.GetActiveTurnId(session.Id) ?? session.LastTurnCloseout?.TurnId;
            diagnostics = _traceStore.GetDiagnostics(sessionId: session.Id, turnId: turnId);
        }
        else
        {
            diagnostics = _traceStore.GetDiagnostics(traceId);
        }

        await ReplyAsync(sender, message, FormatTurnDiagnostics(diagnostics), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleDoctorAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        StringBuilder builder = new();
        builder.AppendLine($"Codex Telegram doctor {GetApplicationVersion()}");
        builder.AppendLine();
        builder.AppendLine(await FormatDoctorConversationAsync(message, cancellationToken).ConfigureAwait(false));
        builder.AppendLine();
        await AppendDoctorProjectAndSessionAsync(builder, message, cancellationToken).ConfigureAwait(false);
        builder.AppendLine();
        AppendDoctorWorkspace(builder);
        builder.AppendLine();
        await AppendDoctorOutboundAsync(builder, message, cancellationToken).ConfigureAwait(false);
        builder.AppendLine();
        builder.AppendLine(await BuildDoctorNextActionAsync(message, cancellationToken).ConfigureAwait(false));

        await ReplyAsync(sender, message, builder.ToString().TrimEnd(), null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleStopAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        ResolvedSession resolved = string.IsNullOrWhiteSpace(arguments)
            ? await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false)
            : await ResolveSessionAsync(message.ConversationScope, arguments, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        if (remoteTask is not null)
        {
            if (_remoteSessionControlRelay is null)
            {
                await ReplyAsync(sender, message, "Remote session controls are not configured on this host.", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                CodexRemoteSessionControlResponse result = await _remoteSessionControlRelay.SendAsync(
                    remoteTask,
                    message.UserId,
                    message.ChatId,
                    message.MessageThreadId,
                    message.CommandId ?? $"command:remote-stop:{Guid.NewGuid():N}",
                    "stop",
                    null,
                    cancellationToken).ConfigureAwait(false);
                await ReplyAsync(sender, message, $"{result.Message} for {resolved.Session.Name}. Pending queued messages for that session were cleared.", null, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                await ReplyAsync(sender, message, exception.Message, null, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await _sessionManager.StopAsync(resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, $"Stopped {resolved.Session.Name}. Pending queued messages for that session were cleared.", null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleRestartAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        await ReplyAsync(
            sender,
            message,
            "Restart is managed outside this standalone process. Stop the terminal process and start Incursa.Codex.Telegram again, or run it under a service manager that restarts on exit.",
            null,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleKillAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string[] parts = SplitArguments(arguments, 2);
        if (parts.Length != 2 || !string.Equals(parts[1], "confirm", StringComparison.OrdinalIgnoreCase))
        {
            await ReplyAsync(sender, message, "Usage: /kill <sessionId> confirm", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedSession resolved = await ResolveSessionAsync(message.ConversationScope, parts[0], cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(message.UserId, resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        if (remoteTask is not null)
        {
            if (_remoteSessionControlRelay is null)
            {
                await ReplyAsync(sender, message, "Remote session controls are not configured on this host.", null, cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                CodexRemoteSessionControlResponse result = await _remoteSessionControlRelay.SendAsync(
                    remoteTask,
                    message.UserId,
                    message.ChatId,
                    message.MessageThreadId,
                    message.CommandId ?? $"command:remote-kill:{Guid.NewGuid():N}",
                    "kill",
                    null,
                    cancellationToken).ConfigureAwait(false);
                await ReplyAsync(sender, message, $"{result.Message} for {resolved.Session.Name}. Pending queued messages for that session were cleared.", null, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                await ReplyAsync(sender, message, exception.Message, null, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await _sessionManager.KillAsync(resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, $"Killed {resolved.Session.Name}. Pending queued messages for that session were cleared.", null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleRenameAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        string[] parts = SplitArguments(arguments, 2);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[1]))
        {
            await ReplyAsync(sender, message, "Usage: /rename <sessionId> <new name>", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        ResolvedSession resolved = await ResolveSessionAsync(message.ConversationScope, parts[0], cancellationToken).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _sessionManager.RenameAsync(resolved.Session.Id, parts[1], cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, $"Renamed to {parts[1].Trim()}.", null, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleForgetAsync(TelegramInboundMessage message, string arguments, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        ResolvedSession resolved = await ResolveSessionAsync(message.ConversationScope, arguments, cancellationToken).ConfigureAwait(false);
        if (resolved.Session is null)
        {
            await ReplyAsync(sender, message, resolved.Message, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _sessionManager.ForgetAsync(resolved.Session.Id, cancellationToken).ConfigureAwait(false);
        await ReplyAsync(sender, message, $"Forgot {resolved.Session.Name}. Transcript logs were not deleted.", null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ResolvedSession> ResolveActiveSessionAsync(
        TelegramConversationScope conversation,
        CancellationToken cancellationToken,
        long? ownerUserId = null)
    {
        string? activeSessionId = await _stateStore.GetActiveSessionIdAsync(conversation, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(activeSessionId))
        {
            return new ResolvedSession(null, "No active session is selected in this conversation. Use /sessions, /new [name], /use <sessionId>, or just send a message to start a new session.");
        }

        CodexSessionSummary? session;
        try
        {
            session = await _sessionManager.GetSessionAsync(activeSessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsUnreadableCodexThreadException(exception))
        {
            _logger.LogWarning(
                exception,
                "Clearing selected Codex session {SessionId} because its local thread store is unreadable.",
                activeSessionId);
            await _stateStore.ClearActiveSessionAsync(conversation, cancellationToken).ConfigureAwait(false);
            return new ResolvedSession(null, "The selected session could not be read and was cleared. Use /sessions, /new [name], /use <sessionId>, or send a message to start a new session.");
        }

        if (session is null)
        {
            session = await GetRemoteSessionAsync(ownerUserId ?? conversation.ChatId, activeSessionId, cancellationToken).ConfigureAwait(false);
            if (session is null)
            {
                await _stateStore.ClearActiveSessionAsync(conversation, cancellationToken).ConfigureAwait(false);
                return new ResolvedSession(null, "The selected session is no longer known. Use /sessions, /new [name], /use <sessionId>, or send a message to start a new session.");
            }
        }

        if (!IsSessionInConfiguredRepository(session))
        {
            return new ResolvedSession(null, BuildRepositorySessionRejectedMessage());
        }

        return new ResolvedSession(session, string.Empty);
    }

    private async Task<ResolvedSession> ResolveSessionAsync(
        TelegramConversationScope conversation,
        string arguments,
        CancellationToken cancellationToken,
        long? ownerUserId = null)
    {
        string sessionId = SplitArguments(arguments, 2).FirstOrDefault() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return await ResolveActiveSessionAsync(conversation, cancellationToken, ownerUserId).ConfigureAwait(false);
        }

        IReadOnlyCollection<CodexSessionSummary> sessions = await _sessionManager.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        List<CodexSessionSummary> matches = sessions
            .Where(session => session.Id.Equals(sessionId, StringComparison.OrdinalIgnoreCase)
                || session.Id.StartsWith(sessionId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (CodexSupervisionTaskSnapshot task in await _supervisionLedger.ListTasksAsync(ownerUserId ?? conversation.ChatId, cancellationToken).ConfigureAwait(false))
        {
            if ((task.CodexThreadId.Equals(sessionId, StringComparison.OrdinalIgnoreCase)
                    || task.CodexThreadId.StartsWith(sessionId, StringComparison.OrdinalIgnoreCase))
                && matches.All(session => !session.Id.Equals(task.CodexThreadId, StringComparison.Ordinal)))
            {
                matches.Add(ToRemoteSession(task));
            }
        }

        if (IsRepositoryMode)
        {
            if (matches.Count == 1 && !IsSessionInConfiguredRepository(matches[0]))
            {
                return new ResolvedSession(null, BuildRepositorySessionRejectedMessage());
            }

            matches = matches.Where(IsSessionInConfiguredRepository).ToList();
        }

        return matches.Count switch
        {
            0 => new ResolvedSession(null, IsRepositoryMode ? BuildRepositorySessionRejectedMessage() : $"Session '{sessionId}' was not found. Use /sessions to list known sessions."),
            1 => new ResolvedSession(matches[0], string.Empty),
            _ => new ResolvedSession(null, $"Session id '{sessionId}' is ambiguous. Use a longer id from /sessions."),
        };
    }

    private async Task<ResolvedSession> ResolveAttachDefaultSessionAsync(TelegramInboundMessage message, CancellationToken cancellationToken)
    {
        ResolvedSession currentTopicSession = await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        if (currentTopicSession.Session is not null)
        {
            return currentTopicSession;
        }

        TelegramConversationScope privateConversation = new(message.UserId, null);
        ResolvedSession privateSession = await ResolveActiveSessionAsync(privateConversation, cancellationToken).ConfigureAwait(false);
        if (privateSession.Session is not null)
        {
            return privateSession;
        }

        return new ResolvedSession(null, "No session is available to attach. Use /topic attach <sessionId>, /sessions, or select a session in your private chat first.");
    }

    private async Task<CodexSessionSummary> ResolveOrCreateChatSessionAsync(TelegramInboundMessage message, CancellationToken cancellationToken)
    {
        ResolvedSession resolved = await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false);
        if (resolved.Session is not null)
        {
            return resolved.Session;
        }

        string? workingDirectory = await ResolvePreferredWorkingDirectoryAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
        CodexSessionSummary session = await _sessionManager.CreateSessionAsync(
            new CreateCodexSessionRequest(BuildDefaultSessionNameForWorkingDirectory(workingDirectory), workingDirectory),
            cancellationToken).ConfigureAwait(false);
        await _stateStore.SetActiveSessionIdAsync(message.ConversationScope, session.Id, cancellationToken).ConfigureAwait(false);
        _followRegistry.FollowThread(message.ConversationScope, session.Id);
        return session;
    }

    private async Task<CodexSessionSummary> CreateAndSelectSessionAsync(
        TelegramConversationScope conversation,
        string name,
        string? workingDirectory,
        CancellationToken cancellationToken,
        CodexTaskRecipeSnapshot? recipe = null)
    {
        CodexSessionSummary session = await _sessionManager.CreateSessionAsync(
            new CreateCodexSessionRequest(name, workingDirectory, recipe),
            cancellationToken).ConfigureAwait(false);
        await _stateStore.SetActiveSessionIdAsync(conversation, session.Id, cancellationToken).ConfigureAwait(false);
        _followRegistry.FollowThread(conversation, session.Id);
        return session;
    }

    private async Task<ResolvedProject> ResolveActiveProjectAsync(TelegramConversationScope conversation, CancellationToken cancellationToken)
    {
        if (IsRepositoryMode)
        {
            return new ResolvedProject(
                new ProjectChoice(
                    GetProjectKey(_configuredRepositoryPath!),
                    CodexTextFormatting.ResolveProjectName(_configuredRepositoryPath),
                    _configuredRepositoryPath!,
                    DateTimeOffset.MinValue),
                string.Empty);
        }

        string? activeProject = await _stateStore.GetActiveProjectWorkingDirectoryAsync(conversation, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(activeProject))
        {
            IReadOnlyList<ProjectChoice> projects = await ListProjectChoicesAsync(cancellationToken).ConfigureAwait(false);
            string guidance = projects.Count == 0
                ? "Select a project before creating a session. Use /project add <absolute directory path>."
                : "Select a project before creating a session. Use /projects, then tap Use.";
            return new ResolvedProject(null, guidance);
        }

        IReadOnlyList<ProjectChoice> knownProjects = await ListProjectChoicesAsync(cancellationToken).ConfigureAwait(false);
        ProjectChoice? project = knownProjects.FirstOrDefault(candidate => PathComparer.Equals(candidate.WorkingDirectory, activeProject));
        if (project is null)
        {
            await _stateStore.ClearActiveProjectAsync(conversation, cancellationToken).ConfigureAwait(false);
            return new ResolvedProject(null, "The selected project is no longer known. Use /projects or /project add <absolute directory path>.");
        }

        return new ResolvedProject(project, string.Empty);
    }

    private async Task<string?> ResolvePreferredWorkingDirectoryAsync(TelegramConversationScope conversation, CancellationToken cancellationToken)
    {
        if (IsRepositoryMode)
        {
            return _configuredRepositoryPath;
        }

        string? activeProject = await _stateStore.GetActiveProjectWorkingDirectoryAsync(conversation, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(activeProject))
        {
            return null;
        }

        IReadOnlyList<ProjectChoice> knownProjects = await ListProjectChoicesAsync(cancellationToken).ConfigureAwait(false);
        ProjectChoice? project = knownProjects.FirstOrDefault(candidate => PathComparer.Equals(candidate.WorkingDirectory, activeProject));
        if (project is null)
        {
            await _stateStore.ClearActiveProjectAsync(conversation, cancellationToken).ConfigureAwait(false);
            return null;
        }

        return project.WorkingDirectory;
    }

    private async Task<IReadOnlyList<ProjectChoice>> ListProjectChoicesAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<CodexProjectCatalogRecord> projects = await _projectCatalogStore.ListAsync(cancellationToken).ConfigureAwait(false);
        return projects.Select(ToProjectChoice).ToArray();
    }

    private bool IsSessionInConfiguredRepository(CodexSessionSummary session)
        => session.IsRemote || !IsRepositoryMode || PathsEqual(session.WorkingDirectory, _configuredRepositoryPath);

    private async Task<CodexSessionSummary?> GetRemoteSessionAsync(
        long userId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        CodexSupervisionTaskSnapshot? task = (await _supervisionLedger.ListTasksAsync(userId, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(candidate => string.Equals(candidate.CodexThreadId, sessionId, StringComparison.Ordinal));
        return task is null ? null : ToRemoteSession(task);
    }

    private async Task<CodexSupervisionTaskSnapshot?> GetRemoteTaskForSessionAsync(
        long userId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        CodexSupervisionTaskSnapshot? task = await _supervisionLedger.GetTaskForSessionAsync(
            userId,
            sessionId,
            cancellationToken).ConfigureAwait(false);
        if (task?.WorkerId is null || _workerRegistry is null)
        {
            return null;
        }

        CodexWorkerSnapshot localWorker = await _workerRegistry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return string.Equals(task.WorkerId, localWorker.WorkerId, StringComparison.Ordinal)
            ? null
            : task;
    }

    private async Task<CodexSessionModelSettings> GetModelSettingsForSessionAsync(
        CodexSessionSummary session,
        long ownerUserId,
        CancellationToken cancellationToken)
    {
        CodexSupervisionTaskSnapshot? remoteTask = await GetRemoteTaskForSessionAsync(ownerUserId, session.Id, cancellationToken).ConfigureAwait(false);
        return remoteTask is null
            ? await _sessionManager.GetModelSettingsAsync(session.Id, cancellationToken).ConfigureAwait(false)
            : _remoteSessionSettingsRelay is null
                ? throw new InvalidOperationException("Remote model and goal controls are not configured on this host.")
                : await _remoteSessionSettingsRelay.GetModelSettingsAsync(remoteTask, ownerUserId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> IsRemoteTaskAsync(
        CodexSupervisionTaskRecord task,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(task.WorkerId) || _workerRegistry is null)
        {
            return false;
        }

        CodexWorkerSnapshot localWorker = await _workerRegistry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return !string.Equals(task.WorkerId, localWorker.WorkerId, StringComparison.Ordinal);
    }

    private static CodexSessionSummary ToRemoteSession(CodexSupervisionTaskSnapshot task)
        => new(
            task.CodexThreadId,
            task.SessionName,
            CodexSessionStatus.Exited,
            null,
            task.CreatedAt,
            task.UpdatedAt,
            null,
            null,
            null,
            true);

    private string BuildRepositorySessionRejectedMessage()
        => IsRepositoryMode
            ? $"That session belongs to another repository (or has no repository path). This bot is bound to {_repositoryDisplayLabel ?? CodexTextFormatting.ResolveProjectName(_configuredRepositoryPath)}; use /new or send a prompt to create a session here."
            : "The requested session is not available.";

    private static string? NormalizeConfiguredRepositoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            string normalized = Path.GetFullPath(path.Trim());
            string? pathRoot = Path.GetPathRoot(normalized);
            return !string.IsNullOrWhiteSpace(pathRoot)
                && string.Equals(normalized, pathRoot, PathComparison)
                ? normalized
                : normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private static bool PathsEqual(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && PathComparer.Equals(
                NormalizeConfiguredRepositoryPath(left),
                NormalizeConfiguredRepositoryPath(right));

    private async Task ReplyAsync(
        ITelegramBotMessageSender sender,
        TelegramConversationScope conversation,
        string text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
        CancellationToken cancellationToken)
        => await ReplyAsync(sender, conversation, text, buttons, cancellationToken, includeNavigationButtons: true, editMessageId: null).ConfigureAwait(false);

    private async Task ReplyAsync(
        ITelegramBotMessageSender sender,
        TelegramInboundMessage message,
        string text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
        CancellationToken cancellationToken,
        bool includeNavigationButtons = true)
        => await ReplyAsync(sender, message.ConversationScope, text, buttons, cancellationToken, includeNavigationButtons, message.SourceMessageId).ConfigureAwait(false);

    private async Task ReplyAsync(
        ITelegramBotMessageSender sender,
        TelegramConversationScope conversation,
        string text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
        CancellationToken cancellationToken,
        bool includeNavigationButtons,
        int? editMessageId)
    {
        TelegramDebugMessageContext? debugContext = await CreateReplyDebugContextAsync(conversation, cancellationToken).ConfigureAwait(false);
        int maxChunkLength = _debugPreambleMode.IsEnabled
            ? Math.Min(_options.MaxTelegramMessageLength, TelegramOutboundDefaults.MaxMessageChars)
            : _options.MaxTelegramMessageLength;
        IReadOnlyList<string> chunks = _chunker.Split(text, maxChunkLength);
        for (int index = 0; index < chunks.Count; index++)
        {
            bool isLastChunk = index == chunks.Count - 1;
            IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? chunkButtons = isLastChunk
                ? MergeButtons(buttons, includeNavigationButtons ? BuildNavigationButtons(IsRepositoryMode) : null)
                : null;

            if (index == 0 && editMessageId.HasValue && chunks.Count == 1)
            {
                try
                {
                    await sender.EditTextMessageAsync(conversation, editMessageId.Value, chunks[index], chunkButtons, cancellationToken, debugContext).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(
                        exception,
                        "Telegram card edit failed for chat {ChatId} message {MessageId}; sending a replacement message.",
                        conversation.ChatId,
                        editMessageId.Value);
                    await sender.SendTextMessageAsync(conversation, chunks[index], chunkButtons, cancellationToken, debugContext).ConfigureAwait(false);
                }

                continue;
            }

            await sender.SendTextMessageAsync(conversation, chunks[index], chunkButtons, cancellationToken, debugContext).ConfigureAwait(false);
        }
    }

    private static async Task ReactToSourceMessageAsync(
        ITelegramBotMessageSender sender,
        TelegramInboundMessage message,
        TelegramMessageReactionKind kind,
        CancellationToken cancellationToken)
    {
        if (!message.SourceMessageId.HasValue)
        {
            return;
        }

        await sender.ReactToMessageAsync(
            new TelegramMessageReaction(message.ConversationScope, message.SourceMessageId.Value, kind),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task EditCallbackProgressAsync(
        ITelegramBotMessageSender sender,
        TelegramInboundMessage message,
        string text,
        CancellationToken cancellationToken)
    {
        if (!message.SourceMessageId.HasValue)
        {
            return;
        }

        TelegramDebugMessageContext? debugContext = await CreateReplyDebugContextAsync(message.ConversationScope, cancellationToken, "callback-edit").ConfigureAwait(false);
        try
        {
            await sender.EditTextMessageAsync(
                message.ConversationScope,
                message.SourceMessageId.Value,
                text,
                buttons: null,
                cancellationToken: cancellationToken,
                debugContext: debugContext).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Telegram callback progress edit failed for chat {ChatId} message {MessageId}; sending a replacement message.",
                message.ChatId,
                message.SourceMessageId.Value);
            await sender.SendTextMessageAsync(
                message.ConversationScope,
                text,
                buttons: null,
                cancellationToken: cancellationToken,
                debugContext: debugContext).ConfigureAwait(false);
        }
    }

    private async Task<TelegramDebugMessageContext?> CreateReplyDebugContextAsync(
        TelegramConversationScope conversation,
        CancellationToken cancellationToken,
        string source = "reply")
    {
        if (!_debugPreambleMode.IsEnabled)
        {
            return null;
        }

        string? sessionId = await _stateStore.GetActiveSessionIdAsync(conversation, cancellationToken).ConfigureAwait(false);
        return CreateDebugContext(source, sessionId);
    }

    private TelegramDebugMessageContext CreateDebugContext(
        string source,
        string? sessionId,
        string? turnId = null,
        string? kind = null,
        string? messageId = null,
        int? itemCount = null,
        string? traceId = null)
    {
        string? activeTurnId = string.IsNullOrWhiteSpace(sessionId)
            ? null
            : _turnCoordinator.GetActiveTurnId(sessionId);
        return new TelegramDebugMessageContext(source, sessionId, turnId, activeTurnId, kind, messageId, itemCount, traceId);
    }

    private async Task<bool> IsAuthorizedAsync(TelegramInboundCallback callback, CancellationToken cancellationToken)
        => TelegramAuthorization.IsAuthorized(
            callback.UserId,
            callback.ChatId,
            callback.ChatType,
            _options.AllowedUserIds,
            _options.AllowedChatIds,
            await _stateStore.GetTrustedChatIdsAsync(cancellationToken).ConfigureAwait(false));

    private async Task<bool> IsAuthorizedAsync(TelegramInboundMessage message, CancellationToken cancellationToken)
        => TelegramAuthorization.IsAuthorized(
            message.UserId,
            message.ChatId,
            message.ChatType,
            _options.AllowedUserIds,
            _options.AllowedChatIds,
            await _stateStore.GetTrustedChatIdsAsync(cancellationToken).ConfigureAwait(false));

    private static bool IsWhoAmI(ParsedTelegramCommand command)
        => command.IsCommand && string.Equals(command.Name, "whoami", StringComparison.OrdinalIgnoreCase);

    private bool CanRunChatTrustSetup(TelegramInboundMessage message, ParsedTelegramCommand command)
        => IsAllowedUser(message.UserId)
            && !IsPrivateChat(message)
            && (IsTrust(command) || IsDoctor(command));

    private static bool IsTrust(ParsedTelegramCommand command)
        => command.IsCommand && string.Equals(command.Name, "trust", StringComparison.OrdinalIgnoreCase);

    private static bool IsDoctor(ParsedTelegramCommand command)
        => command.IsCommand
            && (string.Equals(command.Name, "doctor", StringComparison.OrdinalIgnoreCase)
                || string.Equals(command.Name, "diag", StringComparison.OrdinalIgnoreCase)
                || string.Equals(command.Name, "diagnostics", StringComparison.OrdinalIgnoreCase));

    private bool IsAllowedUser(long userId)
        => _options.AllowedUserIds.Contains(userId);

    private bool IsConfiguredAllowedSharedChat(long chatId)
        => _options.AllowedChatIds.Contains(chatId);

    private static bool IsPrivateChat(TelegramInboundMessage message)
        => TelegramRoutingPolicy.IsPrivateChat(message.ChatType);

    private static bool IsForumTopicChat(TelegramInboundMessage message)
        => string.Equals(message.ChatType, "supergroup", StringComparison.OrdinalIgnoreCase);

    private static bool CanRoutePlainText(TelegramInboundMessage message)
        => TelegramRoutingPolicy.CanAutoRoute(message.ChatType, message.MessageThreadId);

    private static string BuildNotRoutedMessage(TelegramInboundMessage message)
        => TelegramRoutingPolicy.BuildNotRoutedMessage(message.ChatType);

    private static bool IsChatNotForumError(Exception exception)
        => exception.Message.Contains("chat is not a forum", StringComparison.OrdinalIgnoreCase);

    private static string BuildTopicCreationUnsupportedMessage(TelegramInboundMessage message)
        => IsPrivateChat(message)
            ? "This is a private chat, so /topic new cannot create a Telegram forum topic here. Use /new [name] to create a Codex session in this chat, or run /topic new inside a forum-enabled supergroup."
            : $"This is a {message.ChatType} chat, so /topic new only works in a forum-enabled supergroup. Use /new [name] to create a Codex session here.";

    private static string FormatActionFailurePrefix(ParsedTelegramCommand command, TelegramInboundMessage message)
        => command.IsCommand
            ? "Command"
            : !string.IsNullOrWhiteSpace(message.AudioFilePath)
                ? "Audio message"
                : message.Attachments is { Count: > 0 } ? "Attachment message" : "Message";

    private static void TryDeleteAudioFile(string? audioFilePath)
    {
        if (string.IsNullOrWhiteSpace(audioFilePath))
        {
            return;
        }

        try
        {
            File.Delete(audioFilePath);
        }
        catch
        {
        }
    }

    private static void TryDeleteAttachments(IReadOnlyList<TelegramAttachmentDescriptor>? attachments)
    {
        foreach (TelegramAttachmentDescriptor attachment in attachments ?? [])
        {
            try
            {
                File.Delete(attachment.FilePath);
            }
            catch
            {
            }
        }
    }

    private Task ShowHelpAsync(TelegramInboundMessage message, bool all, ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        if (all)
        {
            return ReplyAsync(sender, message, BuildHelpText(), null, cancellationToken);
        }

        string text = string.Join(Environment.NewLine, [
            "Send a message to work with Codex.",
            IsRepositoryMode ? "Repository · /repo   /sessions   /new" : "Choose work · /projects   /sessions   /new",
            "Follow progress · /status   /queue   /drafts   /stop",
            "Plan or adjust · /plan   /answer   /steer   /model",
            "Troubleshoot · /doctor   /help all"
        ]);
        return ReplyAsync(sender, message, text,
            [[new("Sessions", "nav:sessions"), new("Drafts", "nav:drafts")], [new("All commands", "nav:commands")]],
            cancellationToken, includeNavigationButtons: false);
    }

    private string BuildHelpText()
    {
        List<string> lines =
        [
            "Commands:",
            IsRepositoryMode
                ? "Use the buttons below for quick navigation between sessions, the configured repository, and help."
                : "Use the buttons below for quick navigation between sessions, projects, and help.",
            $"/help - {TelegramCommandCatalog.GetDescription("help")}",
            $"/whoami - {TelegramCommandCatalog.GetDescription("whoami")}",
            $"/version - {TelegramCommandCatalog.GetDescription("version")}",
            $"/trust - {TelegramCommandCatalog.GetDescription("trust")}",
            $"/setup openai-key - configure voice transcription in this private chat",
        ];

        if (IsRepositoryMode)
        {
            lines.Add($"/repo - {TelegramCommandCatalog.GetDescription("repo")}");
        }
        else
        {
            lines.Add($"/projects - {TelegramCommandCatalog.GetDescription("projects")}");
            lines.Add($"/project add <path> - {TelegramCommandCatalog.GetDescription("project")}");
            lines.Add($"/project <number|name|path> - {TelegramCommandCatalog.GetDescription("project")}");
        }

        lines.AddRange([
            "/topics - list Telegram topics/sessions in this chat",
            "/topic list - list Telegram topics/sessions in this chat",
            "/topic new <name> [| <absolute directory path>] - create a new Telegram forum topic and session in a forum-enabled supergroup",
            "/topic attach [sessionId] - bind the current Telegram forum topic to an existing Codex session",
            "/topic current - show the active topic/session in this conversation",
            "/sessions - show active and Telegram-managed sessions",
            "/sessions all [count] - show recent Codex history",
            "/new [name] - create and select a Codex session in this conversation",
            "/task <new|remote|status|release|discard> ... - manage an isolated task workspace",
            "/update status|confirm|rollback confirm - request or inspect an external host update",
            "/use <sessionId> - select the active session for this conversation",
            "/resume <sessionId> - resume a session in this conversation",
            "/send <text> - send text to the active session",
            "/plan <request> - ask Codex to plan and clarify before implementation",
            "/answer <answer> - answer a pending Plan mode question",
            "/steer <text> - steer the active turn in the selected session",
            "/queue - review, edit, remove or apply queued prompts",
            "/drafts - review saved input in the selected session",
            "/model [model] [thinking <effort>] - show or change the selected session model",
            "/thinking <minimal|low|medium|high|xhigh> - change the selected session thinking effort",
            "/goal [objective|set <objective>|clear|pause|resume|complete] - show or change the selected session goal",
            "/tail [count] - show recent output and keep following the session live",
            "/status [sessionId] - show session status",
            "/handoff [sessionId] - emit a bounded task/review context handoff",
            "/usage - show Codex account usage remaining and reset times",
            "/doctor - explain authorization, routing, active project/session, workspace roots, and queue state",
            "/debug [status|on|off|reset] - show or change diagnostic message preambles",
            "/debug trace <on|off|status|latest> - control or inspect local trace diagnostics",
            "/trace [latest|traceId|status|on|off|reset] - inspect turn delivery diagnostics",
            "/output mode [compact|verbose|live|balanced|final|reset] - show or change Telegram output presentation mode",
            "/turn [updates|progress|full|final] [sessionId] [turnId] - show operational turn history",
            "/outbound - show outbound Telegram queue status",
            "/stop [sessionId] - gracefully stop a session",
            "/restart confirm - explain how to restart this standalone process",
            "/kill <sessionId> confirm - hard-stop a session",
            "/rename <sessionId> <new name> - rename a session",
            "/forget <sessionId> - hide a stopped/exited session without deleting logs",
            "Plain text and audio in a private chat, trusted group, or topic stay on that conversation's session; if the conversation has none yet, the first message starts one and live output follows automatically.",
            "In forum topics, if plain text gets no response, Telegram bot privacy is likely hiding non-command messages; use /send <text> or disable privacy for this bot.",
            "Images, documents, and other attachments are forwarded to Codex; voice notes are transcribed with the configured OpenAI transcription model first.",
            "Voice/text control phrase: Codex settings model gpt-5.4-mini thinking high: <prompt>"
        ]);

        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildVersionText()
        => string.Join(Environment.NewLine, [
            $"Incursa Codex Telegram {GetApplicationVersion()}",
            "If a documented command is unknown, the Telegram process is probably running an older binary than the repository or release you are reading."
        ]);

    private string FormatDebugModeStatus(string heading)
    {
        string overrideText = _debugPreambleMode.RuntimeOverrideEnabled switch
        {
            true => "on",
            false => "off",
            null => "(none)",
        };

        return string.Join(Environment.NewLine, [
            heading,
            $"Effective: {(_debugPreambleMode.IsEnabled ? "on" : "off")}",
            $"Runtime override: {overrideText}",
            $"Config default: {(_debugPreambleMode.ConfiguredDefaultEnabled ? "on" : "off")}",
            "When enabled, Telegram text messages are prefixed with source, chat/topic, session, turn, and active-turn metadata."
        ]);
    }

    private string FormatTraceStatus(string heading)
    {
        string overrideText = _traceStore.RuntimeEnabledOverride switch
        {
            true => "on",
            false => "off",
            null => "(none)",
        };

        return string.Join(Environment.NewLine, [
            heading,
            $"Trace files: {(_traceStore.IsFileTraceEnabled ? "on" : "off")}",
            $"Runtime override: {overrideText}",
            $"Latest trace: {_traceStore.LatestTraceId ?? "(none)"}",
            "In-memory diagnostics remain available for recent turns even when file tracing is disabled."
        ]);
    }

    private string FormatCaptureStatus(string heading)
    {
        TelegramDebugCaptureStatus status = _traceStore.CaptureStatus;
        string runtimeTrace = status.RuntimeEnabledOverride switch
        {
            true => "on",
            false => "off",
            null => "(none)",
        };
        string runtimeFull = status.RuntimeFullCaptureOverride switch
        {
            true => "on",
            false => "off",
            null => "(none)",
        };

        List<string> lines =
        [
            heading,
            $"Mode: {status.Mode}",
            $"Trace files: {(status.FileTraceEnabled ? "on" : "off")}",
            $"Full bodies: {(status.FullCaptureEnabled ? "on" : "off")}",
            $"Runtime trace override: {runtimeTrace}",
            $"Runtime full override: {runtimeFull}",
            $"Full capture expires: {status.FullCaptureExpiresUtc?.ToString("u", CultureInfo.InvariantCulture) ?? "(not set)"}",
            $"Latest trace: {status.LatestTraceId ?? "(none)"}",
            "Metadata capture records ids, counts, lengths, event types, paths, and errors. Full capture also records redacted text bodies.",
        ];

        if (status.FullCaptureEnabled)
        {
            lines.Add("FULL CAPTURE IS ENABLED. Message bodies and Codex/output text are being written to local trace files with secret redaction.");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static TimeSpan? ParseCaptureTtl(string value)
    {
        string trimmed = value.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        char suffix = trimmed[^1];
        string numberText = char.IsLetter(suffix) ? trimmed[..^1] : trimmed;
        if (!double.TryParse(numberText, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount) || amount <= 0)
        {
            return null;
        }

        return char.ToLowerInvariant(suffix) switch
        {
            'h' => TimeSpan.FromHours(amount),
            'm' => TimeSpan.FromMinutes(amount),
            _ => TimeSpan.FromMinutes(amount),
        };
    }

    private static string FormatTurnDiagnostics(TelegramTurnDiagnostics diagnostics)
    {
        StringBuilder builder = new();
        builder.AppendLine("Turn diagnostics");
        builder.AppendLine($"Session: {diagnostics.SessionId ?? "(unknown)"}");
        builder.AppendLine($"Turn: {diagnostics.TurnId ?? "(unknown)"}");
        builder.AppendLine($"Trace: {diagnostics.TraceId ?? "(none)"}");
        builder.AppendLine($"Telegram input received: {(diagnostics.TelegramInputReceived ? "yes" : "no")}");
        builder.AppendLine($"Bundled: {(diagnostics.TelegramInputBundled ? "yes" : "no")}");
        builder.AppendLine($"Sent: {(diagnostics.TelegramInputSent ? "yes" : "no")}");
        builder.AppendLine($"Queued: {(diagnostics.TelegramInputQueued ? "yes" : "no")}");
        builder.AppendLine($"Steered: {(diagnostics.TelegramInputSteered ? "yes" : "no")}");
        builder.AppendLine($"Codex send/plan requested: {(diagnostics.CodexRequestStarted ? "yes" : "no")}");
        builder.AppendLine($"Codex turn started: {(diagnostics.CodexTurnStarted ? "yes" : "no")}");
        builder.AppendLine($"Codex steer requested: {(diagnostics.CodexSteerCalled ? "yes" : "no")}");
        builder.AppendLine($"Terminal event seen: {(diagnostics.TerminalEventSeen ? "yes" : "no")}");
        builder.AppendLine($"Terminal type: {diagnostics.TerminalEventType ?? "(none)"}");
        builder.AppendLine($"Codex events received: {diagnostics.CodexEventsReceived.ToString(CultureInfo.InvariantCulture)}");
        builder.AppendLine($"Codex output chars received: {diagnostics.AssistantOutputCharsReceived.ToString(CultureInfo.InvariantCulture)}");
        builder.AppendLine($"Final assistant output captured: {(diagnostics.FinalAssistantOutputCaptured ? "yes" : "no")}");
        builder.AppendLine($"Telegram outbound chars queued: {diagnostics.TelegramOutboundCharsQueued.ToString(CultureInfo.InvariantCulture)}");
        builder.AppendLine($"Telegram chunks sent: {diagnostics.TelegramChunksSent.ToString(CultureInfo.InvariantCulture)}");
        builder.AppendLine($"Telegram chars sent: {diagnostics.TelegramCharsSent.ToString(CultureInfo.InvariantCulture)}");
        builder.AppendLine($"Pending chunks: {diagnostics.PendingChunks.ToString(CultureInfo.InvariantCulture)}");
        builder.AppendLine($"Compacted: {(diagnostics.Compacted ? "yes" : "no")}");
        builder.AppendLine($"Rate limited: {(diagnostics.RateLimited ? "yes" : "no")}");
        builder.AppendLine($"Send timed out: {(diagnostics.SendTimedOut ? "yes" : "no")}");
        builder.AppendLine($"Likely status: {diagnostics.LikelyStatus}");
        if (!string.IsNullOrWhiteSpace(diagnostics.LastError))
        {
            builder.AppendLine($"Last error: {diagnostics.LastError}");
        }

        return builder.ToString().TrimEnd();
    }

    private static string GetApplicationVersion()
        => typeof(TelegramCodexBotCommandHandler).Assembly.GetName().Version?.ToString() ?? "unknown";

    private static string FormatProjects(IReadOnlyList<ProjectChoice> projects, string? activeProject)
    {
        if (projects.Count == 0)
        {
            return "No projects are configured. Use /project add <absolute directory path>.";
        }

        StringBuilder builder = new();
        builder.AppendLine("Projects:");
        for (int index = 0; index < projects.Count; index++)
        {
            ProjectChoice project = projects[index];
            string activeMarker = PathComparer.Equals(project.WorkingDirectory, activeProject) ? "*" : " ";
            builder.AppendLine($"{activeMarker} {index + 1}. {project.Name}");
            builder.AppendLine($"   {project.WorkingDirectory}");
        }

        builder.AppendLine("Use /project add <absolute path> to add another.");
        return builder.ToString().TrimEnd();
    }

    private static string FormatTrustResult(TelegramInboundMessage message, bool alreadyConfigured, bool alreadyTrusted)
    {
        string action = alreadyConfigured
            ? "This chat is already allowed by TelegramBot:AllowedChatIds."
            : alreadyTrusted
                ? "This chat is already trusted from Telegram."
                : "Trusted this chat for allowlisted users.";
        string topicLine = message.MessageThreadId.HasValue
            ? $"Topic thread ID: {message.MessageThreadId.Value.ToString(CultureInfo.InvariantCulture)}"
            : "Topic thread ID: (none)";

        return string.Join(Environment.NewLine, [
            action,
            $"Chat ID: {message.ChatId.ToString(CultureInfo.InvariantCulture)}",
            topicLine,
            "Trust applies to this Telegram chat; the chat root and each forum topic keep their own active project and session.",
            "Group-root messages can auto-route after trust, using the chat root as its own project/session scope.",
            "Use /trust remove here to remove Telegram-granted trust."
        ]);
    }

    private async Task ReplyWithProjectAsync(TelegramInboundMessage message, string action, ProjectChoice project,
        ITelegramBotMessageSender sender, CancellationToken cancellationToken)
    {
        var active = await ResolveActiveSessionAsync(message.ConversationScope, cancellationToken, message.UserId).ConfigureAwait(false);
        string hint = active.Session is null
            ? "Send a message to start here."
            : $"New sessions will use {project.Name}. You’re still chatting in {active.Session.Name}.";
        string text = $"{action} project {project.Name}.\n{project.WorkingDirectory}\n{hint}";
        await ReplyAsync(sender, message, text, [[new($"Start in {project.Name}", $"newat:{project.Key}")]],
            cancellationToken, includeNavigationButtons: false).ConfigureAwait(false);
    }

    private static string FormatProjectStatus(ProjectChoice project)
        => string.Join(Environment.NewLine, [
            $"Project: {project.Name}",
            $"Path: {project.WorkingDirectory}",
            "New sessions will start in this directory."
        ]);

    private static SessionListView BuildSessionListView(
        IReadOnlyCollection<CodexSessionSummary> sessions,
        string? activeSessionId,
        IReadOnlyCollection<string> trackedSessionIds,
        SessionListRequest request)
    {
        HashSet<string> tracked = new(trackedSessionIds, StringComparer.OrdinalIgnoreCase);
        IOrderedEnumerable<CodexSessionSummary> ordered = sessions.OrderByDescending(session => session.LastActivityUtc);
        List<CodexSessionSummary> filtered = request.IncludeAll
            ? ordered.ToList()
            : ordered
                .Where(session => IsLive(session.Status)
                    || tracked.Contains(session.Id)
                    || string.Equals(session.Id, activeSessionId, StringComparison.OrdinalIgnoreCase))
                .ToList();

        return new SessionListView(
            filtered.Take(request.Limit).ToArray(),
            sessions.Count,
            filtered.Count,
            request.IncludeAll,
            request.Limit,
            activeSessionId);
    }

    private static string FormatSessions(SessionListView view)
    {
        if (view.Sessions.Count == 0)
        {
            return view.TotalSessionCount == 0
                ? "No Codex sessions are known yet. Use /new [name] to create one."
                : "No active or Telegram-managed sessions. Use /new [name], or /sessions all 10 to browse recent Codex history.";
        }

        StringBuilder builder = new();
        builder.AppendLine(view.IncludeAll ? "Recent Codex sessions:" : "Sessions:");
        for (int index = 0; index < view.Sessions.Count; index++)
        {
            CodexSessionSummary session = view.Sessions[index];
            string activeMarker = string.Equals(session.Id, view.ActiveSessionId, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
            builder.AppendLine($"{activeMarker} {index + 1}. {session.Name} · {FormatStatusValue(session.Status)} · {FormatRelativeAge(session.LastActivityUtc)}");
        }

        if (view.FilteredSessionCount > view.Sessions.Count)
        {
            builder.AppendLine($"Showing {view.Sessions.Count} of {view.FilteredSessionCount}. Use /sessions all {Math.Min(view.FilteredSessionCount, view.Limit + DefaultSessionListLimit)} for more.");
        }

        if (!view.IncludeAll && view.TotalSessionCount > view.FilteredSessionCount)
        {
            builder.AppendLine("Older idle history is hidden. Use /sessions all 10.");
        }

        return builder.ToString().TrimEnd();
    }

    private static string FormatTopicList(
        IReadOnlyList<TelegramConversationState> states,
        IReadOnlyDictionary<string, CodexSessionSummary> sessionsById,
        TelegramConversationScope currentScope)
    {
        if (states.Count == 0)
        {
            return "No Telegram topics or chat sessions are registered for this chat yet. Use /topic new <name> [| <absolute directory path>] or send a message in a topic.";
        }

        StringBuilder builder = new();
        builder.AppendLine("Telegram threads in this chat:");
        for (int index = 0; index < states.Count; index++)
        {
            TelegramConversationState state = states[index];
            string activeMarker = state.Scope.Equals(currentScope) ? "*" : " ";
            string scopeLabel = state.Scope.MessageThreadId is null
                ? "main chat"
                : $"topic {state.Scope.MessageThreadId.Value.ToString(CultureInfo.InvariantCulture)}";
            string sessionText = FormatTopicSessionSummary(state.ActiveSessionId, sessionsById);
            string projectText = string.IsNullOrWhiteSpace(state.ActiveProjectWorkingDirectory)
                ? string.Empty
                : $" · project {CodexTextFormatting.ResolveProjectName(state.ActiveProjectWorkingDirectory)}";
            string queueText = state.QueuedPromptCount > 0
                ? $" · queued {state.QueuedPromptCount.ToString(CultureInfo.InvariantCulture)}"
                : string.Empty;

            builder.AppendLine($"{activeMarker} {index + 1}. {scopeLabel} · {sessionText}{projectText}{queueText}");
        }

        builder.AppendLine("Open a Telegram topic and send a message there to keep work isolated.");
        return builder.ToString().TrimEnd();
    }

    private static string FormatTopicSessionSummary(
        string? sessionId,
        IReadOnlyDictionary<string, CodexSessionSummary> sessionsById)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return "<no session>";
        }

        if (!sessionsById.TryGetValue(sessionId, out CodexSessionSummary? session))
        {
            return $"session {GetShortSessionId(sessionId)} missing";
        }

        return $"{session.Name} · {FormatStatusValue(session.Status)} · {FormatRelativeAge(session.LastActivityUtc)}";
    }

    private string FormatStatus(CodexSessionSummary session, CodexSessionModelSettings? settings = null, string? usageSummary = null)
    {
        StringBuilder builder = new();
        if (IsRepositoryMode)
        {
            builder.AppendLine($"Repository: {_repositoryDisplayLabel ?? CodexTextFormatting.ResolveProjectName(_configuredRepositoryPath)}");
        }

        builder.AppendLine($"Session: {session.Name}");
        builder.AppendLine($"Status: {FormatStatusValue(session.Status)}");
        builder.AppendLine($"Working directory: {session.WorkingDirectory ?? "<default>"}");
        if (settings is not null)
        {
            builder.AppendLine($"Model: {FormatModelDisplay(settings)}");
            builder.AppendLine($"Thinking: {FormatValue(settings.ReasoningEffort)}");
        }

        if (!string.IsNullOrWhiteSpace(usageSummary))
        {
            builder.AppendLine(usageSummary);
        }

        builder.AppendLine($"Created: {FormatRelativeAge(session.CreatedUtc)}");
        builder.AppendLine($"Last activity: {FormatRelativeAge(session.LastActivityUtc)}");
        if (session.LastTurnCloseout is not null)
        {
            builder.AppendLine($"Last turn: {FormatTurnCloseout(session.LastTurnCloseout)}");
            builder.AppendLine($"Closeout: {session.LastTurnCloseout.Message}");
        }

        builder.AppendLine($"Use command: /use {GetShortSessionId(session.Id)}");
        if (session.ExitCode.HasValue)
        {
            builder.AppendLine($"Exit code: {session.ExitCode}");
        }

        if (!string.IsNullOrWhiteSpace(session.LastError))
        {
            builder.AppendLine($"Last error: {session.LastError}");
        }

        return builder.ToString().TrimEnd();
    }

    private async Task<TelegramSessionStatusCard> FormatSessionStatusCardAsync(
        CodexSessionSummary session,
        CodexSessionModelSettings? settings,
        string? usageSummary,
        TelegramConversationScope conversation,
        CancellationToken cancellationToken)
    {
        StringBuilder builder = new();
        builder.AppendLine("Status");
        if (IsRepositoryMode)
        {
            builder.AppendLine($"Repository: {_repositoryDisplayLabel ?? CodexTextFormatting.ResolveProjectName(_configuredRepositoryPath)}");
        }

        builder.AppendLine($"Session: {session.Name} ({GetShortSessionId(session.Id)})");
        string? activeTurnId = _turnCoordinator.GetActiveTurnId(session.Id);
        string? diagnosticTurnId = activeTurnId ?? session.LastTurnCloseout?.TurnId;
        TelegramOutboundQueueStatus outbound = await _outboundQueue.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        TelegramOutboundDestinationStatus? destination = outbound.Destinations.FirstOrDefault(item =>
            item.ChatId == conversation.ChatId
            && item.MessageThreadId == conversation.MessageThreadId);
        IReadOnlyList<TelegramQueuedPrompt> queued = await _stateStore.ListQueuedPromptsAsync(null, conversation, cancellationToken).ConfigureAwait(false);
        TelegramTurnDiagnostics diagnostics = _traceStore.GetDiagnostics(sessionId: session.Id, turnId: diagnosticTurnId);
        CodexActiveTurnStateVm? activeTurn = _turnCoordinator.TryGetActiveTurnState(session.Id);
        TelegramSessionCardBehavior behavior = TelegramSessionCardBehavior.Resolve(session, activeTurnId, activeTurn, destination, diagnostics);

        bool active = activeTurnId is not null;
        builder.AppendLine($"Active: {(active ? "yes" : "no")}");
        builder.AppendLine($"Current: {FormatCurrentActivity(behavior, activeTurn)}");
        if (activeTurn is not null)
        {
            builder.AppendLine($"Elapsed: {FormatDuration(DateTimeOffset.UtcNow - activeTurn.StartedAt)}");
        }

        builder.AppendLine($"Queue: {queued.Count.ToString(CultureInfo.InvariantCulture)} pending");
        int pendingMessages = destination?.PendingMessageCount ?? 0;
        int pendingChunks = destination?.PendingChunkCount ?? 0;
        if (pendingMessages > 0 || pendingChunks > 0)
        {
            builder.AppendLine($"Telegram: {pendingMessages.ToString(CultureInfo.InvariantCulture)} messages, {pendingChunks.ToString(CultureInfo.InvariantCulture)} chunks pending");
        }

        builder.AppendLine($"Mode: {_outputModeState.CurrentMode}");
        if (settings is not null)
        {
            builder.AppendLine($"Model: {FormatModelDisplay(settings)}");
        }

        if (!string.IsNullOrWhiteSpace(usageSummary))
        {
            builder.AppendLine(usageSummary);
        }

        builder.AppendLine($"Last activity: {FormatRelativeAge(session.LastActivityUtc)}");
        if (session.LastTurnCloseout is not null)
        {
            builder.AppendLine($"Last turn: {FormatTurnCloseout(session.LastTurnCloseout)}");
        }

        if (!active && diagnostics.TraceId is not null && !string.Equals(diagnostics.LikelyStatus, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            builder.AppendLine($"Delivery: {diagnostics.LikelyStatus}");
        }

        if (destination?.ChatBackoffUntilUtc is { } backoff)
        {
            builder.AppendLine($"Telegram delivery delayed until: {backoff:u}");
        }

        if (!string.IsNullOrWhiteSpace(session.LastError))
        {
            builder.AppendLine($"Last error: {session.LastError}");
        }

        return new TelegramSessionStatusCard(builder.ToString().TrimEnd(), behavior.Buttons);
    }

    private static string FormatCurrentActivity(TelegramSessionCardBehavior behavior, CodexActiveTurnStateVm? activeTurn)
    {
        if (activeTurn?.LastEvent is null)
        {
            return behavior.StateText;
        }

        string? text = activeTurn.LastEvent.Title;
        if (string.IsNullOrWhiteSpace(text))
        {
            text = activeTurn.LastEvent.Body;
        }

        return string.IsNullOrWhiteSpace(text)
            ? behavior.StateText
            : FormatStatusActivity(text);
    }

    private static string FormatStatusActivity(string text)
    {
        string normalized = SingleLine(text.Trim());
        const int maxActivityCharacters = 80;
        return normalized.Length <= maxActivityCharacters
            ? normalized
            : normalized[..(maxActivityCharacters - 1)].TrimEnd() + "...";
    }

    private static string FormatTurnCloseout(CodexTurnCloseoutSummary closeout)
    {
        string flags = closeout.Warning
            ? "warning"
            : closeout.FinalResponseSeen ? "final response" : "no final response";
        return $"{closeout.Status} {FormatRelativeAge(closeout.CompletedAtUtc)} ({flags})";
    }

    private string FormatOutputModeStatus(string? heading = null)
    {
        StringBuilder builder = new();
        if (!string.IsNullOrWhiteSpace(heading))
        {
            builder.AppendLine(heading);
        }

        builder.AppendLine($"Output mode: {_outputModeState.CurrentMode}");
        builder.AppendLine($"Source: {(_outputModeState.HasRuntimeOverride ? "runtime override" : "configuration")}");
        builder.AppendLine();
        builder.AppendLine("Compact: final messages plus sparse still-working pulses.");
        builder.AppendLine("Verbose: durable progress/update/final messages.");
        builder.AppendLine("LiveCard: progress/update events update a card; final output stays durable.");
        builder.AppendLine("Balanced: concise milestones plus sparse still-working pulses; final output stays durable.");
        builder.AppendLine("FinalOnly: only final output, errors, approvals, and artifacts are pushed.");
        return builder.ToString().TrimEnd();
    }

    private static IReadOnlyList<IReadOnlyList<TelegramReplyButton>> BuildOutputModeButtons()
        =>
        [
            [
                new TelegramReplyButton("Compact", "outmode:compact"),
                new TelegramReplyButton("Verbose", "outmode:verbose"),
                new TelegramReplyButton("LiveCard", "outmode:live"),
            ],
            [
                new TelegramReplyButton("Balanced", "outmode:balanced"),
                new TelegramReplyButton("FinalOnly", "outmode:final"),
                new TelegramReplyButton("Reset", "outmode:reset"),
            ],
        ];

    private static bool TryParseOutputMode(string value, out TelegramOutputPresentationMode mode)
    {
        string normalized = value.Trim();
        if (normalized.Equals("compact", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("quiet", StringComparison.OrdinalIgnoreCase))
        {
            mode = TelegramOutputPresentationMode.Compact;
            return true;
        }

        if (normalized.Equals("live", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("card", StringComparison.OrdinalIgnoreCase))
        {
            mode = TelegramOutputPresentationMode.LiveCard;
            return true;
        }

        if (normalized.Equals("final", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("finalonly", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("final-only", StringComparison.OrdinalIgnoreCase))
        {
            mode = TelegramOutputPresentationMode.FinalOnly;
            return true;
        }

        if (normalized.Equals("balanced", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("milestones", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("milestone", StringComparison.OrdinalIgnoreCase))
        {
            mode = TelegramOutputPresentationMode.Balanced;
            return true;
        }

        return Enum.TryParse(normalized, ignoreCase: true, out mode);
    }

    private string FormatTurnHistory(CodexSessionSummary session, string view, string? turnId)
    {
        string normalizedView = string.IsNullOrWhiteSpace(view) ? "updates" : view.Trim().ToLowerInvariant();
        string? effectiveTurnId = string.IsNullOrWhiteSpace(turnId)
            ? _turnCoordinator.GetActiveTurnId(session.Id) ?? session.LastTurnCloseout?.TurnId
            : turnId;
        IReadOnlyList<CodexSessionEventRecord> events = _eventLog
            .GetRecent(session.Id, 200)
            .Where(evt => string.IsNullOrWhiteSpace(effectiveTurnId) || string.Equals(evt.TurnId, effectiveTurnId, StringComparison.OrdinalIgnoreCase))
            .Where(evt => IncludeHistoryEvent(evt, normalizedView))
            .TakeLast(40)
            .ToArray();

        StringBuilder builder = new();
        builder.AppendLine($"Turn {FormatHistoryViewName(normalizedView)}");
        builder.AppendLine($"Session: {session.Name} ({GetShortSessionId(session.Id)})");
        builder.AppendLine($"Turn: {effectiveTurnId ?? "(latest)"}");
        builder.AppendLine();

        if (events.Count == 0)
        {
            builder.AppendLine("No matching operational history is available in this process. Use /tail or /trace for deeper diagnostics.");
            return builder.ToString().TrimEnd();
        }

        foreach (CodexSessionEventRecord evt in events)
        {
            builder.AppendLine(FormatHistoryEvent(evt));
        }

        return builder.ToString().TrimEnd();
    }

    private static IReadOnlyList<IReadOnlyList<TelegramReplyButton>> BuildTurnHistoryButtons(string sessionId)
    {
        return
        [
            [
                new TelegramReplyButton("Show Updates", $"turn:updates|{sessionId}"),
                new TelegramReplyButton("Show Progress", $"turn:progress|{sessionId}"),
            ],
            [
                new TelegramReplyButton("Show Full Turn", $"turn:full|{sessionId}"),
                new TelegramReplyButton("Final", $"turn:final|{sessionId}"),
            ],
            [
                new TelegramReplyButton("Trace", $"trace:{sessionId}"),
            ],
        ];
    }

    private static bool IncludeHistoryEvent(CodexSessionEventRecord evt, string view)
        => view switch
        {
            "full" => true,
            "progress" => evt.Kind is CodexSessionEventKind.ToolProgress or CodexSessionEventKind.InternalNoise,
            "final" => evt.Kind == CodexSessionEventKind.AssistantOutput
                && (evt.Type.Equals("turn.finalResponse", StringComparison.OrdinalIgnoreCase)
                    || evt.Type.Equals("telegram.assistant.visible", StringComparison.OrdinalIgnoreCase)
                    || evt.Type.Equals("turn.assistant.recovered", StringComparison.OrdinalIgnoreCase)),
            _ => evt.Kind is not (CodexSessionEventKind.ToolProgress or CodexSessionEventKind.InternalNoise),
        };

    private static string FormatHistoryViewName(string view)
        => view switch
        {
            "full" => "full history",
            "progress" => "progress history",
            "final" => "final response",
            _ => "updates",
        };

    private static string FormatHistoryEvent(CodexSessionEventRecord evt)
    {
        string age = FormatRelativeAge(evt.Timestamp);
        string summary = string.IsNullOrWhiteSpace(evt.Summary)
            ? evt.Title
            : $"{evt.Title}: {evt.Summary}";
        return $"- {age} [{evt.Kind}] {summary}";
    }

    private static string FormatGoal(CodexThreadGoalVm goal)
    {
        StringBuilder builder = new();
        builder.AppendLine($"Objective: {goal.Objective}");
        builder.AppendLine($"Status: {FormatGoalStatus(goal.Status)}");

        if (goal.TokenBudget.HasValue)
        {
            builder.AppendLine($"Token budget: {goal.TokensUsed.ToString("N0", CultureInfo.InvariantCulture)}/{goal.TokenBudget.Value.ToString("N0", CultureInfo.InvariantCulture)}");
        }
        else if (goal.TokensUsed > 0)
        {
            builder.AppendLine($"Tokens used: {goal.TokensUsed.ToString("N0", CultureInfo.InvariantCulture)}");
        }

        if (goal.TimeUsedSeconds > 0)
        {
            builder.AppendLine($"Time used: {FormatDuration(TimeSpan.FromSeconds(goal.TimeUsedSeconds))}");
        }

        builder.AppendLine($"Updated: {FormatRelativeAge(goal.UpdatedAt)}");
        return builder.ToString().TrimEnd();
    }

    private static string FormatGoalStatus(CodexThreadGoalStatus status)
        => status switch
        {
            CodexThreadGoalStatus.Active => "active",
            CodexThreadGoalStatus.Paused => "paused",
            CodexThreadGoalStatus.BudgetLimited => "budget limited",
            CodexThreadGoalStatus.Complete => "complete",
            _ => status.ToString(),
        };

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
        {
            return $"{(int)duration.TotalHours}h {duration.Minutes}m";
        }

        if (duration.TotalMinutes >= 1)
        {
            return $"{(int)duration.TotalMinutes}m {duration.Seconds}s";
        }

        return $"{Math.Max(0, (int)duration.TotalSeconds)}s";
    }

    private static string FormatAccountUsage(CodexAccountUsageVm usage)
    {
        if (usage.RateLimits.Count == 0)
        {
            return "Codex usage: no account usage windows were reported by Codex.";
        }

        CodexRateLimitSnapshotVm primaryBucket = ResolvePrimaryUsageBucket(usage)!;
        StringBuilder builder = new();
        builder.AppendLine("Codex usage");

        string bucketName = primaryBucket.LimitName ?? primaryBucket.LimitId ?? "default";
        if (!string.IsNullOrWhiteSpace(primaryBucket.PlanType))
        {
            builder.AppendLine($"Plan: {primaryBucket.PlanType}");
        }

        builder.AppendLine($"Bucket: {bucketName}");
        AppendUsageWindow(builder, "Primary window", primaryBucket.Primary, usage.RetrievedAtUtc);
        AppendUsageWindow(builder, "Secondary window", primaryBucket.Secondary, usage.RetrievedAtUtc);

        if (!string.IsNullOrWhiteSpace(primaryBucket.RateLimitReachedType))
        {
            builder.AppendLine($"Limit status: {primaryBucket.RateLimitReachedType}");
        }

        if (usage.RateLimits.Count > 1)
        {
            builder.AppendLine($"Other buckets reported: {(usage.RateLimits.Count - 1).ToString(CultureInfo.InvariantCulture)}");
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// Builds the best-effort compact account usage line for fast control replies.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the lookup.</param>
    /// <returns>Compact usage text, or <see langword="null" /> when usage is unavailable or too slow.</returns>
    private Task<string?> TryBuildAccountUsageSummaryAsync(CancellationToken cancellationToken)
        => TryBuildAccountUsageSummaryAsync(InlineUsageSummaryTimeout, useCachedMissingSummary: true, cancellationToken);

    /// <summary>
    /// Builds the compact account usage line for the explicit status command.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the lookup.</param>
    /// <returns>Compact usage text, or <see langword="null" /> when usage is unavailable.</returns>
    private Task<string?> TryBuildStatusAccountUsageSummaryAsync(CancellationToken cancellationToken)
        => TryBuildAccountUsageSummaryAsync(StatusUsageSummaryTimeout, useCachedMissingSummary: false, cancellationToken);

    /// <summary>
    /// Builds and caches the compact account usage line with caller-specific timeout behavior.
    /// </summary>
    /// <param name="timeoutDuration">Maximum time to wait for the Codex app-server.</param>
    /// <param name="useCachedMissingSummary">Whether a cached missing result is good enough for this caller.</param>
    /// <param name="cancellationToken">Cancellation token for the lookup.</param>
    /// <returns>Compact usage text, or <see langword="null" /> when usage is unavailable.</returns>
    private async Task<string?> TryBuildAccountUsageSummaryAsync(
        TimeSpan timeoutDuration,
        bool useCachedMissingSummary,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (CanUseCachedUsageSummary(now, useCachedMissingSummary))
        {
            return _cachedUsageSummary;
        }

        await _usageSummaryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (CanUseCachedUsageSummary(now, useCachedMissingSummary))
            {
                return _cachedUsageSummary;
            }

            _cachedUsageSummary = await FetchAccountUsageSummaryAsync(timeoutDuration, cancellationToken).ConfigureAwait(false);
            _cachedUsageSummaryExpiresAtUtc = now.Add(InlineUsageSummaryCacheDuration);
            _hasCachedUsageSummary = true;
            return _cachedUsageSummary;
        }
        finally
        {
            _usageSummaryLock.Release();
        }
    }

    /// <summary>
    /// Checks whether the cached usage summary is acceptable for the current caller.
    /// </summary>
    /// <param name="now">Current UTC time.</param>
    /// <param name="useCachedMissingSummary">Whether cached missing data should suppress another lookup.</param>
    /// <returns><see langword="true" /> when the cache can be reused.</returns>
    private bool CanUseCachedUsageSummary(DateTimeOffset now, bool useCachedMissingSummary)
        => _hasCachedUsageSummary
            && _cachedUsageSummaryExpiresAtUtc > now
            && (useCachedMissingSummary || !string.IsNullOrWhiteSpace(_cachedUsageSummary));

    /// <summary>
    /// Fetches and formats a compact usage line from Codex within a bounded timeout.
    /// </summary>
    /// <param name="timeoutDuration">Maximum time to wait for Codex.</param>
    /// <param name="cancellationToken">Cancellation token for the lookup.</param>
    /// <returns>Compact usage text, or <see langword="null" /> when usage cannot be shown inline.</returns>
    private async Task<string?> FetchAccountUsageSummaryAsync(TimeSpan timeoutDuration, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutDuration);

        try
        {
            CodexAccountUsageVm usage = await _accountUsageService.GetUsageAsync(timeout.Token).ConfigureAwait(false);
            return FormatAccountUsageSummary(usage);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(exception, "Codex usage summary lookup timed out before a control reply was sent.");
            return null;
        }
        catch (FileNotFoundException exception)
        {
            _logger.LogDebug(exception, "Skipping inline Codex usage summary because the Codex executable was not found.");
            return null;
        }
        catch (CodexCapabilityNotSupportedException exception)
        {
            _logger.LogDebug(exception, "Skipping inline Codex usage summary because the configured backend does not support account rate limits.");
            return null;
        }
        catch (CodexMethodNotFoundException exception)
        {
            _logger.LogDebug(exception, "Skipping inline Codex usage summary because the installed Codex app-server does not expose account rate limits.");
            return null;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Skipping inline Codex usage summary because usage lookup failed.");
            return null;
        }
    }

    private static string? FormatAccountUsageSummary(CodexAccountUsageVm usage)
    {
        CodexRateLimitSnapshotVm? primaryBucket = ResolvePrimaryUsageBucket(usage);
        if (primaryBucket is null)
        {
            return null;
        }

        List<string> windows = [];
        AddUsageWindowSummary(windows, "primary block", primaryBucket.Primary, usage.RetrievedAtUtc);
        AddUsageWindowSummary(windows, "secondary block", primaryBucket.Secondary, usage.RetrievedAtUtc);
        if (windows.Count == 0)
        {
            return null;
        }

        string prefix = string.IsNullOrWhiteSpace(primaryBucket.PlanType)
            ? "Rate limits"
            : $"Rate limits ({primaryBucket.PlanType})";
        return $"{prefix}: {string.Join("; ", windows)}";
    }

    private static CodexRateLimitSnapshotVm? ResolvePrimaryUsageBucket(CodexAccountUsageVm usage)
        => usage.RateLimits.FirstOrDefault(bucket => string.Equals(bucket.LimitId, "codex", StringComparison.OrdinalIgnoreCase))
            ?? usage.RateLimits.FirstOrDefault();

    private static void AddUsageWindowSummary(
        List<string> windows,
        string fallbackLabel,
        CodexRateLimitWindowVm? window,
        DateTimeOffset retrievedAtUtc)
    {
        if (window is null)
        {
            return;
        }

        string label = FormatWindowSummaryLabel(fallbackLabel, window.WindowDurationMinutes);
        int remainingPercent = Math.Clamp(100 - window.UsedPercent, 0, 100);
        StringBuilder builder = new();
        builder.Append($"{label}: {remainingPercent.ToString(CultureInfo.InvariantCulture)}%");
        if (window.ResetsAtUtc is { } resetsAtUtc)
        {
            builder.Append($", resets {FormatCompactResetTime(retrievedAtUtc, resetsAtUtc)}");
        }

        windows.Add(builder.ToString());
    }

    private static void AppendUsageWindow(StringBuilder builder, string fallbackLabel, CodexRateLimitWindowVm? window, DateTimeOffset retrievedAtUtc)
    {
        if (window is null)
        {
            builder.AppendLine($"{fallbackLabel}: not reported");
            return;
        }

        string label = FormatWindowLabel(fallbackLabel, window.WindowDurationMinutes);
        int remainingPercent = Math.Clamp(100 - window.UsedPercent, 0, 100);
        builder.Append($"{label}: {remainingPercent.ToString(CultureInfo.InvariantCulture)}% remaining ({window.UsedPercent.ToString(CultureInfo.InvariantCulture)}% used)");
        if (window.ResetsAtUtc is { } resetsAtUtc)
        {
            builder.Append($"; resets {FormatResetDistance(retrievedAtUtc, resetsAtUtc)} at {FormatResetTime(resetsAtUtc)}");
        }

        builder.AppendLine();
    }

    private static string FormatWindowLabel(string fallbackLabel, long? windowDurationMinutes)
    {
        if (!windowDurationMinutes.HasValue || windowDurationMinutes.Value <= 0)
        {
            return fallbackLabel;
        }

        return windowDurationMinutes.Value switch
        {
            300 => "5-hour window",
            10080 => "Weekly window",
            _ when windowDurationMinutes.Value % 1440 == 0 => $"{(windowDurationMinutes.Value / 1440).ToString(CultureInfo.InvariantCulture)}-day window",
            _ when windowDurationMinutes.Value % 60 == 0 => $"{(windowDurationMinutes.Value / 60).ToString(CultureInfo.InvariantCulture)}-hour window",
            _ => $"{windowDurationMinutes.Value.ToString(CultureInfo.InvariantCulture)}-minute window",
        };
    }

    /// <summary>
    /// Formats a short block label for compact status and menu usage summaries.
    /// </summary>
    /// <param name="fallbackLabel">Label to use when Codex does not report a duration.</param>
    /// <param name="windowDurationMinutes">Reported window duration in minutes.</param>
    /// <returns>Short block label.</returns>
    private static string FormatWindowSummaryLabel(string fallbackLabel, long? windowDurationMinutes)
    {
        if (!windowDurationMinutes.HasValue || windowDurationMinutes.Value <= 0)
        {
            return fallbackLabel;
        }

        return windowDurationMinutes.Value switch
        {
            300 => "5-hour block",
            10080 => "weekly block",
            _ when windowDurationMinutes.Value % 1440 == 0 => $"{(windowDurationMinutes.Value / 1440).ToString(CultureInfo.InvariantCulture)}-day block",
            _ when windowDurationMinutes.Value % 60 == 0 => $"{(windowDurationMinutes.Value / 60).ToString(CultureInfo.InvariantCulture)}-hour block",
            _ => $"{windowDurationMinutes.Value.ToString(CultureInfo.InvariantCulture)}-minute block",
        };
    }

    /// <summary>
    /// Formats a compact local reset timestamp for one-line usage summaries.
    /// </summary>
    /// <param name="retrievedAtUtc">UTC time when the usage data was retrieved.</param>
    /// <param name="resetsAtUtc">UTC reset time reported by Codex.</param>
    /// <returns>Local reset time using the shortest unambiguous format.</returns>
    private static string FormatCompactResetTime(DateTimeOffset retrievedAtUtc, DateTimeOffset resetsAtUtc)
    {
        DateTimeOffset retrievedAtLocal = retrievedAtUtc.ToLocalTime();
        DateTimeOffset resetsAtLocal = resetsAtUtc.ToLocalTime();
        string format = resetsAtLocal.Date == retrievedAtLocal.Date
            ? "h:mm tt"
            : resetsAtLocal.Year == retrievedAtLocal.Year
                ? "MMM d h:mm tt"
                : "yyyy-MM-dd h:mm tt";

        return resetsAtLocal.ToString(format, CultureInfo.InvariantCulture);
    }

    private static string FormatResetDistance(DateTimeOffset retrievedAtUtc, DateTimeOffset resetsAtUtc)
    {
        TimeSpan remaining = resetsAtUtc.ToUniversalTime() - retrievedAtUtc.ToUniversalTime();
        if (remaining <= TimeSpan.Zero)
        {
            return "now";
        }

        if (remaining >= TimeSpan.FromDays(1))
        {
            return $"in {(int)remaining.TotalDays}d {remaining.Hours}h";
        }

        if (remaining >= TimeSpan.FromHours(1))
        {
            return $"in {(int)remaining.TotalHours}h {remaining.Minutes}m";
        }

        return $"in {Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes)).ToString(CultureInfo.InvariantCulture)}m";
    }

    private static string FormatResetTime(DateTimeOffset resetsAtUtc)
        => resetsAtUtc.ToLocalTime().ToString("MMM d h:mm tt", CultureInfo.InvariantCulture);

    private static string BuildQueueUsage()
        => string.Join(Environment.NewLine, [
            "Queue commands:",
            "/queue",
            "/queue all",
            "/queue edit <id> <new text>",
            "/queue delete <id>",
            "/queue send <id>"
        ]);

    private static string FormatQueuedPrompts(
        IReadOnlyList<TelegramQueuedPrompt> prompts,
        bool includeAll,
        TelegramConversationScope currentConversation,
        string? prefix)
    {
        StringBuilder builder = new();
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            builder.AppendLine(prefix);
            builder.AppendLine();
        }

        if (prompts.Count == 0)
        {
            builder.Append(includeAll
                ? "You do not have any queued prompts."
                : "No queued prompts for this conversation.");
            return builder.ToString();
        }

        builder.AppendLine($"Queue: {prompts.Count.ToString(CultureInfo.InvariantCulture)} pending");
        for (int index = 0; index < prompts.Count; index++)
        {
            TelegramQueuedPrompt prompt = prompts[index];
            string scopeText = includeAll
                ? $" · {FormatQueuedPromptScope(prompt.ConversationScope, currentConversation)}"
                : string.Empty;
            string attachmentText = prompt.Attachments is { Count: > 0 }
                ? $" · {prompt.Attachments.Count.ToString(CultureInfo.InvariantCulture)} attachment(s)"
                : string.Empty;

            builder.AppendLine($"{index + 1}. {GetShortQueuedPromptId(prompt.Id)} · {prompt.SessionName} · {FormatRelativeAge(prompt.EnqueuedAt)}{scopeText}{attachmentText}");
            builder.AppendLine($"   {FormatQueuedPromptPreview(prompt)}");
        }

        return builder.ToString().TrimEnd();
    }

    private static string FormatQueuedPromptScope(TelegramConversationScope scope, TelegramConversationScope currentConversation)
    {
        if (scope == currentConversation)
        {
            return "current conversation";
        }

        return scope.MessageThreadId is null
            ? $"chat {scope.ChatId.ToString(CultureInfo.InvariantCulture)}"
            : $"chat {scope.ChatId.ToString(CultureInfo.InvariantCulture)} topic {scope.MessageThreadId.Value.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string FormatQueuedPromptPreview(TelegramQueuedPrompt prompt)
    {
        string text = string.IsNullOrWhiteSpace(prompt.Text)
            ? "<attachment-only prompt>"
            : SingleLine(prompt.Text.Trim());

        return text.Length <= QueuedPromptPreviewLength
            ? text
            : text[..QueuedPromptPreviewLength].TrimEnd() + "...";
    }

    private static string SingleLine(string text)
    {
        StringBuilder builder = new(text.Length);
        bool lastWasWhiteSpace = false;
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasWhiteSpace)
                {
                    builder.Append(' ');
                    lastWasWhiteSpace = true;
                }

                continue;
            }

            builder.Append(ch);
            lastWasWhiteSpace = false;
        }

        return builder.ToString();
    }

    private IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? BuildQueuedPromptButtons(IReadOnlyList<TelegramQueuedPrompt> prompts)
    {
        if (prompts.Count == 0)
        {
            return null;
        }

        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        for (int index = 0; index < prompts.Count; index++)
        {
            TelegramQueuedPrompt prompt = prompts[index];
            string suffix = prompts.Count == 1 ? string.Empty : $" {(index + 1).ToString(CultureInfo.InvariantCulture)}";
            List<TelegramReplyButton> row = [];
            if (prompt.ApplyToTurnId is not null && _turnCoordinator.GetActiveTurnId(prompt.SessionId) == prompt.ApplyToTurnId)
            {
                row.Add(new($"Apply now{suffix}", $"qnow:{prompt.Id}"));
            }

            row.Add(new($"Edit{suffix}", $"qedit:{prompt.Id}"));
            row.Add(new($"Remove{suffix}", $"qdel:{prompt.Id}"));
            rows.Add(row);
        }

        return rows;
    }

    private static string GetShortQueuedPromptId(string promptId)
        => promptId.Length <= 8 ? promptId : promptId[..8];

    private static bool IsAllQueueSelector(string value)
        => value.Equals("all", StringComparison.OrdinalIgnoreCase)
            || value.Equals("mine", StringComparison.OrdinalIgnoreCase);

    private static string FormatOutboundStatus(TelegramOutboundQueueStatus status, long currentChatId)
    {
        StringBuilder builder = new();
        builder.AppendLine("Outbound Telegram queue:");
        builder.AppendLine($"Pending destinations: {status.PendingDestinationCount}");
        builder.AppendLine($"Pending messages: {status.PendingMessageCount}");
        builder.AppendLine($"Pending chunks: {status.PendingChunkCount}");
        builder.AppendLine($"Pending chars: {status.PendingCharacterCount}");

        if (status.OldestWaitingDestination is { } oldest)
        {
            builder.AppendLine($"Oldest waiting: chat {oldest.ChatId}, topic {oldest.MessageThreadId?.ToString(CultureInfo.InvariantCulture) ?? "<none>"} since {FormatNullableAge(status.OldestFirstPendingUtc)}");
        }

        if (status.GlobalBackoffUntilUtc is { } globalBackoff)
        {
            builder.AppendLine($"Global backoff: until {globalBackoff:u}");
        }

        IReadOnlyList<TelegramOutboundDestinationStatus> chatDestinations = status.Destinations
            .Where(destination => destination.ChatId == currentChatId)
            .Take(8)
            .ToArray();
        if (chatDestinations.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("This chat:");
            foreach (TelegramOutboundDestinationStatus destination in chatDestinations)
            {
                builder.AppendLine($"- topic {destination.MessageThreadId?.ToString(CultureInfo.InvariantCulture) ?? "<none>"}: {destination.PendingMessageCount} msg, {destination.PendingChunkCount} chunks, oldest {FormatNullableAge(destination.FirstPendingUtc)}");
                if (destination.ChatBackoffUntilUtc is { } chatBackoff)
                {
                    builder.AppendLine($"  backoff until {chatBackoff:u}");
                }
            }
        }

        return builder.ToString().TrimEnd();
    }

    private async Task<string> FormatDoctorConversationAsync(TelegramInboundMessage message, CancellationToken cancellationToken)
    {
        bool userAllowed = IsAllowedUser(message.UserId);
        bool chatNeedsAllowlist = !IsPrivateChat(message);
        bool configuredChatAllowed = IsConfiguredAllowedSharedChat(message.ChatId);
        bool telegramTrustedChat = chatNeedsAllowlist && await _stateStore.IsChatTrustedAsync(message.ChatId, cancellationToken).ConfigureAwait(false);
        bool chatAllowed = !chatNeedsAllowlist || configuredChatAllowed || telegramTrustedChat;
        bool authorized = await IsAuthorizedAsync(message, cancellationToken).ConfigureAwait(false);
        string routing = CanRoutePlainText(message)
            ? "Plain text, audio, and attachments can auto-route in this conversation."
            : "Plain text and attachments do not auto-route from this chat type. Use /send <text> or message me privately.";
        string chatAllowlistText = chatNeedsAllowlist
            ? chatAllowed ? configuredChatAllowed ? "allowed by config" : "trusted from Telegram" : "not allowed"
            : "not required for private chat";

        return string.Join(Environment.NewLine, [
            "Conversation:",
            $"- Chat: {message.ChatId.ToString(CultureInfo.InvariantCulture)} ({DescribeChat(message)})",
            $"- Topic thread: {message.MessageThreadId?.ToString(CultureInfo.InvariantCulture) ?? "<none>"}",
            $"- User allowlist: {(userAllowed ? "allowed" : "not allowed")}",
            $"- Chat allowlist: {chatAllowlistText}",
            $"- Effective access: {(authorized ? "allowed" : "blocked except setup commands")}",
            $"- Routing: {routing}"
        ]);
    }

    private async Task AppendDoctorProjectAndSessionAsync(StringBuilder builder, TelegramInboundMessage message, CancellationToken cancellationToken)
    {
        builder.AppendLine("Project and session:");

        try
        {
            IReadOnlyList<ProjectChoice> projects = await ListProjectChoicesAsync(cancellationToken).ConfigureAwait(false);
            string? activeProject = await _stateStore.GetActiveProjectWorkingDirectoryAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
            ProjectChoice? project = string.IsNullOrWhiteSpace(activeProject)
                ? null
                : projects.FirstOrDefault(candidate => PathComparer.Equals(candidate.WorkingDirectory, activeProject));

            builder.AppendLine($"- Known projects: {projects.Count.ToString(CultureInfo.InvariantCulture)}");
            builder.AppendLine(project is null
                ? "- Active project: <none>"
                : $"- Active project: {project.Name} ({project.WorkingDirectory})");
        }
        catch (Exception exception)
        {
            builder.AppendLine($"- Project state: unavailable ({exception.Message})");
        }

        try
        {
            IReadOnlyCollection<CodexSessionSummary> sessions = await _sessionManager.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            string? activeSessionId = await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
            CodexSessionSummary? activeSession = string.IsNullOrWhiteSpace(activeSessionId)
                ? null
                : sessions.FirstOrDefault(session => string.Equals(session.Id, activeSessionId, StringComparison.OrdinalIgnoreCase));

            builder.AppendLine($"- Known sessions: {sessions.Count.ToString(CultureInfo.InvariantCulture)}");
            builder.AppendLine(activeSession is null
                ? "- Active session: <none>"
                : $"- Active session: {activeSession.Name} ({FormatStatusValue(activeSession.Status)}, {FormatRelativeAge(activeSession.LastActivityUtc)})");
        }
        catch (Exception exception)
        {
            builder.AppendLine($"- Session state: unavailable ({exception.Message})");
        }
    }

    private void AppendDoctorWorkspace(StringBuilder builder)
    {
        builder.AppendLine("Workspace:");
        try
        {
            CodexWorkspaceOverviewVm overview = _workspaceBrowser.GetWorkspaceOverview();
            builder.AppendLine($"- Server platform: {overview.ServerPlatform}");
            builder.AppendLine($"- Process directory: {overview.CurrentWorkingDirectory}");
            builder.AppendLine($"- Default working directory: {overview.ConfiguredWorkingDirectory ?? "<none>"}");
            builder.AppendLine($"- Workspace roots: {overview.WorkspaceRoots.Count.ToString(CultureInfo.InvariantCulture)}");

            foreach (CodexWorkspaceRootVm root in overview.WorkspaceRoots.Take(4))
            {
                builder.AppendLine($"  - {root.Path} ({root.Status})");
            }

            if (overview.WorkspaceRoots.Count > 4)
            {
                builder.AppendLine($"  - ... {overview.WorkspaceRoots.Count - 4} more");
            }
        }
        catch (Exception exception)
        {
            builder.AppendLine($"- Workspace state: unavailable ({exception.Message})");
        }
    }

    private async Task AppendDoctorOutboundAsync(StringBuilder builder, TelegramInboundMessage message, CancellationToken cancellationToken)
    {
        builder.AppendLine("Outbound queue:");
        try
        {
            TelegramOutboundQueueStatus status = await _outboundQueue.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            builder.AppendLine($"- Pending messages: {status.PendingMessageCount.ToString(CultureInfo.InvariantCulture)}");
            builder.AppendLine($"- Pending chunks: {status.PendingChunkCount.ToString(CultureInfo.InvariantCulture)}");
            builder.AppendLine($"- Pending destinations: {status.PendingDestinationCount.ToString(CultureInfo.InvariantCulture)}");

            TelegramOutboundDestinationStatus? current = status.Destinations.FirstOrDefault(destination =>
                destination.ChatId == message.ChatId
                && destination.MessageThreadId == message.MessageThreadId);
            if (current is not null)
            {
                builder.AppendLine($"- This conversation: {current.PendingMessageCount.ToString(CultureInfo.InvariantCulture)} messages, {current.PendingChunkCount.ToString(CultureInfo.InvariantCulture)} chunks");
            }

            if (status.GlobalBackoffUntilUtc is { } backoff)
            {
                builder.AppendLine($"- Global backoff until: {backoff:u}");
            }
        }
        catch (Exception exception)
        {
            builder.AppendLine($"- Queue state: unavailable ({exception.Message})");
        }
    }

    private async Task<string> BuildDoctorNextActionAsync(TelegramInboundMessage message, CancellationToken cancellationToken)
    {
        bool userAllowed = IsAllowedUser(message.UserId);
        if (!userAllowed)
        {
            return "Next: add this Telegram user ID to TelegramBot:AllowedUserIds, then restart or relaunch if your configuration source does not reload.";
        }

        if (!IsPrivateChat(message)
            && !IsConfiguredAllowedSharedChat(message.ChatId)
            && !await _stateStore.IsChatTrustedAsync(message.ChatId, cancellationToken).ConfigureAwait(false))
        {
            return "Next: send /trust here to trust this chat for allowlisted users, or continue in a private chat.";
        }

        if (!CanRoutePlainText(message))
        {
            return "Next: use /send <text> or message me privately. This chat type is not automatically routed to Codex.";
        }

        try
        {
            string? activeProject = await _stateStore.GetActiveProjectWorkingDirectoryAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(activeProject))
            {
                return "Next: use /projects or /project add <absolute directory path>, then /new [name].";
            }

            string? activeSessionId = await _stateStore.GetActiveSessionIdAsync(message.ConversationScope, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(activeSessionId))
            {
                return "Next: use /new [name], or just send a message to start a session in the active project.";
            }
        }
        catch
        {
            return "Next: use /projects and /sessions to refresh local state; check the terminal logs if either command fails.";
        }

        return "Next: send a normal message to continue, or use /status, /tail, /usage, /model, /thinking, /goal, and /outbound if something seems off.";
    }

    private static string DescribeChat(TelegramInboundMessage message)
    {
        if (IsPrivateChat(message))
        {
            return "private chat";
        }

        if (message.MessageThreadId is not null)
        {
            return $"{message.ChatType} topic";
        }

        return $"{message.ChatType} root";
    }

    private static string FormatModelSettings(CodexSessionModelSettings settings, string? usageSummary = null)
    {
        StringBuilder builder = new();
        builder.AppendLine($"Session: {settings.SessionName}");
        builder.AppendLine($"Model: {FormatModelDisplay(settings)}");
        builder.AppendLine($"Thinking: {FormatValue(settings.ReasoningEffort)}");
        if (!string.IsNullOrWhiteSpace(usageSummary))
        {
            builder.AppendLine(usageSummary);
        }

        if (settings.AvailableReasoningEfforts.Count > 0)
        {
            builder.AppendLine($"Available thinking: {string.Join(", ", settings.AvailableReasoningEfforts)}");
        }

        if (settings.AvailableModels.Count > 0)
        {
            builder.AppendLine("Use /model <model> thinking <effort>. Examples:");
            foreach (CodexModelVm model in settings.AvailableModels.Take(8))
            {
                builder.AppendLine($"- /model {model.Id} thinking {model.DefaultReasoningEffort}");
            }
        }

        builder.AppendLine("Voice phrase: Codex settings model gpt-5.4-mini thinking high: <prompt>");
        return builder.ToString().TrimEnd();
    }

    private static string FormatModelDisplay(CodexSessionModelSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Model))
        {
            CodexModelVm? model = settings.AvailableModels.FirstOrDefault(candidate => string.Equals(candidate.Id, settings.Model, StringComparison.OrdinalIgnoreCase));
            return model is null ? settings.Model : model.DisplayName;
        }

        CodexModelVm? defaultModel = settings.AvailableModels.FirstOrDefault(candidate => candidate.IsDefault) ?? settings.AvailableModels.FirstOrDefault();
        return defaultModel is null ? "<default>" : $"{defaultModel.DisplayName} (default)";
    }

    private static string FormatValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? "<default>" : value;

    private static string FormatStatusValue(CodexSessionStatus status)
        => status switch
        {
            CodexSessionStatus.Exited => "idle",
            _ => status.ToString().ToLowerInvariant(),
        };

    private static string FormatRelativeAge(DateTimeOffset value)
    {
        TimeSpan age = DateTimeOffset.UtcNow - value.ToUniversalTime();
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        if (age < TimeSpan.FromMinutes(1))
        {
            return "just now";
        }

        if (age < TimeSpan.FromHours(1))
        {
            return $"{(int)age.TotalMinutes}m ago";
        }

        if (age < TimeSpan.FromDays(1))
        {
            return $"{(int)age.TotalHours}h ago";
        }

        return $"{(int)age.TotalDays}d ago";
    }

    private static string FormatNullableAge(DateTimeOffset? value)
        => value is null ? "<none>" : FormatRelativeAge(value.Value);

    private string BuildSelectedSessionReply(
        string action,
        CodexSessionSummary session,
        CodexSessionModelSettings settings,
        string? projectName = null,
        string? usageSummary = null)
    {
        List<string> lines =
        [
            $"{action} {session.Name}.",
            IsRepositoryMode
                ? $"Repository: {_repositoryDisplayLabel ?? projectName ?? CodexTextFormatting.ResolveProjectName(session.WorkingDirectory)}"
                : $"Project: {projectName ?? CodexTextFormatting.ResolveProjectName(session.WorkingDirectory)}",
            $"Model: {FormatModelDisplay(settings)}",
            $"Thinking: {FormatValue(settings.ReasoningEffort)}",
        ];

        if (!string.IsNullOrWhiteSpace(usageSummary))
        {
            lines.Add(usageSummary);
        }

        lines.Add("Send a message to continue.");
        return string.Join(Environment.NewLine, lines);
    }

    internal static IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? BuildSessionButtons(
        IReadOnlyList<CodexSessionSummary> sessions,
        bool includeUse = true)
    {
        if (sessions.Count == 0 || !includeUse)
        {
            return null;
        }

        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        for (int index = 0; index < sessions.Count; index++)
        {
            CodexSessionSummary session = sessions[index];
            string suffix = sessions.Count == 1 ? string.Empty : $" {(index + 1).ToString(CultureInfo.InvariantCulture)}";
            List<TelegramReplyButton> row = [];
            row.Add(new TelegramReplyButton($"Use{suffix}", $"use:{session.Id}"));

            rows.Add(row);
        }

        return rows;
    }

    internal static IReadOnlyList<IReadOnlyList<TelegramReplyButton>> BuildNavigationButtons(bool repositoryMode = false)
        => repositoryMode
            ? [[
                new TelegramReplyButton("Sessions", "nav:sessions"),
                new TelegramReplyButton("Repository", "nav:repository"),
                new TelegramReplyButton("Help", "nav:help")
            ]]
            : [[
                new TelegramReplyButton("Sessions", "nav:sessions"),
                new TelegramReplyButton("Projects", "nav:projects"),
                new TelegramReplyButton("Help", "nav:help")
            ]];

    private static IReadOnlyList<IReadOnlyList<TelegramReplyButton>> BuildNoSessionButtons(bool repositoryMode = false)
        => repositoryMode
            ? [
                [
                    new TelegramReplyButton("Create session", "new:_"),
                    new TelegramReplyButton("Sessions", "nav:sessions"),
                ],
                [
                    new TelegramReplyButton("Repository", "nav:repository"),
                    new TelegramReplyButton("Help", "nav:help"),
                ],
            ]
            : [
                [
                    new TelegramReplyButton("Create session", "new:_"),
                    new TelegramReplyButton("Sessions", "nav:sessions"),
                ],
                [
                    new TelegramReplyButton("Projects", "nav:projects"),
                    new TelegramReplyButton("Help", "nav:help"),
                ],
            ];

    private static string BuildDefaultTopicName(ProjectChoice project)
    {
        string projectName = string.IsNullOrWhiteSpace(project.Name)
            ? CodexTextFormatting.ResolveProjectName(project.WorkingDirectory)
            : project.Name.Trim();

        if (string.IsNullOrWhiteSpace(projectName))
        {
            projectName = "Topic";
        }

        string topicName = $"{projectName} lane {DateTimeOffset.UtcNow:yyyyMMdd HHmm}";
        return topicName.Length <= 120 ? topicName : topicName[..120].TrimEnd();
    }

    private static string BuildDefaultSessionName(ProjectChoice project)
    {
        string projectName = string.IsNullOrWhiteSpace(project.Name)
            ? CodexTextFormatting.ResolveProjectName(project.WorkingDirectory)
            : project.Name.Trim();

        return BuildDefaultSessionNameFromProjectName(projectName);
    }

    private static string BuildDefaultSessionNameForWorkingDirectory(string? workingDirectory)
        => string.IsNullOrWhiteSpace(workingDirectory)
            ? BuildDefaultSessionNameFromProjectName("Telegram")
            : BuildDefaultSessionNameFromProjectName(CodexTextFormatting.ResolveProjectName(workingDirectory));

    private static string BuildDefaultSessionNameFromProjectName(string? projectName)
    {
        string normalizedProjectName = string.IsNullOrWhiteSpace(projectName)
            ? "Telegram"
            : projectName.Trim();
        string sessionName = $"{normalizedProjectName} session {DateTimeOffset.UtcNow:yyyyMMdd HHmm}";
        return sessionName.Length <= 80 ? sessionName : sessionName[..80].TrimEnd();
    }

    private static IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? MergeButtons(
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? primary,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? secondary)
    {
        if (primary is null)
        {
            return secondary;
        }

        if (secondary is null)
        {
            return primary;
        }

        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        rows.AddRange(primary);
        rows.AddRange(secondary);
        return rows;
    }

    private static IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? BuildModelSelectionButtons(CodexSessionModelSettings settings)
    {
        if (settings.AvailableModels.Count == 0)
        {
            return null;
        }

        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        string sessionToken = GetShortSessionId(settings.SessionId);
        foreach (var item in settings.AvailableModels.Take(8).Select((model, index) => new { Model = model, Index = index }))
        {
            string label = item.Model.DisplayName;
            if (!string.IsNullOrWhiteSpace(settings.Model) && string.Equals(settings.Model, item.Model.Id, StringComparison.OrdinalIgnoreCase))
            {
                label = "[x] " + label;
            }

            rows.Add([new TelegramReplyButton(label, $"ms:{sessionToken}|{item.Index}")]);
        }

        rows.Add([new TelegramReplyButton("Back", $"back:{sessionToken}")]);
        return rows;
    }

    private static IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? BuildThinkingSelectionButtons(CodexSessionModelSettings settings)
    {
        if (settings.AvailableReasoningEfforts.Count == 0)
        {
            return null;
        }

        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        string sessionToken = GetShortSessionId(settings.SessionId);
        foreach (CodexReasoningEffort effort in settings.AvailableReasoningEfforts.Distinct())
        {
            string label = effort.ToString();
            if (!string.IsNullOrWhiteSpace(settings.ReasoningEffort) && string.Equals(settings.ReasoningEffort, effort.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                label = "[x] " + label;
            }

            rows.Add([new TelegramReplyButton(label, $"ts:{sessionToken}|{effort}")]);
        }

        rows.Add([new TelegramReplyButton("Back", $"back:{sessionToken}")]);
        return rows;
    }

    private static IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? BuildProjectButtons(IReadOnlyList<ProjectChoice> projects)
    {
        if (projects.Count == 0)
        {
            return null;
        }

        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        for (int index = 0; index < projects.Count; index++)
        {
            ProjectChoice project = projects[index];
            string suffix = projects.Count == 1 ? string.Empty : $" {(index + 1).ToString(CultureInfo.InvariantCulture)}";
            rows.Add([new TelegramReplyButton($"Use{suffix}", $"project:{project.Key}")]);
        }

        return rows;
    }

    private static ResolvedProject ResolveProject(IReadOnlyList<ProjectChoice> projects, string arguments)
    {
        string selector = SplitArguments(arguments, 2).FirstOrDefault() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(selector))
        {
            return new ResolvedProject(null, "Usage: /project <number|name|path>");
        }

        if (projects.Count == 0)
        {
            return new ResolvedProject(null, "No projects are configured. Use /project add <absolute directory path>.");
        }

        if (int.TryParse(selector, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)
            && index >= 1
            && index <= projects.Count)
        {
            return new ResolvedProject(projects[index - 1], string.Empty);
        }

        List<ProjectChoice> matches = projects
            .Where(project => project.Key.Equals(selector, StringComparison.OrdinalIgnoreCase)
                || project.WorkingDirectory.Equals(selector, PathComparison)
                || project.Name.Equals(selector, StringComparison.OrdinalIgnoreCase)
                || project.Name.StartsWith(selector, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return matches.Count switch
        {
            0 => new ResolvedProject(null, $"Project '{selector}' was not found. Use /projects to list known projects."),
            1 => new ResolvedProject(matches[0], string.Empty),
            _ => new ResolvedProject(null, $"Project '{selector}' is ambiguous. Use the number from /projects or the full path."),
        };
    }

    private static ProjectChoice ToProjectChoice(CodexProjectCatalogRecord project)
        => new(
            GetProjectKey(project.WorkingDirectory),
            CodexTextFormatting.ResolveProjectName(project.WorkingDirectory),
            project.WorkingDirectory,
            project.AddedAt);

    private static string GetProjectKey(string workingDirectory)
    {
        string normalized = Path.GetFullPath(workingDirectory);
        if (OperatingSystem.IsWindows())
        {
            normalized = normalized.ToUpperInvariant();
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static SessionListRequest ParseSessionListRequest(string arguments)
    {
        string[] parts = SplitArguments(arguments, 2);
        bool includeAll = parts.Length > 0
            && (parts[0].Equals("all", StringComparison.OrdinalIgnoreCase)
                || parts[0].Equals("recent", StringComparison.OrdinalIgnoreCase)
                || parts[0].Equals("history", StringComparison.OrdinalIgnoreCase));
        int limit = DefaultSessionListLimit;

        if (includeAll && parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit))
        {
            limit = parsedLimit;
        }
        else if (!includeAll && parts.Length > 0 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedLimit))
        {
            limit = parsedLimit;
        }

        return new SessionListRequest(includeAll, Math.Clamp(limit, 1, 20));
    }

    private static GoalCommandRequest ParseGoalCommand(string arguments)
    {
        string text = arguments.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return new GoalCommandRequest(GoalCommandAction.Show, string.Empty, null);
        }

        string[] parts = SplitArguments(text, 2);
        string verb = parts[0];
        string remainder = parts.Length > 1 ? parts[1] : string.Empty;

        if (verb.Equals("show", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("current", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            return new GoalCommandRequest(GoalCommandAction.Show, string.Empty, null);
        }

        if (verb.Equals("clear", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("remove", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("delete", StringComparison.OrdinalIgnoreCase))
        {
            return new GoalCommandRequest(GoalCommandAction.Clear, string.Empty, null);
        }

        if (verb.Equals("pause", StringComparison.OrdinalIgnoreCase))
        {
            return new GoalCommandRequest(GoalCommandAction.Pause, string.Empty, null);
        }

        if (verb.Equals("resume", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("active", StringComparison.OrdinalIgnoreCase))
        {
            return new GoalCommandRequest(GoalCommandAction.Resume, string.Empty, null);
        }

        if (verb.Equals("complete", StringComparison.OrdinalIgnoreCase)
            || verb.Equals("done", StringComparison.OrdinalIgnoreCase))
        {
            return new GoalCommandRequest(GoalCommandAction.Complete, string.Empty, null);
        }

        string objective = verb.Equals("set", StringComparison.OrdinalIgnoreCase)
            ? remainder.Trim()
            : text;
        if (string.IsNullOrWhiteSpace(objective))
        {
            return GoalCommandRequest.Invalid;
        }

        long? tokenBudget = ExtractTokenBudget(ref objective);
        return string.IsNullOrWhiteSpace(objective)
            ? GoalCommandRequest.Invalid
            : new GoalCommandRequest(GoalCommandAction.Set, objective.Trim(), tokenBudget);
    }

    private static long? ExtractTokenBudget(ref string objective)
    {
        foreach (string marker in new[] { " --budget ", " --tokens ", " budget ", " tokens " })
        {
            int markerIndex = objective.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
            {
                continue;
            }

            string value = objective[(markerIndex + marker.Length)..].Trim().Replace(",", string.Empty, StringComparison.Ordinal);
            if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedBudget) || parsedBudget <= 0)
            {
                return null;
            }

            objective = objective[..markerIndex].Trim();
            return parsedBudget;
        }

        return null;
    }

    private static string GetShortSessionId(string sessionId)
        => sessionId.Length <= 8 ? sessionId : sessionId[..8];

    private static bool IsUnreadableCodexThreadException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            string message = current.Message;
            bool mentionsThreadRead = message.Contains("failed to read thread", StringComparison.OrdinalIgnoreCase)
                || message.Contains("thread-store internal error", StringComparison.OrdinalIgnoreCase);
            bool mentionsEmptyRollout = message.Contains("rollout", StringComparison.OrdinalIgnoreCase)
                && message.Contains("is empty", StringComparison.OrdinalIgnoreCase);
            bool mentionsMissingRollout = message.Contains("no rollout found for thread id", StringComparison.OrdinalIgnoreCase);

            if (mentionsMissingRollout
                || (mentionsThreadRead && mentionsEmptyRollout)
                || (mentionsThreadRead && message.Contains(".jsonl", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static TopicCreationRequest ParseTopicCreationRequest(string arguments)
    {
        string text = arguments.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return TopicCreationRequest.Empty;
        }

        int separatorIndex = text.IndexOf('|');
        if (separatorIndex < 0)
        {
            return new TopicCreationRequest(text, null, true);
        }

        string name = text[..separatorIndex].Trim();
        string? workingDirectory = text[(separatorIndex + 1)..].Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return TopicCreationRequest.Empty;
        }

        return new TopicCreationRequest(name, string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory, true);
    }

    private static ModelControlRequest TryExtractModelControl(string text)
    {
        string trimmed = text.Trim();
        foreach (string prefix in new[] { "codex settings", "codex use model", "codex model", "codex use" })
        {
            if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (trimmed.Length > prefix.Length && !char.IsWhiteSpace(trimmed[prefix.Length]) && trimmed[prefix.Length] != ':')
            {
                continue;
            }

            string remainder = trimmed[prefix.Length..].TrimStart();
            if (remainder.StartsWith(':'))
            {
                remainder = remainder[1..].TrimStart();
            }

            int separatorIndex = IndexOfControlSeparator(remainder);
            string directive = separatorIndex >= 0 ? remainder[..separatorIndex] : remainder;
            string remainingText = separatorIndex >= 0 ? remainder[(separatorIndex + 1)..].Trim() : string.Empty;
            ModelControlRequest parsed = ParseModelControlArguments(directive);
            return parsed with { RemainingText = remainingText };
        }

        return ModelControlRequest.Empty;
    }

    private static ModelControlRequest ParseModelControlArguments(string arguments)
    {
        string text = arguments.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return ModelControlRequest.Empty;
        }

        if (TryRemoveLeadingKeyword(ref text, "model"))
        {
            text = text.Trim();
        }

        if (TryRemoveLeadingKeyword(ref text, "thinking")
            || TryRemoveLeadingKeyword(ref text, "reasoning")
            || TryRemoveLeadingKeyword(ref text, "effort"))
        {
            return new ModelControlRequest(null, text.Trim(), string.Empty, !string.IsNullOrWhiteSpace(text));
        }

        string[] parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int thinkingIndex = Array.FindIndex(parts, IsThinkingKeyword);
        if (thinkingIndex >= 0)
        {
            string model = string.Join(' ', parts.Take(thinkingIndex));
            string effort = string.Join(' ', parts.Skip(thinkingIndex + 1));
            return new ModelControlRequest(
                string.IsNullOrWhiteSpace(model) ? null : model,
                string.IsNullOrWhiteSpace(effort) ? null : effort,
                string.Empty,
                !string.IsNullOrWhiteSpace(model) || !string.IsNullOrWhiteSpace(effort));
        }

        if (parts.Length >= 2 && IsReasoningEffort(string.Join(' ', parts.TakeLast(2))))
        {
            return new ModelControlRequest(
                string.Join(' ', parts.Take(parts.Length - 2)),
                string.Join(' ', parts.TakeLast(2)),
                string.Empty,
                true);
        }

        if (parts.Length >= 2 && IsReasoningEffort(parts[^1]))
        {
            return new ModelControlRequest(
                string.Join(' ', parts.Take(parts.Length - 1)),
                parts[^1],
                string.Empty,
                true);
        }

        return new ModelControlRequest(text, null, string.Empty, true);
    }

    private static int IndexOfControlSeparator(string text)
    {
        int index = -1;
        foreach (char separator in new[] { ':', ';', '\n' })
        {
            int candidate = text.IndexOf(separator, StringComparison.Ordinal);
            if (candidate >= 0 && (index < 0 || candidate < index))
            {
                index = candidate;
            }
        }

        return index;
    }

    private static bool TryRemoveLeadingKeyword(ref string text, string keyword)
    {
        if (!text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (text.Length > keyword.Length && !char.IsWhiteSpace(text[keyword.Length]))
        {
            return false;
        }

        text = text[keyword.Length..].TrimStart();
        return true;
    }

    private static bool IsThinkingKeyword(string value)
        => value.Equals("thinking", StringComparison.OrdinalIgnoreCase)
            || value.Equals("reasoning", StringComparison.OrdinalIgnoreCase)
            || value.Equals("effort", StringComparison.OrdinalIgnoreCase);

    private static bool IsReasoningEffort(string value)
        => NormalizeToken(value) is "none" or "minimal" or "min" or "low" or "medium" or "med" or "high" or "xhigh" or "extra" or "extrahigh" or "veryhigh" or "max" or "maximum";

    private static string NormalizeToken(string value)
    {
        Span<char> buffer = stackalloc char[value.Length];
        int index = 0;
        foreach (char ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[index++] = char.ToLowerInvariant(ch);
            }
        }

        return new string(buffer[..index]);
    }

    private static string[] SplitArguments(string arguments, int count)
        => string.IsNullOrWhiteSpace(arguments)
            ? []
            : arguments.Trim().Split((char[]?)null, count, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string[] SplitCallbackData(string? data)
        => string.IsNullOrWhiteSpace(data)
            ? []
            : data.Split(':', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private async Task CreateTopicAndSessionAsync(
        TelegramInboundMessage message,
        string topicName,
        string? workingDirectory,
        ITelegramBotMessageSender sender,
        CancellationToken cancellationToken)
    {
        if (!IsForumTopicChat(message))
        {
            await ReplyAsync(sender, message, BuildTopicCreationUnsupportedMessage(message), null, cancellationToken).ConfigureAwait(false);
            return;
        }

        TelegramForumTopicCreationResult topic;
        try
        {
            topic = await _topicService.CreateForumTopicAsync(message.ChatId, topicName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsChatNotForumError(exception))
        {
            await ReplyAsync(
                sender,
                message.ConversationScope,
                "This Telegram chat does not have Topics enabled, so /topic new cannot create a forum topic here. Enable Topics in the group settings or use /new [name] to create a Codex session in this chat.",
                null,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        TelegramConversationScope topicScope = new(message.ChatId, topic.MessageThreadId);

        CodexSessionSummary session = await CreateAndSelectSessionAsync(
            topicScope,
            topicName,
            workingDirectory,
            cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            await _stateStore.SetActiveProjectWorkingDirectoryAsync(topicScope, workingDirectory, cancellationToken).ConfigureAwait(false);
        }

        CodexSessionModelSettings settings = await _sessionManager.GetModelSettingsAsync(session.Id, cancellationToken).ConfigureAwait(false);
        string? usageSummary = await TryBuildAccountUsageSummaryAsync(cancellationToken).ConfigureAwait(false);
        string projectName = CodexTextFormatting.ResolveProjectName(workingDirectory);
        await ReplyAsync(
            sender,
            message,
            $"Created topic {topic.Name} and session {session.Name}. Open the new topic to continue.",
            null,
            cancellationToken).ConfigureAwait(false);
        await ReplyAsync(
            sender,
            topicScope,
            BuildSelectedSessionReply("Created and selected", session, settings, projectName, usageSummary),
            BuildSessionButtons([session], includeUse: false),
            cancellationToken).ConfigureAwait(false);
    }

    private static TelegramInboundMessage ToMessage(TelegramInboundCallback callback)
        => new(callback.UserId, callback.ChatId, callback.ChatType, null, callback.MessageThreadId, SourceMessageId: callback.SourceMessageId, TraceId: callback.TraceId, UpdateId: callback.UpdateId);

    private static bool IsLive(CodexSessionStatus status)
        => status is CodexSessionStatus.Running or CodexSessionStatus.Starting;

    private sealed record ResolvedSession(CodexSessionSummary? Session, string Message);

    private sealed record ResolvedQueuedPrompt(TelegramQueuedPrompt? Prompt, string Message);

    private sealed record ResolvedProject(ProjectChoice? Project, string Message);

    private sealed record ProjectChoice(string Key, string Name, string WorkingDirectory, DateTimeOffset AddedAt);

    private sealed record TopicCreationRequest(string Name, string? WorkingDirectory, bool IsValid)
    {
        public static TopicCreationRequest Empty { get; } = new(string.Empty, null, false);
    }

    private sealed record ModelControlRequest(string? Model, string? ReasoningEffort, string RemainingText, bool HasControl)
    {
        public static ModelControlRequest Empty { get; } = new(null, null, string.Empty, false);
    }

    private sealed record GoalCommandRequest(GoalCommandAction Action, string Objective, long? TokenBudget)
    {
        public static GoalCommandRequest Invalid { get; } = new(GoalCommandAction.Invalid, string.Empty, null);
    }

    private enum GoalCommandAction
    {
        Invalid,
        Show,
        Set,
        Clear,
        Pause,
        Resume,
        Complete,
    }

    private sealed record SessionListRequest(bool IncludeAll, int Limit);

    private sealed record SessionListView(
        IReadOnlyList<CodexSessionSummary> Sessions,
        int TotalSessionCount,
        int FilteredSessionCount,
        bool IncludeAll,
        int Limit,
        string? ActiveSessionId);
}
