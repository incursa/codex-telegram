using System.Globalization;
using System.Text;
using Incursa.Codex.Telegram.Services;

namespace Incursa.Codex.Telegram.Telegram;

internal sealed partial class TelegramCodexBotCommandHandler
{
    private const int ChoicesPerPage = 5;
    private const int MaxSessionChoices = 20;

    private async Task HandleChooserPageAsync(TelegramInboundMessage message, string value,
        ITelegramBotMessageSender sender, CancellationToken token)
    {
        string[] parts = value.Split('|');
        if (int.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out int page))
        {
            if (parts is ["projects", _])
            {
                await HandleProjectsAsync(message, sender, token, page);
                return;
            }

            if (parts is ["managed" or "history", var count, _]
                && int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out int limit)
                && limit is >= 1 and <= MaxSessionChoices && page <= (limit - 1) / ChoicesPerPage)
            {
                await HandleSessionsAsync(message, sender, token, page, new SessionListRequest(parts[0] == "history", limit));
                return;
            }
        }

        await ReplyAsync(sender, message, "That page is unavailable. Open the list again from Home.",
            [[new("Home", "nav:home")]], token, includeNavigationButtons: false);
    }

    private async Task ShowSessionsAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender,
        SessionListView view, CancellationToken token, int page)
    {
        int count = view.Sessions.Count;
        int start = ChoicePageStart(page, count);
        string title = view.IncludeAll ? "Recent sessions" : "Sessions";
        string text = ChoiceHeading(title, start, count);
        if (count == 0)
        {
            text += Environment.NewLine + (view.IncludeAll
                ? "No recent sessions. Start a new session to begin."
                : "No sessions here yet. Check History or start a new session.");
        }
        else if (view.FilteredSessionCount > count)
        {
            text += Environment.NewLine + $"Showing {count} of {view.FilteredSessionCount} sessions.";
        }

        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        var names = view.Sessions.Select(session => ChoiceName(session.Name, "Untitled session")).ToArray();
        for (int index = start; index < Math.Min(start + ChoicesPerPage, count); index++)
        {
            CodexSessionSummary session = view.Sessions[index];
            bool selected = string.Equals(session.Id, view.ActiveSessionId, StringComparison.OrdinalIgnoreCase);
            string name = names[index];
            if (names.Count(item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase)) > 1)
            {
                name = $"{index + 1}. {name}";
            }
            string detail = session.Status == CodexSessionStatus.Exited
                ? FormatRelativeAge(session.LastActivityUtc)
                : FormatStatusValue(session.Status);
            string key = Encoding.UTF8.GetByteCount(session.Id) <= 60 ? session.Id : GetShortSessionId(session.Id);
            rows.Add([new($"{(selected ? "✓ " : "")}{name} · {detail}", $"use:{key}")]);
        }

        string scope = view.IncludeAll ? "history" : "managed";
        AddChoicePaging(rows, $"browse:{scope}|{view.Limit}", start, count);
        List<TelegramReplyButton> browse = [];
        if (view.IncludeAll)
        {
            browse.Add(new("Back to sessions", "nav:sessions"));
        }
        else
        {
            browse.Add(new("History", $"browse:history|{MaxSessionChoices}|0"));
        }

        if (start + ChoicesPerPage >= count && view.FilteredSessionCount > count && count < MaxSessionChoices)
        {
            browse.Add(new("Show more", $"browse:{scope}|{MaxSessionChoices}|{count / ChoicesPerPage}"));
        }

        if (browse.Count > 0)
        {
            rows.Add(browse);
        }

        rows.Add([new("New session", "new:_"), new("Home", "nav:home")]);
        await ReplyAsync(sender, message, text, rows, token, includeNavigationButtons: false);
    }

    private async Task ShowProjectsAsync(TelegramInboundMessage message, ITelegramBotMessageSender sender,
        IReadOnlyList<ProjectChoice> projects, string? activeProject, CancellationToken token, int page)
    {
        int start = ChoicePageStart(page, projects.Count);
        string text = ChoiceHeading("Projects", start, projects.Count) + Environment.NewLine
            + (projects.Count == 0
                ? "Add your first project with /project add <absolute path>."
                : "Choose where new sessions will start.");
        List<IReadOnlyList<TelegramReplyButton>> rows = [];
        for (int index = start; index < Math.Min(start + ChoicesPerPage, projects.Count); index++)
        {
            ProjectChoice project = projects[index];
            string selected = PathComparer.Equals(project.WorkingDirectory, activeProject) ? "✓ " : "";
            string number = projects.Count > 1 ? $"{index + 1}. " : "";
            rows.Add([new($"{selected}{number}{ChoiceName(project.Name, "Workspace")}", $"project:{project.Key}")]);
        }

        AddChoicePaging(rows, "browse:projects", start, projects.Count);
        rows.Add([new("Home", "nav:home")]);
        await ReplyAsync(sender, message, text, rows, token, includeNavigationButtons: false);
    }

    private static int ChoicePageStart(int page, int count)
        => Math.Clamp(page, 0, Math.Max(0, (count - 1) / ChoicesPerPage)) * ChoicesPerPage;

    private static string ChoiceHeading(string title, int start, int count)
        => count <= ChoicesPerPage ? title : $"{title} · {start + 1}–{Math.Min(start + ChoicesPerPage, count)} of {count}";

    private static void AddChoicePaging(List<IReadOnlyList<TelegramReplyButton>> rows, string prefix, int start, int count)
    {
        if (count <= ChoicesPerPage)
        {
            return;
        }

        int page = start / ChoicesPerPage;
        List<TelegramReplyButton> paging = [];
        if (start > 0)
        {
            paging.Add(new("Previous", $"{prefix}|{page - 1}"));
        }
        if (start + ChoicesPerPage < count)
        {
            paging.Add(new("Next", $"{prefix}|{page + 1}"));
        }
        rows.Add(paging);
    }

    private static string ChoiceName(string value, string fallback)
    {
        string name = CodexTextFormatting.ResolveDisplayName(value, null);
        if (name.Length == 0 || name.Contains('\\') || name.StartsWith('/') || name.Contains(" /") || name.Contains(":/"))
        {
            return fallback;
        }

        const int maxLength = 24;
        int[] elements = StringInfo.ParseCombiningCharacters(name);
        return elements.Length <= maxLength ? name : name[..elements[maxLength - 1]].TrimEnd() + "…";
    }
}
