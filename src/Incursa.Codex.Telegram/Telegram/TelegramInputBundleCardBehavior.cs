using System.Globalization;

namespace Incursa.Codex.Telegram.Telegram;

internal sealed record TelegramInputBundleCardContext(
    bool HasSteerableTurn,
    bool ShouldQueueForLater,
    bool AllowAttachmentSteering);

internal sealed record TelegramInputBundleAction(
    string Label,
    string CallbackPrefix);

internal sealed record TelegramInputBundleCardBehavior(
    string StatusText,
    bool QueueWhenBusy,
    string? AdvisoryText,
    IReadOnlyList<IReadOnlyList<TelegramInputBundleAction>> ActionRows)
{
    public static TelegramInputBundleCardBehavior Resolve(
        TelegramInputBundle bundle,
        TelegramInputBundleCardContext context,
        bool timerEnabled = true)
    {
        if (bundle.Status != TelegramInputBundleStatus.Capturing)
        {
            return new(FormatTerminalStatus(bundle.Status), false, null, []);
        }

        bool busy = context.HasSteerableTurn || context.ShouldQueueForLater;
        List<IReadOnlyList<TelegramInputBundleAction>> rows = [];
        string? advisory = null;
        if (bundle.HasContent)
        {
            List<TelegramInputBundleAction> actions = [busy ? new("Queue next", "bqueue") : new("Send now", "bsend")];
            if (context.HasSteerableTurn)
            {
                if (bundle.Attachments.Count == 0 || context.AllowAttachmentSteering)
                {
                    actions.Add(new("Apply now", "bsteer"));
                }
                else
                {
                    advisory = "Files can only be queued for the next task.";
                    if (!string.IsNullOrWhiteSpace(bundle.CombinedText))
                    {
                        actions.Add(new("Apply text only", "bsteertext"));
                    }
                }
            }

            rows.Add(actions);
        }

        List<TelegramInputBundleAction> controls = [];
        if (timerEnabled && bundle.HasContent)
        {
            controls.Add(new(bundle.IsHeld ? "Restart timer" : "Hold", "bhold"));
        }

        controls.Add(new("Discard", "bcancel"));
        rows.Add(controls);
        return new(bundle.HasContent ? "Draft" : "Add input", busy, advisory, rows);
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
            TelegramInputBundleStatus.Paused => "Draft saved. Use /drafts to review.",
            TelegramInputBundleStatus.Submitted => "Sending…",
            TelegramInputBundleStatus.Queued => "Queued for next turn",
            TelegramInputBundleStatus.Steered => "Added to the current task.",
            TelegramInputBundleStatus.Sent => "Sent to Codex",
            TelegramInputBundleStatus.Cancelled => "Draft discarded",
            TelegramInputBundleStatus.Expired => "Draft expired",
            _ => status.ToString(),
        };

}

internal sealed record TelegramInputBundleCallback(string BundleId, string? Revision);
