using System.Text;
using ImageManager.Domain;

namespace ImageManager.Application;

// Builds the commit message for a re-sync. The body is the readable record of what happened to the
// manuscript -- splits and renumbers especially, since git cannot express "this chapter came out of
// that one" on its own, and every "renamed" label a git client shows is only that client's guess.
//
// The subject can be overridden from the sync page; the body is always generated, because it is a
// factual account of the plan rather than a description of it.
public static class ChapterCommitMessage
{
    private const string NothingToSay = "Re-sync chapters (no changes)";

    public static string For(IReadOnlyList<PlannedChapter> changes, string? subject = null)
    {
        if (changes.Count == 0) return NothingToSay;

        var line = Clean(subject) ?? Subject(changes);
        return $"{line}\n\n{Body(changes)}";
    }

    // The default subject, and what the sync page pre-fills for editing.
    public static string Subject(IReadOnlyList<PlannedChapter> changes)
    {
        if (changes.Count == 0) return NothingToSay;

        var counts = new List<string>();
        void Count(ChapterSyncAction action, string label)
        {
            var n = changes.Count(c => c.Action == action);
            if (n > 0) counts.Add($"{n} {label}");
        }

        Count(ChapterSyncAction.Added, "added");
        Count(ChapterSyncAction.Updated, "edited");
        var paired = changes.Count(c => c.RenamedFrom is not null);
        var renamed = changes.Count(c => c.Action == ChapterSyncAction.Renamed) + paired;
        if (renamed > 0) counts.Add($"{renamed} renamed");
        Count(ChapterSyncAction.Reordered, "reordered");
        Count(ChapterSyncAction.Removed, "removed");

        return $"Re-sync {changes.Count} chapter{(changes.Count == 1 ? "" : "s")}: {string.Join(", ", counts)}";
    }

    // The message for the move-only commit that precedes a content change.
    public static string ForRenames(IReadOnlyList<PlannedChapter> renamed)
    {
        var pairs = renamed
            .OrderBy(c => c.Book, StringComparer.Ordinal)
            .ThenBy(c => c.Number)
            .Select(c => $"{c.Book} - {c.RenamedFrom!.Title} -> {c.Title}")
            .ToList();

        var subject = pairs.Count == 1
            ? $"Rename {pairs[0]}"
            : $"Rename {pairs.Count} chapters";

        var body = string.Join("\n", pairs);
        return subject
             + "\n\nContent is untouched, so the rename is recorded exactly rather than inferred"
             + "\nfrom similarity.\n\n"
             + body
             + "\n";
    }

    public static string Body(IReadOnlyList<PlannedChapter> changes)
    {
        var sb = new StringBuilder();

        foreach (var chapter in changes
            .OrderBy(c => c.Book, StringComparer.Ordinal)
            .ThenBy(c => c.Number))
        {
            // Drift carries no chapter number, so naming one would invent a fact.
            sb.Append(chapter.Action == ChapterSyncAction.Removed && chapter.Previous is null
                ? $"{chapter.Action,-9} {chapter.Book} - {chapter.Title}"
                : $"{chapter.Action,-9} {chapter.Book} - Chapter {chapter.Number} - {chapter.Title}");
            var note = Note(chapter);
            if (note is not null) sb.Append($" ({note})");
            sb.Append('\n');
        }

        return sb.ToString();
    }

    // A git subject is one line. Anything pasted in with newlines collapses rather than silently
    // turning the rest of the sentence into body text.
    private static string? Clean(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return null;

        var single = string.Join(" ", subject
            .Split('\n', '\r')
            .Select(part => part.Trim())
            .Where(part => part.Length > 0));

        return single.Length == 0 ? null : single;
    }

    private static string? Note(PlannedChapter chapter)
    {
        if (chapter.Match is { Kind: ChapterMatchKind.Split } split)
            return $"split from {string.Join(", ", split.Sources)}";

        if (chapter.Match is { Kind: ChapterMatchKind.Merge } merge)
            return $"merged from {string.Join(", ", merge.Sources)}";

        if (chapter.RenamedFrom is { } paired)
            return $"was {paired.Title}, moved in the preceding commit";

        if (chapter.Action == ChapterSyncAction.Renamed && chapter.Previous is { } renamed)
            return $"was {renamed.Title}";

        if (chapter.Action == ChapterSyncAction.Reordered && chapter.Previous is { } moved)
            return $"was chapter {moved.Number}";

        if (chapter.Action == ChapterSyncAction.Removed && chapter.Previous is null)
            return "no longer in Drive, and never recorded in the manifest";

        return null;
    }
}
