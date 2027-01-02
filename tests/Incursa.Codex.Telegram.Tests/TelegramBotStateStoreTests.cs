using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Telegram;
using Microsoft.Extensions.Options;

namespace Incursa.Codex.Telegram.Tests;

public sealed class TelegramBotStateStoreTests
{
    [Fact]
    public async Task RestartHoldsAnUnconfirmedSendUntilItsOwnerResolvesThatAttempt()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramConversationScope scope = new(123, 4);
        var prompt = new TelegramQueuedPrompt("q1", 123, 123, "s1", "work", "draft", DateTimeOffset.UtcNow, 4);
        string id;
        using (var first = CreateStore(temp.Path))
        {
            await first.EnqueueQueuedPromptAsync(prompt, default);
            await first.EnqueueQueuedPromptAsync(prompt with { Id = "q2" }, default);
            var sending = await first.ClaimPromptAsync("q1", 123, scope, default);
            await first.SetQueuePausedAsync(scope, true, default);
            id = Assert.IsType<string>(sending?.DispatchId);
            Assert.False(await first.ResolveDispatchAsync(id, 123, scope, true, default));
            Assert.Null(await first.TryRemoveQueuedPromptAsync("q1", 123, scope, default));
        }

        using var restarted = CreateStore(temp.Path);
        Assert.True(await restarted.IsQueuePausedAsync(scope, default));
        await restarted.SetQueuePausedAsync(scope, false, default);
        Assert.Null(await restarted.ClaimPromptAsync("q2", 123, scope, default));
        Assert.Null(await restarted.DequeueQueuedPromptAsync(default));
        Assert.False(await restarted.ResolveDispatchAsync(id, 456, scope, true, default));
        Assert.False(await restarted.ResolveDispatchAsync(id, 123, new(123, 5), true, default));
        Assert.True(await restarted.ResolveDispatchAsync(id, 123, scope, true, default));
        var retry = Assert.IsType<TelegramQueuedPrompt>(await restarted.ClaimPromptAsync("q1", 123, scope, default));
        await restarted.FinishPromptAsync(retry, DispatchOutcome.Unknown);
        Assert.False(await restarted.ResolveDispatchAsync(id, 123, scope, false, default));
        Assert.True(await restarted.ResolveDispatchAsync(retry.DispatchId!, 123, scope, false, default));
        Assert.Equal("q2", (await restarted.DequeueQueuedPromptAsync(default))?.Id);
    }

    [Fact]
    public async Task UpdateReceiptsPersistCompletionAndRejectReplays()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramBotStateStore store = CreateStore(temp.Path);

        Assert.True(await store.TryBeginUpdateAsync(42, CancellationToken.None));
        Assert.False(await store.TryBeginUpdateAsync(42, CancellationToken.None));

        await store.CompleteUpdateAsync(42, CancellationToken.None);
        store.Dispose();

        TelegramBotStateStore reloaded = CreateStore(temp.Path);
        Assert.False(await reloaded.TryBeginUpdateAsync(42, CancellationToken.None));
    }

    [Fact]
    public async Task AbandonedUpdateReceiptCanBeClaimedAgain()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramBotStateStore store = CreateStore(temp.Path);

        Assert.True(await store.TryBeginUpdateAsync(43, CancellationToken.None));
        await store.AbandonUpdateAsync(43, CancellationToken.None);

        Assert.True(await store.TryBeginUpdateAsync(43, CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentClaimsAllowOnlyOneOwner()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramBotStateStore store = CreateStore(temp.Path);

        bool[] results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => store.TryBeginUpdateAsync(44, CancellationToken.None)));

        Assert.Single(results, result => result);
    }

    [Fact]
    public async Task ExpiredInFlightReceiptCanBeReclaimed()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-09-14T12:00:00Z"));
        TelegramBotStateStore store = CreateStore(temp.Path, clock);

        Assert.True(await store.TryBeginUpdateAsync(45, CancellationToken.None));
        clock.Advance(TimeSpan.FromMinutes(16));

        Assert.True(await store.TryBeginUpdateAsync(45, CancellationToken.None));
    }

    [Fact]
    public async Task CompletedReceiptIsPrunedAfterRetentionWindow()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-09-14T12:00:00Z"));
        TelegramBotStateStore store = CreateStore(temp.Path, clock);

        Assert.True(await store.TryBeginUpdateAsync(46, CancellationToken.None));
        await store.CompleteUpdateAsync(46, CancellationToken.None);
        clock.Advance(TimeSpan.FromDays(8));

        Assert.True(await store.TryBeginUpdateAsync(46, CancellationToken.None));
    }

    [Fact]
    public async Task LegacyStateWithoutReceiptsRemainsReadable()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "telegram-state.json"),
            "{\"TrackedSessionIds\":[\"thread-legacy\"]}",
            CancellationToken.None);
        TelegramBotStateStore store = CreateStore(temp.Path);

        Assert.True(await store.TryBeginUpdateAsync(47, CancellationToken.None));
        Assert.Contains("thread-legacy", await store.GetTrackedSessionIdsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task StatePersistsActiveSessionAndProjectByConversationScope()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramConversationScope conversation = new(1234, 55);
        TelegramBotStateStore store = CreateStore(temp.Path);

        await store.SetActiveSessionIdAsync(conversation, "thread-1", CancellationToken.None);
        await store.SetActiveProjectWorkingDirectoryAsync(conversation, temp.Path, CancellationToken.None);

        TelegramBotStateStore reloaded = CreateStore(temp.Path);

        Assert.Equal("thread-1", await reloaded.GetActiveSessionIdAsync(conversation, CancellationToken.None));
        Assert.Equal(temp.Path, await reloaded.GetActiveProjectWorkingDirectoryAsync(conversation, CancellationToken.None));
        Assert.Contains("thread-1", await reloaded.GetTrackedSessionIdsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ListConversationStatesReturnsPersistedConversationScopes()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramConversationScope privateConversation = new(1234, null);
        TelegramConversationScope topicConversation = new(1234, 55);
        TelegramBotStateStore store = CreateStore(temp.Path);

        await store.SetActiveSessionIdAsync(privateConversation, "thread-private", CancellationToken.None);
        await store.SetActiveProjectWorkingDirectoryAsync(privateConversation, Path.Combine(temp.Path, "private"), CancellationToken.None);
        await store.SetActiveSessionIdAsync(topicConversation, "thread-topic", CancellationToken.None);

        TelegramBotStateStore reloaded = CreateStore(temp.Path);
        IReadOnlyCollection<TelegramConversationState> states = await reloaded.ListConversationStatesAsync(CancellationToken.None);

        Assert.Contains(states, state =>
            state.Scope == privateConversation
            && state.ActiveSessionId == "thread-private"
            && state.ActiveProjectWorkingDirectory == Path.GetFullPath(Path.Combine(temp.Path, "private")));
        Assert.Contains(states, state =>
            state.Scope == topicConversation
            && state.ActiveSessionId == "thread-topic");
    }

    [Fact]
    public async Task TrustedChatsPersistAndCanBeRemoved()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramBotStateStore store = CreateStore(temp.Path);

        await store.TrustChatAsync(-1005555, CancellationToken.None);
        await store.TrustChatAsync(-1005555, CancellationToken.None);

        TelegramBotStateStore reloaded = CreateStore(temp.Path);
        Assert.True(await reloaded.IsChatTrustedAsync(-1005555, CancellationToken.None));
        Assert.Equal([-1005555], await reloaded.GetTrustedChatIdsAsync(CancellationToken.None));

        Assert.True(await reloaded.RemoveTrustedChatAsync(-1005555, CancellationToken.None));
        Assert.False(await reloaded.IsChatTrustedAsync(-1005555, CancellationToken.None));
        Assert.False(await reloaded.RemoveTrustedChatAsync(-1005555, CancellationToken.None));
    }

    [Fact]
    public async Task QueuedPromptSkipsUnavailableSessions()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramBotStateStore store = CreateStore(temp.Path);
        TelegramQueuedPrompt prompt = new(
            "prompt-1",
            1234,
            55,
            "thread-1",
            "Session",
            "hello",
            DateTimeOffset.UtcNow,
            null,
            null);

        await store.EnqueueQueuedPromptAsync(prompt, CancellationToken.None);

        Assert.Null(await store.DequeueNextQueuedPromptAsync(["thread-1"], CancellationToken.None));
        Assert.Equal(prompt, await store.DequeueNextQueuedPromptAsync([], CancellationToken.None));
    }

    [Fact]
    public async Task ListQueuedPromptsFiltersByUserAndConversationInQueueOrder()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramConversationScope conversation = new(55, 9);
        TelegramBotStateStore store = CreateStore(temp.Path);
        TelegramQueuedPrompt first = CreatePrompt("prompt-1", userId: 1234, conversation, "first", DateTimeOffset.Parse("2026-05-06T12:00:00Z"));
        TelegramQueuedPrompt second = CreatePrompt("prompt-2", userId: 1234, conversation, "second", DateTimeOffset.Parse("2026-05-06T12:01:00Z"));
        TelegramQueuedPrompt otherUser = CreatePrompt("prompt-3", userId: 9999, conversation, "other", DateTimeOffset.Parse("2026-05-06T12:02:00Z"));
        TelegramQueuedPrompt otherConversation = CreatePrompt("prompt-4", userId: 1234, new TelegramConversationScope(55, 10), "topic", DateTimeOffset.Parse("2026-05-06T12:03:00Z"));

        await store.EnqueueQueuedPromptAsync(second, CancellationToken.None);
        await store.EnqueueQueuedPromptAsync(otherUser, CancellationToken.None);
        await store.EnqueueQueuedPromptAsync(otherConversation, CancellationToken.None);
        await store.EnqueueQueuedPromptAsync(first, CancellationToken.None);

        IReadOnlyList<TelegramQueuedPrompt> prompts = await store.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None);

        Assert.Equal(["prompt-1", "prompt-2"], prompts.Select(prompt => prompt.Id));
    }

    [Fact]
    public async Task TryUpdateQueuedPromptTextRequiresOwnerAndPreservesQueueItem()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramConversationScope conversation = new(55, null);
        TelegramBotStateStore store = CreateStore(temp.Path);
        TelegramQueuedPrompt prompt = CreatePrompt("prompt-1", userId: 1234, conversation, "original", DateTimeOffset.Parse("2026-05-06T12:00:00Z"));

        await store.EnqueueQueuedPromptAsync(prompt, CancellationToken.None);

        Assert.Null(await store.TryUpdateQueuedPromptTextAsync("prompt-1", 9999, "blocked", CancellationToken.None));
        TelegramQueuedPrompt? updated = await store.TryUpdateQueuedPromptTextAsync("prompt-1", 1234, "updated", CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal("updated", updated.Text);
        TelegramQueuedPrompt persisted = Assert.Single(await store.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
        Assert.Equal("updated", persisted.Text);
        Assert.Equal(prompt.EnqueuedAt, persisted.EnqueuedAt);
    }

    [Fact]
    public async Task TryRemoveQueuedPromptRequiresOwnerAndReturnsRemovedPrompt()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramConversationScope conversation = new(55, null);
        TelegramBotStateStore store = CreateStore(temp.Path);
        TelegramQueuedPrompt prompt = CreatePrompt("prompt-1", userId: 1234, conversation, "text", DateTimeOffset.Parse("2026-05-06T12:00:00Z"));

        await store.EnqueueQueuedPromptAsync(prompt, CancellationToken.None);

        Assert.Null(await store.TryRemoveQueuedPromptAsync("prompt-1", 9999, CancellationToken.None));
        TelegramQueuedPrompt? removed = await store.TryRemoveQueuedPromptAsync("prompt-1", 1234, CancellationToken.None);

        Assert.Equal(prompt, removed);
        Assert.Empty(await store.ListQueuedPromptsAsync(1234, conversation, CancellationToken.None));
    }

    [Fact]
    public async Task ScopedQueuedPromptMutationsRequireOriginatingConversation()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        TelegramConversationScope origin = new(55, 9);
        TelegramConversationScope other = new(55, 10);
        TelegramBotStateStore store = CreateStore(temp.Path);
        TelegramQueuedPrompt prompt = CreatePrompt("prompt-1", userId: 1234, origin, "original", DateTimeOffset.UtcNow);

        await store.EnqueueQueuedPromptAsync(prompt, CancellationToken.None);

        Assert.Null(await store.TryGetQueuedPromptAsync(prompt.Id, other, CancellationToken.None));
        Assert.Null(await store.TryUpdateQueuedPromptTextAsync(prompt.Id, 1234, "blocked", other, CancellationToken.None));
        Assert.Null(await store.TryRemoveQueuedPromptAsync(prompt.Id, 1234, other, CancellationToken.None));
        Assert.Equal("original", (await store.TryGetQueuedPromptAsync(prompt.Id, origin, CancellationToken.None))?.Text);
    }

    private static TelegramQueuedPrompt CreatePrompt(
        string id,
        long userId,
        TelegramConversationScope conversation,
        string text,
        DateTimeOffset enqueuedAt)
        => new(
            id,
            userId,
            conversation.ChatId,
            "thread-1",
            "Session",
            text,
            enqueuedAt,
            conversation.MessageThreadId,
            null);

    private static TelegramBotStateStore CreateStore(string dataRoot, TimeProvider? timeProvider = null)
        => new(Microsoft.Extensions.Options.Options.Create(new CodexTelegramOptions
        {
            Workspace = new CodexWorkspaceOptions
            {
                DataRoot = dataRoot,
            },
        }), timeProvider ?? TimeProvider.System);

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan amount) => _utcNow += amount;
    }
}
