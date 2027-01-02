using System.Collections.Concurrent;
using System.Security.Cryptography;
using Incursa.Codex.Telegram.Telegram;
using Telegram.Bot;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using static Incursa.Codex.Telegram.Configuration.TelegramSetupOperationStatus;
using Telegram.Bot.Types.Enums;

namespace Incursa.Codex.Telegram.Configuration;

/// <summary>
/// Minimal Telegram Bot API client used only by the local first-run setup wizard.
/// </summary>
internal interface ITelegramSetupClient
{
    /// <summary>
    /// Calls Telegram's <c>getMe</c> endpoint to verify that a bot token is usable.
    /// </summary>
    /// <param name="token">The normalized Telegram bot token.</param>
    /// <param name="cancellationToken">Cancellation token for the API request.</param>
    /// <returns>Identity details for the configured bot.</returns>
    Task<TelegramBotIdentity> ValidateBotTokenAsync(string token, CancellationToken cancellationToken);

    /// <summary>
    /// Waits for one private Telegram message containing the setup challenge so setup can capture the operator's numeric user ID.
    /// </summary>
    /// <param name="token">The normalized Telegram bot token.</param>
    /// <param name="expectedChallenge">Random setup challenge that must be present in the message text.</param>
    /// <param name="timeout">Maximum time to wait for a matching private message.</param>
    /// <param name="cancellationToken">Cancellation token for the polling operation.</param>
    /// <returns>The captured Telegram user when a matching private message arrives; otherwise <see langword="null"/>.</returns>
    Task<TelegramSetupUser?> WaitForPrivateUserMessageAsync(string token, string expectedChallenge, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// The Bot API operations used by the repeatable setup/profile pass. Keeping this
/// seam separate from the first-run wizard interface makes the pass fakeable
/// without requiring a live bot or a token in tests.
/// </summary>
internal interface ITelegramProfileSetupClient
{
    Task<TelegramSetupOperationStatus> SetMyCommandsAsync(string token, IEnumerable<BotCommand> commands, string? languageCode, CancellationToken cancellationToken);

    Task<TelegramSetupOperationStatus> SetChatMenuButtonAsync(string token, long? chatId, MenuButton menuButton, CancellationToken cancellationToken);

    Task<TelegramSetupOperationStatus> SetMyNameAsync(string token, string name, string? languageCode, CancellationToken cancellationToken);

    Task<TelegramSetupOperationStatus> SetMyDescriptionAsync(string token, string description, bool fillOnly, string? languageCode, CancellationToken cancellationToken);

    Task<TelegramSetupOperationStatus> SetMyShortDescriptionAsync(string token, string shortDescription, bool fillOnly, string? languageCode, CancellationToken cancellationToken);

    Task<TelegramSetupOperationStatus> SetMyProfilePhotoAsync(string token, string? profilePhotoPath, bool fillOnly, CancellationToken cancellationToken);

    Task<TelegramSetupOperationStatus> SetPrivateChatDefaultsAsync(string token, CancellationToken cancellationToken);
}

/// <summary>
/// Identity details returned for a validated Telegram bot token.
/// </summary>
/// <param name="Id">Telegram bot user ID.</param>
/// <param name="Username">Telegram bot username without the leading at sign.</param>
/// <param name="DisplayName">Human-readable bot display name.</param>
/// <param name="CanJoinGroups">Whether Telegram reports that the bot can be invited to groups.</param>
/// <param name="CanReadAllGroupMessages">Whether Telegram reports privacy mode is disabled for the bot.</param>
internal sealed record TelegramBotIdentity(
    long Id,
    string? Username,
    string DisplayName,
    bool? CanJoinGroups,
    bool? CanReadAllGroupMessages);

/// <summary>
/// Telegram operator identity captured by the setup wizard from a private chat message.
/// </summary>
/// <param name="UserId">Numeric Telegram user ID to allowlist.</param>
/// <param name="Username">Telegram username without the leading at sign, when present.</param>
/// <param name="DisplayName">Human-readable sender name.</param>
/// <param name="ChatId">Private chat ID for the captured setup message.</param>
internal sealed record TelegramSetupUser(
    long UserId,
    string? Username,
    string DisplayName,
    long ChatId);

/// <summary>
/// Telegram Bot API implementation of the first-run setup operations.
/// </summary>
internal sealed class TelegramSetupClient : ITelegramSetupClient, ITelegramProfileSetupClient
{
    private static readonly ConcurrentDictionary<string, ChallengeLease> ActiveChallenges = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ChallengeGate = new();
    private static readonly TimeSpan DefaultChallengeLifetime = TimeSpan.FromMinutes(2);
    private readonly Func<string, ITelegramBotClient> _clientFactory;
    private (string Token, ITelegramBotClient Client)? _current;

    internal TelegramSetupClient()
        : this(static token => new TelegramBotClient(token))
    {
    }

    internal TelegramSetupClient(ITelegramBotClient client)
        : this(_ => client ?? throw new ArgumentNullException(nameof(client)))
    {
    }

    internal TelegramSetupClient(Func<string, ITelegramBotClient> clientFactory)
    {
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
    }

    /// <summary>
    /// Applies the app-owned command/menu defaults and explicitly opted-in
    /// profile fields. The operation result never contains the bot token.
    /// </summary>
    internal Task<TelegramProfileSetupResult> ApplyProfileSetupAsync(
        string token,
        TelegramProfileSetupOptions? options = null,
        CancellationToken cancellationToken = default)
        => new TelegramProfileSetup(this).ApplyAsync(token, options, cancellationToken);

    /// <inheritdoc />
    public async Task<TelegramBotIdentity> ValidateBotTokenAsync(string token, CancellationToken cancellationToken)
    {
        ITelegramBotClient client = CreateClient(token);
        User bot = await client.GetMe(cancellationToken).ConfigureAwait(false);
        return new TelegramBotIdentity(
            bot.Id,
            bot.Username,
            BuildDisplayName(bot),
            bot.CanJoinGroups,
            bot.CanReadAllGroupMessages);
    }

    /// <inheritdoc />
    public async Task<TelegramSetupUser?> WaitForPrivateUserMessageAsync(string token, string expectedChallenge, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero || string.IsNullOrWhiteSpace(expectedChallenge))
        {
            return null;
        }

        string normalizedChallenge = expectedChallenge.Trim();
        if (!TryClaimChallenge(normalizedChallenge, timeout))
        {
            return null;
        }

        try
        {
            ITelegramBotClient client = CreateClient(token);
            using IDisposable receiverLease = TelegramUpdateReceiverLock.Acquire(token);
            // Coordinate with the hosted receiver before reading the polling
            // stream. A null offset starts at Telegram's earliest unconfirmed
            // update and, unlike the old negative offset, does not flush the
            // queue before setup begins.
            int? offset = null;

            using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            while (!timeoutSource.IsCancellationRequested)
            {
                Update[] updates;
                try
                {
                    updates = await client.GetUpdates(
                        offset: offset,
                        limit: 20,
                        timeout: 5,
                        // Telegram keeps this filter between polls. Buffer every event the
                        // hosted receiver supports, including callbacks that arrive in setup.
                        allowedUpdates: TelegramCodexBotHostedService.AllowedUpdates,
                        cancellationToken: timeoutSource.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                foreach (Update update in updates)
                {
                    offset = update.Id + 1;
                    Message? message = update.Message;
                    User? sender = message?.From;
                    if (message is null || sender is null || sender.IsBot || message.Chat.Type is not ChatType.Private
                        || message.Chat.Id != sender.Id || !TextContainsSetupChallenge(message.Text, normalizedChallenge))
                    {
                        TelegramSetupUpdateBuffer.Enqueue(token, update);
                        continue;
                    }

                    TelegramSetupUser setupUser = new(
                        sender.Id,
                        sender.Username,
                        BuildDisplayName(sender),
                        message.Chat.Id);

                    await TryAcknowledgeCaptureAsync(client, setupUser, timeoutSource.Token).ConfigureAwait(false);
                    return setupUser;
                }
            }

            return null;
        }
        finally
        {
            // A challenge can be claimed only once. Removing it here also
            // bounds the in-memory state when polling times out or is canceled.
            ActiveChallenges.TryRemove(normalizedChallenge, out _);
        }
    }

    internal static string CreateSetupChallenge()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach ((string key, ChallengeLease lease) in ActiveChallenges)
        {
            if (lease.ExpiresAtUtc <= now)
            {
                ActiveChallenges.TryRemove(key, out _);
            }
        }

        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        string challenge = $"CT-{Convert.ToHexString(bytes)}";
        ActiveChallenges[challenge] = new(now.Add(DefaultChallengeLifetime), Claimed: false);
        return challenge;
    }

    private static bool TryClaimChallenge(string challenge, TimeSpan timeout)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expiry = now.Add(timeout < DefaultChallengeLifetime ? timeout : DefaultChallengeLifetime);

        lock (ChallengeGate)
        {
            if (ActiveChallenges.TryGetValue(challenge, out ChallengeLease? existing))
            {
                if (existing.ExpiresAtUtc <= now)
                {
                    ActiveChallenges.TryRemove(challenge, out _);
                }
                else if (existing.Claimed)
                {
                    return false;
                }
            }

            // Keep compatibility with callers that supplied a challenge string
            // directly before challenge registration was introduced.
            ActiveChallenges[challenge] = new(expiry, Claimed: true);
            return true;
        }
    }

    private sealed record ChallengeLease(DateTimeOffset ExpiresAtUtc, bool Claimed);

    internal static bool TextContainsSetupChallenge(string? messageText, string expectedChallenge)
    {
        if (string.IsNullOrWhiteSpace(expectedChallenge) || string.IsNullOrWhiteSpace(messageText))
        {
            return false;
        }

        // Accept only the setup forms the normal receiver will suppress on redelivery.
        string text = messageText.Trim();
        const string prefix = "setup code";
        if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && text.Length > prefix.Length && char.IsWhiteSpace(text[prefix.Length]))
        {
            text = text[prefix.Length..].TrimStart();
        }

        return text.Equals(expectedChallenge.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private ITelegramBotClient CreateClient(string token)
    {
        if (!TelegramBotToken.TryNormalize(token, out string normalizedToken, out string error))
        {
            throw new ArgumentException(error, nameof(token));
        }

        if (_current is { } existing && existing.Token == normalizedToken)
        {
            return existing.Client;
        }

        ITelegramBotClient client = _clientFactory(normalizedToken);
        _current = (normalizedToken, client);
        return client;
    }

    async Task<TelegramSetupOperationStatus> ITelegramProfileSetupClient.SetMyCommandsAsync(
        string token,
        IEnumerable<BotCommand> commands,
        string? languageCode,
        CancellationToken cancellationToken)
    {
        ITelegramBotClient client = CreateClient(token);
        BotCommandScope scope = BotCommandScope.Default();
        string language = languageCode ?? string.Empty;
        BotCommand[] current = await client.GetMyCommands(scope, language, cancellationToken).ConfigureAwait(false);
        BotCommand[] requested = commands.ToArray();
        if (current.Select(c => (c.Command, c.Description)).SequenceEqual(requested.Select(c => (c.Command, c.Description))))
        {
            return Unchanged;
        }

        await client.SetMyCommands(requested, scope, language, cancellationToken).ConfigureAwait(false);
        return Succeeded;
    }

    async Task<TelegramSetupOperationStatus> ITelegramProfileSetupClient.SetChatMenuButtonAsync(
        string token,
        long? chatId,
        MenuButton menuButton,
        CancellationToken cancellationToken)
    {
        ITelegramBotClient client = CreateClient(token);
        MenuButton current = await client.GetChatMenuButton(chatId, cancellationToken).ConfigureAwait(false);
        if (current is MenuButtonWebApp)
        {
            return Preserved;
        }

        if (current is MenuButtonCommands && menuButton is MenuButtonCommands)
        {
            return Unchanged;
        }

        await client.SetChatMenuButton(chatId, menuButton, cancellationToken).ConfigureAwait(false);
        return Succeeded;
    }

    async Task<TelegramSetupOperationStatus> ITelegramProfileSetupClient.SetMyNameAsync(
        string token,
        string name,
        string? languageCode,
        CancellationToken cancellationToken)
    {
        ITelegramBotClient client = CreateClient(token);
        string language = languageCode ?? string.Empty;
        BotName current = await client.GetMyName(language, cancellationToken).ConfigureAwait(false);
        if (current.Name == name)
        {
            return Unchanged;
        }

        await client.SetMyName(name, language, cancellationToken).ConfigureAwait(false);
        return Succeeded;
    }

    async Task<TelegramSetupOperationStatus> ITelegramProfileSetupClient.SetMyDescriptionAsync(
        string token,
        string description,
        bool fillOnly,
        string? languageCode,
        CancellationToken cancellationToken)
    {
        ITelegramBotClient client = CreateClient(token);
        string language = languageCode ?? string.Empty;
        BotDescription current = await client.GetMyDescription(language, cancellationToken).ConfigureAwait(false);
        if (current.Description == description)
        {
            return Unchanged;
        }

        if (fillOnly && !string.IsNullOrEmpty(current.Description))
        {
            return Preserved;
        }

        await client.SetMyDescription(description, language, cancellationToken).ConfigureAwait(false);
        return Succeeded;
    }

    async Task<TelegramSetupOperationStatus> ITelegramProfileSetupClient.SetMyShortDescriptionAsync(
        string token,
        string shortDescription,
        bool fillOnly,
        string? languageCode,
        CancellationToken cancellationToken)
    {
        ITelegramBotClient client = CreateClient(token);
        string language = languageCode ?? string.Empty;
        BotShortDescription current = await client.GetMyShortDescription(language, cancellationToken).ConfigureAwait(false);
        if (current.ShortDescription == shortDescription)
        {
            return Unchanged;
        }

        if (fillOnly && !string.IsNullOrEmpty(current.ShortDescription))
        {
            return Preserved;
        }

        await client.SetMyShortDescription(shortDescription, language, cancellationToken).ConfigureAwait(false);
        return Succeeded;
    }

    async Task<TelegramSetupOperationStatus> ITelegramProfileSetupClient.SetMyProfilePhotoAsync(
        string token,
        string? profilePhotoPath,
        bool fillOnly,
        CancellationToken cancellationToken)
    {
        ITelegramBotClient client = CreateClient(token);
        if (fillOnly)
        {
            User bot = await client.GetMe(cancellationToken).ConfigureAwait(false);
            UserProfilePhotos photos = await client.GetUserProfilePhotos(bot.Id, limit: 1, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (photos.TotalCount > 0)
            {
                return Preserved;
            }
        }

        await using Stream stream = profilePhotoPath is null
            ? typeof(TelegramSetupClient).Assembly.GetManifestResourceStream("TelegramProfile.jpg")
                ?? throw new FileNotFoundException()
            : File.OpenRead(profilePhotoPath);
        if (stream.ReadByte() != 0xff || stream.ReadByte() != 0xd8 || stream.ReadByte() != 0xff)
        {
            throw new InvalidDataException();
        }

        stream.Position = 0;
        InputProfilePhotoStatic photo = new() { Photo = InputFile.FromStream(stream, "avatar.jpg") };
        await client.SetMyProfilePhoto(photo, cancellationToken).ConfigureAwait(false);
        return Succeeded;
    }

    async Task<TelegramSetupOperationStatus> ITelegramProfileSetupClient.SetPrivateChatDefaultsAsync(
        string token,
        CancellationToken cancellationToken)
    {
        ITelegramBotClient client = CreateClient(token);
        User bot = await client.GetMe(cancellationToken).ConfigureAwait(false);
        if (bot.CanJoinGroups == false && bot.CanReadAllGroupMessages == false)
        {
            return Unchanged;
        }

        if (!await client.SendRequest(new PrivateChatSettingsRequest(), cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException();
        }

        return Succeeded;
    }

    // Bot API 10.5. The pinned client has no typed setMySettings request.
    // Omitted settings retain their values. Both false values must be serialized.
    private sealed class PrivateChatSettingsRequest() : RequestBase<bool>("setMySettings")
    {
        public override HttpContent ToHttpContent()
            => new StringContent("""{"can_join_groups":false,"can_read_all_group_messages":false}""", System.Text.Encoding.UTF8, "application/json");
    }

    private static async Task TryAcknowledgeCaptureAsync(
        ITelegramBotClient client,
        TelegramSetupUser setupUser,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.SendMessage(
                setupUser.ChatId,
                "Code matched. Confirm your account on the host, then start the bot and send /home.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Setup can still complete if the acknowledgement message fails after the inbound message was captured.
        }
    }

    private static string BuildDisplayName(User user)
    {
        string fullName = string.Join(' ', new[] { user.FirstName, user.LastName }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (!string.IsNullOrWhiteSpace(fullName))
        {
            return fullName;
        }

        return string.IsNullOrWhiteSpace(user.Username) ? user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : user.Username;
    }
}
