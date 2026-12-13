using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Telegram;
using Microsoft.Extensions.Options;

namespace Incursa.Codex.Telegram.Tests;

public sealed class TelegramInputBundleCardRendererTests
{
    [Fact]
    public void Render_WhenActiveTurn_ReturnsDecisionButtonsWithoutTraceButton()
    {
        TelegramInputBundleCardRenderer renderer = CreateRenderer(previewCharacters: 80);
        TelegramInputBundle bundle = new()
        {
            Id = "bundle-1",
            UserId = 42,
            Conversation = new TelegramConversationScope(1234, 55),
            Intent = TelegramInputBundleIntent.SteerCurrentTurn,
            Status = TelegramInputBundleStatus.Capturing,
            TextParts =
            [
                new TelegramInputTextPart(new string('x', 90), "text", 10, DateTimeOffset.Parse("2026-05-23T10:00:00Z")),
            ],
            Attachments =
            [
                new TelegramAttachmentDescriptor(@"C:\temp\image.png", "image.png", "image/png", IsImage: true),
            ],
            SourceMessageIds = [10],
            CreatedAt = DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
            UpdatedAt = DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
            ExpiresAt = DateTimeOffset.Parse("2026-05-23T10:30:00Z"),
            TraceId = "trace-123456789",
        };

        TelegramInputBundleCard card = renderer.Render(
            bundle,
            new TelegramInputBundleCardContext(
                HasSteerableTurn: true,
                ShouldQueueForLater: false,
                AllowAttachmentSteering: true));

        Assert.Contains("Draft", card.Text);
        Assert.DoesNotContain("Action:", card.Text);
        Assert.Contains("Queues next after 25s of inactivity", card.Text);
        Assert.DoesNotContain("chars", card.Text);
        Assert.Contains("Attachments: 1 file (image)", card.Text);
        Assert.DoesNotContain("Sources:", card.Text);
        Assert.DoesNotContain("Preview:", card.Text);
        Assert.Contains(string.Concat(new string('x', 80), "..."), card.Text);
        Assert.DoesNotContain("Trace:", card.Text);

        Assert.Equal(
            ["Queue next", "Apply now", "Hold", "Discard"],
            card.Buttons.SelectMany(row => row.Select(button => button.Text)).ToArray());
        Assert.Equal(
            [
                TelegramInputBundleCardBehavior.CallbackData(bundle, "bqueue"),
                TelegramInputBundleCardBehavior.CallbackData(bundle, "bsteer"),
                TelegramInputBundleCardBehavior.CallbackData(bundle, "bhold"),
                TelegramInputBundleCardBehavior.CallbackData(bundle, "bcancel"),
            ],
            card.Buttons.SelectMany(row => row.Select(button => button.CallbackData)).ToArray());
    }

    [Fact]
    public void Render_WhenIdle_ReturnsSendButtonWithoutQueueSteerOrTrace()
    {
        TelegramInputBundleCardRenderer renderer = CreateRenderer(previewCharacters: 80);
        TelegramInputBundle bundle = new()
        {
            Id = "bundle-1",
            UserId = 42,
            Conversation = new TelegramConversationScope(1234, 55),
            Intent = TelegramInputBundleIntent.SendNow,
            Status = TelegramInputBundleStatus.Capturing,
            TextParts =
            [
                new TelegramInputTextPart("ready to send", "text", 10, DateTimeOffset.Parse("2026-05-23T10:00:00Z")),
            ],
            CreatedAt = DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
            UpdatedAt = DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
            TraceId = "trace-123456789",
        };

        TelegramInputBundleCard card = renderer.Render(
            bundle,
            new TelegramInputBundleCardContext(
                HasSteerableTurn: false,
                ShouldQueueForLater: false,
                AllowAttachmentSteering: true));

        Assert.Contains("Draft", card.Text);
        Assert.DoesNotContain("Action:", card.Text);
        Assert.Contains("Sends after 25s of inactivity", card.Text);
        Assert.DoesNotContain("chars", card.Text);
        Assert.DoesNotContain("Preview:", card.Text);
        Assert.Contains("ready to send", card.Text);
        Assert.DoesNotContain("Trace:", card.Text);
        Assert.Equal(
            ["Send now", "Hold", "Discard"],
            card.Buttons.SelectMany(row => row.Select(button => button.Text)).ToArray());
        Assert.Equal(
            [
                TelegramInputBundleCardBehavior.CallbackData(bundle, "bsend"),
                TelegramInputBundleCardBehavior.CallbackData(bundle, "bhold"),
                TelegramInputBundleCardBehavior.CallbackData(bundle, "bcancel"),
            ],
            card.Buttons.SelectMany(row => row.Select(button => button.CallbackData)).ToArray());
    }

    [Fact]
    public void Render_WhenAttachmentSteeringDisabled_QueuesFullBundleAndOffersTextOnlySteer()
    {
        TelegramInputBundleCardRenderer renderer = CreateRenderer(previewCharacters: 80);
        TelegramInputBundle bundle = new()
        {
            Id = "bundle-1",
            UserId = 42,
            Conversation = new TelegramConversationScope(1234, 55),
            Intent = TelegramInputBundleIntent.SteerCurrentTurn,
            Status = TelegramInputBundleStatus.Capturing,
            TextParts =
            [
                new TelegramInputTextPart("transcript", "voice transcript", 10, DateTimeOffset.Parse("2026-05-23T10:00:00Z")),
            ],
            Attachments =
            [
                new TelegramAttachmentDescriptor(@"C:\temp\image.png", "image.png", "image/png", IsImage: true),
            ],
            CreatedAt = DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
            UpdatedAt = DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
        };

        TelegramInputBundleCard card = renderer.Render(
            bundle,
            new TelegramInputBundleCardContext(
                HasSteerableTurn: true,
                ShouldQueueForLater: false,
                AllowAttachmentSteering: false));

        Assert.Contains("Queues next after 25s", card.Text);
        Assert.Contains("Files can only be queued", card.Text);
        Assert.Equal(
            ["Queue next", "Apply text only", "Hold", "Discard"],
            card.Buttons.SelectMany(row => row.Select(button => button.Text)).ToArray());
    }

    [Fact]
    public void Render_WhenTelegramIsDrainingWithoutActiveTurn_QueuesInsteadOfSteering()
    {
        TelegramInputBundleCardRenderer renderer = CreateRenderer(previewCharacters: 80);
        TelegramInputBundle bundle = new()
        {
            Id = "bundle-1",
            UserId = 42,
            Conversation = new TelegramConversationScope(1234, 55),
            Intent = TelegramInputBundleIntent.QueueNext,
            Status = TelegramInputBundleStatus.Capturing,
            TextParts = [new("next", "text", 10, DateTimeOffset.UtcNow)],
            CreatedAt = DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
            UpdatedAt = DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
        };

        TelegramInputBundleCard card = renderer.Render(
            bundle,
            new TelegramInputBundleCardContext(
                HasSteerableTurn: false,
                ShouldQueueForLater: true,
                AllowAttachmentSteering: true));

        Assert.Contains("Queues next after 25s", card.Text);
        Assert.Equal(
            ["Queue next", "Hold", "Discard"],
            card.Buttons.SelectMany(row => row.Select(button => button.Text)).ToArray());
    }

    [Fact]
    public void Render_WhenBundleIsTerminal_ReturnsStatusWithoutActionsOrPrompt()
    {
        TelegramInputBundleCardRenderer renderer = CreateRenderer(previewCharacters: 80);
        TelegramInputBundle bundle = new()
        {
            Id = "bundle-1",
            UserId = 42,
            Conversation = new TelegramConversationScope(1234, 55),
            Intent = TelegramInputBundleIntent.SendNow,
            Status = TelegramInputBundleStatus.Sent,
            TextParts =
            [
                new TelegramInputTextPart("sent prompt", "text", 10, DateTimeOffset.Parse("2026-05-23T10:00:00Z")),
            ],
            CreatedAt = DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
            UpdatedAt = DateTimeOffset.Parse("2026-05-23T10:00:00Z"),
        };

        TelegramInputBundleCard card = renderer.Render(
            bundle,
            new TelegramInputBundleCardContext(
                HasSteerableTurn: false,
                ShouldQueueForLater: false,
                AllowAttachmentSteering: true));

        Assert.Equal("Sent to Codex", card.Text);
        Assert.Empty(card.Buttons);
        Assert.DoesNotContain("sent prompt", card.Text);
    }

    private static TelegramInputBundleCardRenderer CreateRenderer(int previewCharacters)
        => new(Microsoft.Extensions.Options.Options.Create(new TelegramInputOptions
        {
            PreviewCharacters = previewCharacters,
        }));
}
