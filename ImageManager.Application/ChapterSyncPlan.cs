using ImageManager.Domain;

namespace ImageManager.Application;

public enum ChapterSyncAction
{
    // Prose, number and title all match what is already committed.
    Unchanged,

    // No manifest entry for this Drive file: either a genuinely new chapter or a split half.
    Added,

    // The prose changed.
    Updated,

    // Retitled. Paths are built from the title, so this moves files.
    Renamed,

    // Renumbered only. No file moves, but index.md and the search index both need to follow.
    Reordered,

    // The manifest has it, Drive no longer does.
    Removed
}

// One chapter as the sync proposes to record it.
//
// The rendered markdown and the original bytes ride along on the plan so that approving it does
// not mean downloading and converting the whole manuscript a second time.
public sealed class PlannedChapter
{
    public required string Id { get; init; }
    public required string Book { get; init; }
    public required int Number { get; init; }
    public required string Title { get; init; }
    public required string DriveFileId { get; init; }
    public required ChapterSyncAction Action { get; init; }
    public required string MarkdownPath { get; init; }
    public required string DocxPath { get; init; }

    public string Markdown { get; init; } = "";
    public byte[] Docx { get; init; } = Array.Empty<byte>();
    public string MarkdownSha { get; init; } = "";

    // What the manifest held for this chapter before the sync, when it held anything.
    public ManifestChapter? Previous { get; init; }

    // Set only for chapters with no manifest entry, where similarity had to guess whether this is
    // new prose or a piece of something already committed.
    public ChapterMatch? Match { get; set; }

    // Cleared by the user in the review step to leave a chapter out of the commit.
    public bool Approved { get; set; } = true;

    // Set on an Added chapter to say it is really a retitle of a chapter being removed. Git stores no
    // renames, so the sync commits the move on its own first, keeping the content identical, which is
    // the only way to make the rename certain rather than a similarity guess.
    public PlannedChapter? RenamedFrom { get; set; }

    // Removed chapters this one could be a retitle of, best candidate first. Populated during planning
    // so the review step can offer them without another pass over the repository.
    public IReadOnlyList<RenameCandidate> RenameCandidates { get; set; } = Array.Empty<RenameCandidate>();

    // Paired removals are not deletions: the move carries the file to its new name.
    public bool PairedAway { get; set; }

    // True when the tool proposed the pairing rather than the author choosing it. Shown as a
    // suggestion, because a wrong pairing nobody notices buries a chapter's history.
    public bool RenameAutoSuggested { get; set; }

    public ChapterSyncAction Effective =>
        RenamedFrom is not null ? ChapterSyncAction.Renamed : Action;

    // A similarity verdict of anything but Same is a guess, and guessing wrong either buries a
    // chapter's history or forks it. Those get held back for a human.
    public bool NeedsReview => Match is not null && Match.Kind != ChapterMatchKind.Same;

    public ManifestChapter ToManifestEntry() =>
        new(Id, Book, Number, Title, MarkdownPath, DocxPath, MarkdownSha);
}

public sealed class ChapterSyncPlan
{
    public required IReadOnlyList<PlannedChapter> Chapters { get; init; }

    // The manifest as it stood before this sync.
    public required ChapterManifest Manifest { get; init; }

    public IReadOnlyList<PlannedChapter> Changes =>
        Chapters.Where(c => c.Action != ChapterSyncAction.Unchanged).ToList();

    // Removals available to pair with, in the same book, excluding ones already claimed.
    public IReadOnlyList<PlannedChapter> PairableWith(PlannedChapter added) =>
        Chapters.Where(c => c.Action == ChapterSyncAction.Removed
                         && c.Book == added.Book
                         && (!c.PairedAway || c.Id == added.RenamedFrom?.Id))
                .ToList();

    public IReadOnlyList<PlannedChapter> Review => Chapters.Where(c => c.NeedsReview).ToList();

    public int UnchangedCount => Chapters.Count(c => c.Action == ChapterSyncAction.Unchanged);
}

// RenameCommitSha is set when moves were committed ahead of the content, which happens only when the
// user paired a removal with an addition.
public sealed record ChapterSyncResult(
    string? CommitSha, int Committed, int Reindexed, int Removed, string? RenameCommitSha = null);

// A removal an addition might be a retitle of, with how much of their prose overlaps.
public sealed record RenameCandidate(string Id, string Title, double Similarity);
