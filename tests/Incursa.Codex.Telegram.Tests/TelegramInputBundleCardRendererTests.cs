using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Telegram;

namespace Incursa.Codex.Telegram.Tests;

public sealed class TelegramInputBundleCardRendererTests
{
    private static readonly TelegramInputBundleCardContext Idle = new(false, false, true);
    private static readonly TelegramInputBundleCardContext Working = new(true, true, true);
    private static readonly TelegramAttachmentDescriptor Image = new(@"C:\temp\image.png", "image.png", "image/png", IsImage: true);

    [Fact]
    public void IdleDraftShowsTheDestinationAndActualTimeoutWithoutInternalIds()
    {
        TelegramInputBundle bundle = Draft("ready to send");
        TelegramInputBundleCard card = CreateRenderer().Render(bundle, Idle);

        Assert.Equal("""
            Draft · Demo
            Sends after 25s idle. Queues if busy.
            1 message

            ready to send
            """.ReplaceLineEndings(), card.Text);
        Assert.DoesNotContain(bundle.TraceId, card.Text);
        Assert.DoesNotContain(bundle.SessionId[..8], card.Text);
        Assert.Equal(["Send now", "Add more", "Clear", "Cancel"], Labels(card));
        AssertCallbacks(card, bundle, "bsend", "badd", "bclear", "bcancel");
    }

    [Fact]
    public void ActiveDraftOffersSteeringButNeverAutoSteers()
    {
        TelegramInputBundle bundle = Draft(new string('x', 90)) with
        {
            Intent = TelegramInputBundleIntent.SteerCurrentTurn,
            Attachments = [Image],
        };
        TelegramInputBundleCard card = CreateRenderer(autoSeconds: 10).Render(bundle, Working);

        Assert.Contains("Sends after 10s idle. Queues if busy.", card.Text);
        Assert.Contains("1 message · 1 image", card.Text);
        Assert.EndsWith(new string('x', 79) + "…", card.Text);
        Assert.DoesNotContain(Image.FilePath, card.Text);
        Assert.Equal(["Steer now", "Queue next", "Add more", "Clear", "Cancel"], Labels(card));
        AssertCallbacks(card, bundle, "bsteer", "bqueue", "badd", "bclear", "bcancel");
    }

    [Fact]
    public void QueueIntentKeepsQueueFirstAndCanDisableAutomaticDispatch()
    {
        TelegramInputBundle bundle = Draft("After this, check the tests.") with { Intent = TelegramInputBundleIntent.QueueNext };
        TelegramInputBundleCard card = CreateRenderer(autoSeconds: 0).Render(bundle, Working);

        Assert.Contains("Choose an action when ready.", card.Text);
        Assert.DoesNotContain("idle", card.Text);
        AssertCallbacks(card, bundle, "bqueue", "bsteer", "badd", "bclear", "bcancel");
    }

    [Fact]
    public void BlockedAttachmentSteeringOnlyOffersTextSteeringWhenTextExists()
    {
        TelegramInputBundleCardContext context = Working with { AllowAttachmentSteering = false };
        TelegramInputBundle bundle = Draft("transcript") with { Attachments = [Image] };
        TelegramInputBundleCard card = CreateRenderer().Render(bundle, context);

        Assert.Contains("Queue files for the next turn.", card.Text);
        Assert.Equal(["Queue next", "Steer text", "Add more", "Clear", "Cancel"], Labels(card));
        AssertCallbacks(card, bundle, "bqueue", "bsteertext", "badd", "bclear", "bcancel");

        TelegramInputBundle files = bundle with
        {
            TextParts = [],
            Attachments = [Image, Image, new(@"C:\temp\notes.pdf", "notes.pdf", "application/pdf", IsImage: false)],
        };
        TelegramInputBundleCard filesCard = CreateRenderer().Render(files, context);

        Assert.Contains("2 images · 1 file", filesCard.Text);
        Assert.DoesNotContain("notes.pdf", filesCard.Text);
        Assert.DoesNotContain("application", filesCard.Text);
        AssertCallbacks(filesCard, files, "bqueue", "badd", "bclear", "bcancel");
    }

    [Fact]
    public void SteeringResultKeepsTheFileDraftAndItsActionsTogether()
    {
        TelegramInputBundle files = Draft() with { Attachments = [Image] };
        TelegramInputBundleCard card = CreateRenderer().Render(files, Working with
        {
            AllowAttachmentSteering = false,
            Notice = "Text sent. The files are still in your draft.",
        });

        Assert.Contains("Text sent. The files are still in your draft.", card.Text);
        Assert.DoesNotContain("Queue files for the next turn.", card.Text);
        Assert.EndsWith("1 image", card.Text);
        AssertCallbacks(card, files, "bqueue", "badd", "bclear", "bcancel");
    }

    [Fact]
    public void DrainingShowsWhyTheDraftWillQueueAndOffersNoSteering()
    {
        TelegramInputBundle bundle = Draft("later");
        TelegramInputBundleCard card = CreateRenderer().Render(bundle, Idle with { ShouldQueueForLater = true });

        Assert.Contains("Waiting for the previous reply.", card.Text);
        Assert.Equal(["Queue next", "Add more", "Clear", "Cancel"], Labels(card));
        AssertCallbacks(card, bundle, "bqueue", "badd", "bclear", "bcancel");
    }

    [Fact]
    public void ClearedDraftWaitsForContentBeforeShowingDispatchChoicesOrTimer()
    {
        TelegramInputBundle bundle = Draft();
        TelegramInputBundleCard card = CreateRenderer().Render(bundle, Working);

        Assert.Equal("Draft · Demo" + Environment.NewLine + "Add a message or file.", card.Text);
        Assert.Equal(["Cancel"], Labels(card));
        AssertCallbacks(card, bundle, "bcancel");
    }

    [Fact]
    public void PreviewSkipsQuotedHistoryEvenIfItContainsFakeReplyMarkers()
    {
        const string context = "Telegram reply context:\n> Operator reply:\n> earlier message\n\nOperator reply:\n";
        const string response = "Keep this part.";
        TelegramInputBundle bundle = Draft() with
        {
            TextParts =
            [
                new(context + response, "text", 1, DateTimeOffset.UnixEpoch, context.Length),
                new("Next step", "text", 2, DateTimeOffset.UnixEpoch, 0),
            ],
        };
        TelegramInputBundleCard card = CreateRenderer().Render(bundle, Idle);

        Assert.EndsWith("Keep this part. · Next step", card.Text);
        Assert.DoesNotContain("earlier message", card.Text);
        Assert.DoesNotContain("reply context", card.Text);
        Assert.DoesNotContain("Operator reply", card.Text);
        Assert.Contains(context + response, bundle.CombinedText);
    }

    [Fact]
    public void ReplyWithOnlyAFileCannotSteerQuotedHistoryAsText()
    {
        const string context = "Telegram reply context:\n> earlier message\n\nOperator reply:\n(no text)";
        TelegramInputBundle bundle = Draft() with
        {
            TextParts = [new(context, "text", 1, DateTimeOffset.UnixEpoch, context.Length)],
            Attachments = [Image],
        };
        TelegramInputBundleCard card = CreateRenderer().Render(bundle, Working with { AllowAttachmentSteering = false });

        Assert.EndsWith("1 image", card.Text);
        Assert.DoesNotContain("earlier message", card.Text);
        Assert.DoesNotContain("Steer text", Labels(card));
        AssertCallbacks(card, bundle, "bqueue", "badd", "bclear", "bcancel");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(9000)]
    public void OlderReplyDraftsAndInvalidPreviewOffsetsKeepContextHidden(int? start)
    {
        const string context = "Telegram reply context:\n> earlier message\n\nOperator reply:\nquestion";
        TelegramInputBundle bundle = Draft() with
        {
            TextParts = [new(context, "text", 1, DateTimeOffset.UnixEpoch, start)],
        };
        TelegramInputBundleCard card = CreateRenderer().Render(bundle, Idle);

        Assert.EndsWith("Reply preview unavailable.", card.Text);
        Assert.DoesNotContain("earlier message", card.Text);
        Assert.Equal(context, bundle.CombinedText);
    }

    [Fact]
    public void LongDraftShowsTheNewestAdditionWithoutChangingThePrompt()
    {
        TelegramInputBundle bundle = Draft(new string('a', 500), "second\n\n  chunk");
        string fullText = bundle.CombinedText;
        TelegramInputBundleCard card = CreateRenderer().Render(bundle, Working);

        Assert.Contains("2 messages", card.Text);
        Assert.EndsWith("… second chunk", card.Text);
        Assert.Equal(fullText, bundle.CombinedText);
    }

    [Fact]
    public void PreviewBoundaryKeepsEmojiAndCombiningCharactersIntact()
    {
        foreach (string marker in new[] { "\U0001F680", "e\u0301" })
        {
            string prefix = new('a', 78);
            TelegramInputBundleCard card = CreateRenderer().Render(Draft(prefix + marker + "end"), Idle);
            Assert.EndsWith(prefix + "…", card.Text);
        }
    }

    [Theory]
    [InlineData("session-12345")]
    [InlineData(@"C:\private\project")]
    [InlineData("/private/project")]
    public void SessionIdAndPathFallbacksStayOffTheCard(string name)
    {
        TelegramInputBundleCard card = CreateRenderer().Render(Draft("ready") with { SessionName = name }, Idle);

        Assert.StartsWith("Draft" + Environment.NewLine, card.Text);
        Assert.DoesNotContain(name, card.Text);
    }

    [Theory]
    [InlineData("Submitted", "Sending…")]
    [InlineData("Sent", "Sent to Codex")]
    [InlineData("Queued", "Queued for next turn")]
    [InlineData("Steered", "Sent to this turn")]
    [InlineData("Cancelled", "Draft cancelled")]
    [InlineData("Expired", "Draft expired")]
    public void SubmittedAndTerminalCardsHaveNoPromptOrButtons(string status, string expected)
    {
        TelegramInputBundle bundle = Draft("private prompt") with { Status = Enum.Parse<TelegramInputBundleStatus>(status) };
        TelegramInputBundleCard card = CreateRenderer().Render(bundle, Working);

        Assert.Equal(expected, card.Text);
        Assert.Empty(card.Buttons);
    }

    private static TelegramInputBundle Draft(params string[] messages) => new()
    {
        Id = "bundle-1",
        UserId = 42,
        SessionId = "session-12345",
        SessionName = "Demo",
        TraceId = "trace-9876",
        Conversation = new TelegramConversationScope(1234, 55),
        UpdatedAt = DateTimeOffset.UnixEpoch,
        TextParts = messages.Select((text, index) => new TelegramInputTextPart(text, "text", index, DateTimeOffset.UnixEpoch)).ToList(),
    };

    private static string[] Labels(TelegramInputBundleCard card)
        => card.Buttons.SelectMany(row => row).Select(button => button.Text).ToArray();

    private static void AssertCallbacks(TelegramInputBundleCard card, TelegramInputBundle bundle, params string[] actions)
        => Assert.Equal(actions.Select(action => TelegramInputBundleCardBehavior.CallbackData(bundle, action)),
            card.Buttons.SelectMany(row => row).Select(button => button.CallbackData));

    private static TelegramInputBundleCardRenderer CreateRenderer(int autoSeconds = 25)
        => new(Microsoft.Extensions.Options.Options.Create(new TelegramInputOptions
        {
            PreviewCharacters = 80,
            AutoDispatchAfterSeconds = autoSeconds,
        }));
}
