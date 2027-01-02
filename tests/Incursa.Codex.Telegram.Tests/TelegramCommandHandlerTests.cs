using System.Globalization;
using Incursa.OpenAI.Codex;
using Incursa.Codex.Telegram.Configuration;
using Incursa.Codex.Telegram.Models;
using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Services;
using Incursa.Codex.Telegram.Telegram;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Incursa.Codex.Telegram.Tests;

public sealed class TelegramCommandHandlerTests
{
    [Theory]
    [InlineData("/menu")]
    [InlineData("/home")]
    [InlineData("/start")]
    public async Task HomeOffersSetupAndNamedDestinationsWithoutDuplicateFooters(string command)
    {
        using var harness = CommandHandlerHarness.Create();
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", command), harness.Sender, default);
        var home = Assert.Single(harness.Sender.Sent);
        Assert.Contains("First time", home.Text);
        Assert.Equal(["CLI setup", "Bot menu", "New session", "Sessions", "Projects", "Queue", "Settings", "Help"], FlattenButtonLabels(home));
        Assert.Equal(4, home.Buttons!.Count);
        Assert.All(home.Buttons, row => Assert.Equal(2, row.Count));
        Assert.Equal(0, harness.SessionManager.ListCalls);
    }

    [Fact]
    public async Task MenuUpdateRequiresOnePrivateOperatorConfirmationAndHonorsCancellation()
    {
        int syncs = 0;
        using var harness = CommandHandlerHarness.Create(
            botOptions: new TelegramBotOptions { AllowedUserIds = [1234, 4567], RuntimeOperatorUserId = 1234, AllowedChatIds = [-444] },
            menuSync: (_, mode, _) =>
            {
                Assert.Equal(CodexTelegramMode.GeneralPurpose, mode);
                syncs++;
                return Task.FromResult("Commands updated");
            });
        async Task<EditedTelegramMessage> Tap(string data, long user = 1234, long chat = 1234)
        {
            await harness.Handler.HandleCallbackAsync(new(Guid.NewGuid().ToString(), user, chat, chat < 0 ? "supergroup" : "private", data, SourceMessageId: 9), harness.Sender, default);
            return harness.Sender.Edited.Last();
        }

        var settings = await Tap("nav:settings");
        Assert.Contains("Update bot menu", FlattenButtonLabels(settings));
        Assert.DoesNotContain("Update bot menu", FlattenButtonLabels(await Tap("nav:settings", 4567, 4567)));
        Assert.DoesNotContain("Update bot menu", FlattenButtonLabels(await Tap("nav:settings", 1234, -444)));
        Assert.DoesNotContain("Apply menu", FlattenButtonLabels(await Tap("nav:sync", 4567, 4567)));
        var preview = await Tap("nav:sync");
        Assert.Contains("for everyone", preview.Text);
        Assert.Contains("/home", preview.Text);
        Assert.Equal(["Apply menu", "Cancel"], FlattenButtonLabels(preview));
        var apply = preview.Buttons![0][0].CallbackData;
        await Tap(preview.Buttons[0][1].CallbackData);
        await Tap(apply);
        Assert.Equal(0, syncs);
        var second = await Tap("nav:sync");
        apply = second.Buttons![0][0].CallbackData;
        await Tap(apply, 1234, -444);
        await Tap(apply, 4567, 4567);
        Assert.Equal(0, syncs);
        Assert.Equal("Commands updated", (await Tap(apply)).Text);
        await Tap(apply);
        Assert.Equal(1, syncs);
        Assert.Empty(harness.Sender.Sent);
    }

    [Fact]
    public async Task TextInputDirectSendsIdleTextQuietlyAndResetRestoresConfiguredDrafts()
    {
        using var harness = CommandHandlerHarness.Create(inputOptionsOverride: new TelegramInputOptions
        {
            DefaultCaptureMode = TelegramInputCaptureMode.BundleAlways,
        });
        var scope = new TelegramConversationScope(1234, null);
        harness.SessionManager.Sessions.Add(CreateSession("demo", "Demo", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(scope, "demo", default);
        harness.OutputModeState.SetRuntimeMode(TelegramOutputPresentationMode.FinalOnly);
        async Task<EditedTelegramMessage> Tap(string action)
        {
            await harness.Handler.HandleCallbackAsync(new(action, 1234, 1234, "private", action, SourceMessageId: 9), harness.Sender, default);
            return harness.Sender.Edited.Last();
        }

        var settings = await Tap("nav:settings");
        var input = Assert.Single(settings.Buttons!.SelectMany(row => row), button => button.Text == "Text input");
        Assert.Equal("inputmode:show", input.CallbackData);
        Assert.Contains("✓ Draft first", FlattenButtonLabels(await Tap(input.CallbackData)));
        Assert.Contains("✓ Send directly", FlattenButtonLabels(await Tap("inputmode:quick")));
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "short question", SourceMessageId: 10), harness.Sender, default);

        Assert.Equal("short question", Assert.Single(harness.SessionManager.SendRequests));
        Assert.Empty(await harness.InputBundleStore.ListAsync(scope, default));
        Assert.Empty(harness.Sender.Sent);
        Assert.Empty(harness.TurnOutputRelay.RepostRequests);
        Assert.Equal(TelegramOutputPresentationMode.FinalOnly, harness.OutputModeState.CurrentMode);

        Assert.Contains("✓ Draft first", FlattenButtonLabels(await Tap("inputmode:reset")));
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "hold for editing", SourceMessageId: 11), harness.Sender, default);
        Assert.Equal("hold for editing", Assert.Single(await harness.InputBundleStore.ListAsync(scope, default)).CombinedText);
        Assert.Single(harness.SessionManager.SendRequests);
        Assert.Equal(TelegramOutputPresentationMode.FinalOnly, harness.OutputModeState.CurrentMode);
    }

    [Fact]
    public async Task TextInputDirectPreservesAnOpenDraftAfterSwitchingFromDraftFirst()
    {
        using var harness = CommandHandlerHarness.Create(inputOptionsOverride: new TelegramInputOptions
        {
            DefaultCaptureMode = TelegramInputCaptureMode.BundleWhenActiveOrMedia,
        });
        var scope = new TelegramConversationScope(1234, null);
        harness.SessionManager.Sessions.Add(CreateSession("demo", "Demo", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(scope, "demo", default);
        await harness.Handler.HandleCallbackAsync(new("draft", 1234, 1234, "private", "inputmode:draft", SourceMessageId: 9), harness.Sender, default);
        Assert.Contains("✓ Draft first", FlattenButtonLabels(Assert.Single(harness.Sender.Edited)));
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "first part", SourceMessageId: 10), harness.Sender, default);
        var draft = Assert.Single(await harness.InputBundleStore.ListAsync(scope, default));
        await harness.Handler.HandleCallbackAsync(new("quick", 1234, 1234, "private", "inputmode:quick", SourceMessageId: 9), harness.Sender, default);
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "second part", SourceMessageId: 11), harness.Sender, default);

        var updated = Assert.Single(await harness.InputBundleStore.ListAsync(scope, default));
        Assert.Equal(draft.Id, updated.Id);
        Assert.Equal(["first part", "second part"], updated.TextParts.Select(part => part.Text));
        Assert.Empty(harness.SessionManager.SendRequests);
        Assert.Equal(TelegramOutputPresentationMode.LiveCard, harness.OutputModeState.CurrentMode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TextInputDirectHoldsBusyTextAndIdleMediaInDrafts(bool busy)
    {
        using var harness = CommandHandlerHarness.Create(inputOptionsOverride: new TelegramInputOptions());
        var scope = new TelegramConversationScope(1234, null);
        harness.SessionManager.Sessions.Add(CreateSession("demo", "Demo", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(scope, "demo", default);
        await harness.Handler.HandleCallbackAsync(new("quick", 1234, 1234, "private", "inputmode:quick", SourceMessageId: 9), harness.Sender, default);
        IReadOnlyList<TelegramAttachmentDescriptor>? files = null;
        if (busy)
        {
            harness.TurnCoordinator.ActiveThreadIds.Add("demo");
        }
        else
        {
            string path = Path.Combine(harness.Temp.Path, "sample.png");
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            files = [new(path, "sample.png", "image/png", IsImage: true)];
        }

        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "follow up", Attachments: files, SourceMessageId: 10), harness.Sender, default);
        var draft = Assert.Single(await harness.InputBundleStore.ListAsync(scope, default));
        Assert.Equal(TelegramInputBundleStatus.Capturing, draft.Status);
        Assert.Equal("follow up", draft.CombinedText);
        Assert.Equal(busy ? 0 : 1, draft.Attachments.Count);
        Assert.Empty(harness.SessionManager.SendRequests);
        Assert.Empty(await harness.StateStore.ListQueuedPromptsAsync(1234, scope, default));
    }

    [Theory]
    [InlineData(1234, -444, "supergroup")]
    [InlineData(4567, 4567, "private")]
    public async Task TextInputPreferencesStayInThePrivateOperatorConversation(long user, long chat, string type)
    {
        using var harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234, 4567],
            RuntimeOperatorUserId = 1234,
            AllowedChatIds = [-444],
        }, inputOptionsOverride: new TelegramInputOptions());
        var other = new TelegramConversationScope(chat, null);
        harness.SessionManager.Sessions.Add(CreateSession("other", "Other", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(other, "other", default);
        await harness.Handler.HandleCallbackAsync(new("settings", user, chat, type, "nav:settings", SourceMessageId: 9), harness.Sender, default);
        Assert.DoesNotContain("Text input", FlattenButtonLabels(Assert.Single(harness.Sender.Edited)));

        await harness.Handler.HandleCallbackAsync(new("opt-in", 1234, 1234, "private", "inputmode:quick", SourceMessageId: 20), harness.Sender, default);
        await harness.Handler.HandleCallbackAsync(new("forged", user, chat, type, "inputmode:quick", SourceMessageId: 9), harness.Sender, default);
        Assert.Contains("Only the operator", harness.Sender.Edited.Last().Text);
        Assert.Empty(FlattenButtonLabels(harness.Sender.Edited.Last()));
        await harness.Handler.HandleMessageAsync(new(user, chat, type, "other chat", SourceMessageId: 10), harness.Sender, default);
        Assert.Equal("other chat", Assert.Single(await harness.InputBundleStore.ListAsync(other, default)).CombinedText);
        Assert.Empty(harness.SessionManager.SendRequests);

        await harness.Handler.HandleCallbackAsync(new("reset", user, chat, type, "inputmode:reset", SourceMessageId: 9), harness.Sender, default);
        Assert.Contains("Only the operator", harness.Sender.Edited.Last().Text);
        await harness.Handler.HandleCallbackAsync(new("topic", 1234, 1234, "private", "inputmode:show", MessageThreadId: 55, SourceMessageId: 21), harness.Sender, default);
        Assert.Contains("✓ Draft first", FlattenButtonLabels(harness.Sender.Edited.Last()));
        await harness.Handler.HandleCallbackAsync(new("show", 1234, 1234, "private", "inputmode:show", SourceMessageId: 20), harness.Sender, default);
        Assert.Contains("✓ Send directly", FlattenButtonLabels(harness.Sender.Edited.Last()));
        Assert.Equal(TelegramOutputPresentationMode.LiveCard, harness.OutputModeState.CurrentMode);
    }

    [Fact]
    public async Task SharedReplyStyleCannotBeChangedOutsidePrivateOperatorChat()
    {
        using var harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234, 4567],
            RuntimeOperatorUserId = 1234,
            AllowedChatIds = [-444],
        });
        await harness.Handler.HandleMessageAsync(new(4567, 4567, "private", "/output mode final"), harness.Sender, default);
        await harness.Handler.HandleCallbackAsync(new("live", 1234, -444, "supergroup", "outmode:verbose"), harness.Sender, default);
        Assert.Equal(TelegramOutputPresentationMode.LiveCard, harness.OutputModeState.CurrentMode);
        Assert.Equal(2, harness.Sender.Sent.Count);
        Assert.All(harness.Sender.Sent, item => Assert.Contains("Only the operator", item.Text));
    }

    [Fact]
    public async Task LiveShortcutTargetsOnlyCurrentPrivateWorkWithoutChangingReplyMode()
    {
        using var harness = CommandHandlerHarness.Create(new TelegramBotOptions { AllowedUserIds = [1234], AllowedChatIds = [-333] });
        var scope = new TelegramConversationScope(1234, null);
        await harness.StateStore.SetActiveSessionIdAsync(scope, "selected", default);
        await harness.StateStore.SetActiveSessionIdAsync(new(-333, null), "selected", default);
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "/live"), harness.Sender, default);
        Assert.Contains("Nothing is running", harness.Sender.Sent.Last().Text);
        harness.TurnCoordinator.ActiveThreadIds.Add("selected");
        await harness.Handler.HandleMessageAsync(new(1234, -333, "supergroup", "/live"), harness.Sender, default);
        Assert.Empty(harness.TurnOutputRelay.Moves);
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "/live"), harness.Sender, default);
        Assert.Equal(("selected", "turn-1", scope), Assert.Single(harness.TurnOutputRelay.Moves));
        harness.OutputModeState.SetRuntimeMode(TelegramOutputPresentationMode.FinalOnly);
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "/live"), harness.Sender, default);
        Assert.Single(harness.TurnOutputRelay.Moves);
        Assert.Contains("Final only", harness.Sender.Sent.Last().Text);
        Assert.Equal(TelegramOutputPresentationMode.FinalOnly, harness.OutputModeState.CurrentMode);
    }

    [Fact]
    public async Task LiveCardOpensControlsAndUpdatesWithoutOverwritingProgress()
    {
        using var harness = CommandHandlerHarness.Create();
        var id = Guid.NewGuid().ToString();
        harness.SessionManager.Sessions.Add(CreateSession(id, "Mobile demo", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(new(1234, null), id, default);
        harness.TurnCoordinator.ActiveThreadIds.Add(id);
        foreach (string action in new[] { "controls", "updates" })
        {
            await harness.Handler.HandleCallbackAsync(new(action, 1234, 1234, "private", $"{action}:{id}", SourceMessageId: 77), harness.Sender, default);
        }
        Assert.Empty(harness.Sender.Edited);
        Assert.Equal(2, harness.Sender.Sent.Count);
        var panel = harness.Sender.Sent[0];
        Assert.Equal(["Steer", "Queue next", "Interrupt and pause queue", "History", "Queue", "Live here", "More", "Refresh", "Home"], FlattenButtonLabels(panel));
        Assert.True(panel.Buttons!.Count <= 4);
        Assert.True(panel.Text.Length < 200);
        await harness.Handler.HandleCallbackAsync(new("more", 1234, 1234, "private", $"more:{id}", SourceMessageId: 81), harness.Sender, default);
        var options = Assert.Single(harness.Sender.Edited);
        Assert.Equal(81, options.MessageId);
        Assert.Contains("Restore live card", FlattenButtonLabels(options));
        Assert.Contains("Stop session", FlattenButtonLabels(options));
        Assert.All(panel.Buttons.Concat(options.Buttons!).SelectMany(row => row), button => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(button.CallbackData), 1, 64));
    }

    [Fact]
    public async Task PagedPickersKeepSelectionAndOmitLocalPaths()
    {
        using var harness = CommandHandlerHarness.Create();
        var scope = new TelegramConversationScope(1234, null);
        for (int i = 0; i < 7; i++)
        {
            harness.SessionManager.Sessions.Add(CreateSession($"s{i}", $"Choice {i}", harness.Temp.Path));
            await harness.StateStore.TrackSessionAsync($"s{i}", default);
            harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
            {
                WorkingDirectory = harness.Temp.CreateDirectory($"work-{i}"),
                AddedAt = DateTimeOffset.UtcNow,
            });
        }
        await harness.StateStore.SetActiveSessionIdAsync(scope, "s0", default);
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "/sessions"), harness.Sender, default);
        var first = Assert.Single(harness.Sender.Sent);
        Assert.StartsWith("✓ Choice 0", first.Buttons![0][0].Text);
        Assert.Equal(5, first.Buttons.SelectMany(row => row).Count(button => button.CallbackData.StartsWith("use:", StringComparison.Ordinal)));
        foreach (string page in new[] { "browse:managed|8|1", "browse:projects|1" })
        {
            await harness.Handler.HandleCallbackAsync(new("page", 1234, 1234, "private", page, SourceMessageId: 42), harness.Sender, default);
            var view = harness.Sender.Edited.Last();
            Assert.Contains("6–7 of 7", view.Text);
            Assert.DoesNotContain(harness.Temp.Path, view.Text);
            Assert.Contains("Previous", FlattenButtonLabels(view));
            Assert.DoesNotContain("Next", FlattenButtonLabels(view));
        }
        Assert.Equal("s0", await harness.StateStore.GetActiveSessionIdAsync(scope, default));
    }

    [Fact]
    public async Task ReplyDraftShowsOnlyNewTextButKeepsContextForTheSession()
    {
        using var harness = CommandHandlerHarness.Create(inputOptionsOverride: new TelegramInputOptions());
        var scope = new TelegramConversationScope(1234, null);
        harness.SessionManager.Sessions.Add(CreateSession("demo", "Demo", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(scope, "demo", default);
        TelegramReplyContext reply = new(7, TelegramMessageAuthor.Bot, "Previous example", []);
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "Continue here", SourceMessageId: 10, ReplyContext: reply), harness.Sender, default);
        var draft = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Continue here", draft.Text);
        Assert.DoesNotContain("Previous example", draft.Text);
        Assert.DoesNotContain("Telegram reply context", draft.Text);
        Assert.Contains("Previous example", Assert.Single(await harness.InputBundleStore.ListAsync(scope, default)).CombinedText);
        string cancel = draft.Buttons!.SelectMany(row => row).Single(item => item.Text == "Cancel").CallbackData;
        await harness.Handler.HandleCallbackAsync(new("cancel", 1234, 1234, "private", cancel, SourceMessageId: 1), harness.Sender, default);
        Assert.Equal("Draft cancelled", harness.Sender.Edited.Last().Text);
        Assert.Empty(FlattenButtonLabels(harness.Sender.Edited.Last()));
    }

    [Fact]
    public void FallbackUsageIsTimestampedAndNeverCrossesAReset()
    {
        var now = DateTimeOffset.UtcNow;
        var sample = new CodexAccountUsageVm(now, [new("codex", null, null, null, new(14, now.AddMinutes(3), 300), null)]);
        var text = TelegramCodexBotCommandHandler.RecentUsageSummary(sample, now.AddMinutes(1));
        Assert.Contains("86%", text);
        Assert.Contains("sampled", text);
        Assert.Null(TelegramCodexBotCommandHandler.RecentUsageSummary(sample, now.AddMinutes(3)));
        Assert.Null(TelegramCodexBotCommandHandler.RecentUsageSummary(sample with { RetrievedAtUtc = now.AddMinutes(-6) }, now));
    }

    [Fact]
    public async Task BackToSelectedPanelAvoidsListingAllSessions()
    {
        using var harness = CommandHandlerHarness.Create();
        string id = Guid.NewGuid().ToString();
        harness.SessionManager.Sessions.Add(CreateSession(id, "Selected", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(new(1234, null), id, default);
        await harness.Handler.HandleCallbackAsync(new("back", 1234, 1234, "private", $"status:{id}", SourceMessageId: 9), harness.Sender, default);
        Assert.Contains("Selected", Assert.Single(harness.Sender.Edited).Text);
        Assert.Equal(0, harness.SessionManager.ListCalls);
    }

    [Fact]
    public async Task PanelLinksSessionSettingsAndReopensUncertainSendsWithoutAutomaticRetry()
    {
        using var harness = CommandHandlerHarness.Create();
        var scope = new TelegramConversationScope(1234, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(scope, "thread-1", default);
        var prompt = CreateQueuedPrompt("aaaaaaaabbbb", 1234, scope, "draft");
        await harness.StateStore.EnqueueQueuedPromptAsync(prompt, default);
        var claim = await harness.StateStore.ClaimPromptAsync(prompt.Id, 1234, scope, default);
        await harness.StateStore.FinishPromptAsync(claim!, DispatchOutcome.Unknown);
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "/panel"), harness.Sender, default);
        var panel = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Queue paused", panel.Text);
        Assert.Contains("thinking", panel.Text);
        Assert.True(panel.Buttons!.Count <= 4);
        var actions = panel.Buttons!.SelectMany(row => row).Select(button => button.CallbackData).ToArray();
        Assert.Contains("more:thread-1", actions);
        Assert.DoesNotContain("review:thread-1", actions);
        Assert.Contains("model:thread-1", actions);
        async Task Tap(string action) => await harness.Handler.HandleCallbackAsync(
            new(Guid.NewGuid().ToString(), 1234, 1234, "private", action, SourceMessageId: 1), harness.Sender, default);
        await Tap("more:thread-1");
        var more = harness.Sender.Edited.Last().Buttons!.SelectMany(row => row).Select(button => button.CallbackData).ToArray();
        Assert.Contains("thinking:thread-1", more);
        Assert.Contains("review:thread-1", more);
        Assert.Contains("nav:usage", more);
        await Tap("panel:queue");
        await Tap(harness.Sender.Edited.Last().Buttons![0][0].CallbackData);
        string retry = harness.Sender.Edited.Last().Buttons![1][0].CallbackData;
        Assert.NotNull((await harness.StateStore.TryGetQueuedPromptAsync(prompt.Id, default))?.DispatchId);
        await Tap(retry);
        Assert.Null(Assert.Single(await harness.StateStore.ListQueuedPromptsAsync(1234, scope, default)).DispatchId);
        await Tap(retry);
        Assert.Contains("expired", harness.Sender.Edited.Last().Text);
    }

    [Fact]
    public async Task InterruptPausesOnlyThePrivateQueueAndPreservesWork()
    {
        using var harness = CommandHandlerHarness.Create();
        var scope = new TelegramConversationScope(1234, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(scope, "thread-1", default);
        harness.TurnCoordinator.ActiveThreadIds.Add("thread-1");
        await harness.StateStore.EnqueueQueuedPromptAsync(CreateQueuedPrompt("queued", 1234, scope, "draft"), default);
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "/panel"), harness.Sender, default);
        var interrupt = harness.Sender.Sent.Last().Buttons!.SelectMany(row => row).Single(button => button.Text.StartsWith("Interrupt", StringComparison.Ordinal));
        await harness.Handler.HandleCallbackAsync(new("interrupt", 1234, 1234, "private", interrupt.CallbackData, SourceMessageId: 8), harness.Sender, default);
        Assert.Empty(harness.SessionManager.StopRequests);
        Assert.Equal(("thread-1", "turn-1"), harness.TurnCoordinator.Interrupted);
        Assert.True(await harness.StateStore.IsQueuePausedAsync(scope, default));
        Assert.False(await harness.StateStore.IsQueuePausedAsync(new(5678, null), default));
        Assert.Null(await harness.StateStore.ClaimPromptAsync("queued", 1234, scope, default));
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "/queue resume"), harness.Sender, default);
        Assert.NotNull(await harness.StateStore.ClaimPromptAsync("queued", 1234, scope, default));
    }

    private sealed class Roster(params CodexWorkerSnapshot[] workers) : ICodexCoordinatorWorkerStore
    {
        public Task<bool> UpsertAsync(CodexWorkerSnapshot worker, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<CodexWorkerSnapshot>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<CodexWorkerSnapshot>>(workers);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RosterFiltersRemoteMachinesAndHidesAddresses(bool enabled)
    {
        using var temp = TemporaryDirectory.Create();
        FakeWorkerRegistry registry = new();
        var stale = (await registry.GetSnapshotAsync(default)) with
        {
            WorkerId = "lab",
            IsRemote = true,
            Readiness = "unavailable",
            ControlPlaneUrl = "https://private.invalid",
        };
        using var harness = CommandHandlerHarness.Create(workerRegistry: registry,
            workerStore: new Roster(stale, stale with { WorkerId = "filtered" }),
            codexOptionsOverride: new CodexTelegramOptions
            {
                Workspace = new() { DataRoot = temp.Path, WorkspaceRoots = [temp.Path] },
                Coordinator = new() { Enabled = enabled, AllowedWorkerIds = ["lab"] },
            });
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "/workers"), harness.Sender, default);
        var list = Assert.Single(harness.Sender.Sent);
        Assert.Equal(enabled, list.Text.Contains("lab (remote) · unavailable", StringComparison.Ordinal));
        Assert.DoesNotContain("private.invalid", list.Text);
        Assert.DoesNotContain("filtered", list.Text);
        Assert.DoesNotContain(FlattenButtonLabels(list), label => label.Contains("lab", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkersRequirePrivateOperatorAndOneConfirmationPerChange()
    {
        FakeWorkerRegistry registry = new();
        registry.ActiveTaskIds.Add("running");
        using var harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234, 4444],
            AllowedChatIds = [-20],
            RuntimeOperatorUserId = 1234,
        }, workerRegistry: registry);
        await harness.Handler.HandleMessageAsync(new(1234, -20, "supergroup", "/workers"), harness.Sender, default);
        Assert.DoesNotContain("worker:test", harness.Sender.Sent.Last().Text);
        await harness.Handler.HandleMessageAsync(new(4444, 4444, "private", "/workers"), harness.Sender, default);
        Assert.DoesNotContain("worker:test", harness.Sender.Sent.Last().Text);
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "/workers"), harness.Sender, default);
        var list = harness.Sender.Sent.Last();
        Assert.Contains("1/2", list.Text);
        async Task Tap(string data, long user = 1234) => await harness.Handler.HandleCallbackAsync(
            new(Guid.NewGuid().ToString(), user, user, "private", data, SourceMessageId: 1), harness.Sender, default);
        await Tap(list.Buttons![0][0].CallbackData);
        string confirm = harness.Sender.Edited.Last().Buttons![0][0].CallbackData;
        await Tap(confirm, 4444);
        Assert.False(registry.Draining);
        await Tap(confirm);
        Assert.True(registry.Draining);
        Assert.Contains("running", registry.ActiveTaskIds);
        await Tap("workers:list");
        await Tap(harness.Sender.Edited.Last().Buttons![0][0].CallbackData);
        await Tap(harness.Sender.Edited.Last().Buttons![0][0].CallbackData);
        Assert.False(registry.Draining);
        await Tap(confirm);
        Assert.False(registry.Draining);
    }

    [Fact]
    public async Task OnlyDesignatedOperatorInOwnPrivateChatCanInstall()
    {
        using var temp = TemporaryDirectory.Create();
        var runtime = new RuntimeSetupTests.FakeRuntime();
        var setup = new RuntimeSetup(temp.Path, Path.Combine(temp.Path, "absent.exe"), runtime, runtime);
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234, 4321],
            AllowedChatIds = [-20],
            RuntimeOperatorUserId = 1234,
        }, runtimeSetup: setup);
        const string install = "/runtime install confirm";
        foreach (var message in new TelegramInboundMessage[]
        {
            new(1234, -20, "supergroup", install),
            new(4321, 4321, "private", install),
            new(1234, 4321, "private", install),
            new(9001, 9001, "private", install),
            new(1234, 1234, "private", install + " extra"),
        })
        {
            await harness.Handler.HandleMessageAsync(message, harness.Sender, default);
        }

        Assert.Equal(0, runtime.Downloads);
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", install), harness.Sender, default);
        Assert.Equal(1, runtime.Downloads);
        Assert.Contains("login confirm", harness.Sender.Sent.Last().Text);
    }

    [Fact]
    public async Task HandleMessageAsync_DuplicateCommandDoesNotCreateAnotherCodexSend()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        TelegramConversationScope conversation = new(5555, null);
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);
        TelegramInboundMessage message = new(
            1234,
            conversation.ChatId,
            "private",
            "send this once",
            CommandId: "command:stable-test");

        await harness.Handler.HandleMessageAsync(message, harness.Sender, CancellationToken.None);
        await harness.Handler.HandleMessageAsync(message, harness.Sender, CancellationToken.None);

        Assert.Single(harness.SessionManager.SendRequests);
        CodexSupervisionTaskSnapshot task = Assert.Single(await harness.SupervisionLedger.ListTasksAsync(1234, CancellationToken.None));
        Assert.Equal("thread-1", task.CodexThreadId);
        Assert.Equal(CodexSupervisionRunState.Running, task.LatestRun!.State);
        Assert.Equal("command:stable-test", task.LatestRun.CommandId);
    }

    [Fact]
    public async Task HandleMessageAsync_HandoffReportsDurableTaskAndProvenance()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        TelegramConversationScope conversation = new(5555, null);
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "send this", CommandId: "command:handoff-test"),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/handoff"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage handoff = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Codex handoff", handoff.Text);
        Assert.Contains("Task: task:", handoff.Text);
        Assert.Contains("Run state: Running", handoff.Text);
        Assert.Contains("Codex thread: thread-1", handoff.Text);
        Assert.Contains("Command: command:handoff-test", handoff.Text);
        Assert.Contains("bounded context handoff", handoff.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_TaskCreatesOwnedWorkspaceAndStatusResolvesIt()
    {
        using TemporaryDirectory workspaceTemp = TemporaryDirectory.Create();
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            taskWorkspaceManager: new FakeCodexTaskWorkspaceManager(workspaceTemp.CreateDirectory("worktrees")));
        string projectPath = harness.Temp.CreateDirectory("repo");
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z", CultureInfo.InvariantCulture),
        });
        TelegramConversationScope conversation = new(5555, null);
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/task new Fix login | main"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage created = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Task workspace created", created.Text);
        Assert.Contains("Branch: codex/task/", created.Text);
        Assert.Contains("Development port:", created.Text);
        Assert.Contains("Database namespace:", created.Text);
        CreateCodexSessionRequest sessionRequest = Assert.Single(harness.SessionManager.CreateRequests);
        Assert.Equal("Fix login", sessionRequest.Name);
        Assert.NotEqual(projectPath, sessionRequest.WorkingDirectory);
        Assert.Contains("worktrees", sessionRequest.WorkingDirectory, StringComparison.Ordinal);

        CodexSupervisionTaskSnapshot task = Assert.Single(await harness.SupervisionLedger.ListTasksAsync(1234, CancellationToken.None));
        Assert.Equal(sessionRequest.WorkingDirectory, harness.TaskWorkspaceManager!.Records.Single().WorktreePath);
        Assert.Equal("thread-1", task.CodexThreadId);

        harness.Sender.Sent.Clear();
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/task status"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage status = Assert.Single(harness.Sender.Sent);
        Assert.Contains($"Task: {task.TaskId}", status.Text);
        Assert.Contains("Workspace state: Provisioned", status.Text);
        Assert.Contains("Worktree:", status.Text);

        harness.Sender.Sent.Clear();
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", $"/task release {task.TaskId} confirm"),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains("Workspace state: Released", Assert.Single(harness.Sender.Sent).Text);
        Assert.Null(await harness.StateStore.GetActiveSessionIdAsync(conversation, CancellationToken.None));
    }

    [Fact]
    public async Task HandleMessageAsync_TaskReleaseRequiresStoppedSession()
    {
        using TemporaryDirectory workspaceTemp = TemporaryDirectory.Create();
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            taskWorkspaceManager: new FakeCodexTaskWorkspaceManager(workspaceTemp.CreateDirectory("worktrees")));
        string projectPath = harness.Temp.CreateDirectory("repo");
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z", CultureInfo.InvariantCulture),
        });
        TelegramConversationScope conversation = new(5555, null);
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/task new Running task"),
            harness.Sender,
            CancellationToken.None);

        CodexSupervisionTaskSnapshot task = Assert.Single(await harness.SupervisionLedger.ListTasksAsync(1234, CancellationToken.None));
        int sessionIndex = harness.SessionManager.Sessions.FindIndex(session => session.Id == task.CodexThreadId);
        harness.SessionManager.Sessions[sessionIndex] = harness.SessionManager.Sessions[sessionIndex] with { Status = CodexSessionStatus.Running };
        harness.Sender.Sent.Clear();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", $"/task discard {task.TaskId} confirm"),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains("Stop the task session first", Assert.Single(harness.Sender.Sent).Text);
        Assert.Equal(CodexTaskWorkspaceState.Provisioned, harness.TaskWorkspaceManager!.Records.Single().State);
    }

    [Fact]
    public async Task HandleMessageAsync_PairApprovesOnlyPrivateBrowserSession()
    {
        FakeBrowserPairingStore pairing = new("ABCD2345EFGH");
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(browserPairingStore: pairing);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/pair ABCD2345EFGH"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(1234, pairing.ApprovedUserId);
        Assert.Contains("Browser pairing approved", Assert.Single(harness.Sender.Sent).Text);

        harness.Sender.Sent.Clear();
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, -1005555, "supergroup", "/pair ABCD2345EFGH"),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains("private chat", Assert.Single(harness.Sender.Sent).Text);
        Assert.Equal(1, pairing.ApprovalCount);
    }

    [Fact]
    public async Task HandleMessageAsync_TaskRecipeIsSnapshottedAndAppliedToSessionContext()
    {
        CodexTaskRecipeSnapshot recipe = new(
            "review-branch",
            "7",
            "Review branch",
            "Review the branch and report evidence.",
            "base policy",
            "developer policy",
            "model-x",
            "high",
            ["Findings"],
            ["task-workspaces"]);
        using TemporaryDirectory workspaceTemp = TemporaryDirectory.Create();
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            taskWorkspaceManager: new FakeCodexTaskWorkspaceManager(workspaceTemp.CreateDirectory("worktrees")),
            recipeCatalog: new FakeRecipeCatalog(recipe));
        string projectPath = harness.Temp.CreateDirectory("repo");
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z", CultureInfo.InvariantCulture),
        });
        TelegramConversationScope conversation = new(5555, null);
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/task new Review | main | review-branch"),
            harness.Sender,
            CancellationToken.None);

        CreateCodexSessionRequest sessionRequest = Assert.Single(harness.SessionManager.CreateRequests);
        Assert.Equal(recipe, sessionRequest.Recipe);
        CodexSupervisionTaskSnapshot task = Assert.Single(await harness.SupervisionLedger.ListTasksAsync(1234, CancellationToken.None));
        Assert.Equal("review-branch", task.RecipeId);
        Assert.Equal("7", task.RecipeVersion);
    }

    [Fact]
    public async Task HandleMessageAsync_TaskCreationFailsClosedWhenWorkerIsDraining()
    {
        using TemporaryDirectory workspaceTemp = TemporaryDirectory.Create();
        FakeWorkerRegistry worker = new() { Draining = true };
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            taskWorkspaceManager: new FakeCodexTaskWorkspaceManager(workspaceTemp.CreateDirectory("worktrees")),
            workerRegistry: worker);
        string projectPath = harness.Temp.CreateDirectory("repo");
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.UtcNow,
        });
        TelegramConversationScope conversation = new(5555, null);
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/task new Blocked task"),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains("capacity", Assert.Single(harness.Sender.Sent).Text, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(harness.SessionManager.CreateRequests);
        Assert.Empty(harness.TaskWorkspaceManager!.Records);
        Assert.Empty(worker.ActiveTaskIds);
    }

    [Fact]
    public async Task HandleMessageAsync_IgnoresUnauthorizedNonWhoamiMessages()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
        });

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(9999, 5555, "private", "/sessions"),
            harness.Sender,
            CancellationToken.None);

        Assert.Empty(harness.Sender.Sent);
        Assert.Empty(harness.Sender.Edited);
    }

    [Fact]
    public async Task HandleMessageAsync_AllowsUnauthorizedWhoamiMessages()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
        });

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(9999, 5555, "private", "/whoami"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Telegram user ID: 9999", sent.Text);
        Assert.Contains("Chat ID: 5555", sent.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_AllowsUnauthorizedSharedChatWhoamiMessages()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [],
        });

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(9999, -1005555, "supergroup", "/whoami@codex_bot"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Telegram user ID: 9999", sent.Text);
        Assert.Contains("Chat ID: -1005555", sent.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_SessionsListUsesNamedSelectionButtons()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "First session", harness.Temp.Path));
        harness.SessionManager.Sessions.Add(CreateSession("thread-2", "Second session", harness.Temp.Path));
        await harness.StateStore.TrackSessionAsync("thread-1", CancellationToken.None);
        await harness.StateStore.TrackSessionAsync("thread-2", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/sessions"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.StartsWith("First session ·", sent.Buttons![0][0].Text);
        Assert.StartsWith("Second session ·", sent.Buttons[1][0].Text);
        Assert.Equal(["use:thread-1", "use:thread-2", "browse:history|20|0", "new:_", "nav:home"], sent.Buttons.SelectMany(row => row).Select(button => button.CallbackData));
        Assert.DoesNotContain(FlattenButtonLabels(sent), label => IsSessionControlLabel(label));
    }

    [Fact]
    public async Task HandleMessageAsync_ExplainsGroupCommandsWhenChatIsNotTrusted()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [],
        });

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, -1005555, "supergroup", "/sessions"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("not trusted", sent.Text);
        Assert.Contains("/trust", sent.Text);
        Assert.Empty(harness.Sender.Edited);
    }

    [Fact]
    public async Task HandleMessageAsync_TrustAllowsGroupCommandsWithoutConfiguredChatAllowlist()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [],
        });

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, -1005555, "supergroup", "/trust"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage trustReply = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Trusted this chat", trustReply.Text);
        Assert.True(await harness.StateStore.IsChatTrustedAsync(-1005555, CancellationToken.None));

        harness.Sender.Sent.Clear();
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, -1005555, "supergroup", "/sessions"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sessionsReply = Assert.Single(harness.Sender.Sent);
        Assert.Contains("No sessions here yet.", sessionsReply.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_AllowsGroupCommandsWhenUserAndChatAreAllowed()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [-1005555],
        });

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, -1005555, "supergroup", "/sessions"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("No sessions here yet.", sent.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_RoutesTrustedGroupRootPlainTextToChatRootSession()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [-1005555],
        });
        string projectPath = harness.Temp.CreateDirectory("repo");
        TelegramConversationScope conversation = new(-1005555, null);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, -1005555, "supergroup", "please look at this"),
            harness.Sender,
            CancellationToken.None);

        CreateCodexSessionRequest request = Assert.Single(harness.SessionManager.CreateRequests);
        Assert.StartsWith("repo session ", request.Name, StringComparison.Ordinal);
        Assert.Equal(projectPath, request.WorkingDirectory);
        Assert.Equal("please look at this", Assert.Single(harness.SessionManager.SendRequests));
        Assert.Equal("thread-1", await harness.StateStore.GetActiveSessionIdAsync(conversation, CancellationToken.None));
        Assert.Empty(harness.Sender.Sent);
    }

    [Fact]
    public async Task HandleMessageAsync_RegistersSourceMessageForTurnReaction()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "please inspect this", SourceMessageId: 77),
            harness.Sender,
            CancellationToken.None);

        TelegramTurnReactionTarget? target = harness.TurnReactionRegistry.TryTake("thread-1", "turn-1");
        Assert.NotNull(target);
        Assert.Equal(new TelegramConversationScope(5555, null), target.Conversation);
        Assert.Equal(77, target.MessageId);
    }

    [Fact]
    public async Task HandleMessageAsync_WhenSendFailsReactsToSourceMessage()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.SendExceptions.Enqueue(new InvalidOperationException("send failed"));

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "please inspect this", SourceMessageId: 77),
            harness.Sender,
            CancellationToken.None);

        TelegramMessageReaction reaction = Assert.Single(harness.Sender.Reactions);
        Assert.Equal(TelegramMessageReactionKind.Failed, reaction.Kind);
        Assert.Equal(77, reaction.MessageId);
    }

    [Fact]
    public async Task HandleMessageAsync_RoutesTrustedGroupRootAttachment()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [-1005555],
        });
        string projectPath = harness.Temp.CreateDirectory("repo");
        TelegramConversationScope conversation = new(-1005555, null);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);
        string photoPath = Path.Combine(harness.Temp.Path, "photo.png");
        await File.WriteAllBytesAsync(photoPath, [1, 2, 3]);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(
                1234,
                -1005555,
                "supergroup",
                null,
                Attachments:
                [
                    new TelegramAttachmentDescriptor(
                        photoPath,
                        "photo.png",
                        "image/png",
                        IsImage: true),
                ]),
            harness.Sender,
            CancellationToken.None);

        IReadOnlyList<CodexInputItem> input = Assert.IsAssignableFrom<IReadOnlyList<CodexInputItem>>(Assert.Single(harness.SessionManager.SendRequests));
        CodexLocalImageInput image = Assert.IsType<CodexLocalImageInput>(Assert.Single(input));
        Assert.Equal(photoPath, image.Path);
        Assert.True(File.Exists(photoPath));
        Assert.Empty(harness.Sender.Sent);
    }

    [Fact]
    public async Task HandleMessageAsync_RoutesTrustedGroupRootAudio()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [-1005555],
        });
        string projectPath = harness.Temp.CreateDirectory("repo");
        TelegramConversationScope conversation = new(-1005555, null);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(
                1234,
                -1005555,
                "supergroup",
                null,
                AudioFilePath: "not-created.ogg"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal("transcribed text", Assert.Single(harness.SessionManager.SendRequests));
        Assert.Contains("Transcription complete", Assert.Single(harness.Sender.Edited).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_RoutesTopicAttachmentAndEmojiCaptionToActiveSession()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [-1005555],
        });
        TelegramConversationScope conversation = new(-1005555, 77);
        harness.SessionManager.Sessions.Add(CreateSession("thread-topic", "Topic session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-topic", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(
                1234,
                conversation.ChatId,
                "supergroup",
                "inspect this image 🚀",
                conversation.MessageThreadId,
                Attachments:
                [
                    new TelegramAttachmentDescriptor(
                        Path.Combine(harness.Temp.Path, "photo.png"),
                        "photo.png",
                        "image/png",
                        IsImage: true),
                ]),
            harness.Sender,
            CancellationToken.None);

        IReadOnlyList<CodexInputItem> input = Assert.IsAssignableFrom<IReadOnlyList<CodexInputItem>>(Assert.Single(harness.SessionManager.SendRequests));
        Assert.Collection(
            input,
            item => Assert.Equal("inspect this image 🚀", Assert.IsType<CodexTextInput>(item).Text),
            item => Assert.EndsWith("photo.png", Assert.IsType<CodexLocalImageInput>(item).Path, StringComparison.Ordinal));
        Assert.Empty(harness.Sender.Sent);
    }

    [Fact]
    public async Task HandleMessageAsync_WhenActiveTurnUsesEditableInputBundleAndSteerButton()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleWhenActiveOrMedia,
            });
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path, CodexSessionStatus.Running));
        harness.TurnCoordinator.ActiveThreadIds.Add("thread-1");
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "voice transcript note", SourceMessageId: 10),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage card = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Draft", card.Text);
        Assert.Contains("voice transcript note", card.Text);
        string steerCallback = Assert.Single(card.Buttons!.SelectMany(row => row), button => button.Text == "Steer now").CallbackData;
        string imagePath = Path.Combine(harness.Temp.Path, "screen.png");
        await File.WriteAllBytesAsync(imagePath, [1, 2, 3]);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(
                1234,
                conversation.ChatId,
                "private",
                "extra screenshot context",
                Attachments:
                [
                    new TelegramAttachmentDescriptor(imagePath, "screen.png", "image/png", IsImage: true),
                ],
                SourceMessageId: 11),
            harness.Sender,
            CancellationToken.None);

        EditedTelegramMessage edited = Assert.Single(harness.Sender.Edited);
        Assert.Contains("extra screenshot context", edited.Text);
        Assert.Contains("1 image", edited.Text);
        Assert.Empty(harness.SessionManager.SendRequests);
        steerCallback = Assert.Single(edited.Buttons!.SelectMany(row => row), button => button.Text == "Steer now").CallbackData;

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("bundle-steer", 1234, conversation.ChatId, "private", steerCallback, SourceMessageId: edited.MessageId),
            harness.Sender,
            CancellationToken.None);

        (string sessionId, object inputObject) = Assert.Single(harness.SessionManager.SteerRequests);
        Assert.Equal("thread-1", sessionId);
        IReadOnlyList<CodexInputItem> input = Assert.IsAssignableFrom<IReadOnlyList<CodexInputItem>>(inputObject);
        Assert.Contains(input, item => item is CodexTextInput text && text.Text.Contains("voice transcript note", StringComparison.Ordinal));
        CodexLocalImageInput imageInput = Assert.IsType<CodexLocalImageInput>(Assert.Single(input, item => item is CodexLocalImageInput));
        Assert.Contains("telegram-attachments", imageInput.Path, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(imageInput.Path));
        Assert.False(File.Exists(imagePath));
    }

    [Fact]
    public async Task HandleMessageAsync_DefaultCaptureModeCapturesShortPlainTextBeforeStartingTurn()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions());
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "short prompt", SourceMessageId: 9),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Draft", sent.Text);
        Assert.Contains("short prompt", sent.Text);
        Assert.Empty(harness.SessionManager.SendRequests);

        TelegramInputBundle bundle = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Capturing, bundle.Status);
        Assert.Equal("short prompt", bundle.CombinedText);
    }

    [Fact]
    public async Task HandleMessageAsync_LongPlainTextCapturesBundleBeforeStartingTurn()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.ImmediateText,
            });
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        string firstChunk = new('a', TelegramBotDefaults.MaxTelegramMessageLength + 1);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", firstChunk, SourceMessageId: 10),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Draft", sent.Text);
        Assert.Contains("1 message", sent.Text);
        Assert.Empty(harness.SessionManager.SendRequests);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "second chunk", SourceMessageId: 11),
            harness.Sender,
            CancellationToken.None);

        EditedTelegramMessage edited = Assert.Single(harness.Sender.Edited);
        Assert.Contains("2 messages", edited.Text);
        Assert.Empty(harness.SessionManager.SendRequests);

        TelegramInputBundle bundle = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(2, bundle.TextParts.Count);
        Assert.Equal("second chunk", bundle.TextParts[1].Text);
        Assert.Contains("second chunk", bundle.CombinedText);
    }

    [Fact]
    public async Task HandleMessageAsync_WhenBundleCardEditFailsStoresReplacementMessageId()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleAlways,
            });
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "first", SourceMessageId: 10),
            harness.Sender,
            CancellationToken.None);
        harness.Sender.EditFailures.Enqueue(new InvalidOperationException("message to edit not found"));

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "second", SourceMessageId: 11),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "third", SourceMessageId: 12),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(2, harness.Sender.Sent.Count);
        Assert.Collection(
            harness.Sender.Edited,
            edited => Assert.Equal(1, edited.MessageId),
            edited => Assert.Equal(2, edited.MessageId));
        TelegramInputBundle bundle = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(2, bundle.StatusCardMessageId);
    }

    [Fact]
    public async Task HandleCallbackAsync_BundleClearClearsContentAndLeavesBundleOpen()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleAlways,
            });
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);
        string imagePath = Path.Combine(harness.Temp.Path, "clear.png");
        await File.WriteAllBytesAsync(imagePath, [1, 2, 3]);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(
                1234,
                conversation.ChatId,
                "private",
                "clear me",
                Attachments: [new TelegramAttachmentDescriptor(imagePath, "clear.png", "image/png", IsImage: true)],
                SourceMessageId: 15),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage card = Assert.Single(harness.Sender.Sent);
        string clearCallback = Assert.Single(card.Buttons!.SelectMany(row => row), button => button.Text == "Clear").CallbackData;
        TelegramInputBundle bundleBefore = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        string durablePath = Assert.Single(bundleBefore.Attachments).FilePath;
        Assert.True(File.Exists(durablePath));

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("bundle-clear", 1234, conversation.ChatId, "private", clearCallback, SourceMessageId: 1),
            harness.Sender,
            CancellationToken.None);

        TelegramInputBundle bundleAfter = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Capturing, bundleAfter.Status);
        Assert.Empty(bundleAfter.TextParts);
        Assert.Empty(bundleAfter.Attachments);
        Assert.False(File.Exists(durablePath));
        EditedTelegramMessage edited = Assert.Single(harness.Sender.Edited);
        Assert.Contains("Add a message or file.", edited.Text);
        Assert.DoesNotContain("Attachments:", edited.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_QueuedAttachmentIsCopiedToDurableStateDirectory()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path, CodexSessionStatus.Running));
        harness.TurnCoordinator.ActiveThreadIds.Add("thread-1");
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);
        string sourcePath = Path.Combine(harness.Temp.Path, "queued.png");
        await File.WriteAllBytesAsync(sourcePath, [1, 2, 3]);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(
                1234,
                conversation.ChatId,
                "private",
                "/send queued attachment",
                Attachments: [new TelegramAttachmentDescriptor(sourcePath, "queued.png", "image/png", IsImage: true)],
                SourceMessageId: 21),
            harness.Sender,
            CancellationToken.None);

        TelegramQueuedPrompt prompt = Assert.Single(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        TelegramAttachmentDescriptor attachment = Assert.Single(prompt.Attachments!);
        Assert.Contains("telegram-attachments", attachment.FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(attachment.FilePath));
        Assert.False(File.Exists(sourcePath));
    }

    [Fact]
    public async Task HandleMessageAsync_BundleAlwaysCapturesVoiceTranscriptWithoutImmediateSend()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleAlways,
            });
        harness.AudioTranscription.Transcript = "transcribed bundle text";

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(
                1234,
                5555,
                "private",
                null,
                AudioFilePath: "not-created.ogg",
                SourceMessageId: 20),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage card = Assert.Single(harness.Sender.Sent, sent => sent.Text.Contains("Draft", StringComparison.Ordinal));
        Assert.Contains("Draft", card.Text);
        Assert.Contains("transcribed bundle text", card.Text);
        Assert.Equal(
            ["Send now", "Add more", "Clear", "Cancel"],
            card.Buttons!.SelectMany(row => row.Select(button => button.Text)).ToArray());
        Assert.Empty(harness.SessionManager.SendRequests);
    }

    [Fact]
    public async Task HandleCallbackAsync_BundleSendTransitionsLiveCardToButtonlessTerminalState()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleAlways,
            });
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "send this bundle", SourceMessageId: 30),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage card = Assert.Single(harness.Sender.Sent);
        string sendCallback = Assert.Single(card.Buttons!.SelectMany(row => row), button => button.Text == "Send now").CallbackData;

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("bundle-send", 1234, conversation.ChatId, "private", sendCallback, SourceMessageId: 1),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains(harness.Sender.Edited, edited =>
            edited.Text == "Sending…"
            && edited.Buttons is not null
            && edited.Buttons.Count == 0);
        Assert.Contains(harness.Sender.Edited, edited =>
            edited.Text == "Sent to Codex"
            && edited.Buttons is not null
            && edited.Buttons.Count == 0);
        Assert.Equal("send this bundle", Assert.Single(harness.SessionManager.SendRequests));
    }

    [Fact]
    public async Task ProcessDueInputBundleAsync_IdleVoiceBundleAutoSendsAfterInactivity()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleWhenActiveOrMedia,
                AutoDispatchAfterSeconds = 5,
            });
        TelegramConversationScope conversation = new(5555, null);
        string projectPath = harness.Temp.CreateDirectory("repo");
        string audioPath = Path.Combine(harness.Temp.Path, "voice.ogg");
        await File.WriteAllBytesAsync(audioPath, [1, 2, 3]);
        harness.AudioTranscription.Transcript = "auto send transcript";
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", null, AudioFilePath: audioPath, SourceMessageId: 79),
            harness.Sender,
            CancellationToken.None);

        TelegramInputBundle bundle = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Capturing, bundle.Status);
        Assert.Empty(harness.SessionManager.SendRequests);
        await MarkBundleIdleAsync(harness, bundle, secondsAgo: 10);

        Assert.True(await harness.Handler.ProcessDueInputBundleAsync(harness.Sender, CancellationToken.None));

        Assert.Equal("auto send transcript", Assert.Single(harness.SessionManager.SendRequests));
        Assert.Equal(79, harness.TurnReactionRegistry.TryTake("thread-1", "turn-1")?.MessageId);
        TelegramInputBundle completed = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Sent, completed.Status);
        Assert.Contains(harness.Sender.Edited, edited =>
            edited.Text.Equals("Sent to Codex", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProcessDueInputBundleAsync_MissingRolloutReplacesSessionAndRetries()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleAlways,
                AutoDispatchAfterSeconds = 5,
            });
        TelegramConversationScope conversation = new(5555, null);
        string projectPath = harness.Temp.CreateDirectory("repo");
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        harness.SessionManager.Sessions.Add(CreateSession("thread-stale", "Stale session", projectPath));
        harness.SessionManager.SendExceptions.Enqueue(new InvalidOperationException("no rollout found for thread id thread-stale"));
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-stale", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "retry after rollout loss"),
            harness.Sender,
            CancellationToken.None);

        TelegramInputBundle bundle = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        await MarkBundleIdleAsync(harness, bundle, secondsAgo: 10);

        Assert.True(await harness.Handler.ProcessDueInputBundleAsync(harness.Sender, CancellationToken.None));

        Assert.Equal("thread-1", await harness.StateStore.GetActiveSessionIdAsync(conversation, CancellationToken.None));
        Assert.Equal(projectPath, Assert.Single(harness.SessionManager.CreateRequests).WorkingDirectory);
        Assert.Equal(["thread-1"], harness.SessionManager.SendSessionIds);
        Assert.Equal("retry after rollout loss", Assert.Single(harness.SessionManager.SendRequests));
        TelegramInputBundle completed = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Sent, completed.Status);
        Assert.Contains(harness.Sender.Sent, sent => sent.Text.Contains("could not be resumed", StringComparison.Ordinal));
        Assert.Contains(harness.Sender.Edited, edited => edited.Text.Equals("Sent to Codex", StringComparison.Ordinal));

        IReadOnlyList<CodexSupervisionRecoverySnapshot> recoveries =
            await harness.SupervisionLedger.ListRecoveryActionsAsync(1234, CancellationToken.None);
        Assert.Equal(2, recoveries.Count);
        Assert.All(recoveries, recovery => Assert.Equal("replace_unreadable_thread", recovery.ActionKind));
        Assert.Contains(recoveries, recovery => recovery.State == CodexSupervisionRecoveryState.Requested);
        Assert.Contains(recoveries, recovery => recovery.State == CodexSupervisionRecoveryState.Applied);
    }

    [Fact]
    public async Task ProcessDueInputBundleAsync_ActiveTurnAutoQueuesAfterInactivity()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleWhenActiveOrMedia,
                AutoDispatchAfterSeconds = 5,
            });
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path, CodexSessionStatus.Running));
        harness.TurnCoordinator.ActiveThreadIds.Add("thread-1");
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "queue after idle", SourceMessageId: 24),
            harness.Sender,
            CancellationToken.None);

        TelegramInputBundle bundle = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        await MarkBundleIdleAsync(harness, bundle, secondsAgo: 10);

        Assert.True(await harness.Handler.ProcessDueInputBundleAsync(harness.Sender, CancellationToken.None));

        TelegramQueuedPrompt prompt = Assert.Single(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        Assert.Equal("queue after idle", prompt.Text);
        Assert.Empty(harness.SessionManager.SendRequests);
        Assert.Empty(harness.SessionManager.SteerRequests);
        TelegramInputBundle completed = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Queued, completed.Status);
    }

    [Fact]
    public async Task HandleCallbackAsync_WhenBundleSteerFails_KeepsBundleOpenForRetry()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleWhenActiveOrMedia,
            });
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path, CodexSessionStatus.Running));
        harness.TurnCoordinator.ActiveThreadIds.Add("thread-1");
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "retry this bundle", SourceMessageId: 25),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage card = Assert.Single(harness.Sender.Sent);
        string steerCallback = Assert.Single(card.Buttons!.SelectMany(row => row), button => button.Text == "Steer now").CallbackData;
        harness.SessionManager.SteerExceptions.Enqueue(new InvalidOperationException("steer failed"));

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("bundle-steer-fail", 1234, conversation.ChatId, "private", steerCallback, SourceMessageId: 1),
            harness.Sender,
            CancellationToken.None);

        Assert.Empty(harness.SessionManager.SteerRequests);
        Assert.Contains(harness.Sender.Edited, edited => edited.Text.Contains("could not be steered", StringComparison.Ordinal));
        steerCallback = harness.Sender.Edited[^1]
            .Buttons!
            .SelectMany(row => row)
            .Single(button => button.Text == "Steer now")
            .CallbackData;

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("bundle-steer-retry", 1234, conversation.ChatId, "private", steerCallback, SourceMessageId: 1),
            harness.Sender,
            CancellationToken.None);

        (string sessionId, object input) = Assert.Single(harness.SessionManager.SteerRequests);
        Assert.Equal("thread-1", sessionId);
        Assert.Contains(
            Assert.IsAssignableFrom<IReadOnlyList<CodexInputItem>>(input),
            item => item is CodexTextInput text && text.Text == "retry this bundle");
    }

    [Fact]
    public async Task HandleCallbackAsync_WhenBundleSteerAcceptanceIsSlow_ReportsPendingThenCompletes()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleWhenActiveOrMedia,
            },
            steerStartTimeout: TimeSpan.FromMilliseconds(10));
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path, CodexSessionStatus.Running));
        harness.TurnCoordinator.ActiveThreadIds.Add("thread-1");
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "slow steer bundle", SourceMessageId: 26),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage card = Assert.Single(harness.Sender.Sent);
        string steerCallback = Assert.Single(card.Buttons!.SelectMany(row => row), button => button.Text == "Steer now").CallbackData;
        harness.SessionManager.PendingSteer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("bundle-steer-slow", 1234, conversation.ChatId, "private", steerCallback, SourceMessageId: 1),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains(harness.Sender.CallbackAnswers, answer => answer.Text == "Steering.");
        Assert.Contains(harness.Sender.Sent, sent => sent.Text.Contains("Still waiting for the session", StringComparison.Ordinal));
        TelegramInputBundle pending = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Submitted, pending.Status);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("bundle-steer-slow-duplicate", 1234, conversation.ChatId, "private", steerCallback, SourceMessageId: 1),
            harness.Sender,
            CancellationToken.None);

        Assert.Single(harness.SessionManager.SteerRequests);
        Assert.Contains(harness.Sender.CallbackAnswers, answer => answer.Text == "Draft is no longer active.");

        harness.SessionManager.PendingSteer.SetResult(true);
        await WaitUntilAsync(() => HasSentOrEditedText(harness, "Sent to this turn"));

        TelegramInputBundle completed = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Steered, completed.Status);
    }

    [Fact]
    public async Task HandleCallbackAsync_WhenSlowBundleSteerEventuallyFails_KeepsBundleOpenForRetry()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleWhenActiveOrMedia,
            },
            steerStartTimeout: TimeSpan.FromMilliseconds(10));
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path, CodexSessionStatus.Running));
        harness.TurnCoordinator.ActiveThreadIds.Add("thread-1");
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "slow failed steer bundle", SourceMessageId: 27),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage card = Assert.Single(harness.Sender.Sent);
        string steerCallback = Assert.Single(card.Buttons!.SelectMany(row => row), button => button.Text == "Steer now").CallbackData;
        harness.SessionManager.PendingSteer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("bundle-steer-slow-fail", 1234, conversation.ChatId, "private", steerCallback, SourceMessageId: 1),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains(harness.Sender.Sent, sent => sent.Text.Contains("Still waiting for the session", StringComparison.Ordinal));

        harness.SessionManager.PendingSteer.SetException(new InvalidOperationException("steer transport hung"));
        await WaitUntilAsync(() => HasSentOrEditedText(harness, "could not be steered"));

        TelegramInputBundle stillOpen = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Capturing, stillOpen.Status);
        var retry = harness.Sender.Edited.Last();
        Assert.Contains("could not be steered", retry.Text);
        Assert.Contains("Auto-send paused", retry.Text);
        Assert.DoesNotContain("steer transport hung", retry.Text);
        Assert.Contains("Steer now", FlattenButtonLabels(retry));
        await MarkBundleIdleAsync(harness, stillOpen, secondsAgo: 60);
        Assert.False(await harness.Handler.ProcessDueInputBundleAsync(harness.Sender, default));
    }

    [Fact]
    public async Task HandleCallbackAsync_WhenAttachmentSteeringDisabled_TextOnlySteerLeavesBundleOpen()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleWhenActiveOrMedia,
                AllowAttachmentSteering = false,
            });
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path, CodexSessionStatus.Running));
        harness.TurnCoordinator.ActiveThreadIds.Add("thread-1");
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);
        string imagePath = Path.Combine(harness.Temp.Path, "screen.png");
        await File.WriteAllBytesAsync(imagePath, [1, 2, 3]);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(
                1234,
                conversation.ChatId,
                "private",
                "voice transcript plus screenshot",
                Attachments:
                [
                    new TelegramAttachmentDescriptor(imagePath, "screen.png", "image/png", IsImage: true),
                ],
                SourceMessageId: 31),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage card = Assert.Single(harness.Sender.Sent);
        Assert.Equal(
            ["Queue next", "Steer text", "Add more", "Clear", "Cancel"],
            FlattenButtonLabels(card));
        string steerTextCallback = Assert.Single(card.Buttons!.SelectMany(row => row), button => button.Text == "Steer text").CallbackData;

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("bundle-steer-text", 1234, conversation.ChatId, "private", steerTextCallback, SourceMessageId: 1),
            harness.Sender,
            CancellationToken.None);

        (string sessionId, object input) = Assert.Single(harness.SessionManager.SteerRequests);
        Assert.Equal("thread-1", sessionId);
        IReadOnlyList<CodexInputItem> items = Assert.IsAssignableFrom<IReadOnlyList<CodexInputItem>>(input);
        Assert.Single(items);
        Assert.Equal("voice transcript plus screenshot", Assert.IsType<CodexTextInput>(items[0]).Text);
        TelegramInputBundle bundle = Assert.Single(await harness.InputBundleStore.ListAsync(conversation, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Capturing, bundle.Status);
        Assert.NotEmpty(bundle.Attachments);
        Assert.Empty(bundle.TextParts);
        Assert.True(bundle.ManualDispatchOnly);
        Assert.Contains(harness.Sender.Edited, edited => edited.Text.Contains("Text sent. The files are still in your draft.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HandleCallbackAsync_WhenBundleCallbackRevisionIsStale_RefreshesWithoutSteering()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            inputOptionsOverride: new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.BundleWhenActiveOrMedia,
            });
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path, CodexSessionStatus.Running));
        harness.TurnCoordinator.ActiveThreadIds.Add("thread-1");
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "first note", SourceMessageId: 40),
            harness.Sender,
            CancellationToken.None);
        SentTelegramMessage originalCard = Assert.Single(harness.Sender.Sent);
        string staleSteerCallback = Assert.Single(originalCard.Buttons!.SelectMany(row => row), button => button.Text == "Steer now").CallbackData;

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "second note", SourceMessageId: 41),
            harness.Sender,
            CancellationToken.None);
        EditedTelegramMessage refreshedCard = Assert.Single(harness.Sender.Edited);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("bundle-stale", 1234, conversation.ChatId, "private", staleSteerCallback, SourceMessageId: refreshedCard.MessageId),
            harness.Sender,
            CancellationToken.None);

        Assert.Empty(harness.SessionManager.SteerRequests);
        Assert.Contains(harness.Sender.CallbackAnswers, answer => answer.Text == "Card refreshed.");
        Assert.Contains(harness.Sender.Edited, edited => edited.Text.Contains("second note", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HandleMessageAsync_StatusWithoutSelectedSessionShowsMobileSessionActions()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/status"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("No active session", sent.Text);
        Assert.Equal(["New session", "Sessions", "Projects", "Home"], FlattenButtonLabels(sent));
    }

    [Fact]
    public async Task HandleMessageAsync_DoctorExplainsPrivateChatSetupAndNextAction()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/doctor"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Codex Telegram doctor", sent.Text);
        Assert.Contains("Effective access: allowed", sent.Text);
        Assert.Contains("Routing: Plain text, audio, and attachments can auto-route", sent.Text);
        Assert.Contains("Active project: <none>", sent.Text);
        Assert.Contains("Next: use /projects or /project add", sent.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_DoctorExplainsGroupRootRouting()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [-1005555],
        });

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, -1005555, "supergroup", "/doctor"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("supergroup root", sent.Text);
        Assert.Contains("Plain text, audio, and attachments can auto-route", sent.Text);
        Assert.Contains("Next: use /projects or /project add", sent.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_DoctorExplainsReadyConversation()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        TelegramConversationScope conversation = new(5555, null);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", projectPath));
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/doctor"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Active project: repo", sent.Text);
        Assert.Contains("Active session: Demo session", sent.Text);
        Assert.Contains("Next: send a normal message", sent.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_NewSessionReplyDoesNotShowRedundantSessionControls()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        TelegramConversationScope conversation = new(5555, null);
        SetUsageWindows(harness);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/new Release smoke"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        CreateCodexSessionRequest request = Assert.Single(harness.SessionManager.CreateRequests);
        Assert.Equal("Release smoke", request.Name);
        Assert.Equal(projectPath, request.WorkingDirectory);
        Assert.Contains("Created and selected Release smoke.", sent.Text);
        AssertCompactUsageSummary(sent.Text);
        Assert.Equal(["Home", "Session"], FlattenButtonLabels(sent));
        Assert.DoesNotContain(FlattenButtonLabels(sent), label => IsSessionControlLabel(label));
        Assert.DoesNotContain(FlattenButtonLabels(sent), label => label.StartsWith("Use", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("first run", true)]
    [InlineData("outside", false)]
    [InlineData("missing", false)]
    [InlineData("projects", false)]
    [InlineData("second user", false)]
    [InlineData("stale", false)]
    public async Task NewSessionUsesOnlyTheOperatorsValidFirstRunFolder(string scenario, bool canStart)
    {
        using var temp = TemporaryDirectory.Create();
        string folder = temp.CreateDirectory("sample");
        var options = new CodexTelegramOptions
        {
            Workspace = new() { DataRoot = Path.Combine(temp.Path, "state"), WorkspaceRoots = [folder] },
            Context = new()
            {
                WorkingDirectory = scenario switch
                {
                    "outside" => temp.CreateDirectory("other"),
                    "missing" => Path.Combine(folder, "missing"),
                    _ => folder,
                }
            },
        };
        using var harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234, 4567],
            RuntimeOperatorUserId = 1234,
        }, codexOptionsOverride: options);
        long who = scenario == "second user" ? 4567 : 1234;
        if (scenario == "projects")
        {
            harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord { WorkingDirectory = folder, AddedAt = DateTimeOffset.UtcNow });
        }
        if (scenario == "stale")
        {
            await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(new(who, null), Path.Combine(folder, "old"), default);
        }

        await harness.Handler.HandleMessageAsync(new(who, who, "private", "/home"), harness.Sender, default);
        var home = Assert.Single(harness.Sender.Sent);
        Assert.Equal(canStart, home.Text.Contains("New sessions · sample", StringComparison.Ordinal));
        Assert.DoesNotContain(temp.Path, home.Text);
        await harness.Handler.HandleCallbackAsync(new("start", who, who, "private", "new:_", SourceMessageId: 42), harness.Sender, default);
        if (canStart)
        {
            Assert.Equal(folder, Assert.Single(harness.SessionManager.CreateRequests).WorkingDirectory);
            Assert.Empty(harness.ProjectCatalog.Projects);
        }
        else
        {
            Assert.Empty(harness.SessionManager.CreateRequests);
            Assert.Contains("Projects", FlattenButtonLabels(harness.Sender.Edited.Last()));
        }
    }

    [Fact]
    public async Task HandleMessageAsync_NewWithoutNameUsesProjectBasedDefaultName()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        TelegramConversationScope conversation = new(5555, null);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/new"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        CreateCodexSessionRequest request = Assert.Single(harness.SessionManager.CreateRequests);
        Assert.StartsWith("repo session ", request.Name, StringComparison.Ordinal);
        Assert.Equal(projectPath, request.WorkingDirectory);
        Assert.Contains("Created and selected repo session", sent.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_HelpListsCoreCommandsAndNavigationButtons()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/help"),
            harness.Sender,
            CancellationToken.None);

        var help = Assert.Single(harness.Sender.Sent);
        Assert.True(help.Text.Length < 200);
        Assert.Equal(["Sending work", "Sessions", "Troubleshooting", "Commands", "Home"], FlattenButtonLabels(help));
        await harness.Handler.HandleCallbackAsync(new("all", 1234, 5555, "private", "guide:all", SourceMessageId: 4), harness.Sender, default);
        var commands = Assert.Single(harness.Sender.Edited);
        foreach (var command in new[] { "/projects", "/sessions", "/model", "/version", "/queue", "/debug", "/output", "/turn", "/outbound" })
        {
            Assert.Contains(command, commands.Text);
        }
        Assert.DoesNotContain("/runtime", commands.Text);
        Assert.Equal(["Back to help", "Home"], FlattenButtonLabels(commands));
    }

    [Fact]
    public async Task RepositoryModeCreatesPlainTextSessionsAtConfiguredRootAndRejectsOtherRoots()
    {
        using TemporaryDirectory repository = TemporaryDirectory.Create();
        using TemporaryDirectory state = TemporaryDirectory.Create();
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(
            codexOptionsOverride: new CodexTelegramOptions
            {
                Mode = CodexTelegramMode.Repository,
                RepositoryRoot = repository.Path,
                RepositoryDisplayLabel = "Docs repository",
                Workspace = new CodexWorkspaceOptions { DataRoot = state.Path, WorkspaceRoots = [repository.Path] },
            });

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "show me the README"),
            harness.Sender,
            CancellationToken.None);

        CreateCodexSessionRequest created = Assert.Single(harness.SessionManager.CreateRequests);
        Assert.Equal(repository.Path, created.WorkingDirectory);

        harness.SessionManager.Sessions.Add(CreateSession("other", "Other", Path.Combine(harness.Temp.Path, "other-repo")));
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/use other"),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains("another repository", harness.Sender.Sent[^1].Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleMessageAsync_VersionShowsRunningBinaryVersion()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/version"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Incursa Codex Telegram", sent.Text);
        Assert.Contains("older binary", sent.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_DebugCommandTogglesRuntimePreambleMode()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/debug on"),
            harness.Sender,
            CancellationToken.None);

        Assert.True(harness.DebugPreambleMode.RuntimeOverrideEnabled);
        Assert.Contains("Effective: on", Assert.Single(harness.Sender.Sent).Text);

        harness.Sender.Sent.Clear();
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/debug reset"),
            harness.Sender,
            CancellationToken.None);

        Assert.Null(harness.DebugPreambleMode.RuntimeOverrideEnabled);
        Assert.Contains("reset to configuration", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_DebugCaptureCommandsToggleMetadataAndFullModes()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/debug capture status"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(TelegramDebugCaptureMode.Off, harness.TraceStore.CaptureStatus.Mode);
        Assert.Contains("Mode: Off", Assert.Single(harness.Sender.Sent).Text);

        harness.Sender.Sent.Clear();
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/debug capture on"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(TelegramDebugCaptureMode.Metadata, harness.TraceStore.CaptureStatus.Mode);
        Assert.Contains("Mode: Metadata", Assert.Single(harness.Sender.Sent).Text);

        harness.Sender.Sent.Clear();
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/debug capture full on 30m"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(TelegramDebugCaptureMode.Full, harness.TraceStore.CaptureStatus.Mode);
        Assert.NotNull(harness.TraceStore.CaptureStatus.FullCaptureExpiresUtc);
        Assert.Contains("FULL CAPTURE IS ENABLED", Assert.Single(harness.Sender.Sent).Text);

        harness.Sender.Sent.Clear();
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/debug capture full off"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(TelegramDebugCaptureMode.Metadata, harness.TraceStore.CaptureStatus.Mode);
        Assert.Contains("Full bodies: off", Assert.Single(harness.Sender.Sent).Text);

        harness.Sender.Sent.Clear();
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/debug capture off"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(TelegramDebugCaptureMode.Off, harness.TraceStore.CaptureStatus.Mode);
        Assert.Contains("Mode: Off", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_OutputModeCommandSetsRuntimeMode()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 1234, "private", "/output mode final"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(TelegramOutputPresentationMode.FinalOnly, harness.OutputModeState.CurrentMode);
        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Reply style · Final only", sent.Text);
        Assert.Contains("Applies to all chats", sent.Text);
        Assert.Equal(["Live card", "Balanced", "Compact", "✓ Final only", "Verbose", "Use default", "Settings", "Home"], FlattenButtonLabels(sent));
    }

    [Fact]
    public async Task HandleMessageAsync_OutputModeCommandAcceptsBalancedMilestonesAlias()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 1234, "private", "/output mode milestones"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(TelegramOutputPresentationMode.Balanced, harness.OutputModeState.CurrentMode);
        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Reply style · Balanced", sent.Text);
        Assert.Contains("Balanced · Milestones and reminders", sent.Text);
    }

    [Fact]
    public async Task HandleCallbackAsync_OutputModeButtonSetsRuntimeMode()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-output", 1234, 1234, "private", "outmode:verbose"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(TelegramOutputPresentationMode.Verbose, harness.OutputModeState.CurrentMode);
        Assert.Contains("Reply style · Verbose", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_TurnCommandShowsOperationalHistory()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        harness.EventLog.Record(new CodexSessionEventRecord(
            "thread-1",
            "turn-1",
            DateTimeOffset.UtcNow,
            "item.message",
            CodexSessionEventKind.Other,
            CodexSessionEventLane.Timeline,
            "Updated Telegram output projection",
            "Live card refreshed."));

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/turn updates thread-1 turn-1"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Turn updates", sent.Text);
        Assert.Contains("Demo session", sent.Text);
        Assert.Contains("Updated Telegram output projection · Live card refreshed.", sent.Text);
        Assert.Contains(FlattenButtonLabels(sent), label => label == "Full turn");
        Assert.Contains(FlattenButtonLabels(sent), label => label == "Session");
        Assert.All(sent.Buttons!.SelectMany(row => row), button => Assert.True(button.CallbackData.Length <= 64, button.CallbackData));
    }

    [Fact]
    public async Task TurnUpdatesFitInOneOverviewWithoutFragmentsOrDuplicateAnswers()
    {
        using var harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo", harness.Temp.Path));
        for (int index = 0; index < 16; index++)
        {
            harness.EventLog.Record(new("thread-1", "turn-1", DateTimeOffset.UtcNow, "item.message",
                CodexSessionEventKind.Other, CodexSessionEventLane.Timeline, $"Step {index}", new string('x', 200)));
        }
        foreach (var type in new[] { "item.agentMessage.delta", "turn.finalResponse", "telegram.assistant.visible" })
        {
            harness.EventLog.Record(new("thread-1", "turn-1", DateTimeOffset.UtcNow, type,
                CodexSessionEventKind.AssistantOutput, CodexSessionEventLane.Timeline, "Raw event", "Repeated text"));
        }
        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "/turn updates thread-1 turn-1"), harness.Sender, default);
        var updates = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Step 15", updates.Text);
        Assert.Contains("Reply ready", updates.Text);
        Assert.DoesNotContain("Repeated text", updates.Text);
        Assert.DoesNotContain("Raw event", updates.Text);
        Assert.DoesNotContain("Step 10", updates.Text);
        Assert.True(updates.Text.Length < 400);
    }

    [Fact]
    public async Task HandleMessageAsync_TurnFinalShowsFinalResponseHistory()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        harness.EventLog.Record(new CodexSessionEventRecord(
            "thread-1",
            "turn-1",
            DateTimeOffset.UtcNow,
            "turn.finalResponse",
            CodexSessionEventKind.AssistantOutput,
            CodexSessionEventLane.Timeline,
            "Final response",
            "The final answer is durable."));

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/turn final thread-1 turn-1"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Turn final response", sent.Text);
        Assert.Contains("The final answer is durable.", sent.Text);
        Assert.DoesNotContain("[AssistantOutput]", sent.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_UnknownCommandPointsToHelp()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/doesnotexist"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal("Unknown command. Send /help for the supported commands.", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_ProjectAddSelectsAbsoluteWorkspacePath()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/project add " + projectPath),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Added and selected project repo.", sent.Text);
        Assert.DoesNotContain(projectPath, sent.Text);
        Assert.Equal(projectPath, await harness.StateStore.GetActiveProjectWorkingDirectoryAsync(new TelegramConversationScope(5555, null), CancellationToken.None));
    }

    [Fact]
    public async Task HandleMessageAsync_ProjectCurrentExplainsMissingSelection()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/project current"),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains("Select a project before creating a session", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_ProjectsUsesNamedButtonForSingleProject()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/projects"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Projects", sent.Text);
        Assert.Equal(["repo", "Home"], FlattenButtonLabels(sent));
    }

    [Fact]
    public async Task HandleMessageAsync_UseSelectsSessionByNumber()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "First session", harness.Temp.Path));
        harness.SessionManager.Sessions.Add(CreateSession("thread-2", "Second session", harness.Temp.Path));

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/use thread-2"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Selected Second session.", sent.Text);
        Assert.Equal("thread-2", await harness.StateStore.GetActiveSessionIdAsync(conversation, CancellationToken.None));
        Assert.Equal(["Home", "Session"], FlattenButtonLabels(sent));
    }

    [Fact]
    public async Task HandleMessageAsync_SendWithoutTextShowsUsage()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/send"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal("Usage: /send <text>", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_PlanCommandStartsPlanModeRequest()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        TelegramConversationScope conversation = new(5555, null);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/plan clarify the implementation approach"),
            harness.Sender,
            CancellationToken.None);

        CreateCodexSessionRequest request = Assert.Single(harness.SessionManager.CreateRequests);
        Assert.StartsWith("repo session ", request.Name, StringComparison.Ordinal);
        PlanSendRequest send = Assert.IsType<PlanSendRequest>(Assert.Single(harness.SessionManager.SendRequests));
        Assert.Equal("clarify the implementation approach", send.Input);
    }

    [Fact]
    public async Task HandleMessageAsync_PrivateTextCreatesSessionWhenProjectIsSelected()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        TelegramConversationScope conversation = new(5555, null);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "please inspect the repo"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal("please inspect the repo", Assert.Single(harness.SessionManager.SendRequests));
        Assert.Equal("thread-1", await harness.StateStore.GetActiveSessionIdAsync(conversation, CancellationToken.None));
        Assert.Empty(harness.Sender.Sent);
    }

    [Fact]
    public async Task HandleMessageAsync_TracksTypingWhileWaitingForCodexSendToStart()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        harness.SessionManager.PendingSend = new TaskCompletionSource<CodexThreadExecutionVm>(TaskCreationOptions.RunContinuationsAsynchronously);
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        Task handleTask = harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "please inspect the repo"),
            harness.Sender,
            CancellationToken.None);
        await harness.SessionManager.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Empty(harness.Sender.Sent);
        Assert.Contains(conversation, harness.TypingIndicatorRegistry.GetTargets());

        harness.SessionManager.PendingSend.SetResult(new CodexThreadExecutionVm("thread-1", "turn-1", "running", null));
        await handleTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Empty(harness.Sender.Sent);
        Assert.Empty(harness.TypingIndicatorRegistry.GetTargets());
    }

    [Fact]
    public async Task FinalOnlyKeepsTypingDuringSlowStartAndReportsActualFailure()
    {
        using var harness = CommandHandlerHarness.Create();
        harness.OutputModeState.SetRuntimeMode(TelegramOutputPresentationMode.FinalOnly);
        TelegramConversationScope conversation = new(1234, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", default);
        var pending = new TaskCompletionSource<CodexThreadExecutionVm>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.SessionManager.PendingSend = pending;

        await harness.Handler.HandleMessageAsync(new(1234, 1234, "private", "check the sample"), harness.Sender, default)
            .WaitAsync(TimeSpan.FromSeconds(12));
        Assert.Contains(conversation, harness.TypingIndicatorRegistry.GetTargets());
        Assert.Empty(harness.Sender.Sent);
        Assert.Empty(harness.TurnOutputRelay.RepostRequests);

        pending.SetException(new InvalidOperationException("sample unavailable"));
        await WaitUntilAsync(() => harness.TypingIndicatorRegistry.GetTargets().Count == 0);
        Assert.Contains("failed to start", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_QueuesTextWhenSelectedSessionIsReportedRunning()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession(
            "thread-1",
            "Goal session",
            harness.Temp.Path,
            CodexSessionStatus.Running));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "tell me about the goal"),
            harness.Sender,
            CancellationToken.None);

        Assert.Empty(harness.SessionManager.SendRequests);
        TelegramQueuedPrompt queued = Assert.Single(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        Assert.Equal("thread-1", queued.SessionId);
        Assert.Equal("tell me about the goal", queued.Text);
        Assert.Contains("Queued for Goal session", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_QueuesReplyToOperationalBotCardWithoutDurableAck()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession(
            "thread-1",
            "Goal session",
            harness.Temp.Path,
            CodexSessionStatus.Running));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(
                1234,
                conversation.ChatId,
                "private",
                "do not delete that",
                SourceMessageId: 77,
                ReplyContextWasOperationalBotCard: true),
            harness.Sender,
            CancellationToken.None);

        Assert.Empty(harness.Sender.Sent);
        TelegramMessageReaction reaction = Assert.Single(harness.Sender.Reactions);
        Assert.Equal(TelegramMessageReactionKind.Accepted, reaction.Kind);
        Assert.Equal(77, reaction.MessageId);
        (string ThreadId, TelegramConversationScope Conversation, string Activity) repost = Assert.Single(harness.TurnOutputRelay.RepostRequests);
        Assert.Equal("thread-1", repost.ThreadId);
        Assert.Equal(conversation, repost.Conversation);
        Assert.Equal("Queued operator input.", repost.Activity);
        TelegramQueuedPrompt queued = Assert.Single(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        Assert.Equal("thread-1", queued.SessionId);
        Assert.Equal("do not delete that", queued.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_QueuesReplyToOperationalBotCardSendsAckWhenLiveCardCannotBeReposted()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.TurnOutputRelay.RepostResult = false;
        harness.SessionManager.Sessions.Add(CreateSession(
            "thread-1",
            "Goal session",
            harness.Temp.Path,
            CodexSessionStatus.Running));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(
                1234,
                conversation.ChatId,
                "private",
                "do not delete that",
                SourceMessageId: 77,
                ReplyContextWasOperationalBotCard: true),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains("Queued for Goal session", Assert.Single(harness.Sender.Sent).Text);
        TelegramMessageReaction reaction = Assert.Single(harness.Sender.Reactions);
        Assert.Equal(TelegramMessageReactionKind.Accepted, reaction.Kind);
        Assert.Single(harness.TurnOutputRelay.RepostRequests);
        TelegramQueuedPrompt queued = Assert.Single(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        Assert.Equal("thread-1", queued.SessionId);
        Assert.Equal("do not delete that", queued.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_ReplyPlainTextQueuesTelegramContextWhenSessionIsRunning()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession(
            "thread-1",
            "Goal session",
            harness.Temp.Path,
            CodexSessionStatus.Running));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);
        TelegramReplyContext replyContext = new(
            12,
            TelegramMessageAuthor.Bot,
            "I am going to delete the stale file.",
            [
                new TelegramMessageContextRecord(conversation, 10, TelegramMessageAuthor.Bot, "First progress update.", DateTimeOffset.Parse("2026-05-10T12:00:00Z")),
                new TelegramMessageContextRecord(conversation, 11, TelegramMessageAuthor.Bot, "Second progress update.", DateTimeOffset.Parse("2026-05-10T12:01:00Z")),
            ]);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "do not delete that", ReplyContext: replyContext),
            harness.Sender,
            CancellationToken.None);

        TelegramQueuedPrompt queued = Assert.Single(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        Assert.Contains("Telegram reply context:", queued.Text);
        Assert.Contains("First progress update.", queued.Text);
        Assert.Contains("I am going to delete the stale file.", queued.Text);
        Assert.Contains("Operator reply:", queued.Text);
        Assert.Contains("do not delete that", queued.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_SteerReplyIncludesTelegramContext()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Goal session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);
        TelegramReplyContext replyContext = new(
            12,
            TelegramMessageAuthor.Bot,
            "I am going to delete the stale file.",
            []);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/steer do not delete that", ReplyContext: replyContext),
            harness.Sender,
            CancellationToken.None);

        (string sessionId, object input) = Assert.Single(harness.SessionManager.SteerRequests);
        Assert.Equal("thread-1", sessionId);
        string text = Assert.IsType<string>(input);
        Assert.Contains("Telegram reply context:", text);
        Assert.Contains("I am going to delete the stale file.", text);
        Assert.Contains("Operator reply:", text);
        Assert.Contains("do not delete that", text);
    }

    [Fact]
    public async Task HandleMessageAsync_WhenSteerAcceptanceIsSlow_ReportsPendingThenCompletion()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(steerStartTimeout: TimeSpan.FromMilliseconds(10));
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Goal session", harness.Temp.Path));
        harness.SessionManager.PendingSteer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        Task handleTask = harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/steer keep going"),
            harness.Sender,
            CancellationToken.None);

        await harness.SessionManager.SteerStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await handleTask.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Contains(harness.Sender.Sent, sent => sent.Text.Contains("is taking longer than usual", StringComparison.Ordinal));
        Assert.Equal(("thread-1", (object)"keep going"), Assert.Single(harness.SessionManager.SteerRequests));

        harness.SessionManager.PendingSteer.SetResult(true);
        await WaitUntilAsync(() => HasSentOrEditedText(harness, "Steered Goal session."));
    }

    [Fact]
    public async Task HandleMessageAsync_AudioTranscribesRoutesAndDeletesTemporaryFile()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        string audioPath = Path.Combine(harness.Temp.Path, "voice.ogg");
        await File.WriteAllBytesAsync(audioPath, [1, 2, 3]);
        TelegramConversationScope conversation = new(5555, null);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", null, AudioFilePath: audioPath),
            harness.Sender,
            CancellationToken.None);

        Assert.False(File.Exists(audioPath));
        Assert.Equal("transcribed text", Assert.Single(harness.SessionManager.SendRequests));
        Assert.Contains("Transcribing voice message", Assert.Single(harness.Sender.Sent).Text);
        Assert.Contains("Transcription complete", Assert.Single(harness.Sender.Edited).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_AudioCreatesFreshSessionWhenSelectedThreadStoreIsUnreadable()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        string audioPath = Path.Combine(harness.Temp.Path, "voice.ogg");
        TelegramConversationScope conversation = new(5555, null);
        await File.WriteAllBytesAsync(audioPath, [1, 2, 3]);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        harness.SessionManager.Sessions.Add(CreateSession("thread-stale", "Stale session", projectPath));
        harness.SessionManager.SendExceptions.Enqueue(new InvalidOperationException(
            @"failed to read thread: thread-store internal error: failed to read thread C:\Users\you\.codex\sessions\2026\05\05\rollout-2026-05-05T13-35-46-thread-stale.jsonl: rollout at C:\Users\you\.codex\sessions\2026\05\05\rollout-2026-05-05T13-35-46-thread-stale.jsonl is empty"));
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-stale", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", null, AudioFilePath: audioPath),
            harness.Sender,
            CancellationToken.None);

        Assert.False(File.Exists(audioPath));
        Assert.Equal("thread-1", await harness.StateStore.GetActiveSessionIdAsync(conversation, CancellationToken.None));
        Assert.Equal(projectPath, Assert.Single(harness.SessionManager.CreateRequests).WorkingDirectory);
        Assert.Equal(["thread-1"], harness.SessionManager.SendSessionIds);
        Assert.Equal("transcribed text", Assert.Single(harness.SessionManager.SendRequests));
        Assert.Collection(
            harness.Sender.Sent,
            sent => Assert.Contains("Transcribing voice message", sent.Text),
            sent => Assert.Contains("could not be resumed", sent.Text));
        Assert.Contains("Transcription complete", Assert.Single(harness.Sender.Edited).Text);
        IReadOnlyList<CodexSupervisionRecoverySnapshot> recoveries =
            await harness.SupervisionLedger.ListRecoveryActionsAsync(1234, CancellationToken.None);
        Assert.Equal(2, recoveries.Count);
        Assert.All(recoveries, recovery => Assert.Equal("replace_unreadable_thread", recovery.ActionKind));
        Assert.Contains(recoveries, recovery => recovery.State == CodexSupervisionRecoveryState.Requested);
        Assert.Contains(recoveries, recovery => recovery.State == CodexSupervisionRecoveryState.Applied);
    }

    [Fact]
    public async Task HandleMessageAsync_AudioFailureAndEmptyTranscriptDoNotRouteToCodex()
    {
        using CommandHandlerHarness failureHarness = CommandHandlerHarness.Create();
        string failureAudioPath = Path.Combine(failureHarness.Temp.Path, "failure.ogg");
        await File.WriteAllBytesAsync(failureAudioPath, [1, 2, 3]);
        failureHarness.AudioTranscription.Exception = new InvalidOperationException("speech unavailable");

        await failureHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", null, AudioFilePath: failureAudioPath),
            failureHarness.Sender,
            CancellationToken.None);

        Assert.False(File.Exists(failureAudioPath));
        Assert.Contains("Transcribing voice message", Assert.Single(failureHarness.Sender.Sent).Text);
        Assert.Contains("Audio transcription failed: speech unavailable", Assert.Single(failureHarness.Sender.Edited).Text);
        Assert.Empty(failureHarness.SessionManager.SendRequests);

        using CommandHandlerHarness emptyHarness = CommandHandlerHarness.Create();
        string emptyAudioPath = Path.Combine(emptyHarness.Temp.Path, "empty.ogg");
        await File.WriteAllBytesAsync(emptyAudioPath, [1, 2, 3]);
        emptyHarness.AudioTranscription.Transcript = " ";

        await emptyHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", null, AudioFilePath: emptyAudioPath),
            emptyHarness.Sender,
            CancellationToken.None);

        Assert.False(File.Exists(emptyAudioPath));
        Assert.Contains("Transcribing voice message", Assert.Single(emptyHarness.Sender.Sent).Text);
        Assert.Contains("couldn't transcribe", Assert.Single(emptyHarness.Sender.Edited).Text);
        Assert.Empty(emptyHarness.SessionManager.SendRequests);
    }

    [Fact]
    public async Task HandleMessageAsync_AudioUsesOneLiveCardWhileTranscriptionIsRunning()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        string audioPath = Path.Combine(harness.Temp.Path, "voice.ogg");
        await File.WriteAllBytesAsync(audioPath, [1, 2, 3]);
        TelegramConversationScope conversation = new(5555, null);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        await harness.StateStore.SetActiveProjectWorkingDirectoryAsync(conversation, projectPath, CancellationToken.None);
        harness.AudioTranscription.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task handleTask = harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", null, AudioFilePath: audioPath),
            harness.Sender,
            CancellationToken.None);

        await WaitUntilAsync(() => harness.Sender.Sent.Count == 1);
        await Task.Delay(TimeSpan.FromSeconds(2.1));
        Assert.Contains(harness.Sender.Edited, edited => edited.Text.Contains("Transcribing voice message", StringComparison.Ordinal));

        harness.AudioTranscription.Pending!.SetResult("long-running transcript");
        await handleTask;

        Assert.Contains(harness.Sender.Edited, edited => edited.Text.Contains("Transcription complete", StringComparison.Ordinal));
        Assert.Equal("long-running transcript", Assert.Single(harness.SessionManager.SendRequests));
    }

    [Fact]
    public async Task OpenAiCredentialSetup_DeletesAndSavesOnlyPrivateChatKey()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        LocalSettingsStore settings = LocalSettingsStore.Load(Path.Combine(temp.Path, "appsettings.Local.json"));
        OpenAiCredentialSetupService setup = new(settings, NullLogger<OpenAiCredentialSetupService>.Instance);
        TestTelegramBotMessageSender sender = new() { DeleteSucceeds = true };
        string apiKey = "test-key-that-is-never-logged-" + new string('x', 16);

        setup.Begin(1234, 5555);
        Assert.False(await setup.TryHandlePendingMessageAsync(1234, 5555, "supergroup", 42, apiKey, sender, CancellationToken.None));
        Assert.Empty(sender.DeletedMessageIds);

        Assert.True(await setup.TryHandlePendingMessageAsync(1234, 5555, "private", 42, apiKey, sender, CancellationToken.None));
        Assert.Equal([42], sender.DeletedMessageIds);
        Assert.Contains("configured", Assert.Single(sender.Sent).Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(apiKey, LocalSettingsStore.Load(settings.FilePath).GetOpenAiApiKeyForRuntime());
    }

    [Fact]
    public async Task HandleMessageAsync_TopicNewCreatesForumTopicAndSessionWhenPathIsProvided()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [-1005555],
        });
        string projectPath = harness.Temp.CreateDirectory("repo");

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, -1005555, "supergroup", "/topic new Demo lane | " + projectPath, MessageThreadId: 1),
            harness.Sender,
            CancellationToken.None);

        CreateCodexSessionRequest request = Assert.Single(harness.SessionManager.CreateRequests);
        Assert.Equal("Demo lane", request.Name);
        Assert.Equal(projectPath, request.WorkingDirectory);
        Assert.Equal("thread-1", await harness.StateStore.GetActiveSessionIdAsync(new TelegramConversationScope(-1005555, 123), CancellationToken.None));
        Assert.Contains("Created topic Demo lane and session Demo lane", harness.Sender.Sent[0].Text);
        Assert.Contains("Created and selected Demo lane", harness.Sender.Sent[1].Text);
    }

    [Fact]
    public async Task HandleMessageAsync_TopicNewInPrivateChatExplainsUnsupportedCreation()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/topic new Demo lane | " + projectPath),
            harness.Sender,
            CancellationToken.None);

        string text = Assert.Single(harness.Sender.Sent).Text;
        Assert.Contains("private chat", text);
        Assert.Contains("/new [name]", text);
    }

    [Fact]
    public async Task HandleMessageAsync_TopicAttachAndCurrentUseTopicScopedSession()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [-1005555],
        });
        TelegramConversationScope topic = new(-1005555, 77);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Topic session", harness.Temp.Path));

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, topic.ChatId, "supergroup", "/topic attach thread-1", topic.MessageThreadId),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, topic.ChatId, "supergroup", "/topic current", topic.MessageThreadId),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal("thread-1", await harness.StateStore.GetActiveSessionIdAsync(topic, CancellationToken.None));
        Assert.Collection(
            harness.Sender.Sent,
            sent => Assert.Contains("Attached this topic to Topic session.", sent.Text),
            sent =>
            {
                Assert.Contains("Topic thread ID: 77", sent.Text);
                Assert.Contains("Topic session", sent.Text);
            });
    }

    [Fact]
    public async Task HandleMessageAsync_TopicListShowsRegisteredTopicSessions()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [-1005555],
        });
        TelegramConversationScope topic = new(-1005555, 77);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Topic session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(topic, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, topic.ChatId, "supergroup", "/topics", topic.MessageThreadId),
            harness.Sender,
            CancellationToken.None);

        string text = Assert.Single(harness.Sender.Sent).Text;
        Assert.Contains("Telegram threads in this chat", text);
        Assert.Contains("topic 77", text);
        Assert.Contains("Topic session", text);
    }

    [Fact]
    public async Task HandleMessageAsync_SessionsAllShowsRecentHistoryAndLimitGuidance()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        for (int index = 0; index < 3; index++)
        {
            harness.SessionManager.Sessions.Add(CreateSession($"thread-{index}", $"Session {index}", harness.Temp.Path));
        }

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/sessions all 2"),
            harness.Sender,
            CancellationToken.None);

        string text = Assert.Single(harness.Sender.Sent).Text;
        Assert.Contains("Recent sessions", text);
        Assert.Contains("Showing 2 of 3", text);
        var buttons = harness.Sender.Sent.Single().Buttons!;
        Assert.Equal(2, buttons.SelectMany(row => row).Count(item => item.CallbackData.StartsWith("use:", StringComparison.Ordinal)));
        Assert.Contains("Show more", FlattenButtonLabels(harness.Sender.Sent.Single()));
    }

    [Fact]
    public async Task HandleMessageAsync_ModelMenuRequiresActiveSession()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/model"),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains("No active session is selected", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_ModelMenuShowsModelButtonsForActiveSession()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/model"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Model", sent.Text);
        Assert.DoesNotContain("Voice phrase:", sent.Text);
        Assert.Contains("✓ GPT-5.4 Mini", FlattenButtonLabels(sent));
        Assert.Contains("Session", FlattenButtonLabels(sent));
    }

    [Fact]
    public async Task HandleMessageAsync_ModelUpdateAcceptsThinkingArgument()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        SetUsageWindows(harness);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/model gpt-5.4-mini thinking medium"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(("thread-1", (string?)"gpt-5.4-mini", (string?)"medium"), Assert.Single(harness.SessionManager.UpdateRequests));
        string text = Assert.Single(harness.Sender.Sent).Text;
        Assert.Contains("Model updated", text);
        AssertCompactUsageSummary(text);
    }

    [Fact]
    public async Task HandleMessageAsync_ModelInvalidArgumentsShowUsage()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/model thinking"),
            harness.Sender,
            CancellationToken.None);

        Assert.Contains("Usage: /model", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_ThinkingMenuAndUpdateUseActiveSession()
    {
        using CommandHandlerHarness menuHarness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        menuHarness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", menuHarness.Temp.Path));
        await menuHarness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await menuHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/thinking"),
            menuHarness.Sender,
            CancellationToken.None);

        Assert.Contains("Thinking", Assert.Single(menuHarness.Sender.Sent).Text);
        Assert.Contains("✓ High", FlattenButtonLabels(menuHarness.Sender.Sent.Single()));

        using CommandHandlerHarness updateHarness = CommandHandlerHarness.Create();
        updateHarness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", updateHarness.Temp.Path));
        await updateHarness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await updateHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/thinking xhigh"),
            updateHarness.Sender,
            CancellationToken.None);

        Assert.Equal(("thread-1", (string?)null, (string?)"xhigh"), Assert.Single(updateHarness.SessionManager.UpdateRequests));
        Assert.Contains("Model updated", Assert.Single(updateHarness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_GoalShowsAndSetsActiveSessionGoal()
    {
        using CommandHandlerHarness showHarness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        showHarness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", showHarness.Temp.Path));
        showHarness.SessionManager.Goals["thread-1"] = CreateGoal("thread-1", "Ship the Telegram goal command");
        await showHarness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await showHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/goal"),
            showHarness.Sender,
            CancellationToken.None);

        string showText = Assert.Single(showHarness.Sender.Sent).Text;
        Assert.Contains("Session goal:", showText);
        Assert.Contains("Ship the Telegram goal command", showText);
        Assert.Contains("Status: active", showText);

        using CommandHandlerHarness setHarness = CommandHandlerHarness.Create();
        setHarness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", setHarness.Temp.Path));
        await setHarness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await setHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/goal set Get /goal working --budget 12000"),
            setHarness.Sender,
            CancellationToken.None);

        Assert.Equal(("thread-1", "Get /goal working", (long?)12000), Assert.Single(setHarness.SessionManager.SetGoalRequests));
        string setText = Assert.Single(setHarness.Sender.Sent).Text;
        Assert.Contains("Updated session goal:", setText);
        Assert.Contains("Get /goal working", setText);
        Assert.Contains("12,000", setText);
    }

    [Fact]
    public async Task HandleMessageAsync_GoalControlCommandsUseActiveSession()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        harness.SessionManager.Goals["thread-1"] = CreateGoal("thread-1", "Keep working");
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/goal pause"),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/goal resume"),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/goal complete"),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/goal clear"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(
            [
                ("thread-1", CodexThreadGoalStatus.Paused),
                ("thread-1", CodexThreadGoalStatus.Active),
                ("thread-1", CodexThreadGoalStatus.Complete),
            ],
            harness.SessionManager.SetGoalStatusRequests);
        Assert.Equal(["thread-1"], harness.SessionManager.ClearGoalRequests);
        Assert.Contains("Paused session goal:", harness.Sender.Sent[0].Text);
        Assert.Contains("Resumed session goal:", harness.Sender.Sent[1].Text);
        Assert.Contains("Completed session goal:", harness.Sender.Sent[2].Text);
        Assert.Equal("Cleared the session goal.", harness.Sender.Sent[3].Text);
    }

    [Fact]
    public async Task HandleMessageAsync_StatusAndTailUseActiveSession()
    {
        using CommandHandlerHarness statusHarness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        SetUsageWindows(statusHarness);
        statusHarness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", statusHarness.Temp.Path));
        await statusHarness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await statusHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/status"),
            statusHarness.Sender,
            CancellationToken.None);

        Assert.Contains("Demo session", Assert.Single(statusHarness.Sender.Sent).Text);
        Assert.Contains("Ready ·", statusHarness.Sender.Sent.Single().Text);
        Assert.Contains("0 queued", statusHarness.Sender.Sent.Single().Text);
        Assert.Contains("Live card ·", statusHarness.Sender.Sent.Single().Text);
        AssertCompactUsageSummary(statusHarness.Sender.Sent.Single().Text);

        using CommandHandlerHarness closeoutHarness = CommandHandlerHarness.Create();
        closeoutHarness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", closeoutHarness.Temp.Path) with
        {
            LastTurnCloseout = new CodexTurnCloseoutSummary(
                "turn-1",
                "completed",
                DateTimeOffset.UtcNow,
                AssistantTextSeen: true,
                FinalResponseSeen: false,
                Warning: true,
                "Codex streamed assistant text but ended the turn without a final response item."),
        });
        await closeoutHarness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await closeoutHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/status"),
            closeoutHarness.Sender,
            CancellationToken.None);

        string closeoutStatus = Assert.Single(closeoutHarness.Sender.Sent).Text;
        Assert.Contains("Previous reply · completed", closeoutStatus);
        Assert.Contains("warning", closeoutStatus);
        Assert.DoesNotContain("Closeout:", closeoutStatus);

        using CommandHandlerHarness cachedMissHarness = CommandHandlerHarness.Create();
        cachedMissHarness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", cachedMissHarness.Temp.Path));
        await cachedMissHarness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);
        cachedMissHarness.AccountUsage.ExceptionToThrow = new OperationCanceledException();

        await cachedMissHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/model"),
            cachedMissHarness.Sender,
            CancellationToken.None);

        cachedMissHarness.Sender.Sent.Clear();
        cachedMissHarness.AccountUsage.ExceptionToThrow = null;
        SetUsageWindows(cachedMissHarness);
        await cachedMissHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/thinking"),
            cachedMissHarness.Sender, default);
        AssertCompactUsageSummary(Assert.Single(cachedMissHarness.Sender.Sent).Text);
        cachedMissHarness.Sender.Sent.Clear();

        await cachedMissHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/status"),
            cachedMissHarness.Sender,
            CancellationToken.None);

        AssertCompactUsageSummary(Assert.Single(cachedMissHarness.Sender.Sent).Text);

        using CommandHandlerHarness tailHarness = CommandHandlerHarness.Create();
        tailHarness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", tailHarness.Temp.Path));
        await tailHarness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await tailHarness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/tail 42"),
            tailHarness.Sender,
            CancellationToken.None);

        Assert.Equal(("thread-1", 42), Assert.Single(tailHarness.SessionManager.TailRequests));
        Assert.Equal("tail output", Assert.Single(tailHarness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_TailWithoutCountUsesDefaultLineCount()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/tail"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(("thread-1", 40), Assert.Single(harness.SessionManager.TailRequests));
        Assert.Equal("tail output", Assert.Single(harness.Sender.Sent).Text);
    }

    [Fact]
    public async Task HandleMessageAsync_UsageShowsAccountWindows()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.AccountUsage.Usage = new CodexAccountUsageVm(
            DateTimeOffset.Parse("2026-05-06T12:00:00Z", CultureInfo.InvariantCulture),
            [
                new CodexRateLimitSnapshotVm(
                    "codex",
                    null,
                    "pro",
                    null,
                    new CodexRateLimitWindowVm(
                        17,
                        DateTimeOffset.Parse("2026-05-06T14:30:00Z", CultureInfo.InvariantCulture),
                        300),
                    new CodexRateLimitWindowVm(
                        48,
                        DateTimeOffset.Parse("2026-05-10T12:00:00Z", CultureInfo.InvariantCulture),
                        10080)),
            ]);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/usage"),
            harness.Sender,
            CancellationToken.None);

        string text = Assert.Single(harness.Sender.Sent).Text;
        Assert.Contains("Codex usage", text);
        Assert.Contains("Plan: pro", text);
        Assert.Contains("5-hour window: 83% remaining (17% used)", text);
        Assert.Contains("Weekly window: 52% remaining (48% used)", text);
        Assert.Contains("resets in 2h 30m", text);
    }

    [Fact]
    public async Task HandleMessageAsync_UsageExplainsMissingCodexExecutable()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.AccountUsage.ExceptionToThrow = new FileNotFoundException("missing codex");

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/usage"),
            harness.Sender,
            CancellationToken.None);

        string text = Assert.Single(harness.Sender.Sent).Text;
        Assert.Contains("Codex usage unavailable", text);
        Assert.Contains("Codex:CodexPathOverride", text);
        Assert.Contains("PATH", text);
    }

    [Fact]
    public async Task HandleMessageAsync_OutboundStatusShowsQueueDetails()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.OutboundQueue.Status = new TelegramOutboundQueueStatus(
            1,
            2,
            3,
            100,
            new TelegramDestinationKey(5555, null),
            DateTimeOffset.UtcNow.AddMinutes(-2),
            DateTimeOffset.UtcNow.AddSeconds(5),
            [
                new TelegramOutboundDestinationStatus(
                    5555,
                    null,
                    "thread-1",
                    PendingMessageCount: 2,
                    PendingChunkCount: 3,
                    PendingCharacterCount: 100,
                    FirstPendingUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
                    LastEnqueuedUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
                    ChatBackoffUntilUtc: DateTimeOffset.UtcNow.AddSeconds(10),
                    LastSentUtc: DateTimeOffset.UtcNow.AddSeconds(-30)),
            ]);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/outbound"),
            harness.Sender,
            CancellationToken.None);

        string text = Assert.Single(harness.Sender.Sent).Text;
        Assert.Contains("Outbound Telegram queue", text);
        Assert.Contains("Pending messages: 2", text);
        Assert.Contains("This chat:", text);
    }

    [Fact]
    public async Task HandleMessageAsync_QueueListsConversationPromptsWithControls()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        await harness.StateStore.EnqueueQueuedPromptAsync(
            CreateQueuedPrompt("aaaaaaaa11111111", 1234, conversation, "first line\nsecond line"),
            CancellationToken.None);
        await harness.StateStore.EnqueueQueuedPromptAsync(
            CreateQueuedPrompt("bbbbbbbb22222222", 1234, new TelegramConversationScope(5555, 77), "other topic"),
            CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/queue"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Queue: 1 pending", sent.Text);
        Assert.Contains("1. aaaaaaaa", sent.Text);
        Assert.Contains("first line second line", sent.Text);
        Assert.DoesNotContain("other topic", sent.Text);
        Assert.Equal(["Send now", "Edit", "Delete", "Pause queue", "Refresh", "Home", "Session"], FlattenButtonLabels(sent));
    }

    [Fact]
    public async Task HandleMessageAsync_QueueMentionListsConversationPrompts()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        await harness.StateStore.EnqueueQueuedPromptAsync(
            CreateQueuedPrompt("aaaaaaaa11111111", 1234, conversation, "queued text"),
            CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/queue@codex_bot"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Queue: 1 pending", sent.Text);
        Assert.Contains("queued text", sent.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_QueueEditUpdatesOwnedPromptText()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        await harness.StateStore.EnqueueQueuedPromptAsync(
            CreateQueuedPrompt("aaaaaaaa11111111", 1234, conversation, "old text"),
            CancellationToken.None);

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, conversation.ChatId, "private", "/queue edit aaaaaaaa new steering text"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Updated queued item aaaaaaaa.", sent.Text);
        Assert.Contains("new steering text", sent.Text);
        TelegramQueuedPrompt updated = Assert.Single(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        Assert.Equal("new steering text", updated.Text);
    }

    [Fact]
    public async Task HandleCallbackAsync_QueueSendNowSteersAndRemovesPrompt()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.EnqueueQueuedPromptAsync(
            CreateQueuedPrompt("aaaaaaaa11111111", 1234, conversation, "queued steering"),
            CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-queue", 1234, conversation.ChatId, "private", "qnow:aaaaaaaa11111111", SourceMessageId: 42),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal("Sending queued item.", Assert.Single(harness.Sender.CallbackAnswers).Text);
        Assert.Equal(("thread-1", (object)"queued steering"), Assert.Single(harness.SessionManager.SteerRequests));
        Assert.Empty(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        EditedTelegramMessage edited = Assert.Single(harness.Sender.Edited);
        Assert.Equal(42, edited.MessageId);
        Assert.Contains("Sent queued item aaaaaaaa", edited.Text);
        Assert.Contains("No queued prompts", edited.Text);
    }

    [Fact]
    public async Task HandleCallbackAsync_WhenQueuedSteerAcceptanceIsSlow_ReportsPendingThenCompletes()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(steerStartTimeout: TimeSpan.FromMilliseconds(10));
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        harness.SessionManager.PendingSteer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await harness.StateStore.EnqueueQueuedPromptAsync(
            CreateQueuedPrompt("aaaaaaaa11111111", 1234, conversation, "queued steering"),
            CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-queue-slow", 1234, conversation.ChatId, "private", "qnow:aaaaaaaa11111111", SourceMessageId: 42),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal("Sending queued item.", Assert.Single(harness.Sender.CallbackAnswers).Text);
        Assert.Contains(harness.Sender.Edited, edited => edited.Text.Contains("is taking longer than usual", StringComparison.Ordinal));
        Assert.True(Assert.Single(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None)).Sending);

        harness.SessionManager.PendingSteer.SetResult(true);
        await WaitUntilAsync(() => HasSentOrEditedText(harness, "Sent queued item aaaaaaaa"));
    }

    [Fact]
    public async Task HandleCallbackAsync_QueueSendNowWithAttachmentRetainsTemporaryFileAfterCodexHandoff()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        string attachmentPath = Path.Combine(harness.Temp.Path, "queued.png");
        await File.WriteAllTextAsync(attachmentPath, "image");
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.EnqueueQueuedPromptAsync(
            CreateQueuedPrompt(
                "aaaaaaaa11111111",
                1234,
                conversation,
                "queued steering",
                [
                    new TelegramAttachmentDescriptor(attachmentPath, "queued.png", "image/png", IsImage: true),
                ]),
            CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-queue", 1234, conversation.ChatId, "private", "qnow:aaaaaaaa11111111", SourceMessageId: 42),
            harness.Sender,
            CancellationToken.None);

        (string sessionId, object input) = Assert.Single(harness.SessionManager.SteerRequests);
        Assert.Equal("thread-1", sessionId);
        IReadOnlyList<CodexInputItem> items = Assert.IsAssignableFrom<IReadOnlyList<CodexInputItem>>(input);
        Assert.Collection(
            items,
            item => Assert.Equal("queued steering", Assert.IsType<CodexTextInput>(item).Text),
            item => Assert.Equal(attachmentPath, Assert.IsType<CodexLocalImageInput>(item).Path));
        Assert.True(File.Exists(attachmentPath));
        Assert.Empty(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
    }

    [Fact]
    public async Task HandleCallbackAsync_QueueSendNowRequeuesWhenSteerFails()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        harness.SessionManager.SteerExceptions.Enqueue(new InvalidOperationException("No active turn is currently running for this session."));
        await harness.StateStore.EnqueueQueuedPromptAsync(
            CreateQueuedPrompt("aaaaaaaa11111111", 1234, conversation, "queued steering"),
            CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-queue", 1234, conversation.ChatId, "private", "qnow:aaaaaaaa11111111", SourceMessageId: 42),
            harness.Sender,
            CancellationToken.None);

        TelegramQueuedPrompt queued = Assert.Single(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        Assert.Equal("aaaaaaaa11111111", queued.Id);
        EditedTelegramMessage edited = Assert.Single(harness.Sender.Edited);
        Assert.Contains("It is still queued.", edited.Text);
        Assert.Contains("queued steering", edited.Text);
    }

    [Fact]
    public async Task HandleCallbackAsync_QueueDeleteRemovesPromptAndTemporaryAttachments()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        string attachmentPath = Path.Combine(harness.Temp.Path, "queued.png");
        await File.WriteAllTextAsync(attachmentPath, "image");
        await harness.StateStore.EnqueueQueuedPromptAsync(
            CreateQueuedPrompt(
                "aaaaaaaa11111111",
                1234,
                conversation,
                "queued with attachment",
                [
                    new TelegramAttachmentDescriptor(attachmentPath, "queued.png", "image/png", IsImage: true),
                ]),
            CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-queue", 1234, conversation.ChatId, "private", "qdel:aaaaaaaa11111111", SourceMessageId: 42),
            harness.Sender,
            CancellationToken.None);

        Assert.False(File.Exists(attachmentPath));
        Assert.Empty(await harness.StateStore.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        EditedTelegramMessage edited = Assert.Single(harness.Sender.Edited);
        Assert.Contains("Deleted queued item aaaaaaaa.", edited.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_LifecycleCommandsResolveSessions()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        TelegramConversationScope conversation = new(5555, null);
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);

        await harness.Handler.HandleMessageAsync(new TelegramInboundMessage(1234, conversation.ChatId, "private", "/stop"), harness.Sender, CancellationToken.None);
        await harness.Handler.HandleMessageAsync(new TelegramInboundMessage(1234, conversation.ChatId, "private", "/kill thread-1"), harness.Sender, CancellationToken.None);
        await harness.Handler.HandleMessageAsync(new TelegramInboundMessage(1234, conversation.ChatId, "private", "/kill thread-1 confirm"), harness.Sender, CancellationToken.None);
        await harness.Handler.HandleMessageAsync(new TelegramInboundMessage(1234, conversation.ChatId, "private", "/rename thread-1 Renamed session"), harness.Sender, CancellationToken.None);
        await harness.Handler.HandleMessageAsync(new TelegramInboundMessage(1234, conversation.ChatId, "private", "/forget thread-1"), harness.Sender, CancellationToken.None);

        Assert.Collection(
            harness.Sender.Sent,
            sent => Assert.Contains("Stopped Demo session", sent.Text),
            sent => Assert.Contains("Usage: /kill <sessionId> confirm", sent.Text),
            sent => Assert.Contains("Killed Demo session", sent.Text),
            sent => Assert.Contains("Renamed to Renamed session.", sent.Text),
            sent => Assert.Contains("Forgot Renamed session", sent.Text));
    }

    [Fact]
    public async Task HandleMessageAsync_RestartConfirmExplainsExternalRestart()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();

        await harness.Handler.HandleMessageAsync(
            new TelegramInboundMessage(1234, 5555, "private", "/restart confirm"),
            harness.Sender,
            CancellationToken.None);

        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Restart is managed outside this standalone process.", sent.Text);
        Assert.Contains("service manager", sent.Text);
    }

    [Fact]
    public async Task HandleCallbackAsync_IgnoresUnauthorizedCallbacks()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
        });

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-1", 9999, 5555, "private", "nav:sessions"),
            harness.Sender,
            CancellationToken.None);

        CallbackAnswer answer = Assert.Single(harness.Sender.CallbackAnswers);
        Assert.Equal("callback-1", answer.CallbackQueryId);
        Assert.Null(answer.Text);
        Assert.Empty(harness.Sender.Sent);
        Assert.Empty(harness.Sender.Edited);
    }

    [Fact]
    public async Task HandleCallbackAsync_AllowsTrustedGroupCallbacks()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create(new TelegramBotOptions
        {
            AllowedUserIds = [1234],
            AllowedChatIds = [],
        });
        await harness.StateStore.TrustChatAsync(-1005555, CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-1", 1234, -1005555, "supergroup", "nav:sessions"),
            harness.Sender,
            CancellationToken.None);

        CallbackAnswer answer = Assert.Single(harness.Sender.CallbackAnswers);
        Assert.Null(answer.Text);
        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("No sessions here yet.", sent.Text);
    }

    [Fact]
    public async Task HandleCallbackAsync_RejectsMalformedAndUnknownActions()
    {
        using CommandHandlerHarness malformedHarness = CommandHandlerHarness.Create();

        await malformedHarness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-1", 1234, 5555, "private", "malformed"),
            malformedHarness.Sender,
            CancellationToken.None);

        Assert.Equal("Unsupported action.", Assert.Single(malformedHarness.Sender.CallbackAnswers).Text);

        using CommandHandlerHarness unknownHarness = CommandHandlerHarness.Create();

        await unknownHarness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-2", 1234, 5555, "private", "unknown:value"),
            unknownHarness.Sender,
            CancellationToken.None);

        Assert.Equal("Unsupported action.", Assert.Single(unknownHarness.Sender.CallbackAnswers).Text);
    }

    [Fact]
    public async Task HandleCallbackAsync_NavigationProjectsOpensProjectMenu()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-1", 1234, 5555, "private", "nav:projects"),
            harness.Sender,
            CancellationToken.None);

        Assert.Null(Assert.Single(harness.Sender.CallbackAnswers).Text);
        SentTelegramMessage sent = Assert.Single(harness.Sender.Sent);
        Assert.Contains("Projects", sent.Text);
        Assert.Equal(["repo", "Home"], FlattenButtonLabels(sent));
    }

    [Fact]
    public async Task HandleCallbackAsync_NavigationSessionsHelpAndUnknownTargetsRespond()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        await harness.StateStore.TrackSessionAsync("thread-1", CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-sessions", 1234, 5555, "private", "nav:sessions"),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-help", 1234, 5555, "private", "nav:help"),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-unknown", 1234, 5555, "private", "nav:missing"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(3, harness.Sender.CallbackAnswers.Count);
        Assert.All(harness.Sender.CallbackAnswers, answer => Assert.Null(answer.Text));
        Assert.StartsWith("Demo session ·", harness.Sender.Sent[0].Buttons![0][0].Text);
        Assert.Contains("Commands", FlattenButtonLabels(harness.Sender.Sent[1]));
        Assert.Equal("Unsupported navigation action.", harness.Sender.Sent[^1].Text);
    }

    [Fact]
    public async Task HandleCallbackAsync_UseAndProjectSelectionEditSourceMessage()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        string projectPath = harness.Temp.CreateDirectory("repo");
        TelegramConversationScope conversation = new(5555, null);
        harness.ProjectCatalog.Projects.Add(new CodexProjectCatalogRecord
        {
            WorkingDirectory = projectPath,
            AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
        });
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", projectPath));

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-use", 1234, conversation.ChatId, "private", "use:thread-1", SourceMessageId: 42),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-project", 1234, conversation.ChatId, "private", "project:1", SourceMessageId: 43),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(2, harness.Sender.CallbackAnswers.Count);
        Assert.All(harness.Sender.CallbackAnswers, answer => Assert.Null(answer.Text));
        Assert.Equal("thread-1", await harness.StateStore.GetActiveSessionIdAsync(conversation, CancellationToken.None));
        Assert.Equal(projectPath, await harness.StateStore.GetActiveProjectWorkingDirectoryAsync(conversation, CancellationToken.None));
        Assert.Empty(harness.Sender.Sent);
        Assert.Collection(
            harness.Sender.Edited,
            edited =>
            {
                Assert.Equal(42, edited.MessageId);
                Assert.Contains("Selected Demo session.", edited.Text);
            },
            edited =>
            {
                Assert.Equal(43, edited.MessageId);
                Assert.Contains("Selected project repo.", edited.Text);
            });
    }

    [Fact]
    public async Task HandleCallbackAsync_StatusBackTailAndStopUseRequestedSession()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-status", 1234, 5555, "private", "status:thread-1", SourceMessageId: 10),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-back", 1234, 5555, "private", "back:thread-1", SourceMessageId: 11),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-tail", 1234, 5555, "private", "tail:thread-1", SourceMessageId: 12),
            harness.Sender,
            CancellationToken.None);
        await harness.StateStore.SetActiveSessionIdAsync(new(5555, null), "thread-1", default);
        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-stop", 1234, 5555, "private", "stop:thread-1", SourceMessageId: 13),
            harness.Sender,
            CancellationToken.None);

        Assert.Empty(harness.SessionManager.StopRequests);
        string confirm = harness.Sender.Edited.Last().Buttons![0][0].CallbackData;
        await harness.Handler.HandleCallbackAsync(new TelegramInboundCallback("stop-again", 1234, 5555, "private", confirm, SourceMessageId: 13), harness.Sender, default);
        Assert.Equal([("thread-1", 40)], harness.SessionManager.TailRequests);
        Assert.Equal(["thread-1"], harness.SessionManager.StopRequests);
        Assert.Empty(harness.Sender.Sent);
        Assert.Collection(
            harness.Sender.Edited,
            edited => Assert.Contains("Demo session", edited.Text),
            edited => Assert.Contains("Demo session", edited.Text),
            edited => Assert.Equal("tail output", edited.Text),
            edited => Assert.Contains("clears its queued messages", edited.Text),
            edited => Assert.Contains("Stopped Demo session.", edited.Text));
    }

    [Fact]
    public async Task HandleCallbackAsync_ModelAndThinkingMenusEditSourceMessage()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-model", 1234, 5555, "private", "model:thread-1", SourceMessageId: 10),
            harness.Sender,
            CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-thinking", 1234, 5555, "private", "thinking:thread-1", SourceMessageId: 11),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal(2, harness.Sender.CallbackAnswers.Count);
        Assert.All(harness.Sender.CallbackAnswers, answer => Assert.Null(answer.Text));
        Assert.Empty(harness.Sender.Sent);
        Assert.Collection(
            harness.Sender.Edited,
            edited =>
            {
                Assert.Equal(10, edited.MessageId);
                Assert.Equal("Loading model settings...", edited.Text);
                Assert.Null(edited.Buttons);
            },
            edited =>
            {
                Assert.Contains("Model", edited.Text);
                Assert.Contains("✓ GPT-5.4 Mini", FlattenButtonLabels(edited));
                Assert.Contains("Session", FlattenButtonLabels(edited));
            },
            edited =>
            {
                Assert.Equal(11, edited.MessageId);
                Assert.Equal("Loading thinking settings...", edited.Text);
                Assert.Null(edited.Buttons);
            },
            edited =>
            {
                Assert.Contains("Thinking", edited.Text);
                Assert.Contains("✓ High", FlattenButtonLabels(edited));
                Assert.Contains("Session", FlattenButtonLabels(edited));
            });
    }

    [Fact]
    public async Task HandleCallbackAsync_ModelSelectionAnswersBeforeSettingsUpdateFinishes()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        TaskCompletionSource<CodexSessionModelSettings> updateCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.SessionManager.UpdateModelSettingsCompletion = updateCompletion;

        Task operation = harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-1", 1234, 5555, "private", "modelset:thread-1|gpt-5.4-mini", SourceMessageId: 22),
            harness.Sender,
            CancellationToken.None);

        await WaitUntilAsync(() =>
            harness.Sender.CallbackAnswers.Count == 1
            && harness.Sender.Edited.Count == 1
            && harness.SessionManager.UpdateRequests.Count == 1);
        Assert.Equal("Updating model…", Assert.Single(harness.Sender.CallbackAnswers).Text);
        Assert.False(operation.IsCompleted);
        Assert.Empty(harness.Sender.Sent);
        Assert.Equal("Updating model settings...", Assert.Single(harness.Sender.Edited).Text);
        Assert.Equal(("thread-1", (string?)"gpt-5.4-mini", (string?)null), Assert.Single(harness.SessionManager.UpdateRequests));

        updateCompletion.SetResult(CreateModelSettings("thread-1", "Demo session", "gpt-5.4-mini", "high"));
        await operation;

        Assert.Empty(harness.Sender.Sent);
        Assert.Collection(
            harness.Sender.Edited,
            edited => Assert.Equal("Updating model settings...", edited.Text),
            edited => Assert.Contains("Model", edited.Text));
    }

    [Fact]
    public async Task HandleCallbackAsync_ThinkingSelectionAnswersBeforeSettingsUpdateFinishes()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));
        TaskCompletionSource<CodexSessionModelSettings> updateCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.SessionManager.UpdateModelSettingsCompletion = updateCompletion;

        Task operation = harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-1", 1234, 5555, "private", "thinkingset:thread-1|xhigh", SourceMessageId: 23),
            harness.Sender,
            CancellationToken.None);

        await WaitUntilAsync(() =>
            harness.Sender.CallbackAnswers.Count == 1
            && harness.Sender.Edited.Count == 1
            && harness.SessionManager.UpdateRequests.Count == 1);
        Assert.Equal("Updating thinking…", Assert.Single(harness.Sender.CallbackAnswers).Text);
        Assert.False(operation.IsCompleted);
        Assert.Empty(harness.Sender.Sent);
        Assert.Equal("Updating thinking settings...", Assert.Single(harness.Sender.Edited).Text);
        Assert.Equal(("thread-1", (string?)null, (string?)"xhigh"), Assert.Single(harness.SessionManager.UpdateRequests));

        updateCompletion.SetResult(CreateModelSettings("thread-1", "Demo session", "gpt-5.4-mini", "XHigh"));
        await operation;

        Assert.Empty(harness.Sender.Sent);
        Assert.Collection(
            harness.Sender.Edited,
            edited => Assert.Equal("Updating thinking settings...", edited.Text),
            edited => Assert.Contains("Thinking", edited.Text));
    }

    [Fact]
    public async Task HandleCallbackAsync_StaleModelIndexShowsRefreshGuidance()
    {
        using CommandHandlerHarness harness = CommandHandlerHarness.Create();
        harness.SessionManager.Sessions.Add(CreateSession("thread-1", "Demo session", harness.Temp.Path));

        await harness.Handler.HandleCallbackAsync(
            new TelegramInboundCallback("callback-1", 1234, 5555, "private", "modelset:thread-1|99"),
            harness.Sender,
            CancellationToken.None);

        Assert.Equal("Updating model…", Assert.Single(harness.Sender.CallbackAnswers).Text);
        Assert.Contains("model button is stale", Assert.Single(harness.Sender.Sent).Text);
        Assert.Empty(harness.SessionManager.UpdateRequests);
    }

    private static CodexSessionSummary CreateSession(
        string id,
        string name,
        string? workingDirectory,
        CodexSessionStatus status = CodexSessionStatus.Exited)
        => new(
            id,
            name,
            status,
            workingDirectory,
            DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
            DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
            null,
            null);

    private static TelegramQueuedPrompt CreateQueuedPrompt(
        string id,
        long userId,
        TelegramConversationScope conversation,
        string text,
        IReadOnlyList<TelegramAttachmentDescriptor>? attachments = null)
        => new(
            id,
            userId,
            conversation.ChatId,
            "thread-1",
            "Demo session",
            text,
            DateTimeOffset.Parse("2026-05-06T12:00:00Z", CultureInfo.InvariantCulture),
            conversation.MessageThreadId,
            attachments);

    private static CodexSessionModelSettings CreateModelSettings(string sessionId, string sessionName, string model, string effort)
        => new(
            sessionId,
            sessionName,
            model,
            effort,
            [
                new CodexModelVm(
                    "gpt-5.4-mini",
                    "GPT-5.4 Mini",
                    "Fast model for Telegram tests.",
                    CodexReasoningEffort.High,
                    [CodexReasoningEffort.Low, CodexReasoningEffort.Medium, CodexReasoningEffort.High, CodexReasoningEffort.XHigh],
                    IsDefault: true,
                    Hidden: false,
                    SupportsPersonality: false,
                    AvailabilityMessage: null),
            ],
            [CodexReasoningEffort.Low, CodexReasoningEffort.Medium, CodexReasoningEffort.High, CodexReasoningEffort.XHigh]);

    private static CodexThreadGoalVm CreateGoal(
        string threadId,
        string objective,
        CodexThreadGoalStatus status = CodexThreadGoalStatus.Active,
        long? tokenBudget = null)
        => new(
            threadId,
            objective,
            status,
            tokenBudget,
            tokenBudget.HasValue ? 1000 : 0,
            95,
            DateTimeOffset.Parse("2026-05-06T12:00:00Z", CultureInfo.InvariantCulture),
            DateTimeOffset.Parse("2026-05-06T12:05:00Z", CultureInfo.InvariantCulture));

    private static void SetUsageWindows(CommandHandlerHarness harness)
        => harness.AccountUsage.Usage = new CodexAccountUsageVm(
            DateTimeOffset.Parse("2026-05-06T12:00:00Z", CultureInfo.InvariantCulture),
            [
                new CodexRateLimitSnapshotVm(
                    "codex",
                    null,
                    "pro",
                    null,
                    new CodexRateLimitWindowVm(
                        17,
                        DateTimeOffset.Parse("2026-05-06T14:30:00Z", CultureInfo.InvariantCulture),
                        300),
                    new CodexRateLimitWindowVm(
                        48,
                        DateTimeOffset.Parse("2026-05-10T12:00:00Z", CultureInfo.InvariantCulture),
                        10080)),
            ]);

    private static void AssertCompactUsageSummary(string text)
    {
        Assert.Contains("5h · 83% · resets", text);
        Assert.Contains("Weekly · 52% · resets", text);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (!predicate())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "Timed out waiting for the expected callback-side effect.");
            await Task.Delay(10);
        }
    }

    private static async Task MarkBundleIdleAsync(
        CommandHandlerHarness harness,
        TelegramInputBundle bundle,
        int secondsAgo)
    {
        TelegramInputBundle? updated = await harness.InputBundleStore.TryUpdateBundleAsync(
            bundle.Id,
            bundle.UserId,
            current => current with
            {
                UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(-secondsAgo),
            },
            CancellationToken.None);
        Assert.NotNull(updated);
    }

    private static IReadOnlyList<string> FlattenButtonLabels(SentTelegramMessage message)
        => message.Buttons?.SelectMany(row => row.Select(button => button.Text)).ToArray() ?? [];

    private static IReadOnlyList<string> FlattenButtonLabels(EditedTelegramMessage message)
        => message.Buttons?.SelectMany(row => row.Select(button => button.Text)).ToArray() ?? [];

    private static bool HasSentOrEditedText(CommandHandlerHarness harness, string expected)
        => harness.Sender.Sent.Any(sent => sent.Text.Contains(expected, StringComparison.Ordinal))
            || harness.Sender.Edited.Any(edited => edited.Text.Contains(expected, StringComparison.Ordinal));

    private static bool IsSessionControlLabel(string label)
        => label.StartsWith("Tail", StringComparison.OrdinalIgnoreCase)
            || label.StartsWith("Status", StringComparison.OrdinalIgnoreCase)
            || label.StartsWith("Model", StringComparison.OrdinalIgnoreCase)
            || label.StartsWith("Thinking", StringComparison.OrdinalIgnoreCase);

    private sealed class CommandHandlerHarness : IDisposable
    {
        private CommandHandlerHarness(
            TemporaryDirectory temp,
            FakeCodexSessionManager sessionManager,
            FakeCodexAccountUsageService accountUsage,
            FakeProjectCatalogStore projectCatalog,
            TelegramBotStateStore stateStore,
            FakeOutboundTelegramQueue outboundQueue,
            FakeTurnExecutionCoordinator turnCoordinator,
            FakeTelegramTurnOutputRelay turnOutputRelay,
            TelegramInputBundleStore inputBundleStore,
            TelegramTypingIndicatorRegistry typingIndicatorRegistry,
            TelegramTurnReactionRegistry turnReactionRegistry,
            TestTelegramDebugPreambleMode debugPreambleMode,
            TestTelegramOutputModeState outputModeState,
            TelegramDebugTraceStore traceStore,
            CodexSessionEventLog eventLog,
            CodexSupervisionLedger supervisionLedger,
            FakeCodexTaskWorkspaceManager? taskWorkspaceManager,
            ITelegramMiniAppBrowserPairingStore? browserPairingStore,
            ICodexTaskRecipeCatalog? recipeCatalog,
            ICodexWorkerRegistry? workerRegistry,
            FakeTelegramForumTopicService topicService,
            FakeAudioTranscriptionService audioTranscription,
            TestTelegramBotMessageSender sender,
            TelegramCodexBotCommandHandler handler)
        {
            Temp = temp;
            SessionManager = sessionManager;
            AccountUsage = accountUsage;
            ProjectCatalog = projectCatalog;
            StateStore = stateStore;
            OutboundQueue = outboundQueue;
            TurnCoordinator = turnCoordinator;
            TurnOutputRelay = turnOutputRelay;
            InputBundleStore = inputBundleStore;
            TypingIndicatorRegistry = typingIndicatorRegistry;
            TurnReactionRegistry = turnReactionRegistry;
            DebugPreambleMode = debugPreambleMode;
            OutputModeState = outputModeState;
            TraceStore = traceStore;
            EventLog = eventLog;
            SupervisionLedger = supervisionLedger;
            TaskWorkspaceManager = taskWorkspaceManager;
            BrowserPairingStore = browserPairingStore;
            RecipeCatalog = recipeCatalog;
            WorkerRegistry = workerRegistry;
            TopicService = topicService;
            AudioTranscription = audioTranscription;
            Sender = sender;
            Handler = handler;
        }

        public TemporaryDirectory Temp { get; }

        public FakeCodexSessionManager SessionManager { get; }

        public FakeCodexAccountUsageService AccountUsage { get; }

        public FakeProjectCatalogStore ProjectCatalog { get; }

        public TelegramBotStateStore StateStore { get; }

        public FakeOutboundTelegramQueue OutboundQueue { get; }

        public FakeTurnExecutionCoordinator TurnCoordinator { get; }

        public FakeTelegramTurnOutputRelay TurnOutputRelay { get; }

        public TelegramInputBundleStore InputBundleStore { get; }

        public TelegramTypingIndicatorRegistry TypingIndicatorRegistry { get; }

        public TelegramTurnReactionRegistry TurnReactionRegistry { get; }

        public TestTelegramDebugPreambleMode DebugPreambleMode { get; }

        public TestTelegramOutputModeState OutputModeState { get; }

        public TelegramDebugTraceStore TraceStore { get; }

        public CodexSessionEventLog EventLog { get; }

        public CodexSupervisionLedger SupervisionLedger { get; }

        public FakeCodexTaskWorkspaceManager? TaskWorkspaceManager { get; }

        public ITelegramMiniAppBrowserPairingStore? BrowserPairingStore { get; }

        public ICodexTaskRecipeCatalog? RecipeCatalog { get; }

        public ICodexWorkerRegistry? WorkerRegistry { get; }

        public FakeTelegramForumTopicService TopicService { get; }

        public FakeAudioTranscriptionService AudioTranscription { get; }

        public TestTelegramBotMessageSender Sender { get; }

        public TelegramCodexBotCommandHandler Handler { get; }

        public static CommandHandlerHarness Create(
            TelegramBotOptions? botOptions = null,
            TelegramInputOptions? inputOptionsOverride = null,
            TimeSpan? steerStartTimeout = null,
            CodexTelegramOptions? codexOptionsOverride = null,
            FakeCodexTaskWorkspaceManager? taskWorkspaceManager = null,
            ITelegramMiniAppBrowserPairingStore? browserPairingStore = null,
            ICodexTaskRecipeCatalog? recipeCatalog = null,
            ICodexWorkerRegistry? workerRegistry = null,
            RuntimeSetup? runtimeSetup = null,
            ICodexCoordinatorWorkerStore? workerStore = null,
            Func<string?, CodexTelegramMode, CancellationToken, Task<string>>? menuSync = null)
        {
            TemporaryDirectory temp = TemporaryDirectory.Create();
            IOptions<CodexTelegramOptions> codexOptions = Microsoft.Extensions.Options.Options.Create(new CodexTelegramOptions
            {
                Workspace = new CodexWorkspaceOptions
                {
                    DataRoot = Path.Combine(temp.Path, "state"),
                    WorkspaceRoots = [temp.Path],
                },
            });
            if (codexOptionsOverride is not null)
            {
                codexOptions = Microsoft.Extensions.Options.Options.Create(codexOptionsOverride);
            }

            FakeCodexSessionManager sessionManager = new();
            FakeCodexAccountUsageService accountUsage = new();
            FakeProjectCatalogStore projectCatalog = new();
            TelegramBotStateStore stateStore = new(codexOptions);
            FakeOutboundTelegramQueue outboundQueue = new();
            TelegramTypingIndicatorRegistry typingIndicatorRegistry = new();
            TelegramTurnReactionRegistry turnReactionRegistry = new();
            TestTelegramDebugPreambleMode debugPreambleMode = new();
            TestTelegramOutputModeState outputModeState = new(TelegramOutputPresentationMode.LiveCard);
            FakeTelegramForumTopicService topicService = new();
            FakeAudioTranscriptionService audioTranscription = new();
            TestTelegramBotMessageSender sender = new();
            FakeTelegramTurnOutputRelay turnOutputRelay = new();
            IOptions<TelegramInputOptions> inputOptions = Microsoft.Extensions.Options.Options.Create(inputOptionsOverride ?? new TelegramInputOptions
            {
                DefaultCaptureMode = TelegramInputCaptureMode.ImmediateText,
            });
            TelegramInputBundleStore inputBundleStore = new(codexOptions, inputOptions, TimeProvider.System);
            TelegramInputBundleCardRenderer inputBundleCardRenderer = new(inputOptions);
            TelegramDebugTraceStore traceStore = new(
                codexOptions,
                Microsoft.Extensions.Options.Options.Create(new TelegramDebugTraceOptions()));
            CodexSessionEventLog eventLog = new(Microsoft.Extensions.Options.Options.Create(new TelegramOutputOptions()));
            CodexSupervisionLedger supervisionLedger = new(codexOptions, TimeProvider.System);
            TelegramAttachmentStore attachmentStore = new(codexOptions);
            FakeTurnExecutionCoordinator turnCoordinator = new();
            TelegramCodexBotCommandHandler handler = new(
                new TelegramCommandParser(),
                new TelegramMessageChunker(),
                sessionManager,
                accountUsage,
                projectCatalog,
                new CodexWorkspaceBrowser(codexOptions),
                stateStore,
                turnCoordinator,
                turnOutputRelay,
                new TelegramThreadFollowRegistry(),
                typingIndicatorRegistry,
                turnReactionRegistry,
                new FakeTelegramPlanInputCoordinator(),
                debugPreambleMode,
                outputModeState,
                topicService,
                audioTranscription,
                outboundQueue,
                attachmentStore,
                inputBundleStore,
                inputBundleCardRenderer,
                traceStore,
                eventLog,
                Microsoft.Extensions.Options.Options.Create(botOptions ?? new TelegramBotOptions
                {
                    AllowedUserIds = [1234],
                }),
                inputOptions,
                NullLogger<TelegramCodexBotCommandHandler>.Instance,
                steerStartTimeout,
                codexOptions: codexOptions,
                supervisionLedger: supervisionLedger,
                taskWorkspaceManager: taskWorkspaceManager,
                browserPairingStore: browserPairingStore,
                recipeCatalog: recipeCatalog,
                workerRegistry: workerRegistry,
                runtimeSetup: runtimeSetup, workerStore: workerStore, menuSync: menuSync);

            return new CommandHandlerHarness(temp, sessionManager, accountUsage, projectCatalog, stateStore, outboundQueue, turnCoordinator, turnOutputRelay, inputBundleStore, typingIndicatorRegistry, turnReactionRegistry, debugPreambleMode, outputModeState, traceStore, eventLog, supervisionLedger, taskWorkspaceManager, browserPairingStore, recipeCatalog, workerRegistry, topicService, audioTranscription, sender, handler);
        }


        public void Dispose()
        {
            SupervisionLedger.Dispose();
            Temp.Dispose();
        }
    }

    private sealed class FakeCodexSessionManager : ICodexSessionManager
    {
        public List<CodexSessionSummary> Sessions { get; } = [];

        public List<CreateCodexSessionRequest> CreateRequests { get; } = [];

        public List<object> SendRequests { get; } = [];

        public List<string> SendSessionIds { get; } = [];

        public Queue<Exception> SendExceptions { get; } = [];

        public List<(string SessionId, string? Model, string? ReasoningEffort)> UpdateRequests { get; } = [];

        public Dictionary<string, CodexThreadGoalVm> Goals { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<(string SessionId, string Objective, long? TokenBudget)> SetGoalRequests { get; } = [];

        public List<(string SessionId, CodexThreadGoalStatus Status)> SetGoalStatusRequests { get; } = [];

        public List<string> ClearGoalRequests { get; } = [];

        public List<(string SessionId, int LineCount)> TailRequests { get; } = [];

        public List<string> StopRequests { get; } = [];

        public List<(string SessionId, object Input)> SteerRequests { get; } = [];

        public Queue<Exception> SteerExceptions { get; } = [];

        public TaskCompletionSource<CodexSessionModelSettings>? UpdateModelSettingsCompletion { get; set; }

        public TaskCompletionSource<CodexThreadExecutionVm>? PendingSend { get; set; }

        public TaskCompletionSource<bool> SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool>? PendingSteer { get; set; }

        public TaskCompletionSource<bool> SteerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ListCalls { get; private set; }

        public Task<IReadOnlyCollection<CodexSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyCollection<CodexSessionSummary>>(Sessions.ToArray());
        }

        public Task<CodexSessionSummary> CreateSessionAsync(CreateCodexSessionRequest request, CancellationToken cancellationToken)
        {
            CreateRequests.Add(request);
            CodexSessionSummary session = CreateSession($"thread-{CreateRequests.Count}", request.Name, request.WorkingDirectory);
            Sessions.Add(session);
            return Task.FromResult(session);
        }

        public Task<CodexSessionSummary?> GetSessionAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult(Sessions.FirstOrDefault(session => string.Equals(session.Id, sessionId, StringComparison.OrdinalIgnoreCase)));

        public Task<CodexThreadExecutionVm> SendAsync(string sessionId, string input, CancellationToken cancellationToken)
        {
            ThrowNextSendExceptionIfPresent();
            SendSessionIds.Add(sessionId);
            SendRequests.Add(input);
            SendStarted.TrySetResult(true);
            if (PendingSend is not null)
            {
                return PendingSend.Task;
            }

            return Task.FromResult(new CodexThreadExecutionVm(sessionId, "turn-1", "running", null));
        }

        public Task<CodexThreadExecutionVm> SendAsync(string sessionId, IReadOnlyList<CodexInputItem> input, CancellationToken cancellationToken)
        {
            ThrowNextSendExceptionIfPresent();
            SendSessionIds.Add(sessionId);
            SendRequests.Add(input);
            SendStarted.TrySetResult(true);
            if (PendingSend is not null)
            {
                return PendingSend.Task;
            }

            return Task.FromResult(new CodexThreadExecutionVm(sessionId, "turn-1", "running", null));
        }

        public Task<CodexThreadExecutionVm> SendPlanAsync(string sessionId, string input, CancellationToken cancellationToken)
        {
            ThrowNextSendExceptionIfPresent();
            SendSessionIds.Add(sessionId);
            SendRequests.Add(new PlanSendRequest(input));
            SendStarted.TrySetResult(true);
            if (PendingSend is not null)
            {
                return PendingSend.Task;
            }

            return Task.FromResult(new CodexThreadExecutionVm(sessionId, "turn-1", "running", null));
        }

        private void ThrowNextSendExceptionIfPresent()
        {
            if (SendExceptions.TryDequeue(out Exception? exception))
            {
                throw exception;
            }
        }

        public Task SteerAsync(string sessionId, string input, CancellationToken cancellationToken)
        {
            ThrowNextSteerExceptionIfPresent();
            SteerRequests.Add((sessionId, input));
            SteerStarted.TrySetResult(true);
            return PendingSteer?.Task ?? Task.CompletedTask;
        }

        public Task SteerAsync(string sessionId, IReadOnlyList<CodexInputItem> input, CancellationToken cancellationToken)
        {
            ThrowNextSteerExceptionIfPresent();
            SteerRequests.Add((sessionId, input));
            SteerStarted.TrySetResult(true);
            return PendingSteer?.Task ?? Task.CompletedTask;
        }

        private void ThrowNextSteerExceptionIfPresent()
        {
            if (SteerExceptions.TryDequeue(out Exception? exception))
            {
                throw exception;
            }
        }

        public Task<CodexSessionModelSettings> GetModelSettingsAsync(string sessionId, CancellationToken cancellationToken)
        {
            CodexSessionSummary? session = Sessions.FirstOrDefault(candidate => string.Equals(candidate.Id, sessionId, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(CreateModelSettings(sessionId, session?.Name ?? sessionId, "gpt-5.4-mini", "high"));
        }

        public Task<CodexSessionModelSettings> UpdateModelSettingsAsync(
            string sessionId,
            string? model,
            string? reasoningEffort,
            CancellationToken cancellationToken)
        {
            UpdateRequests.Add((sessionId, model, reasoningEffort));
            if (UpdateModelSettingsCompletion is not null)
            {
                return UpdateModelSettingsCompletion.Task;
            }

            return Task.FromResult(CreateModelSettings(
                sessionId,
                Sessions.FirstOrDefault(session => string.Equals(session.Id, sessionId, StringComparison.OrdinalIgnoreCase))?.Name ?? sessionId,
                model ?? "gpt-5.4-mini",
                reasoningEffort ?? "high"));
        }

        public Task<CodexThreadGoalVm?> GetGoalAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult(Goals.GetValueOrDefault(sessionId));

        public Task<CodexThreadGoalVm> SetGoalAsync(
            string sessionId,
            string objective,
            long? tokenBudget,
            CancellationToken cancellationToken)
        {
            SetGoalRequests.Add((sessionId, objective, tokenBudget));
            CodexThreadGoalVm goal = CreateGoal(sessionId, objective, CodexThreadGoalStatus.Active, tokenBudget);
            Goals[sessionId] = goal;
            return Task.FromResult(goal);
        }

        public Task<CodexThreadGoalVm> SetGoalStatusAsync(
            string sessionId,
            CodexThreadGoalStatus status,
            CancellationToken cancellationToken)
        {
            SetGoalStatusRequests.Add((sessionId, status));
            CodexThreadGoalVm goal = Goals.GetValueOrDefault(sessionId) ?? CreateGoal(sessionId, "Existing goal");
            goal = goal with { Status = status };
            Goals[sessionId] = goal;
            return Task.FromResult(goal);
        }

        public Task<bool> ClearGoalAsync(string sessionId, CancellationToken cancellationToken)
        {
            ClearGoalRequests.Add(sessionId);
            return Task.FromResult(Goals.Remove(sessionId));
        }

        public Task<string> TailAsync(string sessionId, int lineCount, CancellationToken cancellationToken)
        {
            TailRequests.Add((sessionId, lineCount));
            return Task.FromResult("tail output");
        }

        public Task StopAsync(string sessionId, CancellationToken cancellationToken)
        {
            StopRequests.Add(sessionId);
            return Task.CompletedTask;
        }

        public Task KillAsync(string sessionId, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task RenameAsync(string sessionId, string name, CancellationToken cancellationToken)
        {
            int index = Sessions.FindIndex(session => string.Equals(session.Id, sessionId, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                CodexSessionSummary current = Sessions[index];
                Sessions[index] = current with { Name = name };
            }

            return Task.CompletedTask;
        }

        public Task ForgetAsync(string sessionId, CancellationToken cancellationToken)
        {
            Sessions.RemoveAll(session => string.Equals(session.Id, sessionId, StringComparison.OrdinalIgnoreCase));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCodexTaskWorkspaceManager : ICodexTaskWorkspaceManager
    {
        private readonly string _worktreeRoot;

        public FakeCodexTaskWorkspaceManager(string worktreeRoot)
        {
            _worktreeRoot = Path.GetFullPath(worktreeRoot);
        }

        public List<CodexTaskWorkspaceRecord> Records { get; } = [];

        public Task<CodexTaskWorkspaceRecord> CreateAsync(
            string taskId,
            string repositoryRoot,
            string? baseRef,
            CancellationToken cancellationToken)
        {
            CodexTaskWorkspaceRecord? existing = Records.FirstOrDefault(record =>
                record.TaskId == taskId && record.State == CodexTaskWorkspaceState.Provisioned);
            if (existing is not null)
            {
                return Task.FromResult(existing);
            }

            string suffix = taskId.Replace(':', '-');
            string worktreePath = Path.Combine(_worktreeRoot, suffix);
            Directory.CreateDirectory(worktreePath);
            DateTimeOffset now = DateTimeOffset.Parse("2026-05-06T12:00:00Z", CultureInfo.InvariantCulture);
            CodexTaskWorkspaceRecord record = new(
                $"workspace:{suffix}",
                taskId,
                Path.GetFullPath(repositoryRoot),
                worktreePath,
                $"codex/task/{suffix}",
                $"codex_task_{suffix}",
                43123,
                CodexTaskWorkspaceState.Provisioned,
                now,
                now);
            Records.Add(record);
            return Task.FromResult(record);
        }

        public Task<CodexTaskWorkspaceRecord?> GetAsync(string taskId, CancellationToken cancellationToken)
            => Task.FromResult<CodexTaskWorkspaceRecord?>(Records.LastOrDefault(record => record.TaskId == taskId));

        public Task<IReadOnlyList<CodexTaskWorkspaceRecord>> ListAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<CodexTaskWorkspaceRecord>>(Records.ToArray());

        public Task<CodexTaskWorkspaceRecord?> ReleaseAsync(string taskId, bool discardChanges, CancellationToken cancellationToken)
        {
            int index = Records.FindLastIndex(record => record.TaskId == taskId && record.State == CodexTaskWorkspaceState.Provisioned);
            if (index < 0)
            {
                return Task.FromResult<CodexTaskWorkspaceRecord?>(Records.LastOrDefault(record => record.TaskId == taskId));
            }

            CodexTaskWorkspaceRecord released = Records[index] with
            {
                State = CodexTaskWorkspaceState.Released,
                OutcomeCode = discardChanges ? "released_discarded" : "released_clean",
                ReleasedAt = DateTimeOffset.Parse("2026-05-06T12:01:00Z", CultureInfo.InvariantCulture),
            };
            Records[index] = released;
            return Task.FromResult<CodexTaskWorkspaceRecord?>(released);
        }
    }

    private sealed class FakeRecipeCatalog(CodexTaskRecipeSnapshot recipe) : ICodexTaskRecipeCatalog
    {
        public IReadOnlyList<CodexTaskRecipeSnapshot> List() => [recipe];

        public CodexTaskRecipeSnapshot? Find(string id)
            => recipe.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ? recipe : null;
    }

    private sealed class FakeWorkerRegistry : ICodexWorkerRegistry
    {
        public bool Draining { get; set; }

        public HashSet<string> ActiveTaskIds { get; } = new(StringComparer.Ordinal);

        public Task<CodexWorkerSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
            => Task.FromResult(new CodexWorkerSnapshot(
                "worker:test",
                "Test worker",
                Draining ? CodexWorkerState.Draining : CodexWorkerState.Online,
                "ready",
                "test",
                ActiveTaskIds.Count,
                2,
                DateTimeOffset.UnixEpoch,
                DateTimeOffset.UtcNow,
                ["task-workspaces"],
                []));

        public Task<CodexWorkerLease?> TryAcquireLeaseAsync(string taskId, TimeSpan lifetime, CancellationToken cancellationToken)
            => Draining
                ? Task.FromResult<CodexWorkerLease?>(null)
                : Task.FromResult<CodexWorkerLease?>(ActiveTaskIds.Add(taskId)
                    ? new CodexWorkerLease($"lease:{taskId}", taskId, "worker:test", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1))
                    : null);

        public Task<bool> ReleaseLeaseAsync(string taskId, CancellationToken cancellationToken)
            => Task.FromResult(ActiveTaskIds.Remove(taskId));

        public Task<bool> SetDrainingAsync(bool draining, CancellationToken cancellationToken)
        {
            bool changed = Draining != draining;
            Draining = draining;
            return Task.FromResult(changed);
        }
    }

    private sealed class FakeBrowserPairingStore(string expectedCode) : ITelegramMiniAppBrowserPairingStore
    {
        public long? ApprovedUserId { get; private set; }

        public int ApprovalCount { get; private set; }

        public Task<TelegramMiniAppBrowserPairingStart> StartAsync(CancellationToken cancellationToken)
            => Task.FromResult(new TelegramMiniAppBrowserPairingStart("pairing:test", expectedCode, "token:test", DateTimeOffset.UtcNow.AddMinutes(10)));

        public Task<TelegramMiniAppBrowserPairingStatus> GetPairingStatusAsync(string pairingToken, CancellationToken cancellationToken)
            => Task.FromResult(new TelegramMiniAppBrowserPairingStatus("pending", DateTimeOffset.UtcNow.AddMinutes(10), null, null));

        public Task<bool> ApproveAsync(string pairingCode, long userId, CancellationToken cancellationToken)
        {
            if (!string.Equals(pairingCode, expectedCode, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            ApprovalCount++;
            ApprovedUserId = userId;
            return Task.FromResult(true);
        }

        public Task<int> RevokeAsync(long userId, CancellationToken cancellationToken)
            => Task.FromResult(0);

        public Task<long?> AuthenticateSessionAsync(string sessionToken, CancellationToken cancellationToken)
            => Task.FromResult<long?>(null);

        public Task<IReadOnlyList<TelegramMiniAppBrowserSessionSummary>> ListSessionsAsync(long userId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<TelegramMiniAppBrowserSessionSummary>>([]);
    }

    private sealed record PlanSendRequest(string Input);

    private sealed class FakeCodexAccountUsageService : ICodexAccountUsageService
    {
        public CodexAccountUsageVm Usage { get; set; } = new(DateTimeOffset.Parse("2026-05-06T12:00:00Z", CultureInfo.InvariantCulture), []);

        public Exception? ExceptionToThrow { get; set; }

        public Task<CodexAccountUsageVm> GetUsageAsync(CancellationToken cancellationToken)
            => ExceptionToThrow is null ? Task.FromResult(Usage) : Task.FromException<CodexAccountUsageVm>(ExceptionToThrow);
    }

    private sealed class FakeProjectCatalogStore : ICodexProjectCatalogStore
    {
        public List<CodexProjectCatalogRecord> Projects { get; } = [];

        public Task<IReadOnlyList<CodexProjectCatalogRecord>> ListAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<CodexProjectCatalogRecord>>(Projects.ToArray());

        public Task<CodexProjectCatalogRecord> AddAsync(string workingDirectory, CancellationToken cancellationToken)
        {
            CodexProjectCatalogRecord record = new()
            {
                WorkingDirectory = Path.GetFullPath(workingDirectory),
                AddedAt = DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
            };
            Projects.Add(record);
            return Task.FromResult(record);
        }

        public Task<bool> RemoveAsync(string workingDirectory, CancellationToken cancellationToken)
            => Task.FromResult(Projects.RemoveAll(project => string.Equals(project.WorkingDirectory, workingDirectory, StringComparison.OrdinalIgnoreCase)) > 0);
    }

    private sealed class FakeTurnExecutionCoordinator : ICodexTurnExecutionCoordinator
    {
        public HashSet<string> ActiveThreadIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool HasActiveTurn => ActiveThreadIds.Count > 0;

        public IReadOnlyCollection<string> GetActiveThreadIds() => ActiveThreadIds.ToArray();

        public bool HasActiveTurnForThread(string threadId) => ActiveThreadIds.Contains(threadId);

        public string? GetActiveTurnId(string threadId) => HasActiveTurnForThread(threadId) ? "turn-1" : null;

        public CodexActiveTurnStateVm? TryGetActiveTurnState(string threadId)
            => HasActiveTurnForThread(threadId)
                ? new CodexActiveTurnStateVm(threadId, "turn-1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)
                : null;

        public void RegisterActiveTurn(string threadId, string turnId, ICodexTurnHandle? turn = null, CodexTimelineEntryVm? lastEvent = null)
        {
        }

        public void UpdateActiveTurnState(string threadId, string turnId, CodexTimelineEntryVm? lastEvent = null)
        {
        }

        public bool TryClearActiveTurn(string threadId, string turnId) => false;

        public Task SteerAsync(string threadId, string turnId, IReadOnlyList<CodexInputItem> input, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public (string Thread, string Turn)? Interrupted { get; private set; }

        public Task InterruptAsync(string threadId, string turnId, CancellationToken cancellationToken)
        {
            Interrupted = (threadId, turnId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeTelegramTurnOutputRelay : ITelegramTurnOutputRelay
    {
        public bool RepostResult { get; set; } = true;

        public List<(string Thread, string Turn, TelegramConversationScope Scope)> Moves { get; } = [];

        public Task<bool> RestoreLiveCardAsync(string threadId, string turnId, TelegramConversationScope conversation, CancellationToken token)
        {
            Moves.Add((threadId, turnId, conversation));
            return Task.FromResult(true);
        }

        public List<(string ThreadId, TelegramConversationScope Conversation, string Activity)> RepostRequests { get; } = [];

        public Task PublishTurnEventAsync(CodexTimelineEntryVm entry, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task<bool> RepostLiveCardAsync(
            string threadId,
            TelegramConversationScope conversation,
            string activity,
            CancellationToken cancellationToken)
        {
            RepostRequests.Add((threadId, conversation, activity));
            return Task.FromResult(RepostResult);
        }
    }

    private sealed class FakeTelegramPlanInputCoordinator : ITelegramPlanInputCoordinator
    {
        public bool HandleNextPlainText { get; set; }

        public List<string> Answers { get; } = [];

        public System.Text.Json.Nodes.JsonObject? HandleApprovalRequest(string action, System.Text.Json.Nodes.JsonObject? request)
            => null;

        public Task<bool> TryAnswerPendingAsync(
            TelegramConversationScope conversation,
            string text,
            CancellationToken cancellationToken)
        {
            if (!HandleNextPlainText)
            {
                return Task.FromResult(false);
            }

            Answers.Add(text);
            HandleNextPlainText = false;
            return Task.FromResult(true);
        }

        public Task<bool> TryAnswerCallbackAsync(
            string token,
            TelegramConversationScope conversation,
            string callbackQueryId,
            CancellationToken cancellationToken)
            => Task.FromResult(false);
    }

    private sealed class TestTelegramDebugPreambleMode : ITelegramDebugPreambleMode
    {
        public bool ConfiguredDefaultEnabled { get; set; }

        public bool? RuntimeOverrideEnabled { get; private set; }

        public bool IsEnabled => RuntimeOverrideEnabled ?? ConfiguredDefaultEnabled;

        public void SetRuntimeOverride(bool enabled)
            => RuntimeOverrideEnabled = enabled;

        public void ClearRuntimeOverride()
            => RuntimeOverrideEnabled = null;
    }

    private sealed class TestTelegramOutputModeState : ITelegramOutputModeState
    {
        public TestTelegramOutputModeState(TelegramOutputPresentationMode mode)
        {
            CurrentMode = mode;
        }

        public TelegramOutputPresentationMode CurrentMode { get; private set; }

        public bool HasRuntimeOverride { get; private set; }

        public void SetRuntimeMode(TelegramOutputPresentationMode mode)
        {
            CurrentMode = mode;
            HasRuntimeOverride = true;
        }

        public void ClearRuntimeMode()
        {
            HasRuntimeOverride = false;
            CurrentMode = TelegramOutputPresentationMode.LiveCard;
        }
    }

    private sealed class FakeTelegramForumTopicService : ITelegramForumTopicService
    {
        public List<(long ChatId, string Name)> CreateRequests { get; } = [];

        public Task<TelegramForumTopicCreationResult> CreateForumTopicAsync(long chatId, string name, CancellationToken cancellationToken)
        {
            CreateRequests.Add((chatId, name));
            return Task.FromResult(new TelegramForumTopicCreationResult(123, name));
        }
    }

    private sealed class FakeAudioTranscriptionService : IAudioTranscriptionService
    {
        public string Transcript { get; set; } = "transcribed text";

        public Exception? Exception { get; set; }

        public TaskCompletionSource<string>? Pending { get; set; }

        public Task<string> TranscribeAsync(string audioFilePath, CancellationToken cancellationToken)
        {
            if (Exception is not null)
            {
                throw Exception;
            }

            if (Pending is not null)
            {
                return Pending.Task;
            }

            return Task.FromResult(Transcript);
        }
    }

    private sealed class FakeOutboundTelegramQueue : IOutboundTelegramQueue
    {
        public TelegramOutboundQueueStatus Status { get; set; } = new(0, 0, 0, 0, null, null, null, []);

        public ValueTask EnqueueAsync(OutboundTelegramMessage message, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;

        public Task<TelegramOutboundQueueStatus> GetStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(Status);
    }

    private sealed class TestTelegramBotMessageSender : ITelegramBotMessageSender
    {
        public List<SentTelegramMessage> Sent { get; } = [];

        public List<EditedTelegramMessage> Edited { get; } = [];

        public Queue<Exception> EditFailures { get; } = new();

        public List<CallbackAnswer> CallbackAnswers { get; } = [];

        public List<TelegramMessageReaction> Reactions { get; } = [];

        public List<int> DeletedMessageIds { get; } = [];

        public bool DeleteSucceeds { get; set; }

        public Task SendTextMessageAsync(
            TelegramConversationScope conversation,
            string text,
            IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
            CancellationToken cancellationToken,
            TelegramDebugMessageContext? debugContext = null)
        {
            Sent.Add(new SentTelegramMessage(conversation, text, buttons));
            return Task.CompletedTask;
        }

        public Task<int?> SendTextMessageAndGetIdAsync(
            TelegramConversationScope conversation,
            string text,
            IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
            CancellationToken cancellationToken,
            TelegramDebugMessageContext? debugContext = null)
        {
            Sent.Add(new SentTelegramMessage(conversation, text, buttons));
            return Task.FromResult<int?>(Sent.Count);
        }

        public Task EditTextMessageAsync(
            TelegramConversationScope conversation,
            int messageId,
            string text,
            IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? buttons,
            CancellationToken cancellationToken,
            TelegramDebugMessageContext? debugContext = null)
        {
            Edited.Add(new EditedTelegramMessage(conversation, messageId, text, buttons));
            if (EditFailures.TryDequeue(out Exception? exception))
            {
                throw exception;
            }

            return Task.CompletedTask;
        }

        public Task AnswerCallbackQueryAsync(string callbackQueryId, string? text, CancellationToken cancellationToken)
        {
            CallbackAnswers.Add(new CallbackAnswer(callbackQueryId, text));
            return Task.CompletedTask;
        }

        public Task AcknowledgeMessageAsync(TelegramMessageAcknowledgement acknowledgement, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task SendTypingActionAsync(TelegramConversationScope conversation, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task ReactToMessageAsync(TelegramMessageReaction reaction, CancellationToken cancellationToken)
        {
            Reactions.Add(reaction);
            return Task.CompletedTask;
        }

        public Task<bool> TryDeleteMessageAsync(long chatId, int messageId, CancellationToken cancellationToken)
        {
            if (DeleteSucceeds)
            {
                DeletedMessageIds.Add(messageId);
            }

            return Task.FromResult(DeleteSucceeds);
        }
    }

    private sealed record SentTelegramMessage(
        TelegramConversationScope Conversation,
        string Text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? Buttons);

    private sealed record EditedTelegramMessage(
        TelegramConversationScope Conversation,
        int MessageId,
        string Text,
        IReadOnlyList<IReadOnlyList<TelegramReplyButton>>? Buttons);

    private sealed record CallbackAnswer(string CallbackQueryId, string? Text);
}
