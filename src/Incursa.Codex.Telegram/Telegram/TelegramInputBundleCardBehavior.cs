using System.Globalization;

namespace Incursa.Codex.Telegram.Telegram;

internal sealed record TelegramInputBundleCardContext(
    bool HasSteerableTurn,
    bool ShouldQueueForLater,
    bool AllowAttachmentSteering,
    string? Notice = null);

internal sealed record TelegramInputBundleAction(string Label, string CallbackPrefix);

internal sealed record TelegramInputBundleCardBehavior(
    string StatusText,
    string? AdvisoryText,
    IReadOnlyList<IReadOnlyList<TelegramInputBundleAction>> ActionRows)
{
    public static TelegramInputBundleCardBehavior Resolve(
        TelegramInputBundle bundle,
        TelegramInputBundleCardContext context)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(context);

        if (bundle.Status is not TelegramInputBundleStatus.Capturing)
        {
            return new(FormatTerminalStatus(bundle.Status), null, []);
        }

        TelegramInputBundleAction cancel = new("Cancel", "bcancel");
        if (!bundle.HasContent)
        {
            return new("Draft", "Add a message or file.", [[cancel]]);
        }

        TelegramInputBundleAction queue = new("Queue next", "bqueue");
        IReadOnlyList<TelegramInputBundleAction> actions;
        string? advisory = null;
        if (context.HasSteerableTurn)
        {
            if (bundle.Attachments.Count > 0 && !context.AllowAttachmentSteering)
            {
                actions = bundle.TextParts.Any(part => !string.IsNullOrWhiteSpace(part.PreviewText))
                    ? [queue, new("Steer text", "bsteertext")]
                    : [queue];
                advisory = "Queue files for the next turn.";
            }
            else
            {
                TelegramInputBundleAction steer = new("Steer now", "bsteer");
                actions = bundle.Intent is TelegramInputBundleIntent.QueueNext
                    ? [queue, steer]
                    : [steer, queue];
            }
        }
        else if (context.ShouldQueueForLater)
        {
            actions = [queue];
            advisory = "Waiting for the previous reply.";
        }
        else
        {
            actions = [new("Send now", "bsend")];
        }

        return new("Draft", context.Notice ?? advisory, [actions, [new("Add more", "badd"), new("Clear", "bclear"), cancel]]);
    }

    public static string Revision(TelegramInputBundle bundle)
        => bundle.UpdatedAt.UtcTicks.ToString("x", CultureInfo.InvariantCulture);

    public static string CallbackData(TelegramInputBundle bundle, string callbackPrefix)
        => $"{callbackPrefix}:{bundle.Id}|{Revision(bundle)}";

    public static TelegramInputBundleCallback ParseCallback(string value)
    {
        string[] parts = value.Split('|', 2, StringSplitOptions.TrimEntries);
        return new TelegramInputBundleCallback(
            parts.Length > 0 ? parts[0] : string.Empty,
            parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1] : null);
    }

    private static string FormatTerminalStatus(TelegramInputBundleStatus status)
        => status switch
        {
            TelegramInputBundleStatus.Submitted => "Sending…",
            TelegramInputBundleStatus.Queued => "Queued for next turn",
            TelegramInputBundleStatus.Steered => "Sent to this turn",
            TelegramInputBundleStatus.Sent => "Sent to Codex",
            TelegramInputBundleStatus.Cancelled => "Draft cancelled",
            TelegramInputBundleStatus.Expired => "Draft expired",
            _ => status.ToString(),
        };
}

internal sealed record TelegramInputBundleCallback(string BundleId, string? Revision);
