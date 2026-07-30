using System.Text;

namespace ImageManager.Domain;

// A chapter's prose reduced to a set of hashed word-shingles. Punctuation, case and markdown
// markers are stripped, so the same prose fingerprints identically whether it arrives as a Word
// document or as committed markdown.
public sealed class ChapterFingerprint
{
    internal ChapterFingerprint(HashSet<ulong> shingles) => Shingles = shingles;

    internal HashSet<ulong> Shingles { get; }

    public int Size => Shingles.Count;
}

public sealed record FingerprintedChapter(string Key, ChapterFingerprint Fingerprint);

public enum ChapterMatchKind
{
    // Nothing in the repository resembles this chapter.
    New,

    // The same chapter, possibly renamed or renumbered.
    Same,

    // This chapter's prose lives almost entirely inside one existing chapter: the author cut a
    // chapter in two and this is one of the halves.
    Split,

    // Two or more existing chapters live inside this one: they were folded together.
    Merge,

    // Related to an existing chapter but not decisively. Needs a human.
    Ambiguous
}

// How an incoming chapter relates to what the repository already holds. Sources are the existing
// chapter keys involved: the counterpart for Same/Ambiguous, the parent for Split, every parent
// for Merge, and nothing for New.
public sealed record ChapterMatch(string Key, ChapterMatchKind Kind, IReadOnlyList<string> Sources, double Score);

// Recognises a chapter that was renamed, renumbered, split or merged between syncs.
//
// Symmetric similarity alone cannot see a split: each half of a divided chapter shares only about
// half its shingles with the parent, so Jaccard puts both halves in the "maybe" band. Containment
// -- how much of *this* chapter appears in *that* one -- goes to ~1.0 for each half and makes the
// split obvious.
public static class ChapterSimilarity
{
    // Near-identical prose: the same chapter under a different number or title.
    public const double SameThreshold = 0.8;

    // Below this there is no useful relationship left to report.
    public const double AmbiguousThreshold = 0.4;

    // "Practically all of this text is already in that chapter."
    public const double ContainmentThreshold = 0.85;

    private const int ShingleSize = 5;
    private const ulong FnvOffset = 14695981039346656037;
    private const ulong FnvPrime = 1099511628211;

    public static ChapterFingerprint Fingerprint(string text)
    {
        var words = Words(text);
        var shingles = new HashSet<ulong>();

        if (words.Count == 0) return new ChapterFingerprint(shingles);

        // A chapter shorter than one shingle still deserves an identity, otherwise stubs match
        // everything (or nothing) by accident.
        if (words.Count < ShingleSize)
        {
            shingles.Add(Hash(words, 0, words.Count));
            return new ChapterFingerprint(shingles);
        }

        for (var i = 0; i + ShingleSize <= words.Count; i++)
            shingles.Add(Hash(words, i, ShingleSize));

        return new ChapterFingerprint(shingles);
    }

    // Symmetric overlap: high only when the two chapters are near-identical in both directions.
    public static double Jaccard(ChapterFingerprint a, ChapterFingerprint b)
    {
        if (a.Size == 0 || b.Size == 0) return 0;

        var intersection = Intersection(a, b);
        var union = a.Size + b.Size - intersection;
        return union == 0 ? 0 : (double)intersection / union;
    }

    // Asymmetric overlap: the share of <part> that also appears in <whole>. This is what exposes
    // a split, where the part is complete but the whole is much larger.
    public static double Containment(ChapterFingerprint part, ChapterFingerprint whole)
        => part.Size == 0 || whole.Size == 0 ? 0 : (double)Intersection(part, whole) / part.Size;

    // Classifies chapters that could not be matched by their Drive file id.
    //
    // <paramref name="existing"/> must list *every* chapter already in the repository, not only
    // the unmatched ones: when a chapter is split, the original document keeps its Drive id and
    // therefore matched cleanly, yet it is still the parent the new half came out of.
    public static IReadOnlyList<ChapterMatch> Classify(
        IReadOnlyList<FingerprintedChapter> incoming,
        IReadOnlyList<FingerprintedChapter> existing)
    {
        var matches = new List<ChapterMatch>();

        foreach (var candidate in incoming)
        {
            string? bestKey = null;
            var bestJaccard = 0.0;

            // Existing chapters that swallow this one (split), and existing chapters this one
            // swallows (merge).
            var parents = new List<(string Key, double Score)>();
            var absorbed = new List<(string Key, double Score)>();

            foreach (var other in existing)
            {
                var jaccard = Jaccard(candidate.Fingerprint, other.Fingerprint);
                if (jaccard > bestJaccard)
                {
                    bestJaccard = jaccard;
                    bestKey = other.Key;
                }

                var candidateInOther = Containment(candidate.Fingerprint, other.Fingerprint);
                if (candidateInOther >= ContainmentThreshold) parents.Add((other.Key, candidateInOther));

                var otherInCandidate = Containment(other.Fingerprint, candidate.Fingerprint);
                if (otherInCandidate >= ContainmentThreshold) absorbed.Add((other.Key, otherInCandidate));
            }

            matches.Add(Decide(candidate.Key, bestKey, bestJaccard, parents, absorbed));
        }

        return matches;
    }

    private static ChapterMatch Decide(
        string key,
        string? bestKey,
        double bestJaccard,
        List<(string Key, double Score)> parents,
        List<(string Key, double Score)> absorbed)
    {
        // Same first: a chapter that merely moved is contained in its counterpart too, and the
        // symmetric score is the stronger claim.
        if (bestKey is not null && bestJaccard >= SameThreshold)
            return new ChapterMatch(key, ChapterMatchKind.Same, new[] { bestKey }, bestJaccard);

        // A merge holds two whole chapters, so neither of them contains it in turn.
        if (absorbed.Count >= 2)
            return new ChapterMatch(key, ChapterMatchKind.Merge,
                absorbed.Select(a => a.Key).ToList(), absorbed.Min(a => a.Score));

        // One parent is the common case: the author cut a chapter in two, the original kept its
        // Drive id and shrank, and only the new half arrives here looking unfamiliar.
        if (parents.Count >= 1)
            return new ChapterMatch(key, ChapterMatchKind.Split,
                parents.Select(p => p.Key).ToList(), parents.Max(p => p.Score));

        if (bestKey is not null && bestJaccard >= AmbiguousThreshold)
            return new ChapterMatch(key, ChapterMatchKind.Ambiguous, new[] { bestKey }, bestJaccard);

        return new ChapterMatch(key, ChapterMatchKind.New, Array.Empty<string>(), bestJaccard);
    }

    private static int Intersection(ChapterFingerprint a, ChapterFingerprint b)
    {
        var (smaller, larger) = a.Size <= b.Size ? (a, b) : (b, a);
        return smaller.Shingles.Count(larger.Shingles.Contains);
    }

    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();

        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                word.Append(char.ToLowerInvariant(ch));
            }
            else if (word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }

        if (word.Length > 0) words.Add(word.ToString());
        return words;
    }

    // FNV-1a over the shingle's words. An explicit hash rather than string.GetHashCode, which is
    // randomised per process and would make results differ between runs.
    private static ulong Hash(List<string> words, int start, int count)
    {
        var hash = FnvOffset;
        for (var i = start; i < start + count; i++)
        {
            foreach (var ch in words[i])
                hash = (hash ^ ch) * FnvPrime;
            hash = (hash ^ ' ') * FnvPrime;
        }

        return hash;
    }
}
