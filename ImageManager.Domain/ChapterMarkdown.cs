using System.Text;
using System.Text.RegularExpressions;

namespace ImageManager.Domain;

// Renders a parsed Word chapter as markdown meant to be read as a *diff*, not as the finished
// book: bold, italics and headings survive, while fonts, colours, spacing and soft line breaks
// are dropped on purpose.
//
// Determinism is a hard requirement, not a nicety. The git sync decides "this chapter changed"
// by comparing rendered bytes, so any transform that varies between two renders of the same
// document would make every chapter look edited on every sync.
public static class ChapterMarkdown
{
    private const int MaxHeadingLevel = 6;

    public static string Render(IReadOnlyList<DocParagraph> paragraphs)
    {
        var blocks = new List<string>();

        foreach (var paragraph in paragraphs)
        {
            var heading = paragraph.HeadingLevel > 0;

            // Word's heading styles carry bold in the style itself, so emphasis inside a heading
            // is an artifact of the theme rather than the author's intent.
            var body = RenderRuns(paragraph.Runs, dropEmphasis: heading);
            if (body.Length == 0) continue; // spacer paragraphs hold no content

            blocks.Add(heading
                ? new string('#', Math.Min(paragraph.HeadingLevel, MaxHeadingLevel)) + " " + body
                : EscapeBlockStart(body));
        }

        // Exactly one blank line between blocks, LF endings, and a single trailing newline: no
        // "\ No newline at end of file" markers and nothing that varies by host.
        return blocks.Count == 0 ? "" : string.Join("\n\n", blocks) + "\n";
    }

    private static string RenderRuns(IReadOnlyList<DocRun> runs, bool dropEmphasis)
    {
        var normalized = new List<DocRun>();
        foreach (var run in runs)
        {
            var text = NormalizeWhitespace(run.Text);
            if (text.Length == 0) continue;
            normalized.Add(dropEmphasis ? new DocRun(text) : new DocRun(text, run.Bold, run.Italic));
        }

        // Word fragments a single italic phrase into several runs whenever it feels like it —
        // spellcheck state and revision residue both do it, and the split points move between
        // saves. Without merging, one phrase emits "*so**me*" and re-fragments differently every
        // time, so the diff churns on documents nobody touched.
        var merged = new List<DocRun>();
        foreach (var run in normalized)
        {
            var last = merged.Count > 0 ? merged[^1] : null;
            if (last is not null && last.Bold == run.Bold && last.Italic == run.Italic)
                merged[^1] = last with { Text = last.Text + run.Text };
            else
                merged.Add(run);
        }

        var sb = new StringBuilder();
        foreach (var run in merged) sb.Append(Emit(run));

        // Two merged runs can each end/begin with a space once their own whitespace is hoisted out.
        return CollapseSpaces(sb.ToString()).Trim();
    }

    // Markdown ignores emphasis markers that hug whitespace ("* word *"), and Word routinely
    // parks the trailing space inside the italic run. Hoisting the outer spaces back out keeps
    // the emphasis working.
    private static string Emit(DocRun run)
    {
        var text = run.Text;
        var start = 0;
        var end = text.Length;
        while (start < end && text[start] == ' ') start++;
        while (end > start && text[end - 1] == ' ') end--;

        var core = text[start..end];
        if (core.Length == 0) return text; // whitespace only: never wrap it in markers

        var marker = (run.Bold, run.Italic) switch
        {
            (true, true) => "***",
            (true, false) => "**",
            (false, true) => "*",
            _ => ""
        };

        return text[..start] + marker + EscapeInline(core) + marker + text[end..];
    }

    // Non-breaking spaces, tabs, soft line breaks and zero-width junk all collapse to plain
    // spaces. Word swaps between them freely and a diff that churns on invisible characters is
    // worse than useless.
    private static string NormalizeWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            // Zero-width space / non-joiner / joiner, and the byte-order mark.
            if (ch is '\u200B' or '\u200C' or '\u200D' or '\uFEFF') continue;
            sb.Append(char.IsWhiteSpace(ch) ? ' ' : ch);
        }

        return CollapseSpaces(sb.ToString());
    }

    private static string CollapseSpaces(string text) => Regex.Replace(text, " {2,}", " ");

    private static string EscapeInline(string text) => text
        .Replace("\\", "\\\\")
        .Replace("*", "\\*")
        .Replace("_", "\\_")
        .Replace("`", "\\`");

    // A paragraph that happens to open with "#", "- " or "1." would otherwise render as a
    // heading or a list item.
    private static readonly Regex BlockStart = new(@"^(#{1,6} |[-+>] |\d+[.)] )", RegexOptions.Compiled);

    private static string EscapeBlockStart(string text) => BlockStart.IsMatch(text) ? "\\" + text : text;
}
