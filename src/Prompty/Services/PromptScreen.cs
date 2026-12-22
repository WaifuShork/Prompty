using System.Text.RegularExpressions;

namespace Prompty.Services;

/// <summary>One choice in a Claude Code prompt panel, in screen order (0 = top).</summary>
public sealed record PromptOption(int Index, string Label, bool HasCursor);

/// <summary>
/// A choice Claude Code is waiting on, other than an AskUserQuestion question (see <see cref="QuestionScreen"/>):
/// a tool permission prompt, the "Trust this folder?" check, and similar pickers. Read from the console screen,
/// because Claude Code doesn't write them anywhere else. Layout (Claude Code 2.1.354):
/// <code>
/// ────────────────────────────────            a full-width rule opens the panel
///  Create file                                 title
///  hello.txt                                   details (a diff, a command, a path…)
///  Do you want to create hello.txt?            question: the last line above the options
///  ❯ 1. Yes                                    options; ❯ is the cursor. Numbers are optional
///    2. Yes, and switch to accept edits (…)    ("Trust this folder?" has none); long labels wrap
///       session (shift+tab)                    onto deeper-indented lines
///    3. No
///  tab to amend · … · esc to cancel            footer, last line on screen
/// </code>
/// Options are picked with the arrow keys and Enter, which works with or without numbers.
/// </summary>
public sealed partial record PromptScreen(string Title, string Detail, string Question, IReadOnlyList<PromptOption> Options)
{
    /// <summary>Identifies what's on screen, so a card stays put while the same prompt is showing.</summary>
    public string Key => Title + "\n" + Question + "\n" + string.Join("\n", Options.Select(o => o.Label));
    public int CursorIndex => Options.FirstOrDefault(o => o.HasCursor)?.Index ?? 0;

    [GeneratedRegex(@"^─{20,}$")]
    private static partial Regex RuleRegex();
    [GeneratedRegex(@"^\d+\.\s+")]
    private static partial Regex NumberRegex();
    [GeneratedRegex(@"^[╌─\s]+$")]
    private static partial Regex DashedRegex();

    public static PromptScreen? Parse(string screen)
    {
        var lines = screen.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).ToList();
        var footer = lines.FindLastIndex(l => l.Contains("esc to cancel", StringComparison.OrdinalIgnoreCase)
                                              || l.Contains("enter to confirm", StringComparison.OrdinalIgnoreCase));
        // The panel sits at the bottom of the screen; a footer above other content is old scrollback.
        if (footer < 0 || lines.Skip(footer + 1).Any(l => l.Trim().Length > 0)) return null;
        var top = footer > 0 ? lines.FindLastIndex(footer - 1, l => RuleRegex().IsMatch(l.Trim())) : -1;
        if (top < 0) return null;

        var cursor = -1;
        for (var i = top + 1; i < footer; i++)
            if (lines[i].TrimStart().StartsWith('❯')) { cursor = i; break; }
        if (cursor < 0) return null;
        var labelCol = lines[cursor].IndexOf('❯') + 2;

        bool IsOption(string l) => l.Length > labelCol && l[labelCol] != ' ' && l[..labelCol].All(c => c is ' ' or '❯');
        bool IsContinuation(string l) => l.Length > labelCol + 1 && l[..(labelCol + 1)].All(c => c == ' ');

        // Options above the cursor (with their wrapped lines), then down to the footer.
        var first = cursor;
        while (first - 1 > top && (IsOption(lines[first - 1]) || IsContinuation(lines[first - 1]))) first--;
        while (first < cursor && !IsOption(lines[first])) first++;

        var labels = new List<(string Text, bool Cursor)>();
        var end = first;
        for (; end < footer; end++)
        {
            var l = lines[end];
            if (IsOption(l)) labels.Add((l[labelCol..].Trim(), l.Contains('❯')));
            else if (IsContinuation(l) && labels.Count > 0) labels[^1] = (labels[^1].Text + " " + l.Trim(), labels[^1].Cursor);
            else if (l.Trim().Length == 0) continue;
            else break;
        }
        if (labels.Count < 2) return null;

        var above = lines.Skip(top + 1).Take(first - top - 1).Where(l => l.Trim().Length > 0 && !DashedRegex().IsMatch(l)).ToList();
        if (above.Count == 0) return null;
        var title = above[0].Trim();
        var question = above.Count > 1 ? above[^1].Trim() : "";
        var body = above.Skip(1).Take(Math.Max(0, above.Count - 2)).ToList();
        var indent = body.Count == 0 ? 0 : body.Min(l => l.Length - l.TrimStart().Length);
        var detail = string.Join("\n", body.Select(l => l[Math.Min(indent, l.Length)..]));

        var options = labels.Select((o, i) => new PromptOption(i, NumberRegex().Replace(o.Text, ""), o.Cursor)).ToList();
        return new PromptScreen(title, detail, question, options);
    }
}
