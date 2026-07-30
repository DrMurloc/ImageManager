using ImageManager.Domain;

namespace ImageManager.Tests;

public class ChapterSimilarityTests
{
    // Distinct tokens so shingles are unique and overlap is exactly the shared span.
    private static string Words(int from, int count)
        => string.Join(' ', Enumerable.Range(from, count).Select(i => $"w{i}"));

    private static FingerprintedChapter Chapter(string key, string text)
        => new(key, ChapterSimilarity.Fingerprint(text));

    private static ChapterMatch Classify(string incoming, params (string Key, string Text)[] existing)
        => ChapterSimilarity.Classify(
            new[] { Chapter("incoming", incoming) },
            existing.Select(e => Chapter(e.Key, e.Text)).ToList()).Single();

    [Fact]
    public void EmptyText_HasNoShingles()
        => Assert.Equal(0, ChapterSimilarity.Fingerprint("   ").Size);

    [Fact]
    public void TextShorterThanOneShingle_StillHasAnIdentity()
        => Assert.Equal(1, ChapterSimilarity.Fingerprint("three words here").Size);

    [Fact]
    public void MarkdownMarkers_DoNotChangeTheFingerprint()
    {
        var plain = ChapterSimilarity.Fingerprint("the quick brown fox jumped over");
        var marked = ChapterSimilarity.Fingerprint("the *quick* **brown** fox jumped over");

        Assert.Equal(1.0, ChapterSimilarity.Jaccard(plain, marked), 3);
    }

    [Fact]
    public void EmptyFingerprint_ScoresZeroAgainstAnything()
    {
        var empty = ChapterSimilarity.Fingerprint("");
        var real = ChapterSimilarity.Fingerprint(Words(1, 50));

        Assert.Equal(0, ChapterSimilarity.Jaccard(empty, real));
        Assert.Equal(0, ChapterSimilarity.Containment(empty, real));
        Assert.Equal(0, ChapterSimilarity.Containment(real, empty));
    }

    [Fact]
    public void IdenticalProse_IsTheSameChapter()
    {
        var match = Classify(Words(1, 200), ("Connected - Chapter 05 - Meeting", Words(1, 200)));

        Assert.Equal(ChapterMatchKind.Same, match.Kind);
        Assert.Equal(new[] { "Connected - Chapter 05 - Meeting" }, match.Sources);
    }

    [Fact]
    public void HalfOfAnExistingChapter_IsASplit()
    {
        // The author cut a chapter in two: this is the second half arriving as a new Drive file,
        // and every word of it is already inside the committed version of the parent.
        var match = Classify(Words(101, 100), ("parent", Words(1, 200)));

        Assert.Equal(ChapterMatchKind.Split, match.Kind);
        Assert.Equal(new[] { "parent" }, match.Sources);
        Assert.True(match.Score >= ChapterSimilarity.ContainmentThreshold);
    }

    [Fact]
    public void SplitDetection_IsWhatSymmetricSimilarityWouldMiss()
    {
        // Jaccard puts a split half in the "maybe" band, which is why containment carries the call.
        var half = ChapterSimilarity.Fingerprint(Words(101, 100));
        var parent = ChapterSimilarity.Fingerprint(Words(1, 200));

        Assert.InRange(ChapterSimilarity.Jaccard(half, parent), 0.3, 0.7);
        Assert.True(ChapterSimilarity.Containment(half, parent) >= 0.9);
    }

    [Fact]
    public void TwoExistingChaptersInOne_IsAMerge()
    {
        var match = Classify(Words(1, 200), ("first", Words(1, 100)), ("second", Words(101, 100)));

        Assert.Equal(ChapterMatchKind.Merge, match.Kind);
        Assert.Equal(new[] { "first", "second" }, match.Sources.OrderBy(s => s).ToArray());
    }

    [Fact]
    public void UnrelatedProse_IsANewChapter()
    {
        var match = Classify(Words(5000, 200), ("existing", Words(1, 200)));

        Assert.Equal(ChapterMatchKind.New, match.Kind);
        Assert.Empty(match.Sources);
    }

    [Fact]
    public void PartlyRewrittenChapter_IsAmbiguous()
    {
        // Three quarters carried over, a quarter brand new: too close to call, so a human decides.
        var rewritten = Words(1, 150) + " " + Words(9000, 50);
        var match = Classify(rewritten, ("existing", Words(1, 200)));

        Assert.Equal(ChapterMatchKind.Ambiguous, match.Kind);
        Assert.Equal(new[] { "existing" }, match.Sources);
    }

    [Fact]
    public void NothingToCompareAgainst_MakesEveryChapterNew()
    {
        var matches = ChapterSimilarity.Classify(
            new[] { Chapter("a", Words(1, 100)) },
            Array.Empty<FingerprintedChapter>());

        Assert.Equal(ChapterMatchKind.New, matches.Single().Kind);
    }

    [Fact]
    public void ClassifiesEveryIncomingChapter()
    {
        var matches = ChapterSimilarity.Classify(
            new[] { Chapter("a", Words(1, 200)), Chapter("b", Words(5000, 200)) },
            new[] { Chapter("existing", Words(1, 200)) });

        Assert.Equal(2, matches.Count);
        Assert.Equal(ChapterMatchKind.Same, matches.Single(m => m.Key == "a").Kind);
        Assert.Equal(ChapterMatchKind.New, matches.Single(m => m.Key == "b").Kind);
    }
}
