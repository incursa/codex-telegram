using System.Globalization;
using System.Text;
using Incursa.Codex.Telegram.Options;
using Incursa.Codex.Telegram.Services;
using Microsoft.Extensions.Options;

namespace Incursa.Codex.Telegram.Telegram;

internal interface ITelegramInputBundleCardRenderer
{
    TelegramInputBundleCard Render(TelegramInputBundle bundle, TelegramInputBundleCardContext context);
}

internal sealed record TelegramInputBundleCard(
    string Text,
    IReadOnlyList<IReadOnlyList<TelegramReplyButton>> Buttons);

internal sealed class TelegramInputBundleCardRenderer : ITelegramInputBundleCardRenderer
{
    private readonly IOptions<TelegramInputOptions> _options;

    public TelegramInputBundleCardRenderer(IOptions<TelegramInputOptions> options)
    {
        _options = options;
    }

    public TelegramInputBundleCard Render(TelegramInputBundle bundle, TelegramInputBundleCardContext context)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(context);
        TelegramInputBundleCardBehavior behavior = TelegramInputBundleCardBehavior.Resolve(bundle, context);
        return new TelegramInputBundleCard(BuildText(bundle, behavior), BuildButtons(bundle, behavior));
    }

    private string BuildText(TelegramInputBundle bundle, TelegramInputBundleCardBehavior behavior)
    {
        if (bundle.Status is not TelegramInputBundleStatus.Capturing)
        {
            return behavior.StatusText;
        }

        StringBuilder builder = new(behavior.StatusText);
        string name = CodexTextFormatting.ResolveDisplayName(bundle.SessionName, null);
        if (name.Length > 0 && !name.Equals(bundle.SessionId, StringComparison.OrdinalIgnoreCase)
            && !name.Contains('\\') && !name.StartsWith('/') && !name.Contains(" /") && !name.Contains(":/"))
        {
            builder.Append(" · ").Append(TrimPreview(name, 28));
        }

        builder.AppendLine();
        if (bundle.HasContent)
        {
            int seconds = _options.Value.AutoDispatchAfterSeconds;
            if (bundle.ManualDispatchOnly)
            {
                builder.AppendLine("Auto-send paused. Choose an action below.");
            }
            else if (seconds > 0)
            {
                // At dispatch the session may have started or finished work since this card was sent.
                builder.AppendLine(CultureInfo.InvariantCulture, $"Sends after {seconds}s idle. Queues if busy.");
            }
            else
            {
                builder.AppendLine("Choose an action when ready.");
            }
        }

        if (!string.IsNullOrEmpty(behavior.AdvisoryText))
        {
            builder.AppendLine(behavior.AdvisoryText);
        }

        string[] parts = bundle.TextParts
            .Select(part => string.Join(' ', part.PreviewText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(text => text.Length > 0)
            .ToArray();
        int images = bundle.Attachments.Count(attachment => attachment.IsImage);
        List<string> counts = [];
        AddCount(counts, parts.Length, "message");
        AddCount(counts, images, "image");
        AddCount(counts, bundle.Attachments.Count - images, "file");
        builder.AppendJoin(" · ", counts);

        if (parts.Length == 0 && bundle.TextParts.Count > 0 && bundle.Attachments.Count == 0)
        {
            builder.Append("Reply preview unavailable.");
        }

        if (parts.Length > 0)
        {
            builder.AppendLine().AppendLine();
            string preview = string.Join(" · ", parts);
            int limit = GetPreviewCharacters();
            if (preview.Length > limit && parts.Length > 1)
            {
                // Show the latest addition even when the first message fills the entire preview.
                builder.Append("… ").Append(TrimPreview(parts[^1], limit - 2));
            }
            else
            {
                builder.Append(TrimPreview(preview, limit));
            }
        }

        return builder.ToString().TrimEnd();
    }

    private static IReadOnlyList<IReadOnlyList<TelegramReplyButton>> BuildButtons(
        TelegramInputBundle bundle,
        TelegramInputBundleCardBehavior behavior)
        => behavior.ActionRows
            .Select(row => row
                .Select(action => new TelegramReplyButton(
                    action.Label,
                    TelegramInputBundleCardBehavior.CallbackData(bundle, action.CallbackPrefix)))
                .ToArray())
            .ToArray();

    private int GetPreviewCharacters()
        => Math.Clamp(
            _options.Value.PreviewCharacters,
            TelegramInputLimits.MinPreviewCharacters,
            TelegramInputLimits.MaxPreviewCharacters);

    private static string TrimPreview(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        int length = 0;
        while (length < maxLength - 1)
        {
            int next = length + StringInfo.GetNextTextElementLength(value, length);
            if (next >= maxLength)
            {
                break;
            }

            length = next;
        }

        return value[..length].TrimEnd() + "…";
    }

    private static void AddCount(List<string> counts, int count, string noun)
    {
        if (count > 0)
        {
            counts.Add(count == 1 ? $"1 {noun}" : $"{count.ToString(CultureInfo.InvariantCulture)} {noun}s");
        }
    }
}
