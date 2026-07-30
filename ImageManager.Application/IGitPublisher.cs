namespace ImageManager.Application;

// A file to place in the chapter repository. Bytes rather than text so markdown and .docx
// backups travel the same path.
public sealed record RepoFile(string Path, byte[] Content);

// Moving a file to a new path while keeping its content byte-for-byte. Git records no rename of its
// own -- every "renamed" label is a similarity guess made when a diff is displayed -- so the only way
// to make a rename certain is to commit the move on its own, with the content untouched. The new tree
// entry reuses the existing blob, which both proves the content is identical and costs no upload.
public sealed record RepoMove(string From, string To);

public sealed record RepoCommit(
    string Message,
    IReadOnlyList<RepoFile> Files,
    IReadOnlyList<string> Deletions,
    IReadOnlyList<RepoMove>? Moves = null);

// Writes to the public chapter-version repository.
//
// History is append-only here on purpose: the sync never rolls anything back, so there is no need
// to read past commits, rewrite them, or keep a working copy on disk.
public interface IGitPublisher
{
    bool IsConfigured { get; }

    // Human-facing repository location, for links in the UI.
    string RepositoryUrl { get; }

    // Text of a single file on the default branch, or null when it does not exist.
    Task<string?> ReadTextAsync(string path, CancellationToken ct = default);

    // Every file on the default branch, keyed by path with git's blob id as the value. The blob id
    // makes it possible to tell whether a file already holds the content we are about to write --
    // which is how a chapter with no manifest entry is recognised as already committed rather than
    // reported as new.
    Task<IReadOnlyDictionary<string, string>> ListAsync(CancellationToken ct = default);

    // Commits every file, deletion and move together. Returns the new commit sha, or null when the
    // resulting tree would be identical to what is already there.
    //
    // parentCommitSha pins what the commit is built on instead of reading the branch. A ref read can
    // be served from a stale cache for a moment after a write, so a second commit that looked the
    // branch up again would parent itself on the state before the first one and fail to fast-forward.
    Task<string?> CommitAsync(RepoCommit commit, string? parentCommitSha = null, CancellationToken ct = default);
}
