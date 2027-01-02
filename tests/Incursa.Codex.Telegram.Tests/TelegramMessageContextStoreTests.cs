using Incursa.Codex.Telegram.Telegram;

namespace Incursa.Codex.Telegram.Tests;

public sealed class TelegramMessageContextStoreTests
{
    [Fact]
    public async Task IsCardCovered_CountsDistinctNewerBotMessagesInTheSameConversation()
    {
        TelegramMessageContextStore store = new();
        TelegramConversationScope scope = new(5555, 12);
        var now = DateTimeOffset.UtcNow;
        string large = new('x', 321);
        Assert.False(store.IsCardCovered(scope, 40));
        await store.RecordAsync(new(scope, 40, TelegramMessageAuthor.Bot, "Working · 1m", now), default);
        await store.RecordAsync(new(new(5555, 13), 41, TelegramMessageAuthor.Bot, large, now), default);
        await store.RecordAsync(new(new(5555, null), 42, TelegramMessageAuthor.Bot, large, now), default);
        await store.RecordAsync(new(new(6666, 12), 43, TelegramMessageAuthor.Bot, large, now), default);
        await store.RecordAsync(new(scope, 44, TelegramMessageAuthor.User, large, now), default);
        await store.RecordAsync(new(scope, 300, TelegramMessageAuthor.Bot, "Draft", now), default);
        await store.RecordAsync(new(scope, 300, TelegramMessageAuthor.Bot, "Sent to Codex", now.AddMinutes(1)), default);
        await store.RecordAsync(new(scope, 39, TelegramMessageAuthor.Bot, large, now.AddMinutes(2)), default);
        Assert.False(store.IsCardCovered(scope, 40));

        await store.RecordAsync(new(scope, 100, TelegramMessageAuthor.Bot, "Session controls", now), default);
        Assert.True(store.IsCardCovered(scope, 40));
        Assert.False(store.IsCardCovered(scope, 100));
        Assert.False(store.IsCardCovered(scope, 0));
        Assert.False(store.IsCardCovered(scope, -1));
    }

    [Fact]
    public async Task IsCardCovered_UsesCurrentSizeOfSingleNewerMessage()
    {
        TelegramMessageContextStore store = new();
        TelegramConversationScope scope = new(5555, null);
        var message = new TelegramMessageContextRecord(scope, 21, TelegramMessageAuthor.Bot, new string('x', 320), DateTimeOffset.UtcNow);
        await store.RecordAsync(message, default);
        Assert.False(store.IsCardCovered(scope, 20));
        await store.RecordAsync(message with { Text = message.Text + "!" }, default);
        Assert.True(store.IsCardCovered(scope, 20));
        await store.RecordAsync(message with { Text = "Sent" }, default);
        Assert.False(store.IsCardCovered(scope, 20));
    }

    [Fact]
    public async Task IsCardCovered_IgnoresOtherProgressCardsEvenWithLongPreviews()
    {
        TelegramMessageContextStore store = new();
        TelegramConversationScope scope = new(5555, null);
        int id = 12;
        string[] messages =
        [
            "Working · 1m\n" + new string('x', 400),
            "Reply ready · 1m",
            "Done · 2m",
            "Stopped · 3m",
            "Failed · 4m",
            "Progress continues below.",
            "--- live card: working ---",
            "Queue",
        ];
        foreach (string text in messages)
        {
            await store.RecordAsync(new(scope, id++, TelegramMessageAuthor.Bot, text, DateTimeOffset.UtcNow), default);
        }
        Assert.False(store.IsCardCovered(scope, 11));
    }

    [Theory]
    [InlineData("Progress continues below.")]
    [InlineData("Draft · 1 file")]
    [InlineData("Draft\nMessage ready")]
    [InlineData("Sending…")]
    [InlineData("Sent to Codex")]
    [InlineData("Sent to this turn")]
    [InlineData("Session · Example\nReady · now\nLive card · 0 queued")]
    [InlineData("Home · Example\nSend a message to continue.")]
    [InlineData("Session options · Example")]
    [InlineData("Update Telegram menu?\n\n/home")]
    [InlineData("Draft cancelled")]
    [InlineData("Draft expired")]
    [InlineData("Done · 10s")]
    [InlineData("Failed · 1m 30s")]
    [InlineData("Codex error\nPlease try again.")]
    [InlineData("Still working · 30s")]
    [InlineData(
        """
        Codex failed
        Session: 019e5d81
        Mode: LiveCard
        Updates: 0 captured
        Progress: 0 suppressed
        Artifacts: 0
        Final response: captured
        Telegram delivery: draining (0 messages, 1 chunks)
        Latest: Codex turn was interrupted.
        """)]
    [InlineData(
        """
        --- live card: working ---
        Codex is working
        Updates 55 | Progress 1987
        Latest:
        I'm checking the local RFC source text now.
        --- end live card ---
        """)]
    [InlineData(
        """
        --- codex status ---
        Codex produced report.zip, but it is too large for Telegram file delivery.
        --- end codex status ---
        """)]
    [InlineData(
        """
        Session status card
        State: Codex is working
        Queue count: 1
        Telegram delivery: idle
        """)]
    public void ShouldSuppressBotReplyContext_ReturnsTrueForOperationalCardText(string text)
        => Assert.True(TelegramReplyContextTextClassifier.ShouldSuppressBotReplyContext(text));

    [Fact]
    public async Task ResolveReplyContextAsync_ReturnsNullForOperationalBotReply()
    {
        TelegramMessageContextStore store = new();
        TelegramConversationScope conversation = new(5555, null);

        TelegramReplyContext? context = await store.ResolveReplyContextAsync(
            conversation,
            messageId: 12,
            TelegramMessageAuthor.Bot,
            """
            --- live card: interrupted ---
            Codex interrupted
            Updates 0 | Progress 0
            --- end live card ---
            """,
            CancellationToken.None);

        Assert.Null(context);
    }

    [Fact]
    public async Task ResolveReplyContextAsync_FiltersOperationalBotPriorMessages()
    {
        TelegramMessageContextStore store = new();
        TelegramConversationScope conversation = new(5555, null);
        await store.RecordAsync(new TelegramMessageContextRecord(conversation, 10, TelegramMessageAuthor.User, "First context.", DateTimeOffset.Parse("2026-05-10T12:00:00Z")), CancellationToken.None);
        await store.RecordAsync(new TelegramMessageContextRecord(conversation, 11, TelegramMessageAuthor.Bot, """
            --- live card: failed ---
            Codex failed
            Updates 0 | Progress 0
            --- end live card ---
            """, DateTimeOffset.Parse("2026-05-10T12:01:00Z")), CancellationToken.None);
        await store.RecordAsync(new TelegramMessageContextRecord(conversation, 12, TelegramMessageAuthor.User, "Do not delete that.", DateTimeOffset.Parse("2026-05-10T12:02:00Z")), CancellationToken.None);

        TelegramReplyContext? context = await store.ResolveReplyContextAsync(
            conversation,
            messageId: 12,
            TelegramMessageAuthor.User,
            "Do not delete that.",
            CancellationToken.None);

        Assert.NotNull(context);
        Assert.Equal("Do not delete that.", context.Text);
        Assert.Collection(
            context.PriorMessages,
            prior => Assert.Equal("First context.", prior.Text));
    }
}
