using System.Text.Json;
using Incursa.Codex.Telegram.Models;
using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Services;
using Incursa.Codex.Telegram.Telegram;
using Microsoft.Extensions.Logging.Abstractions;

namespace Incursa.Codex.Telegram.Tests;

public sealed class TelegramTurnOutputRelayTests
{
    [Fact]
    public async Task PublishTurnEventAsync_IgnoresEventsWithoutThreadId()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramTurnOutputRelay relay = CreateRelay(queue, new TelegramThreadFollowRegistry());

        await relay.PublishTurnEventAsync(CreateEntry(threadId: " "), CancellationToken.None);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task PublishTurnEventAsync_DoesNothingWhenThreadIsNotFollowed()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramTurnOutputRelay relay = CreateRelay(queue, new TelegramThreadFollowRegistry());

        await relay.PublishTurnEventAsync(CreateEntry(body: "visible update"), CancellationToken.None);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task PublishTurnEventAsync_RestoresFollowerFromPersistedStateForLiveCard()
    {
        using TemporaryDirectory dataRoot = TemporaryDirectory.Create();
        TelegramBotStateStore stateStore = CreateStateStore(dataRoot.Path);
        TelegramConversationScope conversation = new(111, 10);
        await stateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = new();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
            },
            messageSender: sender,
            stateStore: stateStore);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", body: "Tests passed."),
            CancellationToken.None);

        SentTelegramMessage card = Assert.Single(sender.Sent);
        Assert.Equal(conversation, card.Conversation);
        Assert.StartsWith("Working · ", card.Text);
        Assert.Contains(conversation, followRegistry.GetTargets("thread-1"));
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task PublishTurnAcceptedAsync_LiveCardCreatesEditableCardBeforeStreamEvents()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
                LiveCardMinEditIntervalSeconds = 0,
            },
            messageSender: sender);

        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", CancellationToken.None);

        SentTelegramMessage card = Assert.Single(sender.Sent);
        AssertLiveCardShell(card.Text);
        Assert.StartsWith("Working · ", card.Text);
        Assert.DoesNotContain("Progress", card.Text);
        Assert.Empty(queue.Messages);
    }

    [Theory]
    [InlineData(TelegramOutputPresentationMode.Compact)]
    [InlineData(TelegramOutputPresentationMode.Balanced)]
    [InlineData(TelegramOutputPresentationMode.LiveCard)]
    [InlineData(TelegramOutputPresentationMode.FinalOnly)]
    public async Task PreviewAndSuppressedDeltasNeverConsumeTheAnswer(TelegramOutputPresentationMode mode)
    {
        FakeOutboundTelegramQueue queue = new();
        TestTelegramBotMessageSender sender = new();
        var relay = CreateRelay(queue, FollowThread(), outputOptions: new TelegramOutputOptions
        {
            PresentationMode = mode,
            TextFormat = TelegramTextFormat.SafeMarkdownV2,
        }, messageSender: sender);
        const string sentence = "The build passed.";
        const string answer = sentence + "\n\n**Tests** also passed.";

        await relay.PublishTurnEventAsync(CreateEntry(type: "item.agentMessage.delta", body: sentence), default);
        await relay.PublishTurnEventAsync(CreateEntry(type: "turn.finalResponse", body: answer), default);
        await relay.PublishTurnEventAsync(CreateEntry(type: "turn.completed", body: answer + "\n~~ fin ~~"), default);

        var result = Assert.Single(queue.Messages);
        Assert.Equal(answer, result.Text);
        Assert.Equal(TelegramTextFormat.SafeMarkdownV2, result.TextFormat);
        Assert.Equal(CodexOutboundMessageKind.Completion, result.Kind);
        if (mode == TelegramOutputPresentationMode.LiveCard)
        {
            AssertLiveCardShell(Assert.Single(sender.Sent).Text);
            AssertLiveCardShell(sender.Edited.Last().Text, "Done");
            Assert.DoesNotContain("Tests", sender.Edited.Last().Text);
        }
        else
        {
            Assert.Empty(sender.Sent);
            Assert.Empty(sender.Edited);
        }
    }

    [Fact]
    public async Task FinalOnlyFlushesTheFullStreamWhenCompletionHasNoBody()
    {
        FakeOutboundTelegramQueue queue = new();
        var relay = CreateRelay(queue, FollowThread(), outputOptions: new TelegramOutputOptions
        {
            PresentationMode = TelegramOutputPresentationMode.FinalOnly,
        });
        await relay.PublishTurnEventAsync(CreateEntry(type: "item.agentMessage.delta", body: "The build passed."), default);
        await relay.PublishTurnEventAsync(CreateEntry(type: "item.agentMessage.delta", body: "\n\nMore."), default);
        await relay.PublishTurnEventAsync(CreateEntry(type: "turn.completed", body: null), default);
        Assert.Equal("The build passed.\n\nMore.", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task QuietLiveCardShowsElapsedTimeAndStopsAfterCompletion()
    {
        FakeOutboundTelegramQueue queue = new();
        TestTelegramBotMessageSender sender = new();
        var relay = CreateRelay(queue, FollowThread(), outputOptions: new TelegramOutputOptions
        {
            PresentationMode = TelegramOutputPresentationMode.LiveCard,
        }, messageSender: sender);
        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", default);
        var start = DateTimeOffset.UtcNow;
        var interval = TimeSpan.FromSeconds(30);
        await relay.PublishTimedPulseAsync("thread-1", "turn-1", start, start + interval, interval, default);
        Assert.Equal("Working · 30s", Assert.Single(sender.Edited).Text);
        await relay.PublishTurnEventAsync(CreateEntry(type: "turn.completed", body: "Answer."), default);
        await relay.PublishTimedPulseAsync("thread-1", "turn-1", start, start.AddMinutes(2), interval, default);
        Assert.Single(sender.Sent);
        Assert.Equal(2, sender.Edited.Count);
        AssertLiveCardShell(sender.Edited.Last().Text, "Done");
        Assert.Equal("Answer.", Assert.Single(queue.Messages).Text);

        await relay.PublishTurnAcceptedAsync("thread-1", "turn-2", default);
        Assert.Equal(2, sender.Sent.Count);
        AssertLiveCardShell(sender.Sent.Last().Text);
    }

    [Fact]
    public async Task PreviewKeepsWordsTogetherAndDoesNotExposeInternalCommandArguments()
    {
        FakeOutboundTelegramQueue queue = new();
        TestTelegramBotMessageSender sender = new();
        var relay = CreateRelay(queue, FollowThread(), outputOptions: new TelegramOutputOptions
        {
            PresentationMode = TelegramOutputPresentationMode.LiveCard,
            LiveCardMinEditIntervalSeconds = 0,
        }, messageSender: sender);

        await relay.PublishTurnEventAsync(CreateEntry(type: "item.agentMessage.delta", body: "Checking"), default);
        await relay.PublishTurnEventAsync(CreateEntry(type: "item.agentMessage.delta", body: " the build."), default);
        await relay.PublishTurnEventAsync(CreateEntry(type: "item.agentMessage.delta", body: " N"), default);
        await relay.PublishTurnEventAsync(CreateEntry(type: "item.command", body: "internal data", isInternal: true,
            metadata: new Dictionary<string, string?> { ["command"] = "private argument" }), default);

        var card = sender.Edited.Last().Text;
        Assert.Contains("Checking the build.", card);
        Assert.Contains("Running a command", card);
        Assert.DoesNotContain("private argument", card);
        Assert.DoesNotContain("internal data", card);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task PreviewTruncatesAtGraphemeBoundaries()
    {
        TestTelegramBotMessageSender sender = new();
        var relay = CreateRelay(new FakeOutboundTelegramQueue(), FollowThread(), outputOptions: new TelegramOutputOptions
        {
            PresentationMode = TelegramOutputPresentationMode.LiveCard,
        }, messageSender: sender);

        var prefix = new string('a', 158);
        await relay.PublishTurnEventAsync(CreateEntry(type: "item.message", body: prefix + "\U0001F4C2more"), default);
        Assert.EndsWith(prefix + "…", Assert.Single(sender.Sent).Text);
    }

    [Fact]
    public async Task FailureShowsTheReasonWithoutProtocolDetails()
    {
        FakeOutboundTelegramQueue queue = new();
        var relay = CreateRelay(queue, FollowThread(), outputOptions: new TelegramOutputOptions
        {
            PresentationMode = TelegramOutputPresentationMode.FinalOnly,
        });
        await relay.PublishTurnEventAsync(CreateEntry(type: "turn.failed", title: "Turn failed", severity: "danger",
            subtitle: "Codex failure terminal event observed.", body: "The model is unavailable."), default);
        Assert.Equal("Turn failed" + Environment.NewLine + "The model is unavailable.", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task BalancedAcknowledgesTheSameRequestOnlyOnce()
    {
        FakeOutboundTelegramQueue queue = new();
        var relay = CreateRelay(queue, FollowThread(), outputOptions: new TelegramOutputOptions
        {
            PresentationMode = TelegramOutputPresentationMode.Balanced,
        });
        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", default);
        await relay.PublishTurnEventAsync(CreateEntry(type: "turn.started", title: "Turn started", body: null), default);
        Assert.Equal("Working on it.", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task CardCallbacksFitTheTelegramByteLimitWithLongUnicodeSessionIds()
    {
        string id = string.Concat(Enumerable.Repeat("\U0001F4C2", 30));
        var registry = new TelegramThreadFollowRegistry();
        registry.FollowThread(new TelegramConversationScope(1234, 55), id);
        TestTelegramBotMessageSender sender = new();
        var relay = CreateRelay(new(), registry, outputOptions: new TelegramOutputOptions
        {
            PresentationMode = TelegramOutputPresentationMode.LiveCard,
        }, messageSender: sender);
        await relay.PublishTurnAcceptedAsync(id, "turn-1", default);
        var buttons = Assert.Single(Assert.Single(sender.Sent).Buttons!);
        Assert.Equal(2, buttons.Count);
        Assert.All(buttons, button =>
        {
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(button.CallbackData), 1, 64);
            Assert.StartsWith(button.CallbackData.Split(':')[1], id);
        });
    }

    [Fact]
    public async Task PublishTurnEventAsync_CompactModeSendsThrottledProgressPulseWithoutLiveCard()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            options: new TelegramOutboundOptions { IncludeProgressMessages = true },
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.Compact,
                CompactPulseIntervalSeconds = 30,
            },
            messageSender: sender);

        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", body: "Running tests."),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", body: "Still running tests."),
            CancellationToken.None);

        Assert.Empty(sender.Sent);
        Assert.Empty(sender.Edited);
        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.Equal(CodexOutboundMessageKind.Progress, message.Kind);
        Assert.Equal(OutboundPriority.Low, message.Priority);
        Assert.Contains("Still working" + Environment.NewLine + "Running tests.", message.Text);
    }

    [Theory]
    [InlineData(TelegramOutputPresentationMode.Balanced, 2)]
    [InlineData(TelegramOutputPresentationMode.Compact, 1)]
    [InlineData(TelegramOutputPresentationMode.FinalOnly, 0)]
    public async Task TimedUpdatesSurviveDefaultInternalProgressFiltering(TelegramOutputPresentationMode mode, int expected)
    {
        FakeOutboundTelegramQueue queue = new();
        var relay = CreateRelay(queue, FollowThread(), outputOptions: new TelegramOutputOptions { PresentationMode = mode });
        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", default);
        var start = DateTimeOffset.UtcNow;
        var interval = TimeSpan.FromSeconds(30);
        await relay.PublishTimedPulseAsync("thread-1", "turn-1", start, start + interval, interval, default);
        await relay.PublishTimedPulseAsync("thread-1", "turn-1", start, start.AddSeconds(31), interval, default);
        Assert.Equal(expected, queue.Messages.Count);
        Assert.All(queue.Messages, message => Assert.Equal(CodexOutboundMessageKind.Update, message.Kind));
        if (expected > 0)
        {
            Assert.Contains("Still working", queue.Messages.Last().Text);
        }
    }

    [Fact]
    public async Task PublishTurnEventAsync_BalancedModePublishesMilestoneAndPulsesRoutineProgress()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            options: new TelegramOutboundOptions { IncludeProgressMessages = true },
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.Balanced,
                CompactPulseIntervalSeconds = 30,
            },
            messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.command",
                title: "Command",
                body: "",
                isInternal: true,
                metadata: new Dictionary<string, string?>
                {
                    ["command"] = "dotnet test",
                    ["status"] = "completed",
                }),
            CancellationToken.None);

        OutboundTelegramMessage milestone = Assert.Single(queue.Messages);
        Assert.Equal(CodexOutboundMessageKind.Progress, milestone.Kind);
        Assert.Equal("Command finished", milestone.Text);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", body: "Running tests."),
            CancellationToken.None);

        Assert.Equal(2, queue.Messages.Count);
        Assert.Contains("Still working" + Environment.NewLine + "Running tests.", queue.Messages[1].Text);
        Assert.Equal(OutboundPriority.Low, queue.Messages[1].Priority);
        Assert.Empty(sender.Sent);
        Assert.Empty(sender.Edited);
    }

    [Fact]
    public async Task PublishTurnEventAsync_RestoresFollowerFromPersistedStateForDurableFinalResponse()
    {
        using TemporaryDirectory dataRoot = TemporaryDirectory.Create();
        TelegramBotStateStore stateStore = CreateStateStore(dataRoot.Path);
        TelegramConversationScope conversation = new(111, 10);
        await stateStore.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = new();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, stateStore: stateStore);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.finalResponse", title: "Final response", body: "Recovered final answer."),
            CancellationToken.None);

        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.Equal(conversation.ChatId, message.ChatId);
        Assert.Equal(conversation.MessageThreadId, message.MessageThreadId);
        Assert.Equal(CodexOutboundMessageKind.Completion, message.Kind);
        Assert.Equal("Recovered final answer.", message.Text);
        Assert.Contains(conversation, followRegistry.GetTargets("thread-1"));
    }

    [Fact]
    public async Task PublishTurnEventAsync_LiveCardAllowsEventsWithoutTurnId()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
                LiveCardMinEditIntervalSeconds = 0,
            },
            messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", body: "Started.", turnId: null),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.finalResponse", title: "Final response", body: "Finished.", turnId: "turn-1"),
            CancellationToken.None);

        Assert.Single(sender.Sent);
        Assert.Single(sender.Edited);
        AssertLiveCardShell(sender.Sent.Single().Text);
        Assert.Contains("Started.", sender.Sent.Single().Text);
        AssertLiveCardShell(sender.Edited.Single().Text, "Reply ready");
        Assert.Contains("Reply ready", sender.Edited.Single().Text);
        Assert.DoesNotContain("Turn:", sender.Edited.Single().Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Finished.", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_PublishesVisibleUpdateToEveryFollower()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = new();
        followRegistry.FollowThread(new TelegramConversationScope(111, 10), "thread-1");
        followRegistry.FollowThread(new TelegramConversationScope(222, null), "thread-1");
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.tool_output",
                title: "Tool output",
                subtitle: "dotnet test",
                body: "Tests passed."),
            CancellationToken.None);

        Assert.Equal(2, queue.Messages.Count);
        Assert.All(queue.Messages, message =>
        {
            Assert.Equal("thread-1", message.SessionId);
            Assert.Equal(CodexOutboundMessageKind.Update, message.Kind);
            Assert.Equal(OutboundPriority.Normal, message.Priority);
            Assert.Contains("Tool output", message.Text);
            Assert.Contains("dotnet test", message.Text);
            Assert.Contains("Tests passed.", message.Text);
        });
        Assert.Contains(queue.Messages, message => message.ChatId == 111 && message.MessageThreadId == 10);
        Assert.Contains(queue.Messages, message => message.ChatId == 222 && message.MessageThreadId is null);
    }

    [Fact]
    public async Task PublishTurnEventAsync_LiveCardSuppressesDurableUpdateAndCreatesEditableCard()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
                LiveCardMinEditIntervalSeconds = 1,
            },
            messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", subtitle: "dotnet test", body: "Tests passed."),
            CancellationToken.None);

        Assert.Empty(queue.Messages);
        SentTelegramMessage card = Assert.Single(sender.Sent);
        AssertLiveCardShell(card.Text);
        Assert.StartsWith("Working · ", card.Text);
        Assert.DoesNotContain("Turn:", card.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dotnet test", card.Text);
        Assert.Contains(Environment.NewLine + Environment.NewLine + "Tests passed.", card.Text);
        Assert.Collection(Assert.Single(card.Buttons!),
            button => Assert.Equal(("Updates", "updates:thread-1"), (button.Text, button.CallbackData)),
            button => Assert.Equal(("Controls", "controls:thread-1"), (button.Text, button.CallbackData)));
        Assert.All(card.Buttons!.SelectMany(row => row), button => Assert.True(button.CallbackData.Length <= 64, button.CallbackData));
    }

    [Fact]
    public async Task PublishTurnEventAsync_LiveCardKeepsLatestVisibleOutputForInternalReasoningUpdates()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
                LiveCardMinEditIntervalSeconds = 0,
            },
            messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", subtitle: "dotnet test", body: "Tests passed."),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.reasoning", title: "Item completed", body: "checking", isInternal: true),
            CancellationToken.None);

        Assert.Empty(queue.Messages);
        Assert.Single(sender.Sent);
        Assert.Single(sender.Edited);

        string cardText = sender.Edited.Single().Text;
        AssertLiveCardShell(cardText);
        Assert.Contains("Thinking", cardText);
        Assert.DoesNotContain("Turn:", cardText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Environment.NewLine + Environment.NewLine + "Tests passed.", cardText);
        Assert.DoesNotContain("item.reasoning", cardText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("checking", cardText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublishTurnEventAsync_LiveCardDoesNotReplaceLatestVisibleOutputForRetryNotice()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
                LiveCardMinEditIntervalSeconds = 0,
            },
            messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", body: "Initial update."),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "turn.retry",
                title: "Codex completed without visible output",
                subtitle: "Retrying in 5s (1/3).",
                body: "The original message is still pending.",
                severity: "warning"),
            CancellationToken.None);

        Assert.Empty(queue.Messages);
        Assert.Single(sender.Sent);
        Assert.Single(sender.Edited);

        string cardText = sender.Edited.Single().Text;
        AssertLiveCardShell(cardText);
        Assert.Contains("Retrying in 5s (1/3).", cardText);
        Assert.Contains(Environment.NewLine + Environment.NewLine + "Initial update.", cardText);
        Assert.DoesNotContain("Codex completed without visible output", cardText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("The original message is still pending.", cardText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublishTurnEventAsync_LiveCardReusesSameMessageAcrossTurnChanges()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
                LiveCardMinEditIntervalSeconds = 0,
            },
            messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", body: "First update.", turnId: "turn-1"),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", body: "Second update.", turnId: "turn-2"),
            CancellationToken.None);

        Assert.Empty(queue.Messages);
        Assert.Single(sender.Sent);
        Assert.Single(sender.Edited);

        string cardText = sender.Edited.Single().Text;
        AssertLiveCardShell(cardText);
        Assert.DoesNotContain("Progress", cardText);
        Assert.Contains(Environment.NewLine + Environment.NewLine + "Second update.", cardText);
        Assert.DoesNotContain("Turn:", cardText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("First update.", cardText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublishTurnEventAsync_LiveCardStillQueuesFinalResponseAsDurableOutput()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
            },
            messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.finalResponse", title: "Final response", body: "Here is the answer."),
            CancellationToken.None);

        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.Equal(CodexOutboundMessageKind.Completion, message.Kind);
        Assert.Equal(OutboundPriority.High, message.Priority);
        Assert.Equal("Here is the answer.", message.Text);
        Assert.Single(sender.Sent);
        AssertLiveCardShell(sender.Sent.Single().Text, "Reply ready");
        Assert.Contains("Reply ready", sender.Sent.Single().Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_FinalOnlySuppressesUpdatesButQueuesFinalResponse()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.FinalOnly,
            },
            messageSender: sender);

        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", CancellationToken.None);
        Assert.False(await relay.RepostLiveCardAsync("thread-1", new TelegramConversationScope(1234, 55), "Queued", CancellationToken.None));
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", body: "Noisy update."),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.finalResponse", title: "Final response", body: "Final answer."),
            CancellationToken.None);

        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.Equal(CodexOutboundMessageKind.Completion, message.Kind);
        Assert.Equal("Final answer.", message.Text);
        Assert.Empty(sender.Sent);
        Assert.Empty(sender.Edited);
    }

    [Fact]
    public async Task FinalOnlyPreservesApprovalsAndMissingAnswerNoticeWithoutCards()
    {
        FakeOutboundTelegramQueue queue = new();
        TestTelegramBotMessageSender sender = new();
        var relay = CreateRelay(queue, FollowThread(),
            outputOptions: new TelegramOutputOptions { PresentationMode = TelegramOutputPresentationMode.FinalOnly },
            messageSender: sender);
        await relay.PublishTurnEventAsync(CreateEntry("approval.request", "Approval needed", body: "Allow this action?"), default);
        await relay.PublishTurnEventAsync(CreateEntry("turn.completed", "Turn completed", body: ""), default);
        Assert.Contains(queue.Messages, m => m.Text.Contains("Allow this action?", StringComparison.Ordinal));
        Assert.Contains(queue.Messages, m => m.Text.Contains("Finished without a reply", StringComparison.Ordinal));
        Assert.Empty(sender.Sent);
        Assert.Empty(sender.Edited);
    }

    [Fact]
    public async Task DeletedLiveCardIsReplacedWithoutDuplicatingTheAnswer()
    {
        FakeOutboundTelegramQueue queue = new();
        TestTelegramBotMessageSender sender = new();
        var relay = CreateRelay(queue, FollowThread(),
            outputOptions: new TelegramOutputOptions { PresentationMode = TelegramOutputPresentationMode.LiveCard },
            messageSender: sender);
        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", default);
        sender.EditFailures.Enqueue(new InvalidOperationException("message to edit not found"));
        await relay.PublishTurnEventAsync(CreateEntry("turn.finalResponse", "Final response", body: "Answer."), default);
        Assert.Equal(2, sender.Sent.Count);
        AssertLiveCardShell(sender.Sent.Last().Text, "Reply ready");
        Assert.Equal("Answer.", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_FinalOnlyStillQueuesErrors()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.FinalOnly,
            });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.failed", title: "Turn failed", body: "Codex crashed.", severity: "danger"),
            CancellationToken.None);

        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.Equal(CodexOutboundMessageKind.Error, message.Kind);
        Assert.Equal(OutboundPriority.Critical, message.Priority);
        Assert.Contains("Turn failed", message.Text);
        Assert.Contains("Codex crashed.", message.Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_InterruptedTurnShowsInterruptedStateWithoutLatestSummary()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
                LiveCardMinEditIntervalSeconds = 0,
            },
            messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "turn.interrupted",
                title: "Turn interrupted",
                body: "Codex turn was interrupted.",
                severity: "warning"),
            CancellationToken.None);

        Assert.Empty(queue.Messages);
        Assert.Single(sender.Sent);
        Assert.Empty(sender.Edited);

        string cardText = sender.Sent.Single().Text;
        AssertLiveCardShell(cardText, "Stopped");
        Assert.DoesNotContain("Codex failed", cardText);
        Assert.DoesNotContain("Latest:", cardText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Codex turn was interrupted.", cardText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublishTurnEventAsync_InterruptedTurnAfterFinalResponseShowsCapturedOutputState()
    {
        FakeOutboundTelegramQueue queue = new()
        {
            Status = new TelegramOutboundQueueStatus(
                1,
                1,
                0,
                0,
                null,
                null,
                null,
                [new TelegramOutboundDestinationStatus(1234, 55, "thread-1", 1, 1, 0, null, null, null, null)]),
        };
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
                LiveCardMinEditIntervalSeconds = 0,
            },
            messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.finalResponse", title: "Final response", body: "Final answer before interruption."),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "turn.interrupted",
                title: "Turn interrupted",
                body: "Codex turn was interrupted.",
                severity: "warning"),
            CancellationToken.None);

        Assert.Equal("Final answer before interruption.", Assert.Single(queue.Messages).Text);
        Assert.Single(sender.Sent);
        EditedTelegramMessage edit = Assert.Single(sender.Edited);
        AssertLiveCardShell(edit.Text, "Stopped");
        Assert.Contains("Messages may still be arriving.", edit.Text);
        Assert.DoesNotContain("Codex failed", edit.Text);
        Assert.DoesNotContain("Latest: Codex turn was interrupted.", edit.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingToFinalOnlyFinishesTheExistingCardWithoutRepostingIt(bool missing)
    {
        var sender = new TestTelegramBotMessageSender();
        var mode = new TestTelegramOutputModeState(TelegramOutputPresentationMode.LiveCard);
        var queue = new FakeOutboundTelegramQueue();
        var relay = CreateRelay(queue, FollowThread(), outputModeState: mode, messageSender: sender);
        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", default);
        mode.SetRuntimeMode(TelegramOutputPresentationMode.FinalOnly);
        await relay.PublishTurnEventAsync(CreateEntry(body: "Hidden update"), default);
        Assert.Empty(sender.Edited);
        if (missing)
        {
            sender.EditFailures.Enqueue(new InvalidOperationException("Can't edit this message."));
        }
        await relay.PublishTurnEventAsync(CreateEntry(type: "turn.completed", body: "Answer"), default);
        Assert.Equal("Answer", Assert.Single(queue.Messages).Text);
        Assert.Single(sender.Sent);
        var edit = Assert.Single(sender.Edited);
        Assert.Equal(1, edit.MessageId);
        AssertLiveCardShell(edit.Text, "Done");

        await relay.PublishTurnAcceptedAsync("thread-1", "turn-2", default);
        await relay.PublishTurnEventAsync(CreateEntry(type: "turn.completed", turnId: "turn-2", body: "Second"), default);
        Assert.Single(sender.Sent);
        Assert.Single(sender.Edited);
        mode.SetRuntimeMode(TelegramOutputPresentationMode.LiveCard);
        await relay.PublishTurnAcceptedAsync("thread-1", "turn-3", default);
        Assert.Equal(2, sender.Sent.Count);
        AssertLiveCardShell(sender.Sent.Last().Text);
        Assert.Single(sender.Edited);
    }

    [Fact]
    public async Task CoveredCardMovesOnceThenOnlyTheNewestCardReceivesUpdates()
    {
        using var temp = TemporaryDirectory.Create();
        var store = CreateStateStore(temp.Path);
        var scope = new TelegramConversationScope(1234, 55);
        await store.SetActiveSessionIdAsync(scope, "thread-1", default);
        var context = new TelegramMessageContextStore();
        var sender = new TestTelegramBotMessageSender();
        var queue = new FakeOutboundTelegramQueue();
        var relay = CreateRelay(queue, FollowThread(), outputOptions: new() { PresentationMode = TelegramOutputPresentationMode.LiveCard },
            messageSender: sender, stateStore: store, context: context);
        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", default);
        var start = DateTimeOffset.UtcNow;
        Task Check(int seconds) => relay.CheckCardPositionAsync("thread-1", "turn-1", start.AddSeconds(seconds), default);
        await context.RecordAsync(new(scope, 12, TelegramMessageAuthor.Bot, "Menu", start), default);
        await Check(20);
        Assert.Single(sender.Sent);
        await context.RecordAsync(new(scope, 13, TelegramMessageAuthor.Bot, "Queue", start), default);
        await Check(2);
        Assert.Single(sender.Sent);
        await Task.WhenAll(Check(20), Check(20));
        Assert.Equal(2, sender.Sent.Count);
        var old = Assert.Single(sender.Edited);
        Assert.Equal(1, old.MessageId);
        Assert.Equal("Progress continues below.", old.Text);
        Assert.Empty(old.Buttons!);
        await Check(55);
        Assert.Equal(2, sender.Sent.Count);
        await relay.RepostLiveCardAsync("thread-1", scope, "Queued operator input.", default);
        Assert.Equal(2, sender.Edited.Last().MessageId);
        Assert.Contains("Next message queued", sender.Edited.Last().Text);
        await relay.PublishTurnEventAsync(CreateEntry(type: "turn.finalResponse", body: "Complete."), default);
        await Check(121);
        Assert.False(await relay.RestoreLiveCardAsync("thread-1", "turn-1", scope, default));
        Assert.Equal(2, sender.Sent.Count);
        Assert.Equal("Complete.", Assert.Single(queue.Messages).Text);
    }

    [Theory]
    [InlineData("question")]
    [InlineData("different session")]
    [InlineData("disabled")]
    [InlineData("group")]
    [InlineData("delivery delayed")]
    [InlineData("global backoff")]
    [InlineData("terminal")]
    [InlineData("quiet")]
    public async Task CoveredCardWaitsWhenItShouldNotMove(string reason)
    {
        using var temp = TemporaryDirectory.Create();
        var store = CreateStateStore(temp.Path);
        var scope = new TelegramConversationScope(reason == "group" ? -1234 : 1234, 55);
        var registry = new TelegramThreadFollowRegistry();
        registry.FollowThread(scope, "thread-1");
        await store.SetActiveSessionIdAsync(scope, reason == "different session" ? "other" : "thread-1", default);
        var context = new TelegramMessageContextStore();
        var sender = new TestTelegramBotMessageSender();
        var queue = new FakeOutboundTelegramQueue();
        var mode = new TestTelegramOutputModeState(TelegramOutputPresentationMode.LiveCard);
        var relay = CreateRelay(queue, registry, outputOptions: new() { KeepLiveCardRecent = reason != "disabled" },
            outputModeState: mode, messageSender: sender, stateStore: store, context: context);
        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", default);
        var now = DateTimeOffset.UtcNow.AddMinutes(1);
        await context.RecordAsync(new(scope, 20, TelegramMessageAuthor.Bot, new string('a', 500), now), default);
        switch (reason)
        {
            case "question":
                await relay.PublishTurnEventAsync(CreateEntry(type: "plan.question", title: "Waiting for input"), default);
                break;
            case "terminal":
                await relay.PublishTurnEventAsync(CreateEntry(type: "turn.completed", body: "Answer"), default);
                break;
            case "quiet":
                mode.SetRuntimeMode(TelegramOutputPresentationMode.FinalOnly);
                break;
            case "global backoff":
                queue.Status = new(0, 0, 0, 0, null, null, now.AddMinutes(1), []);
                break;
            case "delivery delayed":
                queue.Status = new(0, 0, 0, 0, null, null, null, [new(1234, 55, "thread-1", 0, 0, 0, null, null, now.AddMinutes(1), null)]);
                break;
        }
        await relay.CheckCardPositionAsync("thread-1", "turn-1", now, default);
        Assert.Single(sender.Sent);
        Assert.DoesNotContain(sender.Edited, edit => edit.Text == "Progress continues below.");
    }

    [Fact]
    public async Task FailedMoveKeepsTheOriginalCardAndThrottlesRetries()
    {
        using var temp = TemporaryDirectory.Create();
        var store = CreateStateStore(temp.Path);
        var scope = new TelegramConversationScope(1234, 55);
        await store.SetActiveSessionIdAsync(scope, "thread-1", default);
        var context = new TelegramMessageContextStore();
        var sender = new TestTelegramBotMessageSender();
        var relay = CreateRelay(new FakeOutboundTelegramQueue(), FollowThread(), outputOptions: new() { PresentationMode = TelegramOutputPresentationMode.LiveCard },
            messageSender: sender, stateStore: store, context: context);
        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", default);
        var now = DateTimeOffset.UtcNow.AddSeconds(20);
        await context.RecordAsync(new(scope, 9, TelegramMessageAuthor.Bot, new string('x', 500), now), default);
        sender.FailNextSend = true;
        await relay.CheckCardPositionAsync("thread-1", "turn-1", now, default);
        Assert.False(sender.FailNextSend);
        await relay.CheckCardPositionAsync("thread-1", "turn-1", now.AddSeconds(10), default);
        await relay.RepostLiveCardAsync("thread-1", scope, "Queued operator input.", default);
        Assert.Single(sender.Sent);
        Assert.Equal(1, Assert.Single(sender.Edited).MessageId);
        await relay.CheckCardPositionAsync("thread-1", "turn-1", now.AddSeconds(61), default);
        Assert.Equal(2, sender.Sent.Count);
    }

    [Fact]
    public async Task RestoreReplacesOnlyTheSelectedLiveCardAndRedirectsSubsequentEdits()
    {
        var sender = new TestTelegramBotMessageSender();
        var relay = CreateRelay(new FakeOutboundTelegramQueue(), FollowThread(),
            outputOptions: new TelegramOutputOptions { PresentationMode = TelegramOutputPresentationMode.LiveCard },
            messageSender: sender);
        var scope = new TelegramConversationScope(1234, 55);
        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", default);
        Assert.False(await relay.RestoreLiveCardAsync("thread-1", "turn-2", scope, default));
        Assert.False(await relay.RestoreLiveCardAsync("thread-1", "turn-1", new(1234, 56), default));
        Assert.True(await relay.RestoreLiveCardAsync("thread-1", "turn-1", scope, default));
        Assert.Equal(2, sender.Sent.Count);
        Assert.True(await relay.RepostLiveCardAsync("thread-1", scope, "Follow-up", default));
        Assert.Equal("Progress continues below.", sender.Edited[0].Text);
        Assert.Equal(2, sender.Edited.Last().MessageId);
    }

    [Fact]
    public async Task RepostLiveCardAsync_UpdatesExistingLiveCardWhenLiveCardExists()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
                LiveCardMinEditIntervalSeconds = 0,
            },
            messageSender: sender);

        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", CancellationToken.None);
        bool reposted = await relay.RepostLiveCardAsync(
            "thread-1",
            new TelegramConversationScope(1234, 55),
            "Queued operator input.",
            CancellationToken.None);

        Assert.True(reposted);
        Assert.Single(sender.Sent);
        Assert.Single(sender.Edited);
        AssertLiveCardShell(sender.Edited.Single().Text);
        Assert.Contains("Next message queued", sender.Edited.Single().Text);
        Assert.DoesNotContain("Queued operator input.", sender.Edited.Single().Text);
    }

    [Fact]
    public async Task RepostLiveCardAsync_WaitsForPendingOutboundBeforeEditingExistingCard()
    {
        FakeOutboundTelegramQueue queue = new();
        queue.StatusSequence.Enqueue(
            new TelegramOutboundQueueStatus(
                1,
                1,
                0,
                11,
                new TelegramDestinationKey(1234, 55),
                DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
                null,
                [
                    new TelegramOutboundDestinationStatus(
                        1234,
                        55,
                        "thread-1",
                        PendingMessageCount: 1,
                        PendingChunkCount: 0,
                        PendingCharacterCount: 11,
                        FirstPendingUtc: DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
                        LastEnqueuedUtc: DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
                        ChatBackoffUntilUtc: null,
                        LastSentUtc: null),
                ]));
        queue.StatusSequence.Enqueue(new TelegramOutboundQueueStatus(0, 0, 0, 0, null, null, null, []));
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
                LiveCardMinEditIntervalSeconds = 0,
            },
            messageSender: sender);

        await relay.PublishTurnAcceptedAsync("thread-1", "turn-1", CancellationToken.None);
        bool reposted = await relay.RepostLiveCardAsync(
            "thread-1",
            new TelegramConversationScope(1234, 55),
            "Queued operator input.",
            CancellationToken.None);

        Assert.True(reposted);
        Assert.True(queue.StatusCalls >= 2);
        Assert.Single(sender.Sent);
        Assert.Single(sender.Edited);
        AssertLiveCardShell(sender.Edited.Single().Text);
    }

    [Fact]
    public async Task RepostLiveCardAsync_CreatesFreshCopyWhenNoLiveCardExists()
    {
        FakeOutboundTelegramQueue queue = new();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            FollowThread(),
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
            },
            messageSender: sender);

        bool reposted = await relay.RepostLiveCardAsync(
            "thread-1",
            new TelegramConversationScope(1234, 55),
            "Queued operator input.",
            CancellationToken.None);

        Assert.True(reposted);
        Assert.Empty(queue.Messages);
        SentTelegramMessage card = Assert.Single(sender.Sent);
        AssertLiveCardShell(card.Text);
        Assert.StartsWith("Working · ", card.Text);
        Assert.DoesNotContain("Progress", card.Text);
        Assert.DoesNotContain("Queued operator input.", card.Text);
        Assert.Empty(sender.Edited);
    }

    [Fact]
    public async Task PublishTurnEventAsync_LiveCardEditsExistingCardAfterFinalResponseToKeepItVisible()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TestTelegramBotMessageSender sender = new();
        TelegramTurnOutputRelay relay = CreateRelay(
            queue,
            followRegistry,
            outputOptions: new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.LiveCard,
            },
            messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.tool_output", title: "Tool output", body: "Initial update."),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.finalResponse", title: "Final response", body: "Final answer after replacement."),
            CancellationToken.None);

        Assert.Single(sender.Sent);
        Assert.Single(sender.Edited);
        Assert.Contains("Initial update.", sender.Sent.Single().Text);
        AssertLiveCardShell(sender.Edited.Single().Text, "Reply ready");
        Assert.Contains("Reply ready", sender.Edited.Single().Text);
        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.Equal(CodexOutboundMessageKind.Completion, message.Kind);
        Assert.Equal("Final answer after replacement.", message.Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_FullCaptureRecordsNormalizedCodexEventBody()
    {
        using TemporaryDirectory dataRoot = TemporaryDirectory.Create();
        TelegramDebugTraceStore traceStore = CreateTraceStore(dataRoot.Path);
        traceStore.EnableFullCapture(TimeSpan.FromMinutes(30));
        string traceId = traceStore.CreateTraceId();
        await traceStore.BindTurnAsync(traceId, "thread-1", "turn-1", CancellationToken.None);
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, traceStore: traceStore);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.finalResponse", title: "Final response", body: "captured final answer"),
            CancellationToken.None);

        string path = traceStore.GetTracePath(traceId, DateTimeOffset.Parse("2026-05-04T00:00:00Z"));
        string line = Assert.Single(await File.ReadAllLinesAsync(path, CancellationToken.None));
        using JsonDocument document = JsonDocument.Parse(line);
        JsonElement root = document.RootElement;
        Assert.Equal("codex.event", root.GetProperty("kind").GetString());
        Assert.Equal("CodexNormalizedEvent", root.GetProperty("source").GetString());
        Assert.Equal("captured final answer", root.GetProperty("textBody").GetString());
    }

    [Fact]
    public async Task PublishTurnEventAsync_ExplicitImageMediaQueuesTelegramFilePayload()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        string filePath = Path.Combine(temp.Path, "browser-shot.png");
        await File.WriteAllBytesAsync(filePath, [0x89, 0x50, 0x4e, 0x47], CancellationToken.None);
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.image_view",
                title: "Image",
                body: null,
                metadata: new Dictionary<string, string?>
                {
                    ["explicitMediaKind"] = "image-view",
                    ["path"] = filePath,
                }),
            CancellationToken.None);

        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.Equal(CodexOutboundMessageKind.Update, message.Kind);
        Assert.Equal(OutboundPriority.High, message.Priority);
        Assert.Equal("browser-shot.png", message.Text);
        Assert.NotNull(message.File);
        Assert.Equal(TelegramOutboundFileKind.Photo, message.File.Kind);
        Assert.Equal(filePath, message.File.Path);
        Assert.Equal("browser-shot.png", message.File.FileName);
        Assert.Equal("image/png", message.File.ContentType);
    }

    [Fact]
    public async Task PublishTurnEventAsync_ExplicitGifMediaQueuesDocumentPayload()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        string filePath = Path.Combine(temp.Path, "animation.gif");
        await File.WriteAllBytesAsync(filePath, [0x47, 0x49, 0x46], CancellationToken.None);
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.image_generation",
                title: "Generated image",
                body: null,
                metadata: new Dictionary<string, string?>
                {
                    ["explicitMediaKind"] = "image-generation",
                    ["result"] = filePath,
                }),
            CancellationToken.None);

        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.NotNull(message.File);
        Assert.Equal(TelegramOutboundFileKind.Document, message.File.Kind);
        Assert.Equal("image/gif", message.File.ContentType);
    }

    [Fact]
    public async Task PublishTurnEventAsync_ExplicitBase64ImageMediaMaterializesTelegramFilePayload()
    {
        byte[] imageBytes = new byte[160];
        byte[] pngSignature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        pngSignature.CopyTo(imageBytes, 0);
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.image_generation",
                title: "Generated image",
                body: null,
                metadata: new Dictionary<string, string?>
                {
                    ["explicitMediaKind"] = "image-generation",
                    ["id"] = "ig-test",
                    ["result"] = Convert.ToBase64String(imageBytes),
                }),
            CancellationToken.None);

        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.NotNull(message.File);
        Assert.Equal(TelegramOutboundFileKind.Photo, message.File.Kind);
        Assert.Equal("codex-image-ig-test.png", message.File.FileName);
        Assert.Equal("image/png", message.File.ContentType);
        Assert.True(File.Exists(message.File.Path));
        Assert.Equal(imageBytes, await File.ReadAllBytesAsync(message.File.Path, CancellationToken.None));

        File.Delete(message.File.Path);
    }

    [Theory]
    [InlineData("turn.completed", "info", 1)]
    [InlineData("turn.failed", "danger", 2)]
    public async Task PublishTurnEventAsync_TerminalEventReactsToRegisteredSourceMessage(
        string eventType,
        string severity,
        int expectedReaction)
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnReactionRegistry reactionRegistry = new();
        TestTelegramBotMessageSender sender = new();
        reactionRegistry.Register("thread-1", "turn-1", new TelegramConversationScope(1234, 55), 42);
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, reactionRegistry: reactionRegistry, messageSender: sender);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: eventType,
                title: eventType,
                body: null,
                severity: severity),
            CancellationToken.None);

        TelegramMessageReaction reaction = Assert.Single(sender.Reactions);
        Assert.Equal(new TelegramConversationScope(1234, 55), reaction.Conversation);
        Assert.Equal(42, reaction.MessageId);
        Assert.Equal((TelegramMessageReactionKind)expectedReaction, reaction.Kind);
    }

    [Fact]
    public async Task PublishTurnEventAsync_ContinuesAfterOneDestinationFailsToEnqueue()
    {
        FakeOutboundTelegramQueue queue = new();
        queue.Exceptions.Enqueue(new InvalidOperationException("queue unavailable"));
        TelegramThreadFollowRegistry followRegistry = new();
        followRegistry.FollowThread(new TelegramConversationScope(111, null), "thread-1");
        followRegistry.FollowThread(new TelegramConversationScope(222, null), "thread-1");
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(CreateEntry(body: "still deliver to another chat"), CancellationToken.None);

        Assert.Single(queue.Messages);
        Assert.True(queue.Messages.Single().ChatId is 111 or 222);
    }

    [Fact]
    public async Task PublishTurnEventAsync_FormatsInternalCommandProgressWhenProgressRelayIsEnabled()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.command",
                title: "Internal command",
                isInternal: true,
                metadata: new Dictionary<string, string?>
                {
                    ["command"] = "dotnet test tests/Incursa.Codex.Telegram.Tests",
                    ["status"] = "completed",
                }),
            CancellationToken.None);

        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.Equal(CodexOutboundMessageKind.Progress, message.Kind);
        Assert.Equal(OutboundPriority.Low, message.Priority);
        Assert.Equal("Command finished: dotnet test tests/Incursa.Codex.Telegram.Tests", message.Text);
    }

    [Theory]
    [InlineData("turn.started", null, null, null, null, "Working on it.")]
    [InlineData("item.command", "dotnet build", "status", "running", null, "Running command: dotnet build")]
    [InlineData("item.command", "dotnet test", "status", "failed", null, "Command failed: dotnet test")]
    [InlineData("item.command", "dotnet pack", "exitCode", "2", null, "Command failed (2): dotnet pack")]
    [InlineData("item.tool", "shell", "status", "running", null, "Using tool: shell [running]")]
    [InlineData("item.file_change", "3", "status", "completed", null, "File changes: 3 [completed]")]
    [InlineData("item.web_search", "telegram bot api", null, null, null, "Web search: telegram bot api")]
    [InlineData("item.progress", null, null, null, "Installing packages", "Progress: Installing packages")]
    public async Task PublishTurnEventAsync_FormatsInternalProgressVariants(
        string type,
        string? primaryValue,
        string? secondaryKey,
        string? secondaryValue,
        string? subtitle,
        string expectedText)
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);
        Dictionary<string, string?> metadata = [];
        switch (type)
        {
            case "item.command":
                metadata["command"] = primaryValue;
                break;
            case "item.tool":
                metadata["tool"] = primaryValue;
                break;
            case "item.file_change":
                metadata["changeCount"] = primaryValue;
                break;
            case "item.web_search":
                metadata["query"] = primaryValue;
                break;
        }

        if (secondaryKey is not null)
        {
            metadata[secondaryKey] = secondaryValue;
        }

        await relay.PublishTurnEventAsync(
            CreateEntry(type: type, title: "Internal progress", subtitle: subtitle, isInternal: true, metadata: metadata),
            CancellationToken.None);

        Assert.Equal(expectedText, Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_FormatsInternalMcpToolProgress()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.mcp_tool",
                title: "MCP tool",
                isInternal: true,
                metadata: new Dictionary<string, string?>
                {
                    ["server"] = "github",
                    ["tool"] = "search_issues",
                    ["status"] = "completed",
                }),
            CancellationToken.None);

        Assert.Equal("Using MCP tool: github/search_issues [completed]", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_OmitsWhitespaceStatusSuffixFromInternalToolProgress()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.tool",
                title: "Tool",
                isInternal: true,
                metadata: new Dictionary<string, string?>
                {
                    ["tool"] = "shell",
                    ["status"] = " ",
                }),
            CancellationToken.None);

        Assert.Equal("Using tool: shell", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_TruncatesLongInternalCommandProgress()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);
        string command = new('x', 2100);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.command",
                title: "Command",
                isInternal: true,
                metadata: new Dictionary<string, string?>
                {
                    ["command"] = command,
                    ["status"] = "running",
                }),
            CancellationToken.None);

        string text = Assert.Single(queue.Messages).Text;
        Assert.StartsWith("Running command: ", text, StringComparison.Ordinal);
        Assert.EndsWith("...", text, StringComparison.Ordinal);
        Assert.True(text.Length < command.Length);
    }

    [Fact]
    public async Task PublishTurnEventAsync_FormatsDangerousInternalEventAsError()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.internal_error", title: "Internal error", body: "tool crashed", severity: "danger", isInternal: true),
            CancellationToken.None);

        OutboundTelegramMessage message = Assert.Single(queue.Messages);
        Assert.Equal(CodexOutboundMessageKind.Error, message.Kind);
        Assert.Equal(OutboundPriority.Critical, message.Priority);
        Assert.Equal("Codex error" + Environment.NewLine + "Internal error" + Environment.NewLine + "tool crashed", message.Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_SuppressesInternalReasoningNoise()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.reasoning",
                title: "Reasoning",
                subtitle: "Reasoning (high)",
                isInternal: true),
            CancellationToken.None);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task PublishTurnEventAsync_SuppressesInternalContextCompactionNoise()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "item.compaction",
                title: "Context compaction",
                subtitle: "Context compaction",
                isInternal: true),
            CancellationToken.None);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task PublishTurnEventAsync_PublishesAgentDeltasAndOnlyUnpublishedFinalResponseText()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 5,
            AgentMessageUpdateMaxChars = 12,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "hello world.\nremaining"),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.finalResponse", title: "Final response", body: "hello world.\nremaining", severity: "success"),
            CancellationToken.None);

        Assert.Collection(
            queue.Messages,
            message =>
            {
                Assert.Equal(CodexOutboundMessageKind.Update, message.Kind);
                Assert.Equal(OutboundPriority.High, message.Priority);
                Assert.Equal("hello world.", message.Text);
            },
            message =>
            {
                Assert.Equal(CodexOutboundMessageKind.Completion, message.Kind);
                Assert.Equal(OutboundPriority.High, message.Priority);
                Assert.Equal("remaining", message.Text);
            });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task PublishTurnEventAsync_IgnoresEmptyAgentMessageDelta(string? delta)
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 1,
            AgentMessageUpdateMaxChars = 80,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: delta),
            CancellationToken.None);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task PublishTurnEventAsync_DoesNotPublishCompletionTitleWhenAllAgentTextWasAlreadyPublished()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 5,
            AgentMessageUpdateMaxChars = 20,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "all done.\n"),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.completed", title: "Turn completed", body: "all done.", severity: "success"),
            CancellationToken.None);

        var delivered = Assert.Single(queue.Messages);
        Assert.Equal("all done.", delivered.Text);
        Assert.Equal(CodexOutboundMessageKind.Update, delivered.Kind);
    }

    [Fact]
    public async Task PublishTurnEventAsync_DoesNotRepeatAlreadyPublishedFinalResponseWithLegacyMarker()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 5,
            AgentMessageUpdateMaxChars = 20,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "all done.\n"),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.completed", title: "Turn completed", body: "all done.\n\n~~ fin ~~", severity: "success"),
            CancellationToken.None);

        var delivered = Assert.Single(queue.Messages);
        Assert.Equal("all done.", delivered.Text);
        Assert.Equal(CodexOutboundMessageKind.Update, delivered.Kind);
    }

    [Fact]
    public async Task PublishTurnEventAsync_PublishesShortAgentProgressWithDefaultThresholds()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "hello world."),
            CancellationToken.None);

        Assert.Equal("hello world.", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_RecordsAssistantTextVisibleInTelegram()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        CodexSessionEventLog eventLog = new();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, eventLog: eventLog);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "visible text.", turnId: "turn-1"),
            CancellationToken.None);

        Assert.True(eventLog.HasVisibleAssistantOutput("thread-1", "turn-1"));
        Assert.Contains(eventLog.GetRecent("thread-1", 5), evt => evt.Type == "telegram.assistant.visible");
    }

    [Fact]
    public async Task PublishTurnEventAsync_FlushesUnpublishedAgentTextWhenCompletionHasNoBody()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 20,
            AgentMessageUpdateMaxChars = 50,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "short final"),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.completed", title: "Turn completed", body: null, severity: "success"),
            CancellationToken.None);

        Assert.Equal("short final", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_DoesNotRepeatPublishedPrefixWhenFinalResponseExtendsStream()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "The scaffold is in place."),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(
                type: "turn.finalResponse",
                title: "Final response",
                body: "The scaffold is in place.\n\nI'm validating it now with the solution build/test path before I touch Git history or GitHub, because it's cheaper to fix any project-shape mistakes before the repo is published.",
                severity: "success"),
            CancellationToken.None);

        Assert.Collection(
            queue.Messages,
            message =>
            {
                Assert.Equal(CodexOutboundMessageKind.Update, message.Kind);
                Assert.Equal("The scaffold is in place.", message.Text);
            },
            message =>
            {
                Assert.Equal(CodexOutboundMessageKind.Completion, message.Kind);
                Assert.Equal("I'm validating it now with the solution build/test path before I touch Git history or GitHub, because it's cheaper to fix any project-shape mistakes before the repo is published.", message.Text);
            });
    }

    [Fact]
    public async Task PublishTurnEventAsync_StripsEmbeddedFinishedMarkerFromFinalResponse()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.completed", title: "Turn completed", body: "Finished already" + Environment.NewLine + Environment.NewLine + "~~ fin ~~", severity: "success"),
            CancellationToken.None);

        Assert.Equal("Finished already", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_ExplainsMissingReplyForMarkerOnlyFinalResponse()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.completed", title: "Turn completed", body: "~~ fin ~~", severity: "success"),
            CancellationToken.None);

        Assert.Equal("Finished without a reply. Check /tail for details.", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_ExplainsMissingReplyWhenCompletionHasNoBody()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.completed", title: "Turn completed", body: null, severity: "success"),
            CancellationToken.None);

        Assert.Equal("Finished without a reply. Check /tail for details.", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_DoesNotPublishCompletionTitleWhenCompletionHasNoBodyAfterLiveProgress()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 5,
            AgentMessageUpdateMaxChars = 12,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "hello world.\n"),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.completed", title: "Turn completed", body: null, severity: "success"),
            CancellationToken.None);

        Assert.Contains(queue.Messages, message => message.Text.Contains("hello world.", StringComparison.Ordinal));
        Assert.Single(queue.Messages);
        Assert.DoesNotContain(queue.Messages, message => string.Equals(message.Text, "Turn completed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PublishTurnEventAsync_CleansMarkdownFencesFromAgentProgress()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 1,
            AgentMessageUpdateMaxChars = 80,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "```\n---\nactual progress\n```\n"),
            CancellationToken.None);

        Assert.Equal("actual progress", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_DropsAgentProgressWhenOnlyFenceNoiseWasBuffered()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 1,
            AgentMessageUpdateMaxChars = 80,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "```\n---\n```\n"),
            CancellationToken.None);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task PublishTurnEventAsync_PublishesWhitespaceBoundedAgentProgressAtMaxLength()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 5,
            AgentMessageUpdateMaxChars = 12,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "alpha beta gamma"),
            CancellationToken.None);

        Assert.Equal("alpha beta", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_DoesNotSplitAgentProgressAtTrailingVersionPeriod()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 5,
            AgentMessageUpdateMaxChars = 80,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "Published package 1.0."),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "13 for release. Next step"),
            CancellationToken.None);

        Assert.Equal("Published package 1.0.13 for release.", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_DoesNotSplitAgentProgressAtTrailingDotNetPeriod()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 5,
            AgentMessageUpdateMaxChars = 80,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "Use ."),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "NET 10. It works"),
            CancellationToken.None);

        Assert.Equal("Use .NET 10.", Assert.Single(queue.Messages).Text);
    }

    [Fact]
    public async Task PublishTurnEventAsync_DoesNotGlueSentenceBoundariesTogetherAcrossAgentProgressDeltas()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry, new TelegramOutboundOptions
        {
            AgentMessageUpdateMinChars = 5,
            AgentMessageUpdateMaxChars = 12,
        });

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "repro."),
            CancellationToken.None);
        await relay.PublishTurnEventAsync(
            CreateEntry(type: "item.agentMessage.delta", title: "Agent", body: "The queue itself has a wake signal and a periodic loop, so I am checking the relay heuristics next."),
            CancellationToken.None);

        Assert.DoesNotContain(queue.Messages, message => message.Text.Contains("repro.The", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PublishTurnEventAsync_PublishesFailureMessageWithoutStandaloneCompletionMarker()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(type: "turn.failed", title: "Turn failed", body: "Codex crashed.", severity: "danger"),
            CancellationToken.None);

        Assert.Collection(
            queue.Messages,
            message =>
            {
                Assert.Equal(CodexOutboundMessageKind.Error, message.Kind);
                Assert.Equal(OutboundPriority.Critical, message.Priority);
                Assert.Contains("Turn failed", message.Text);
                Assert.Contains("Codex crashed.", message.Text);
                Assert.DoesNotContain("~~ turn complete ~~", message.Text);
            });
    }

    [Fact]
    public async Task PublishTurnEventAsync_UsesMetadataWhenBodyIsEmpty()
    {
        FakeOutboundTelegramQueue queue = new();
        TelegramThreadFollowRegistry followRegistry = FollowThread();
        TelegramTurnOutputRelay relay = CreateRelay(queue, followRegistry);

        await relay.PublishTurnEventAsync(
            CreateEntry(
                title: "Event",
                body: null,
                metadata: new Dictionary<string, string?>
                {
                    ["path"] = "README.md",
                    ["empty"] = "",
                }),
            CancellationToken.None);

        Assert.Contains("path: README.md", Assert.Single(queue.Messages).Text);
        Assert.DoesNotContain("empty", queue.Messages.Single().Text);
    }

    private static TelegramTurnOutputRelay CreateRelay(
        FakeOutboundTelegramQueue queue,
        TelegramThreadFollowRegistry followRegistry,
        TelegramOutboundOptions? options = null,
        TelegramOutputOptions? outputOptions = null,
        ITelegramOutputModeState? outputModeState = null,
        ITelegramTurnReactionRegistry? reactionRegistry = null,
        TestTelegramBotMessageSender? messageSender = null,
        ICodexSessionEventLog? eventLog = null,
        ITelegramDebugTraceStore? traceStore = null,
        ITelegramBotStateStore? stateStore = null,
        ITelegramMessageContextStore? context = null)
        => new(
            queue,
            followRegistry,
            reactionRegistry ?? new TelegramTurnReactionRegistry(),
            messageSender ?? new TestTelegramBotMessageSender(),
            Microsoft.Extensions.Options.Options.Create(options ?? new TelegramOutboundOptions()),
            Microsoft.Extensions.Options.Options.Create(outputOptions ?? new TelegramOutputOptions
            {
                PresentationMode = TelegramOutputPresentationMode.Verbose,
            }),
            outputModeState ?? new TestTelegramOutputModeState(outputOptions?.PresentationMode ?? TelegramOutputPresentationMode.Verbose),
            NullLogger<TelegramTurnOutputRelay>.Instance,
            eventLog,
            traceStore,
            stateStore,
            messageContext: context);

    private static TelegramDebugTraceStore CreateTraceStore(string dataRoot)
        => new(
            Microsoft.Extensions.Options.Options.Create(new CodexTelegramOptions
            {
                Workspace = new CodexWorkspaceOptions
                {
                    DataRoot = dataRoot,
                },
            }),
            Microsoft.Extensions.Options.Options.Create(new TelegramDebugTraceOptions()));

    private static TelegramBotStateStore CreateStateStore(string dataRoot)
        => new(Microsoft.Extensions.Options.Options.Create(new CodexTelegramOptions
        {
            Workspace = new CodexWorkspaceOptions
            {
                DataRoot = dataRoot,
            },
        }));

    private static TelegramThreadFollowRegistry FollowThread()
    {
        TelegramThreadFollowRegistry followRegistry = new();
        followRegistry.FollowThread(new TelegramConversationScope(1234, 55), "thread-1");
        return followRegistry;
    }

    private static void AssertLiveCardShell(string text, string status = "Working")
    {
        Assert.StartsWith($"{status} · ", text, StringComparison.Ordinal);
        Assert.True(TelegramReplyContextTextClassifier.ShouldSuppressBotReplyContext(text));
        Assert.DoesNotContain("---", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Session:", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Progress", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Mode:", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Activity:", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Artifacts:", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Final response:", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Telegram delivery:", text, StringComparison.OrdinalIgnoreCase);
    }

    private static CodexTimelineEntryVm CreateEntry(
        string type = "item.message",
        string title = "Agent message",
        string? subtitle = null,
        string? body = "Hello from Codex.",
        string severity = "info",
        string? threadId = "thread-1",
        string? turnId = "turn-1",
        IReadOnlyDictionary<string, string?>? metadata = null,
        bool isInternal = false)
        => new(
            type,
            title,
            subtitle,
            body,
            severity,
            DateTimeOffset.Parse("2026-05-04T00:00:00Z"),
            threadId,
            turnId,
            metadata ?? new Dictionary<string, string?>(),
            isInternal);

    private sealed class FakeOutboundTelegramQueue : IOutboundTelegramQueue
    {
        public List<OutboundTelegramMessage> Messages { get; } = [];

        public Queue<Exception> Exceptions { get; } = [];

        public Queue<TelegramOutboundQueueStatus> StatusSequence { get; } = [];

        public int StatusCalls { get; private set; }

        public TelegramOutboundQueueStatus Status { get; set; } = new(0, 0, 0, 0, null, null, null, []);

        public ValueTask EnqueueAsync(OutboundTelegramMessage message, CancellationToken cancellationToken)
        {
            if (Exceptions.TryDequeue(out Exception? exception))
            {
                throw exception;
            }

            Messages.Add(message);
            return ValueTask.CompletedTask;
        }

        public Task<TelegramOutboundQueueStatus> GetStatusAsync(CancellationToken cancellationToken)
        {
            StatusCalls++;
            if (StatusSequence.TryDequeue(out TelegramOutboundQueueStatus? queuedStatus))
            {
                Status = queuedStatus;
                return Task.FromResult(queuedStatus);
            }

            return Task.FromResult(Status);
        }
    }

    private sealed class TestTelegramBotMessageSender : ITelegramBotMessageSender
    {
        public List<TelegramMessageReaction> Reactions { get; } = [];

        public List<SentTelegramMessage> Sent { get; } = [];

        public List<EditedTelegramMessage> Edited { get; } = [];

        public Queue<Exception> EditFailures { get; } = [];

        public bool FailNextSend { get; set; }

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
            if (FailNextSend)
            {
                FailNextSend = false;
                return Task.FromResult<int?>(null);
            }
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
            => Task.CompletedTask;

        public Task AcknowledgeMessageAsync(TelegramMessageAcknowledgement acknowledgement, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task SendTypingActionAsync(TelegramConversationScope conversation, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task ReactToMessageAsync(TelegramMessageReaction reaction, CancellationToken cancellationToken)
        {
            Reactions.Add(reaction);
            return Task.CompletedTask;
        }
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
}
