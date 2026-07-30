using ImageManager.Application;
using ImageManager.Domain;

namespace ImageManager.Tests;

public class ChapterVersionSyncTests
{
    private const string BooksRoot = "books-root";
    private const string BookFolder = "book-connected";

    private readonly FakeDriveUploader _drive = new();
    private readonly FakeDocxMarkdownConverter _markdown = new();
    private readonly FakeDocxTextExtractor _text = new();
    private readonly FakeSearchIndex _index = new();
    private readonly FakeGitPublisher _git = new();

    private readonly ChapterVersionSync _sync;

    public ChapterVersionSyncTests()
    {
        _drive.FoldersByParent[BooksRoot] = new List<DriveFolderRef> { new(BookFolder, "Connected") };
        _drive.FilesByFolder[BookFolder] = new List<DriveFolderRef>();

        var indexer = new BookSearchIndexer(_drive, _text, _index);
        _sync = new ChapterVersionSync(indexer, _drive, _markdown, _text, _index, _git);
    }

    // Adds a chapter to Drive. <content> doubles as the document's identity for the fake converter.
    private void GiveDrive(string fileId, string fileName, byte content, string markdown)
    {
        _drive.FilesByFolder[BookFolder].Add(new DriveFolderRef(fileId, fileName));
        _drive.ContentByFileId[fileId] = new[] { content };
        _markdown.MarkdownByFirstByte[content] = markdown;
    }

    private void RenameInDrive(string fileId, string fileName)
    {
        var files = _drive.FilesByFolder[BookFolder];
        files[files.FindIndex(f => f.Id == fileId)] = new DriveFolderRef(fileId, fileName);
    }

    private Task<ChapterSyncPlan> Plan() => _sync.PlanAsync("token", BooksRoot);

    private static string LongProse(int from, int count)
        => string.Join(' ', Enumerable.Range(from, count).Select(i => $"w{i}")) + "\n";

    [Fact]
    public async Task FirstSync_AddsEveryChapter()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");

        var plan = await Plan();

        var chapter = Assert.Single(plan.Chapters);
        Assert.Equal(ChapterSyncAction.Added, chapter.Action);
        Assert.Equal("Connected/Chapters/Opening.md", chapter.MarkdownPath);
        Assert.Equal("Connected/WordDocs/Opening.docx", chapter.DocxPath);
    }

    [Fact]
    public async Task Apply_CommitsMarkdownDocxAndManifest_ThenIndexes()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");

        var result = await _sync.ApplyAsync(await Plan());

        Assert.Equal("commit-1", result.CommitSha);
        Assert.Equal(1, result.Reindexed);

        var commit = Assert.Single(_git.Commits);
        Assert.Contains("Connected/Chapters/Opening.md", commit.Files.Select(f => f.Path));
        Assert.Contains("Connected/WordDocs/Opening.docx", commit.Files.Select(f => f.Path));
        Assert.Contains(ChapterRepoPaths.ManifestPath, commit.Files.Select(f => f.Path));

        var indexed = Assert.Single(_index.Indexed);
        Assert.Equal(("Connected", 1, "Opening"), (indexed.Book, indexed.Number, indexed.Name));
    }

    [Fact]
    public async Task ResyncWithNoEdits_ProposesNothing()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        await _sync.ApplyAsync(await Plan());

        var plan = await Plan();

        Assert.Empty(plan.Changes);
        Assert.Equal(1, plan.UnchangedCount);
        Assert.Equal(ChapterSyncAction.Unchanged, plan.Chapters.Single().Action);
    }

    [Fact]
    public async Task ResyncAfterAnEdit_UpdatesInPlace()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        await _sync.ApplyAsync(await Plan());

        _markdown.MarkdownByFirstByte[1] = "Opening prose, revised.\n";
        var plan = await Plan();

        Assert.Equal(ChapterSyncAction.Updated, plan.Chapters.Single().Action);
    }

    [Fact]
    public async Task ResavingAnUntouchedDocument_IsNotAChange()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        await _sync.ApplyAsync(await Plan());

        // Word rewrites the container on every save, so the bytes differ while the prose does not.
        _drive.ContentByFileId["file-1"] = new byte[] { 1, 99 };

        Assert.Empty((await Plan()).Changes);
    }

    [Fact]
    public async Task RenumberedChapter_MovesNoFiles_ButUpdatesIndexAndSearch()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        await _sync.ApplyAsync(await Plan());
        _git.Commits.Clear();
        _index.Indexed.Clear();

        // Same Drive file, new number. Paths carry no number, so nothing moves on disk.
        RenameInDrive("file-1", "Chapter 2 - Opening.docx");
        var plan = await Plan();

        Assert.Equal(ChapterSyncAction.Reordered, plan.Chapters.Single().Action);

        await _sync.ApplyAsync(plan);

        var commit = Assert.Single(_git.Commits);
        Assert.Empty(commit.Deletions);
        Assert.Contains(ChapterRepoPaths.Index("Connected"), commit.Files.Select(f => f.Path));

        // Chunk ids carry the chapter number, so stale ones must go or search answers twice.
        Assert.Contains(("Connected", 1), _index.Deleted);
        Assert.Equal(2, Assert.Single(_index.Indexed).Number);
    }

    [Fact]
    public async Task TwoChaptersSharingATitle_AreRefusedRatherThanOverwritingEachOther()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "First prose.\n");
        GiveDrive("file-2", "Chapter 2 - Opening.docx", 2, "Second prose.\n");

        var plan = await Plan();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _sync.ApplyAsync(plan));

        Assert.Contains("Connected/Chapters/Opening.md", error.Message);
        Assert.Empty(_git.Commits);
    }

    [Fact]
    public async Task RetitledChapter_MovesToTheNewFilename()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        await _sync.ApplyAsync(await Plan());

        RenameInDrive("file-1", "Chapter 1 - The Opening.docx");
        var plan = await Plan();

        Assert.Equal(ChapterSyncAction.Renamed, plan.Chapters.Single().Action);
        Assert.Equal("Connected/Chapters/The Opening.md", plan.Chapters.Single().MarkdownPath);
    }

    [Fact]
    public async Task SplitChapter_IsFlaggedForReviewAgainstItsParent()
    {
        // One chapter holding two halves' worth of prose.
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, LongProse(1, 200));
        await _sync.ApplyAsync(await Plan());

        // The author cuts it in two: the original keeps its id and shrinks, the back half arrives
        // as a new document. The halves no longer overlap, so only the committed markdown can
        // reveal where the new one came from.
        _markdown.MarkdownByFirstByte[1] = LongProse(1, 100);
        GiveDrive("file-2", "Chapter 2 - Fallout.docx", 2, LongProse(101, 100));

        var plan = await Plan();
        var added = plan.Chapters.Single(c => c.Action == ChapterSyncAction.Added);

        Assert.Equal(ChapterMatchKind.Split, added.Match?.Kind);
        Assert.Equal(new[] { "Connected - Chapter 1 - Opening" }, added.Match!.Sources);
        Assert.True(added.NeedsReview);
        Assert.Contains(added, plan.Review);
    }

    [Fact]
    public async Task GenuinelyNewChapter_NeedsReviewButNamesNoParent()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, LongProse(1, 200));
        await _sync.ApplyAsync(await Plan());

        GiveDrive("file-2", "Chapter 2 - Elsewhere.docx", 2, LongProse(9000, 200));
        var plan = await Plan();
        var added = plan.Chapters.Single(c => c.Action == ChapterSyncAction.Added);

        Assert.Equal(ChapterMatchKind.New, added.Match?.Kind);
        Assert.Empty(added.Match!.Sources);
    }

    [Fact]
    public async Task RejectedChapter_IsLeftOutOfTheCommitAndTheIndex()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        GiveDrive("file-2", "Chapter 2 - Second.docx", 2, "Second prose.\n");

        var plan = await Plan();
        plan.Chapters.Single(c => c.Title == "Second").Approved = false;

        await _sync.ApplyAsync(plan);

        var paths = Assert.Single(_git.Commits).Files.Select(f => f.Path).ToList();
        Assert.Contains("Connected/Chapters/Opening.md", paths);
        Assert.DoesNotContain("Connected/Chapters/Second.md", paths);
        Assert.Equal(1, Assert.Single(_index.Indexed).Number);
    }

    [Fact]
    public async Task RejectedChapter_IsProposedAgainNextTime()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");

        var plan = await Plan();
        plan.Chapters.Single().Approved = false;
        await _sync.ApplyAsync(plan);

        Assert.Equal(ChapterSyncAction.Added, (await Plan()).Chapters.Single().Action);
    }

    [Fact]
    public async Task ChapterGoneFromDrive_IsProposedForRemoval()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        await _sync.ApplyAsync(await Plan());
        _git.Commits.Clear();

        _drive.FilesByFolder[BookFolder].Clear();
        var plan = await Plan();

        Assert.Equal(ChapterSyncAction.Removed, plan.Chapters.Single().Action);

        await _sync.ApplyAsync(plan);

        var commit = Assert.Single(_git.Commits);
        Assert.Contains("Connected/Chapters/Opening.md", commit.Deletions);
        Assert.Contains(("Connected", 1), _index.Deleted);
        Assert.False(_git.Files.ContainsKey("Connected/Chapters/Opening.md"));
    }

    [Fact]
    public async Task NothingApproved_MakesNoCommit()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        var plan = await Plan();
        plan.Chapters.Single().Approved = false;

        var result = await _sync.ApplyAsync(plan);

        Assert.Null(result.CommitSha);
        Assert.Empty(_git.Commits);
    }

    [Fact]
    public async Task ManifestRecordsWhatWasCommitted()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        await _sync.ApplyAsync(await Plan());

        var manifest = ChapterManifest.Parse(_git.Files[ChapterRepoPaths.ManifestPath]);
        var entry = Assert.Single(manifest.Chapters);

        Assert.Equal("Connected", entry.Book);
        Assert.Equal(1, entry.Number);
        Assert.Equal("Opening", entry.Title);
        Assert.Equal(GitBlobSha.Of("Opening prose.\n"), entry.MarkdownSha);

        // The Drive id is hashed, so a public manifest gives nothing away.
        Assert.DoesNotContain("file-1", _git.Files[ChapterRepoPaths.ManifestPath]);
    }

    [Fact]
    public async Task UnchangedChapters_AreNotReindexed()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        GiveDrive("file-2", "Chapter 2 - Second.docx", 2, "Second prose.\n");
        await _sync.ApplyAsync(await Plan());
        _index.Indexed.Clear();

        _markdown.MarkdownByFirstByte[2] = "Second prose, revised.\n";
        await _sync.ApplyAsync(await Plan());

        Assert.Equal(2, Assert.Single(_index.Indexed).Number);
    }

    [Fact]
    public async Task FilesTheManuscriptDoesNotAccountFor_AreProposedForRemoval()
    {
        // A hand-built seed commit, or a rename made while no manifest existed: the repository holds
        // a chapter that Drive no longer has and the manifest never knew about.
        _git.Files["Connected/Chapters/Perfect.md"] = "Old prose.\n";
        _git.Files["Connected/WordDocs/Perfect.docx"] = "binary";
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");

        var plan = await Plan();
        var drift = plan.Chapters.Single(c => c.Title == "Perfect");

        Assert.Equal(ChapterSyncAction.Removed, drift.Action);
        Assert.Null(drift.Previous);
        Assert.Equal("Connected/Chapters/Perfect.md", drift.MarkdownPath);
        Assert.Equal("Connected/WordDocs/Perfect.docx", drift.DocxPath);
    }

    [Fact]
    public async Task ApprovedDrift_IsDeletedFromTheRepository()
    {
        _git.Files["Connected/Chapters/Perfect.md"] = "Old prose.\n";
        _git.Files["Connected/WordDocs/Perfect.docx"] = "binary";
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");

        // A lone addition beside a lone removal gets a suggested pairing. This test is about the
        // unpaired case, so the suggestion is declined the way the review step would.
        var plan = await Plan();
        var opening = plan.Chapters.Single(c => c.Title == "Opening");
        Assert.True(opening.RenameAutoSuggested);
        opening.RenamedFrom!.PairedAway = false;
        opening.RenamedFrom = null;

        await _sync.ApplyAsync(plan);

        var commit = Assert.Single(_git.Commits);
        Assert.Contains("Connected/Chapters/Perfect.md", commit.Deletions);
        Assert.Contains("Connected/WordDocs/Perfect.docx", commit.Deletions);
        Assert.False(_git.Files.ContainsKey("Connected/Chapters/Perfect.md"));
    }

    [Fact]
    public async Task Drift_NeverClearsSearchChunks_BecauseItsOldNumberIsUnknown()
    {
        _git.Files["Connected/Chapters/Perfect.md"] = "Old prose.\n";
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");

        await _sync.ApplyAsync(await Plan());

        // Chunk ids need a chapter number; guessing 0 would delete the wrong passages.
        Assert.DoesNotContain(("Connected", 0), _index.Deleted);
    }

    [Fact]
    public async Task Drift_IsNotWrittenIntoTheManifest()
    {
        _git.Files["Connected/Chapters/Perfect.md"] = "Old prose.\n";
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");

        await _sync.ApplyAsync(await Plan());

        var manifest = ChapterManifest.Parse(_git.Files[ChapterRepoPaths.ManifestPath]);
        Assert.Equal("Opening", Assert.Single(manifest.Chapters).Title);
    }

    [Fact]
    public async Task TheIndexAndManifestAreNotMistakenForDrift()
    {
        _git.Files[ChapterRepoPaths.Index("Connected")] = "# Connected";
        _git.Files[ChapterRepoPaths.ManifestPath] = "{}";
        _git.Files["README.md"] = "readme";
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");

        var plan = await Plan();

        Assert.DoesNotContain(plan.Chapters, c => c.Action == ChapterSyncAction.Removed);
    }

    [Fact]
    public async Task ChapterAlreadyCommittedWithoutAManifest_ReadsAsUnchangedNotAdded()
    {
        // A hand-built history: the file is already in the repository, but no manifest exists yet.
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        _git.Files["Connected/Chapters/Opening.md"] = "Opening prose.\n";

        var plan = await Plan();

        Assert.Equal(ChapterSyncAction.Unchanged, plan.Chapters.Single().Action);
        Assert.Empty(plan.Changes);
    }

    [Fact]
    public async Task ChapterAlreadyCommittedButSinceEdited_ReadsAsUpdated()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose, revised.\n");
        _git.Files["Connected/Chapters/Opening.md"] = "Opening prose.\n";

        Assert.Equal(ChapterSyncAction.Updated, (await Plan()).Chapters.Single().Action);
    }

    [Fact]
    public async Task AdoptedChapters_AreWrittenIntoTheManifestEvenThoughNothingChanged()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        _git.Files["Connected/Chapters/Opening.md"] = "Opening prose.\n";

        var result = await _sync.ApplyAsync(await Plan());

        Assert.NotNull(result.CommitSha);
        var manifest = ChapterManifest.Parse(_git.Files[ChapterRepoPaths.ManifestPath]);
        Assert.Equal("Opening", Assert.Single(manifest.Chapters).Title);

        // And the index describes the whole book, not just what changed.
        Assert.Contains("Opening", _git.Files[ChapterRepoPaths.Index("Connected")]);
    }

    [Fact]
    public async Task AdoptedChapters_AreNotOfferedForSplitDetection()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, LongProse(1, 200));
        _git.Files["Connected/Chapters/Opening.md"] = LongProse(1, 200);

        var plan = await Plan();

        Assert.Null(plan.Chapters.Single().Match);
        Assert.Empty(plan.Review);
    }

    [Fact]
    public async Task SecondSyncAfterAdoption_SeesNothingToDo()
    {
        GiveDrive("file-1", "Chapter 1 - Opening.docx", 1, "Opening prose.\n");
        _git.Files["Connected/Chapters/Opening.md"] = "Opening prose.\n";
        await _sync.ApplyAsync(await Plan());
        _git.Commits.Clear();

        var result = await _sync.ApplyAsync(await Plan());

        Assert.Null(result.CommitSha);
        Assert.Empty(_git.Commits);
    }

    // --- manual rename pairing ---

    // Sets up a repository holding an old chapter that Drive has replaced under a new title.
    private void GiveRenamedAway(string oldTitle, string oldProse)
    {
        _git.Files[$"Connected/Chapters/{oldTitle}.md"] = oldProse;
        _git.Files[$"Connected/WordDocs/{oldTitle}.docx"] = "binary";
    }

    [Fact]
    public async Task ALoneAdditionFacingALoneRemoval_IsPairedAutomatically()
    {
        GiveRenamedAway("Perfect", LongProse(1, 200));
        GiveDrive("file-1", "Chapter 11 - Endgame.docx", 1, LongProse(1, 200));

        var plan = await Plan();
        var endgame = plan.Chapters.Single(c => c.Title == "Endgame");

        Assert.Equal("Perfect", endgame.RenamedFrom?.Title);
        Assert.Equal(ChapterSyncAction.Renamed, endgame.Effective);
        Assert.True(plan.Chapters.Single(c => c.Title == "Perfect").PairedAway);
    }

    [Fact]
    public async Task CandidatesAreRankedByProseOverlap()
    {
        GiveRenamedAway("Unrelated", LongProse(9000, 200));
        GiveRenamedAway("Perfect", LongProse(1, 200));
        GiveDrive("file-1", "Chapter 11 - Endgame.docx", 1, LongProse(1, 200));

        var plan = await Plan();
        var candidates = plan.Chapters.Single(c => c.Title == "Endgame").RenameCandidates;

        Assert.Equal("Perfect", candidates.First().Title);
        Assert.True(candidates.First().Similarity > candidates.Last().Similarity);
    }

    [Fact]
    public async Task TwoAdditionsAndTwoRemovals_AreLeftForTheAuthorToPair()
    {
        GiveRenamedAway("Perfect", LongProse(1, 200));
        GiveRenamedAway("Soju", LongProse(500, 200));
        GiveDrive("file-1", "Chapter 11 - Endgame.docx", 1, LongProse(1, 200));
        GiveDrive("file-2", "Chapter 29 - CoOp.docx", 2, LongProse(500, 200));

        var plan = await Plan();

        Assert.All(plan.Chapters.Where(c => c.Action == ChapterSyncAction.Added),
            c => Assert.Null(c.RenamedFrom));
    }

    [Fact]
    public async Task APairedRename_MovesTheFileInACommitOfItsOwnBeforeTheContent()
    {
        GiveRenamedAway("Perfect", LongProse(1, 200));
        GiveDrive("file-1", "Chapter 11 - Endgame.docx", 1, LongProse(1, 100));

        var plan = await Plan();
        plan.Chapters.Single(c => c.Title == "Endgame").RenamedFrom =
            plan.Chapters.Single(c => c.Title == "Perfect");
        plan.Chapters.Single(c => c.Title == "Perfect").PairedAway = true;

        var result = await _sync.ApplyAsync(plan);

        Assert.Equal(2, _git.Commits.Count);
        Assert.NotNull(result.RenameCommitSha);

        // The move commit carries no content at all -- that is what makes the rename exact.
        var move = _git.Commits[0];
        Assert.Empty(move.Files);
        Assert.Empty(move.Deletions);
        Assert.Contains(new RepoMove("Connected/Chapters/Perfect.md", "Connected/Chapters/Endgame.md"), move.Moves!);
        Assert.Contains(new RepoMove("Connected/WordDocs/Perfect.docx", "Connected/WordDocs/Endgame.docx"), move.Moves!);
        Assert.StartsWith("Rename Connected - Perfect -> Endgame", move.Message);

        // The content lands afterwards, and the old path is never deleted outright.
        Assert.Contains("Connected/Chapters/Endgame.md", _git.Commits[1].Files.Select(f => f.Path));
        Assert.DoesNotContain("Connected/Chapters/Perfect.md", _git.Commits[1].Deletions);
    }

    [Fact]
    public async Task WithoutAPairing_TheRemovalIsAPlainDeletionInOneCommit()
    {
        GiveRenamedAway("Perfect", LongProse(9000, 200));
        GiveDrive("file-1", "Chapter 11 - Endgame.docx", 1, LongProse(1, 200));

        var plan = await Plan();
        var endgame = plan.Chapters.Single(c => c.Title == "Endgame");
        if (endgame.RenamedFrom is { } auto) { auto.PairedAway = false; endgame.RenamedFrom = null; }

        await _sync.ApplyAsync(plan);

        Assert.Single(_git.Commits);
        Assert.Contains("Connected/Chapters/Perfect.md", _git.Commits[0].Deletions);
    }

    [Fact]
    public async Task APairedRename_RecordsTheOldTitleInTheMessage()
    {
        GiveRenamedAway("Perfect", LongProse(1, 200));
        GiveDrive("file-1", "Chapter 11 - Endgame.docx", 1, LongProse(1, 100));

        var plan = await Plan();
        await _sync.ApplyAsync(plan);

        Assert.Contains("was Perfect, moved in the preceding commit", _git.Commits[1].Message);
    }

    // A ref read can be served stale for a moment after a write, so the content commit must be
    // parented on the sha the rename commit returned rather than looking the branch up again.
    [Fact]
    public async Task TheContentCommitIsParentedOnTheRenameCommit()
    {
        GiveRenamedAway("Perfect", LongProse(1, 200));
        GiveDrive("file-1", "Chapter 11 - Endgame.docx", 1, LongProse(1, 100));

        var result = await _sync.ApplyAsync(await Plan());

        Assert.Equal(2, _git.Parents.Count);
        Assert.Null(_git.Parents[0]);
        Assert.Equal(result.RenameCommitSha, _git.Parents[1]);
    }
}
