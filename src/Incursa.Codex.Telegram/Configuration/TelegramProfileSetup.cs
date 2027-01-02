using Incursa.Codex.Telegram.Options;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;

namespace Incursa.Codex.Telegram.Configuration;

/// <summary>Identifies who owns a Telegram setting after setup.</summary>
internal enum TelegramSetupOwnership
{
    AppManaged,
    Manual,
}

/// <summary>Outcome of one independent Bot API setup operation.</summary>
internal enum TelegramSetupOperationStatus
{
    Succeeded,
    Unchanged,
    Preserved,
    Failed,
    Skipped,
}

/// <summary>Input to the repeatable command/menu/profile setup pass.</summary>
internal sealed record TelegramProfileSetupOptions
{
    public TelegramSetupOwnership CommandsOwnership { get; init; } = TelegramSetupOwnership.AppManaged;

    public TelegramSetupOwnership MenuButtonOwnership { get; init; } = TelegramSetupOwnership.AppManaged;

    public TelegramSetupOwnership NameOwnership { get; init; } = TelegramSetupOwnership.AppManaged;

    public TelegramSetupOwnership DescriptionOwnership { get; init; } = TelegramSetupOwnership.AppManaged;

    public TelegramSetupOwnership ShortDescriptionOwnership { get; init; } = TelegramSetupOwnership.AppManaged;

    public TelegramSetupOwnership ProfilePhotoOwnership { get; init; } = TelegramSetupOwnership.AppManaged;

    public IReadOnlyList<BotCommand>? Commands { get; init; }

    public long? MenuButtonChatId { get; init; }

    public MenuButton? MenuButton { get; init; }

    public string? LanguageCode { get; init; }

    public string? Name { get; init; }

    public string? Description { get; init; }

    public string? ShortDescription { get; init; }

    public string? ProfilePhotoPath { get; init; }

    public bool UsePackagedPhoto { get; init; }

    public bool FillEmptyFieldsOnly { get; init; }

    public bool PrivateChatDefaults { get; init; }

    internal const string SuggestedDescription = "Send a task to your local Codex session. Use /home to start a task, check progress or find help.";
    internal const string SuggestedAbout = "Control a local Codex session from Telegram. Access is limited to approved users.";

    internal static TelegramProfileSetupOptions MenuOnly(CodexTelegramMode mode)
        => new() { Commands = TelegramCommandCatalog.CreateDefaultCommands(mode) };

    internal static TelegramProfileSetupOptions PrivateChat(CodexTelegramMode mode)
        => MenuOnly(mode) with
        {
            Description = SuggestedDescription,
            ShortDescription = SuggestedAbout,
            UsePackagedPhoto = true,
            FillEmptyFieldsOnly = true,
            PrivateChatDefaults = true,
        };
}

/// <summary>Result for one command/menu/profile operation.</summary>
internal sealed record TelegramSetupOperationResult(
    string Operation,
    TelegramSetupOperationStatus Status,
    TelegramSetupOwnership Ownership,
    string? FailureReason = null,
    string? BotFatherFallback = null)
{
    public bool Succeeded => Status is TelegramSetupOperationStatus.Succeeded or TelegramSetupOperationStatus.Unchanged or TelegramSetupOperationStatus.Preserved;

    public string Summary
    {
        get
        {
            string label = Operation switch
            {
                "setMyCommands" => "Commands",
                "setChatMenuButton" => "Menu button",
                "setMyName" => "Display name",
                "setMyDescription" => "Description",
                "setMyShortDescription" => "About",
                "setMyProfilePhoto" => "Photo",
                "setMySettings" => "Group joins and privacy",
                _ => "Telegram setup",
            };
            return Status switch
            {
                TelegramSetupOperationStatus.Succeeded => $"{label} updated",
                TelegramSetupOperationStatus.Unchanged => $"{label} already up to date",
                TelegramSetupOperationStatus.Preserved when Operation == "setChatMenuButton" => "Kept your Mini App button",
                TelegramSetupOperationStatus.Preserved => $"Kept existing {label.ToLowerInvariant()}",
                TelegramSetupOperationStatus.Skipped => $"{label} skipped",
                _ => $"{label} failed. {FailureReason}",
            };
        }
    }

    public bool Failed => Status == TelegramSetupOperationStatus.Failed;
}

/// <summary>Aggregate result from a repeatable setup pass.</summary>
internal sealed record TelegramProfileSetupResult(IReadOnlyList<TelegramSetupOperationResult> Operations)
{
    public bool Succeeded => Operations.All(operation => operation.Succeeded || operation.Status == TelegramSetupOperationStatus.Skipped);

    public bool HasFailures => Operations.Any(operation => operation.Failed);
}

/// <summary>
/// Applies app-owned Telegram commands and menu defaults and, when explicitly
/// selected, profile fields. Every operation is independent so one unsupported
/// optional Bot API feature does not hide the status of the others.
/// </summary>
internal sealed class TelegramProfileSetup
{
    internal const string ProfilePhotoBotFatherFallback =
        "The app could not apply the profile photo. Open @BotFather, send /setuserpic, choose the bot, and upload a neutral JPG photo.";

    private readonly ITelegramProfileSetupClient _client;

    internal TelegramProfileSetup(ITelegramProfileSetupClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    /// <summary>Applies one setup pass through an injected/fakeable client.</summary>
    internal static Task<TelegramProfileSetupResult> ApplyAsync(
        ITelegramProfileSetupClient client,
        string token,
        TelegramProfileSetupOptions? options = null,
        CancellationToken cancellationToken = default)
        => new TelegramProfileSetup(client).ApplyAsync(token, options, cancellationToken);

    internal Task<TelegramProfileSetupResult> ApplyAsync(
        string token,
        TelegramProfileSetupOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        return ApplyCoreAsync(token, options ?? new TelegramProfileSetupOptions(), cancellationToken);
    }

    internal static Task<string> SyncMenuAsync(string? token, CodexTelegramMode mode, CancellationToken cancellationToken)
        => SyncMenuAsync(new TelegramSetupClient(), token, mode, cancellationToken);

    internal static async Task<string> SyncMenuAsync(
        ITelegramProfileSetupClient client,
        string? token,
        CodexTelegramMode mode,
        CancellationToken cancellationToken)
    {
        if (!TelegramBotToken.TryNormalize(token, out string normalized, out _))
        {
            return "Check the bot token on the host and try again.";
        }

        TelegramProfileSetupResult result = await ApplyAsync(
            client,
            normalized,
            TelegramProfileSetupOptions.MenuOnly(mode),
            cancellationToken).ConfigureAwait(false);
        string summary = string.Join("\n", result.Operations.Select(operation => operation.Summary));
        return result.HasFailures
            ? $"{summary}\nTry again or review Telegram setup on the host."
            : $"{summary}\nType / to see commands. Use /home if Telegram still shows the old list.";
    }

    private async Task<TelegramProfileSetupResult> ApplyCoreAsync(
        string token,
        TelegramProfileSetupOptions options,
        CancellationToken cancellationToken)
    {
        List<TelegramSetupOperationResult> results = [];

        async Task RunAsync(
            string operation,
            TelegramSetupOwnership ownership,
            Func<CancellationToken, Task<TelegramSetupOperationStatus>> action,
            string fallback)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ownership == TelegramSetupOwnership.Manual)
            {
                results.Add(new(operation, TelegramSetupOperationStatus.Skipped, ownership));
                return;
            }

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                TelegramSetupOperationStatus status = await action(timeout.Token).ConfigureAwait(false);
                results.Add(new(operation, status, ownership));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Neither Telegram request URLs nor local file errors belong in chat or the wizard.
                string reason = exception switch
                {
                    ApiRequestException { ErrorCode: 401 } => "Verify the bot token on the host.",
                    ApiRequestException { ErrorCode: 429 } => "Telegram is limiting requests. Wait before retrying.",
                    OperationCanceledException => "Telegram didn't respond in time.",
                    HttpRequestException => "Check the connection to Telegram.",
                    IOException or InvalidDataException or UnauthorizedAccessException => "Choose a readable JPEG photo.",
                    _ => "Telegram couldn't apply this setting.",
                };
                results.Add(new(operation, TelegramSetupOperationStatus.Failed, ownership, reason, fallback));
            }
        }

        await RunAsync("setMyCommands", options.CommandsOwnership,
            ct => _client.SetMyCommandsAsync(token, options.Commands ?? TelegramCommandCatalog.CreateDefaultCommands(), options.LanguageCode, ct),
            "Use /setcommands in @BotFather.").ConfigureAwait(false);

        await RunAsync("setChatMenuButton", options.MenuButtonOwnership,
            ct => _client.SetChatMenuButtonAsync(token, options.MenuButtonChatId, options.MenuButton ?? new MenuButtonCommands(), ct),
            "Check the Menu Button under Bot Settings in @BotFather.").ConfigureAwait(false);

        if (options.PrivateChatDefaults)
        {
            await RunAsync("setMySettings", TelegramSetupOwnership.AppManaged,
                ct => _client.SetPrivateChatDefaultsAsync(token, ct),
                "In @BotFather use /setjoingroups to disable group joins and /setprivacy to enable privacy mode.").ConfigureAwait(false);
        }

        if (options.Name is not null)
        {
            await RunAsync("setMyName", options.NameOwnership,
                ct => _client.SetMyNameAsync(token, options.Name, options.LanguageCode, ct),
                "Use /setname in @BotFather.").ConfigureAwait(false);
        }

        if (options.Description is not null)
        {
            await RunAsync("setMyDescription", options.DescriptionOwnership,
                ct => _client.SetMyDescriptionAsync(token, options.Description, options.FillEmptyFieldsOnly, options.LanguageCode, ct),
                "Use /setdescription in @BotFather.").ConfigureAwait(false);
        }

        if (options.ShortDescription is not null)
        {
            await RunAsync("setMyShortDescription", options.ShortDescriptionOwnership,
                ct => _client.SetMyShortDescriptionAsync(token, options.ShortDescription, options.FillEmptyFieldsOnly, options.LanguageCode, ct),
                "Use /setabouttext in @BotFather.").ConfigureAwait(false);
        }

        if (options.ProfilePhotoPath is not null || options.UsePackagedPhoto)
        {
            await RunAsync("setMyProfilePhoto", options.ProfilePhotoOwnership,
                ct => _client.SetMyProfilePhotoAsync(token, options.ProfilePhotoPath, options.FillEmptyFieldsOnly, ct),
                ProfilePhotoBotFatherFallback).ConfigureAwait(false);
        }

        return new TelegramProfileSetupResult(results);
    }
}
