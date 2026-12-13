using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Telegram;
using Microsoft.Extensions.Options;

namespace Incursa.Codex.Telegram.Tests;

public sealed class TelegramInputBundleStoreTests
{
    [Fact]
    public async Task SavedDraftSurvivesRestartUntilNormalExpiryAndStaleActionsCannotClaimItsFile()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        TelegramInputBundleStore store = CreateStore(temp.Path, clock);
        TelegramConversationScope topic = new(1234, 55);
        TelegramConversationScope other = new(1234, 56);
        string path = CreateAttachment(temp, "note.txt");
        CancellationToken token = CancellationToken.None;
        var draft = await store.AppendAsync(new(topic, 42, "checkout", "Checkout", TelegramInputBundleIntent.SendNow,
            "Check tax", "text", [new TelegramAttachmentDescriptor(path, "note.txt", "text/plain", IsImage: false)], 1, "trace"), token);
        clock.Advance(TimeSpan.FromSeconds(5));
        await store.PauseOtherSessionsAsync(topic, "search", token);
        store = CreateStore(temp.Path, clock);
        Assert.Null(await store.TryGetOpenBundleAsync(topic, 42, token));
        Assert.Null(await store.TryGetBundleAsync(draft.Id, 43, topic, token));
        Assert.Null(await store.TryGetBundleAsync(draft.Id, 42, other, token));
        var saved = Assert.Single(await store.ListAsync(topic, token));
        Assert.Equal(TelegramInputBundleStatus.Paused, saved.Status);
        var resumed = await store.TryResumeAsync(saved, token);
        Assert.NotNull(resumed);
        Assert.True(resumed.IsHeld);
        Assert.Null(await store.TrySubmitBundleAsync(draft.Id, 42, topic, TelegramInputBundleIntent.SendNow, token, draft.UpdatedAt));
        Assert.Null(await store.TryCancelAsync(draft.Id, 42, topic, token, draft.UpdatedAt));
        Assert.True(File.Exists(path));
        await store.PauseOtherSessionsAsync(topic, null, token);
        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(draft.Id, Assert.Single(await store.ExpireAsync(token)).Id);
        Assert.False(File.Exists(path));
        Assert.Null(await store.TryResumeAsync(saved, token));
    }

    [Fact]
    public async Task TimerAndManualSendCanOnlyClaimADraftOnce()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        var store = CreateStore(temp.Path, clock);
        TelegramConversationScope scope = new(1234, null);
        var token = CancellationToken.None;
        var draft = await store.AppendAsync(new(scope, 42, "checkout", "Checkout", TelegramInputBundleIntent.SendNow,
            "Check tax", "text", null, 1, "trace"), token);
        Task<TelegramInputBundle?> Claim() =>
            store.TrySubmitBundleAsync(draft.Id, 42, scope, TelegramInputBundleIntent.SendNow, token, draft.UpdatedAt);
        Assert.Single(await Task.WhenAll(Claim(), Claim()), claimed => claimed is not null);
        Assert.Null(await store.TryCancelAsync(draft.Id, 42, scope, token, draft.UpdatedAt));
        var reopened = await store.TryReopenSubmittedBundleAsync(draft.Id, 42, scope, token);
        Assert.NotNull(reopened);
        Assert.True(reopened.IsHeld);
    }

    [Fact]
    public async Task GetOrCreateActiveAsync_ReusesOpenBundleAndPersistsPayload()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        TelegramInputBundleStore store = CreateStore(temp.Path, clock);
        TelegramConversationScope conversation = new(1234, 55);

        TelegramInputBundle created = await store.GetOrCreateActiveAsync(conversation, 42, CancellationToken.None);
        TelegramInputBundle reused = await store.GetOrCreateActiveAsync(conversation, 42, CancellationToken.None);

        Assert.Equal(created.Id, reused.Id);

        string attachmentPath = CreateAttachment(temp, "note.txt");
        clock.Advance(TimeSpan.FromMinutes(5));
        TelegramInputBundle? appended = await store.TryAppendAsync(
            created.Id,
            42,
            "  hello bundle  ",
            [new TelegramAttachmentDescriptor(attachmentPath, "note.txt", "text/plain", IsImage: false)],
            [100, 100, 0],
            CancellationToken.None);
        Assert.NotNull(appended);

        TelegramInputBundle? withCard = await store.TrySetStatusCardMessageIdAsync(created.Id, 42, 77, CancellationToken.None);
        Assert.NotNull(withCard);

        TelegramInputBundleStore reloaded = CreateStore(temp.Path, clock);
        TelegramInputBundle? persisted = await reloaded.TryGetAsync(created.Id, CancellationToken.None);

        Assert.NotNull(persisted);
        Assert.Equal(conversation, persisted.Conversation);
        Assert.Equal(42, persisted.UserId);
        Assert.Equal("hello bundle", Assert.Single(persisted.TextParts).Text);
        Assert.Equal([100], persisted.SourceMessageIds);
        Assert.Equal(attachmentPath, Assert.Single(persisted.Attachments).FilePath);
        Assert.Equal(77, persisted.StatusCardMessageId);
        Assert.Equal(DateTimeOffset.Parse("2026-05-23T10:35:00Z"), persisted.ExpiresAt);
    }

    [Fact]
    public async Task AppendAsync_PausesPreviousSessionAndStartsSeparateDraft()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        TelegramInputBundleStore store = CreateStore(temp.Path, clock);
        TelegramConversationScope conversation = new(1234, 55);

        TelegramInputBundle first = await store.AppendAsync(
            new TelegramInputBundleAppendRequest(
                conversation,
                42,
                "thread-1",
                "First session",
                TelegramInputBundleIntent.SendNow,
                "first note",
                "text",
                null,
                1,
                "trace-1"),
            CancellationToken.None);
        TelegramInputBundle second = await store.AppendAsync(
            new TelegramInputBundleAppendRequest(
                conversation,
                42,
                "thread-2",
                "Second session",
                TelegramInputBundleIntent.SteerCurrentTurn,
                "second note",
                "text",
                null,
                2,
                "trace-2"),
            CancellationToken.None);

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("thread-2", second.SessionId);
        Assert.Equal("Second session", second.SessionName);
        Assert.Equal(TelegramInputBundleIntent.SteerCurrentTurn, second.Intent);
        Assert.Equal("trace-2", second.TraceId);
        Assert.Equal("second note", second.CombinedText);
        Assert.Equal([2], second.SourceMessageIds);
        TelegramInputBundle saved = Assert.IsType<TelegramInputBundle>(await store.TryGetAsync(first.Id, CancellationToken.None));
        Assert.Equal(TelegramInputBundleStatus.Paused, saved.Status);
        Assert.Equal("first note", saved.CombinedText);
    }

    [Fact]
    public async Task TryUpdateAndCompleteRequireOwner()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        TelegramInputBundleStore store = CreateStore(temp.Path, clock);
        TelegramInputBundle bundle = await store.CreateAsync(new TelegramConversationScope(1234, null), 42, CancellationToken.None);
        string attachmentPath = CreateAttachment(temp, "queued.txt");
        await store.TryAppendAsync(
            bundle.Id,
            42,
            "queue me",
            [new TelegramAttachmentDescriptor(attachmentPath, "queued.txt", "text/plain", IsImage: false)],
            [12],
            CancellationToken.None);

        Assert.Null(await store.TrySetIntentAsync(bundle.Id, 99, TelegramInputBundleIntent.QueueNext, CancellationToken.None));
        Assert.Null(await store.TryCompleteBundleAsync(
            bundle.Id,
            99,
            TelegramInputBundleIntent.QueueNext,
            TelegramInputBundleStatus.Queued,
            deleteAttachments: false,
            CancellationToken.None));

        TelegramInputBundle? updated = await store.TrySetIntentAsync(bundle.Id, 42, TelegramInputBundleIntent.QueueNext, CancellationToken.None);
        TelegramInputBundle? completed = await store.TryCompleteBundleAsync(
            bundle.Id,
            42,
            TelegramInputBundleIntent.QueueNext,
            TelegramInputBundleStatus.Queued,
            deleteAttachments: false,
            CancellationToken.None);

        Assert.NotNull(updated);
        Assert.NotNull(completed);
        Assert.Equal(TelegramInputBundleIntent.QueueNext, completed.Intent);
        Assert.Equal(TelegramInputBundleStatus.Queued, completed.Status);
        Assert.True(File.Exists(attachmentPath));
    }

    [Fact]
    public async Task ScopedBundleMutationsRequireOriginatingConversation()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        TelegramInputBundleStore store = CreateStore(temp.Path, clock);
        TelegramConversationScope origin = new(1234, 55);
        TelegramConversationScope other = new(1234, 56);
        TelegramInputBundle bundle = await store.CreateAsync(origin, 42, CancellationToken.None);

        Assert.Null(await store.TryGetBundleAsync(bundle.Id, 42, other, CancellationToken.None));
        Assert.Null(await store.TrySetIntentAsync(bundle.Id, 42, other, TelegramInputBundleIntent.QueueNext, CancellationToken.None));
        Assert.NotNull(await store.TrySetIntentAsync(bundle.Id, 42, origin, TelegramInputBundleIntent.QueueNext, CancellationToken.None));
    }

    [Fact]
    public async Task ScopedBundleLookupRejectsExpiredCapturingBundle()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        TelegramInputBundleStore store = CreateStore(temp.Path, clock, expirationMinutes: 1);
        TelegramConversationScope conversation = new(1234, 55);
        TelegramInputBundle bundle = await store.CreateAsync(conversation, 42, CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Null(await store.TryGetBundleAsync(bundle.Id, 42, conversation, CancellationToken.None));
    }

    [Fact]
    public async Task TrySubmitBundleAsync_LocksBundleUntilCompletionOrReopen()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        TelegramInputBundleStore store = CreateStore(temp.Path, clock);
        TelegramInputBundle bundle = await store.CreateAsync(new TelegramConversationScope(1234, null), 42, CancellationToken.None);

        TelegramInputBundle? submitted = await store.TrySubmitBundleAsync(
            bundle.Id,
            42,
            TelegramInputBundleIntent.SendNow,
            CancellationToken.None);

        Assert.NotNull(submitted);
        Assert.Equal(TelegramInputBundleStatus.Submitted, submitted.Status);
        Assert.Equal(TelegramInputBundleIntent.SendNow, submitted.Intent);
        Assert.Null(await store.TrySubmitBundleAsync(bundle.Id, 42, TelegramInputBundleIntent.QueueNext, CancellationToken.None));
        Assert.Null(await store.TrySetIntentAsync(bundle.Id, 42, TelegramInputBundleIntent.QueueNext, CancellationToken.None));

        TelegramInputBundle? completed = await store.TryCompleteBundleAsync(
            bundle.Id,
            42,
            TelegramInputBundleIntent.SendNow,
            TelegramInputBundleStatus.Sent,
            deleteAttachments: false,
            CancellationToken.None);

        Assert.NotNull(completed);
        Assert.Equal(TelegramInputBundleStatus.Sent, completed.Status);
    }

    [Fact]
    public async Task TryReopenSubmittedBundleAsync_ReturnsSubmittedBundleToCapturing()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        TelegramInputBundleStore store = CreateStore(temp.Path, clock);
        TelegramInputBundle bundle = await store.CreateAsync(new TelegramConversationScope(1234, null), 42, CancellationToken.None);

        await store.TrySubmitBundleAsync(bundle.Id, 42, TelegramInputBundleIntent.SendNow, CancellationToken.None);
        TelegramInputBundle? reopened = await store.TryReopenSubmittedBundleAsync(bundle.Id, 42, CancellationToken.None);

        Assert.NotNull(reopened);
        Assert.Equal(TelegramInputBundleStatus.Capturing, reopened.Status);
        Assert.NotNull(await store.TrySetIntentAsync(bundle.Id, 42, TelegramInputBundleIntent.QueueNext, CancellationToken.None));
    }

    [Fact]
    public async Task TryCancelAsync_DeletesTempAttachmentsAndPersistsCancelledState()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        TelegramInputBundleStore store = CreateStore(temp.Path, clock);
        TelegramInputBundle bundle = await store.CreateAsync(new TelegramConversationScope(1234, null), 42, CancellationToken.None);
        string attachmentPath = CreateAttachment(temp, "cancel.txt");
        await store.TryAppendAsync(
            bundle.Id,
            42,
            null,
            [new TelegramAttachmentDescriptor(attachmentPath, "cancel.txt", "text/plain", IsImage: false)],
            [20],
            CancellationToken.None);

        TelegramInputBundle? cancelled = await store.TryCancelAsync(bundle.Id, 42, CancellationToken.None);

        Assert.NotNull(cancelled);
        Assert.Equal(TelegramInputBundleStatus.Cancelled, cancelled.Status);
        Assert.Empty(cancelled.Attachments);
        Assert.False(File.Exists(attachmentPath));

        TelegramInputBundleStore reloaded = CreateStore(temp.Path, clock);
        TelegramInputBundle? persisted = await reloaded.TryGetAsync(bundle.Id, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(TelegramInputBundleStatus.Cancelled, persisted.Status);
        Assert.Empty(persisted.Attachments);
    }

    [Fact]
    public async Task ExpireAsync_DeletesTempAttachmentsAndNextGetCreatesFreshBundle()
    {
        using TemporaryDirectory temp = TemporaryDirectory.Create();
        ManualTimeProvider clock = new(DateTimeOffset.Parse("2026-05-23T10:00:00Z"));
        TelegramInputBundleStore store = CreateStore(temp.Path, clock, expirationMinutes: 1);
        TelegramConversationScope conversation = new(1234, 55);
        TelegramInputBundle bundle = await store.GetOrCreateActiveAsync(conversation, 42, CancellationToken.None);
        string attachmentPath = CreateAttachment(temp, "expired.txt");
        await store.TryAppendAsync(
            bundle.Id,
            42,
            "expires",
            [new TelegramAttachmentDescriptor(attachmentPath, "expired.txt", "text/plain", IsImage: false)],
            [30],
            CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(2));
        IReadOnlyList<TelegramInputBundle> expired = await store.ExpireAsync(CancellationToken.None);
        TelegramInputBundle next = await store.GetOrCreateActiveAsync(conversation, 42, CancellationToken.None);

        TelegramInputBundle expiredBundle = Assert.Single(expired);
        Assert.Equal(bundle.Id, expiredBundle.Id);
        Assert.Equal(TelegramInputBundleStatus.Expired, expiredBundle.Status);
        Assert.Empty(expiredBundle.Attachments);
        Assert.False(File.Exists(attachmentPath));
        Assert.NotEqual(bundle.Id, next.Id);
    }

    private static TelegramInputBundleStore CreateStore(
        string dataRoot,
        TimeProvider timeProvider,
        int expirationMinutes = 30)
        => new(
            Microsoft.Extensions.Options.Options.Create(new CodexTelegramOptions
            {
                Workspace = new CodexWorkspaceOptions
                {
                    DataRoot = dataRoot,
                },
            }),
            Microsoft.Extensions.Options.Options.Create(new TelegramInputOptions
            {
                BundleExpirationMinutes = expirationMinutes,
            }),
            timeProvider);

    private static string CreateAttachment(TemporaryDirectory temp, string fileName)
    {
        string directory = temp.CreateDirectory("attachments");
        string path = Path.Combine(directory, fileName);
        File.WriteAllText(path, "temporary attachment");
        return path;
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow()
            => _utcNow;

        public void Advance(TimeSpan delta)
            => _utcNow = _utcNow.Add(delta);
    }
}
