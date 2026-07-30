using ImageManager.Application;
using ImageManager.Domain;

namespace ImageManager.Tests;

public class GitBlobShaTests
{
    // The canonical empty-blob hash, the same value "git hash-object -t blob /dev/null" prints.
    [Fact]
    public void EmptyContent_MatchesGitsEmptyBlob()
        => Assert.Equal("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391", GitBlobSha.Of(""));

    [Fact]
    public void KnownContent_MatchesGitsHash()
        => Assert.Equal("ce013625030ba8dba906f756967f9e9ca394464a", GitBlobSha.Of("hello\n"));

    [Fact]
    public void IdenticalTextHashesIdentically()
        => Assert.Equal(GitBlobSha.Of("some prose"), GitBlobSha.Of("some prose"));

    [Fact]
    public void OneCharacterOfDifferenceChangesTheHash()
        => Assert.NotEqual(GitBlobSha.Of("some prose"), GitBlobSha.Of("some prose."));
}

public class ChapterRepoPathsTests
{
    [Fact]
    public void PathsAreBuiltFromTheTitleAlone()
    {
        Assert.Equal("Connected/Chapters/Meeting.md", ChapterRepoPaths.Markdown("Connected", "Meeting"));
        Assert.Equal("Holistic/WordDocs/Storm.docx", ChapterRepoPaths.Docx("Holistic", "Storm"));
    }

    [Fact]
    public void EachBookHasItsOwnIndex()
        => Assert.Equal("Connected/index.md", ChapterRepoPaths.Index("Connected"));

    // The whole reason numbers are absent: renumbering must not move a single file.
    [Fact]
    public void RenumberingCannotChangeAPath()
        => Assert.Equal(ChapterRepoPaths.Markdown("Connected", "Armor"),
                        ChapterRepoPaths.Markdown("Connected", "Armor"));

    [Fact]
    public void PathSeparatorsInDriveNames_CannotEscapeTheFolder()
        => Assert.Equal("Con-nected/Chapters/A- B-C.md", ChapterRepoPaths.Markdown("Con/nected", "A: B/C"));

    [Fact]
    public void BlankNames_FallBackRatherThanProducingABrokenPath()
        => Assert.Equal("Untitled/Chapters/Untitled.md", ChapterRepoPaths.Markdown("  ", ""));
}

public class ChapterIndexTests
{
    private static ManifestChapter Entry(int number, string title) =>
        new($"id-{number}", "Connected", number, title,
            ChapterRepoPaths.Markdown("Connected", title),
            ChapterRepoPaths.Docx("Connected", title), "sha");

    [Fact]
    public void ListsChaptersInOrder_WithoutWritingNumbers()
    {
        var index = ChapterIndex.Render("Connected", new[] { Entry(2, "Exposed"), Entry(1, "Armor") });

        Assert.Equal("# Connected\n\n- [Armor](<Chapters/Armor.md>)\n- [Exposed](<Chapters/Exposed.md>)\n", index);
    }

    // Position carries the order, so inserting a chapter is a one-line diff rather than a rewrite
    // of every line below it.
    [Fact]
    public void InsertingAChapter_ChangesExactlyOneLine()
    {
        var before = ChapterIndex.Render("Connected", new[] { Entry(1, "Armor"), Entry(2, "Exposed") });
        var after = ChapterIndex.Render("Connected",
            new[] { Entry(1, "Armor"), Entry(2, "Gamers"), Entry(3, "Exposed") });

        var added = after.Split('\n').Except(before.Split('\n')).Where(l => l.Length > 0).ToList();

        Assert.Equal(new[] { "- [Gamers](<Chapters/Gamers.md>)" }, added);
    }

    [Fact]
    public void LinkMatchesTheFileThatIsActuallyWritten()
    {
        var index = ChapterIndex.Render("Connected", new[] { Entry(1, "A: B") });

        Assert.Contains(ChapterRepoPaths.FileTitle("A: B") + ".md", index);
    }
}

public class ChapterManifestTests
{
    private static ManifestChapter Entry(string id, string book, int number, string title) =>
        new(id, book, number, title,
            ChapterRepoPaths.Markdown(book, title),
            ChapterRepoPaths.Docx(book, title),
            GitBlobSha.Of(title));

    [Fact]
    public void MissingManifest_ReadsAsEmpty()
    {
        Assert.Empty(ChapterManifest.Parse(null).Chapters);
        Assert.Empty(ChapterManifest.Parse("").Chapters);
    }

    [Fact]
    public void UnreadableManifest_ReadsAsEmptyRatherThanThrowing()
        => Assert.Empty(ChapterManifest.Parse("{ not json").Chapters);

    // Valid JSON with no chapter array would otherwise deserialize to a null list and fault on use.
    [Fact]
    public void ManifestWithNoChapterList_ReadsAsEmpty()
    {
        Assert.Empty(ChapterManifest.Parse("{}").Chapters);
        Assert.Empty(ChapterManifest.Parse("{ \"chapters\": null }").Chapters);
    }

    [Fact]
    public void RoundTripsThroughJson()
    {
        var manifest = new ChapterManifest(new[] { Entry("id-1", "Connected", 5, "Meeting") });

        var parsed = ChapterManifest.Parse(manifest.ToJson());

        Assert.Equal(manifest.Chapters, parsed.Chapters);
    }

    [Fact]
    public void OutputIsSorted_SoDriveEnumerationOrderCannotChurnTheDiff()
    {
        var one = new ChapterManifest(new[]
        {
            Entry("b", "Holistic", 2, "Second"),
            Entry("a", "Connected", 1, "First")
        });
        var other = new ChapterManifest(new[]
        {
            Entry("a", "Connected", 1, "First"),
            Entry("b", "Holistic", 2, "Second")
        });

        Assert.Equal(one.ToJson(), other.ToJson());
    }

    [Fact]
    public void OutputEndsWithANewline()
        => Assert.EndsWith("\n", new ChapterManifest(new[] { Entry("a", "Connected", 1, "First") }).ToJson());

    [Fact]
    public void FindsByIdentity()
    {
        var manifest = new ChapterManifest(new[] { Entry("id-1", "Connected", 5, "Meeting") });

        Assert.Equal(5, manifest.Find("id-1")?.Number);
        Assert.Null(manifest.Find("id-2"));
    }

    [Fact]
    public void IdentityIsDerivedFromTheDriveId_ButNeverRevealsIt()
    {
        var id = ChapterIdentity.For("1a2B3c-drive-file-id");

        Assert.Equal(ChapterIdentity.For("1a2B3c-drive-file-id"), id);
        Assert.NotEqual(ChapterIdentity.For("another-id"), id);
        Assert.DoesNotContain("drive", id);
    }
}

public class ChapterCommitMessageTests
{
    private static PlannedChapter Chapter(
        ChapterSyncAction action, int number, string title, ChapterMatch? match = null, ManifestChapter? previous = null) =>
        new()
        {
            Id = $"id-{number}",
            Book = "Connected",
            Number = number,
            Title = title,
            DriveFileId = $"file-{number}",
            Action = action,
            MarkdownPath = ChapterRepoPaths.Markdown("Connected", title),
            DocxPath = ChapterRepoPaths.Docx("Connected", title),
            Match = match,
            Previous = previous
        };

    [Fact]
    public void NoChanges_StillProducesAMessage()
        => Assert.Equal("Re-sync chapters (no changes)", ChapterCommitMessage.For(Array.Empty<PlannedChapter>()));

    [Fact]
    public void SubjectCountsWhatHappened()
    {
        var message = ChapterCommitMessage.For(new[]
        {
            Chapter(ChapterSyncAction.Added, 1, "Opening"),
            Chapter(ChapterSyncAction.Updated, 2, "Middle"),
            Chapter(ChapterSyncAction.Updated, 3, "Later")
        });

        Assert.StartsWith("Re-sync 3 chapters: 1 added, 2 edited", message);
    }

    [Fact]
    public void OneChapterReadsAsSingular()
        => Assert.StartsWith("Re-sync 1 chapter: 1 added",
            ChapterCommitMessage.For(new[] { Chapter(ChapterSyncAction.Added, 1, "Opening") }));

    [Fact]
    public void SplitProvenanceIsRecorded_BecauseGitCannotExpressIt()
    {
        var match = new ChapterMatch("id-2", ChapterMatchKind.Split, new[] { "Connected - Chapter 01 - Opening" }, 0.95);

        var message = ChapterCommitMessage.For(new[] { Chapter(ChapterSyncAction.Added, 2, "Fallout", match) });

        Assert.Contains("split from Connected - Chapter 01 - Opening", message);
    }

    [Fact]
    public void RenameRecordsTheOldTitle()
    {
        var previous = new ManifestChapter("id-2", "Connected", 2, "Grill", "a.md", "a.docx", "sha");

        var message = ChapterCommitMessage.For(new[]
        {
            Chapter(ChapterSyncAction.Renamed, 2, "Octopus", previous: previous)
        });

        Assert.Contains("was Grill", message);
    }

    [Fact]
    public void ACustomSubjectReplacesTheGeneratedOne_ButKeepsTheBody()
    {
        var changes = new[] { Chapter(ChapterSyncAction.Updated, 1, "Armor") };

        var message = ChapterCommitMessage.For(changes, "Second-pass edits on the opening arc");

        Assert.StartsWith("Second-pass edits on the opening arc\n\n", message);
        Assert.Contains("Updated   Connected - Chapter 1 - Armor", message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnEmptySubjectFallsBackToTheGeneratedOne(string? subject)
    {
        var changes = new[] { Chapter(ChapterSyncAction.Updated, 1, "Armor") };

        Assert.StartsWith(ChapterCommitMessage.Subject(changes), ChapterCommitMessage.For(changes, subject));
    }

    // A git subject is one line; a pasted paragraph must not silently become body text.
    [Fact]
    public void AMultiLineSubjectIsCollapsedToOneLine()
    {
        var changes = new[] { Chapter(ChapterSyncAction.Updated, 1, "Armor") };

        var message = ChapterCommitMessage.For(changes, "Arc rewrite\n\nwith notes\r\nand more");

        Assert.Equal("Arc rewrite with notes and more", message.Split("\n\n")[0]);
    }

    [Fact]
    public void TheGeneratedSubjectIsWhatThePagePreFills()
        => Assert.Equal("Re-sync 2 chapters: 1 added, 1 edited",
            ChapterCommitMessage.Subject(new[]
            {
                Chapter(ChapterSyncAction.Added, 1, "Armor"),
                Chapter(ChapterSyncAction.Updated, 2, "Exposed")
            }));

    [Fact]
    public void ReorderRecordsTheOldNumber()
    {
        var previous = new ManifestChapter("id-2", "Connected", 12, "Church", "a.md", "a.docx", "sha");

        var message = ChapterCommitMessage.For(new[]
        {
            Chapter(ChapterSyncAction.Reordered, 10, "Church", previous: previous)
        });

        Assert.Contains("was chapter 12", message);
    }
}
