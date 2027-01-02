using Incursa.Codex.Telegram.Configuration;
using System.Net;
using System.Text.Json;
using Incursa.Codex.Telegram.Options;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Incursa.Codex.Telegram.Tests;

public sealed class TelegramProfileSetupTests
{
    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("yes\n")]
    [InlineData("!quit\n")]
    [InlineData("3\nNew name\n!quit\ny\ny\n")]
    [InlineData("3\nNew name\n\n\ny\nn\n")]
    public void WizardMakesNoRemoteSelectionWithoutExplicitConsent(string answers)
    {
        Assert.Null(InteractiveBootstrapMenu.ReadTelegramSetupChoice(
            CodexTelegramMode.Repository, new StringReader(answers), TextWriter.Null));
    }

    [Fact]
    public void WizardShowsPublicTextAndGroupImpactBeforePrivateSetup()
    {
        using StringWriter preview = new();
        TelegramProfileSetupOptions? options = InteractiveBootstrapMenu.ReadTelegramSetupChoice(
            CodexTelegramMode.Repository, new StringReader("1\n"), preview);

        Assert.NotNull(options);
        Assert.Contains("Disable group joins", preview.ToString());
        Assert.Contains("enable group privacy", preview.ToString());
        Assert.Contains(options.Description!, preview.ToString());
        Assert.Contains(options.ShortDescription!, preview.ToString());
        Assert.Contains("logo", preview.ToString());
        Assert.Null(options.Name);
        Assert.True(options.PrivateChatDefaults);
        Assert.True(options.UsePackagedPhoto);
        Assert.True(options.FillEmptyFieldsOnly);
        Assert.Contains(options.Commands!, command => command.Command == "repo");
    }

    [Theory]
    [InlineData("2\n", null)]
    [InlineData("3\nNew name\n\n\nn\n\ny\n", "New name")]
    public void WizardKeepsGroupSettingsAndUnselectedFields(string answers, string? expectedName)
    {
        TelegramProfileSetupOptions? options = InteractiveBootstrapMenu.ReadTelegramSetupChoice(
            CodexTelegramMode.GeneralPurpose, new StringReader(answers), TextWriter.Null);

        Assert.NotNull(options);
        Assert.False(options.PrivateChatDefaults);
        Assert.False(options.UsePackagedPhoto);
        Assert.Null(options.ProfilePhotoPath);
        Assert.Null(options.Description);
        Assert.Null(options.ShortDescription);
        Assert.Equal(expectedName, options.Name);
    }

    [Fact]
    public async Task ApplyRunsAppOwnedOperationsIncludingOptedInProfileFields()
    {
        FakeProfileClient client = new();
        TelegramProfileSetup setup = new(client);

        TelegramProfileSetupResult result = await setup.ApplyAsync(
            "123456:token-value",
            new TelegramProfileSetupOptions
            {
                Name = "A name",
                Description = "A description",
                ShortDescription = "A short description",
            });

        Assert.True(result.Succeeded);
        Assert.Equal(["setMyCommands", "setChatMenuButton", "setMyName", "setMyDescription", "setMyShortDescription"], client.Operations);
        Assert.All(result.Operations.Take(2), operation => Assert.Equal(TelegramSetupOperationStatus.Succeeded, operation.Status));
        Assert.All(result.Operations, operation => Assert.Equal(TelegramSetupOperationStatus.Succeeded, operation.Status));
    }

    [Fact]
    public async Task ExplicitManualOwnershipLeavesProfileFieldUntouched()
    {
        FakeProfileClient client = new();
        TelegramProfileSetupResult result = await new TelegramProfileSetup(client).ApplyAsync(
            "123456:token-value",
            new TelegramProfileSetupOptions
            {
                Name = "BotFather name",
                NameOwnership = TelegramSetupOwnership.Manual,
            });

        TelegramSetupOperationResult name = Assert.Single(result.Operations, operation => operation.Operation == "setMyName");
        Assert.Equal(TelegramSetupOperationStatus.Skipped, name.Status);
        Assert.DoesNotContain("setMyName", client.Operations);
    }

    [Fact]
    public async Task OneFailureDoesNotHideOtherOperationResultsOrToken()
    {
        FakeProfileClient client = new()
        {
            Failure = new InvalidOperationException("request included 123456:token-value"),
            FailureOperation = "setMyCommands",
        };
        TelegramProfileSetup setup = new(client);

        TelegramProfileSetupResult result = await setup.ApplyAsync("123456:token-value");

        Assert.True(result.HasFailures);
        Assert.Equal(2, result.Operations.Count);
        Assert.DoesNotContain("request included", result.Operations[0].FailureReason);
        Assert.DoesNotContain("123456:token-value", result.Operations[0].FailureReason);
        Assert.Equal(TelegramSetupOperationStatus.Failed, result.Operations[0].Status);
        Assert.Equal(TelegramSetupOperationStatus.Succeeded, result.Operations[1].Status);
    }

    [Fact]
    public async Task FailedProfilePhotoIncludesBotFatherFallbackWithoutLeakingPath()
    {
        FakeProfileClient client = new()
        {
            Failure = new IOException("C:\\private\\photo.jpg"),
            FailureOperation = "setMyProfilePhoto",
        };
        TelegramProfileSetup setup = new(client);

        TelegramProfileSetupResult result = await setup.ApplyAsync(
            "123456:token-value",
            new TelegramProfileSetupOptions
            {
                ProfilePhotoPath = "C:\\private\\photo.jpg",
                ProfilePhotoOwnership = TelegramSetupOwnership.AppManaged,
            });

        TelegramSetupOperationResult photo = Assert.Single(result.Operations, operation => operation.Operation == "setMyProfilePhoto");
        Assert.Equal(TelegramSetupOperationStatus.Failed, photo.Status);
        Assert.Contains("@BotFather", photo.BotFatherFallback);
        Assert.DoesNotContain("C:\\private", photo.BotFatherFallback);
        Assert.DoesNotContain("C:\\private", photo.Summary);
    }

    [Fact]
    public async Task MenuOnlyUsesModeSpecificDefaultScopeAndPreservesMiniAppButton()
    {
        using ProfileTransport transport = new() { MiniAppButton = true };
        using HttpClient http = new(transport);
        TelegramSetupClient client = new(new TelegramBotClient("123456:token-value", http));
        string summary = await TelegramProfileSetup.SyncMenuAsync(client, "123456:token-value", CodexTelegramMode.Repository, default);

        Assert.Contains("Kept your Mini App button", summary);
        Assert.Contains("Commands updated", summary);
        Assert.Equal(["getMyCommands", "setMyCommands", "getChatMenuButton"], transport.Calls);
        JsonElement commands = transport.Writes["setMyCommands"];
        Assert.Equal("default", commands.GetProperty("scope").GetProperty("type").GetString());
        Assert.Contains(commands.GetProperty("commands").EnumerateArray(), item => item.GetProperty("command").GetString() == "repo");
        Assert.DoesNotContain(commands.GetProperty("commands").EnumerateArray(), item => item.GetProperty("command").GetString() == "projects");
    }

    [Fact]
    public async Task PrivateSetupFillsMissingFieldsOnceAndSendsOnlyTwoFalsePrivacyFlags()
    {
        using ProfileTransport transport = new();
        using HttpClient http = new(transport);
        TelegramSetupClient client = new(new TelegramBotClient("123456:token-value", http));
        TelegramProfileSetupOptions options = TelegramProfileSetupOptions.PrivateChat(CodexTelegramMode.GeneralPurpose);

        TelegramProfileSetupResult result = await client.ApplyProfileSetupAsync("123456:token-value", options);
        Assert.All(result.Operations, operation => Assert.True(operation.Succeeded, operation.Summary));
        Assert.Equal(6, result.Operations.Count);
        Assert.DoesNotContain("setMyName", transport.Calls);
        JsonElement privacy = transport.Writes["setMySettings"];
        Assert.Equal(2, privacy.EnumerateObject().Count());
        Assert.False(privacy.GetProperty("can_join_groups").GetBoolean());
        Assert.False(privacy.GetProperty("can_read_all_group_messages").GetBoolean());
        Assert.False(transport.Writes["setChatMenuButton"].TryGetProperty("chat_id", out _));
        Assert.Equal("commands", transport.Writes["setChatMenuButton"].GetProperty("menu_button").GetProperty("type").GetString());
        Assert.True(transport.UploadedJpeg);
        Assert.Contains("projects", transport.Writes["setMyCommands"].GetRawText());
        Assert.DoesNotContain("repo", transport.Writes["setMyCommands"].GetRawText());

        transport.Calls.Clear();
        TelegramProfileSetupResult second = await client.ApplyProfileSetupAsync("123456:token-value", options);

        Assert.True(second.Succeeded);
        Assert.All(second.Operations, operation => Assert.True(operation.Status is TelegramSetupOperationStatus.Unchanged or TelegramSetupOperationStatus.Preserved, operation.Summary));
        Assert.DoesNotContain(transport.Calls, method => method.StartsWith("set", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExistingProfileAndFailedReadsAreNeverOverwritten()
    {
        using ProfileTransport transport = new() { ExistingProfile = true, FailMethod = "getChatMenuButton" };
        using HttpClient http = new(transport);
        TelegramSetupClient client = new(new TelegramBotClient("123456:token-value", http));

        TelegramProfileSetupResult result = await client.ApplyProfileSetupAsync("123456:token-value", TelegramProfileSetupOptions.PrivateChat(CodexTelegramMode.GeneralPurpose));

        Assert.True(result.HasFailures);
        Assert.Equal(3, result.Operations.Count(op => op.Status == TelegramSetupOperationStatus.Preserved));
        Assert.DoesNotContain("setMyName", transport.Calls);
        Assert.DoesNotContain("setMyDescription", transport.Calls);
        Assert.DoesNotContain("setMyShortDescription", transport.Calls);
        Assert.DoesNotContain("setMyProfilePhoto", transport.Calls);
        Assert.DoesNotContain("setChatMenuButton", transport.Calls);
        Assert.Contains("setMyCommands", transport.Calls);
        Assert.DoesNotContain("private", Assert.Single(result.Operations, op => op.Failed).Summary);
    }

    [Fact]
    public async Task UnsupportedSettingsReturnsManualFallbackAndRetryOnlyWritesMissingSettings()
    {
        using ProfileTransport transport = new() { FailMethod = "setMySettings" };
        using HttpClient http = new(transport);
        TelegramSetupClient client = new(new TelegramBotClient("123456:token-value", http));
        TelegramProfileSetupOptions options = TelegramProfileSetupOptions.PrivateChat(CodexTelegramMode.Repository);

        TelegramProfileSetupResult result = await client.ApplyProfileSetupAsync("123456:token-value", options);

        TelegramSetupOperationResult failure = Assert.Single(result.Operations, op => op.Failed);
        Assert.Contains("/setprivacy", failure.BotFatherFallback);
        Assert.Contains("/setjoingroups", failure.BotFatherFallback);
        Assert.DoesNotContain("private", failure.Summary);
        transport.Calls.Clear();
        transport.FailMethod = null;
        TelegramProfileSetupResult retry = await client.ApplyProfileSetupAsync("123456:token-value", options);
        Assert.True(retry.Succeeded);
        Assert.Equal(["setMySettings"], transport.Calls.Where(method => method.StartsWith("set", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task MenuSyncReturnsSafeFailureAndRespectsCancellation()
    {
        FakeProfileClient client = new()
        {
            Failure = new HttpRequestException("request included 123456:token-value"),
            FailureOperation = "setMyCommands",
        };
        string summary = await TelegramProfileSetup.SyncMenuAsync(client, "123456:token-value", CodexTelegramMode.Repository, default);
        Assert.Contains("Try again", summary);
        Assert.Contains("Menu button updated", summary);
        Assert.DoesNotContain("token-value", summary);
        Assert.DoesNotContain("request included", summary);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TelegramProfileSetup.SyncMenuAsync(client, "123456:token-value", CodexTelegramMode.Repository, new CancellationToken(true)));
        Assert.Equal(2, client.Operations.Count);
    }

    private sealed class ProfileTransport : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        public Dictionary<string, JsonElement> Writes { get; } = [];

        public bool MiniAppButton { get; init; }

        public bool ExistingProfile { get; init; }

        public string? FailMethod { get; set; }

        public bool UploadedJpeg { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string method = request.RequestUri!.Segments.Last();
            Calls.Add(method);
            if (method == FailMethod)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"ok":false,"error_code":400,"description":"private details"}"""),
                };
            }

            if (method == "setMyProfilePhoto")
            {
                byte[] payload = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                UploadedJpeg = payload.AsSpan().IndexOf(new byte[] { 0xff, 0xd8, 0xff }) >= 0;
            }
            else if (method.StartsWith("set", StringComparison.Ordinal))
            {
                Writes[method] = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken));
            }

            bool groupAccess = !Writes.ContainsKey("setMySettings");
            object result = method switch
            {
                "getMe" => new { id = 123456, is_bot = true, first_name = "Demo", can_join_groups = groupAccess, can_read_all_group_messages = groupAccess },
                "getMyCommands" => Writes.TryGetValue("setMyCommands", out JsonElement value) ? value.GetProperty("commands") : Array.Empty<object>(),
                "getChatMenuButton" when MiniAppButton => new { type = "web_app", text = "View", web_app = new { url = "https://example.org" } },
                "getChatMenuButton" => new { type = Writes.ContainsKey("setChatMenuButton") ? "commands" : "default" },
                "getMyDescription" => new { description = ExistingProfile ? "Custom text" : Writes.ContainsKey("setMyDescription") ? TelegramProfileSetupOptions.SuggestedDescription : "" },
                "getMyShortDescription" => new { short_description = ExistingProfile ? "Custom about" : Writes.ContainsKey("setMyShortDescription") ? TelegramProfileSetupOptions.SuggestedAbout : "" },
                "getUserProfilePhotos" => new { total_count = ExistingProfile || UploadedJpeg ? 1 : 0, photos = Array.Empty<object>() },
                _ => true,
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { ok = true, result })),
            };
        }
    }

    private sealed class FakeProfileClient : ITelegramProfileSetupClient
    {
        public List<string> Operations { get; } = [];

        public Exception? Failure { get; init; }

        public string? FailureOperation { get; init; }

        public Task<TelegramSetupOperationStatus> SetMyCommandsAsync(string token, IEnumerable<BotCommand> commands, string? languageCode, CancellationToken cancellationToken)
            => RunAsync("setMyCommands");

        public Task<TelegramSetupOperationStatus> SetChatMenuButtonAsync(string token, long? chatId, MenuButton menuButton, CancellationToken cancellationToken)
            => RunAsync("setChatMenuButton");

        public Task<TelegramSetupOperationStatus> SetMyNameAsync(string token, string name, string? languageCode, CancellationToken cancellationToken)
            => RunAsync("setMyName");

        public Task<TelegramSetupOperationStatus> SetMyDescriptionAsync(string token, string description, bool fillOnly, string? languageCode, CancellationToken cancellationToken)
            => RunAsync("setMyDescription");

        public Task<TelegramSetupOperationStatus> SetMyShortDescriptionAsync(string token, string shortDescription, bool fillOnly, string? languageCode, CancellationToken cancellationToken)
            => RunAsync("setMyShortDescription");

        public Task<TelegramSetupOperationStatus> SetMyProfilePhotoAsync(string token, string? profilePhotoPath, bool fillOnly, CancellationToken cancellationToken)
            => RunAsync("setMyProfilePhoto");

        public Task<TelegramSetupOperationStatus> SetPrivateChatDefaultsAsync(string token, CancellationToken cancellationToken)
            => RunAsync("setMySettings");

        private Task<TelegramSetupOperationStatus> RunAsync(string operation)
        {
            Operations.Add(operation);
            return Failure is not null && (FailureOperation is null || FailureOperation == operation)
                ? Task.FromException<TelegramSetupOperationStatus>(Failure)
                : Task.FromResult(TelegramSetupOperationStatus.Succeeded);
        }
    }
}
