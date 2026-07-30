using System.Text;
using ImageManager.Domain;

namespace ImageManager.Application;

public interface IChapterVersionSync
{
    bool IsConfigured { get; }
    string RepositoryUrl { get; }

    // Works out what changed since the last commit without writing anything.
    Task<ChapterSyncPlan> PlanAsync(string accessToken, string booksRootFolderId, CancellationToken ct = default);

    // Commits the approved chapters and brings the search index in line with them. The subject
    // line can be supplied by the user; the body is always generated from the plan.
    Task<ChapterSyncResult> ApplyAsync(ChapterSyncPlan plan, string? commitSubject = null, CancellationToken ct = default);
}

// Keeps a public git repository in step with the manuscript in Drive: markdown for reading diffs,
// the original Word files alongside as backups.
//
// Chapters are identified by their Drive file id, which survives renames and renumbers, so the
// ordinary case needs no guesswork at all. Similarity only comes into play for a chapter the
// manifest has never seen.
public sealed class ChapterVersionSync : IChapterVersionSync
{
    private readonly IBookSearchIndexer _chapters;
    private readonly IDriveUploader _drive;
    private readonly IDocxMarkdownConverter _markdown;
    private readonly IDocxTextExtractor _text;
    private readonly ISearchIndex _index;
    private readonly IGitPublisher _git;

    public ChapterVersionSync(
        IBookSearchIndexer chapters,
        IDriveUploader drive,
        IDocxMarkdownConverter markdown,
        IDocxTextExtractor text,
        ISearchIndex index,
        IGitPublisher git)
    {
        _chapters = chapters;
        _drive = drive;
        _markdown = markdown;
        _text = text;
        _index = index;
        _git = git;
    }

    public bool IsConfigured => _git.IsConfigured;

    public string RepositoryUrl => _git.RepositoryUrl;

    public async Task<ChapterSyncPlan> PlanAsync(string accessToken, string booksRootFolderId, CancellationToken ct = default)
    {
        var manifest = ChapterManifest.Parse(await _git.ReadTextAsync(ChapterRepoPaths.ManifestPath, ct));

        // One tree read serves three jobs: recognising chapters already committed without a manifest
        // entry, spotting files the manuscript no longer accounts for, and doing both without a
        // request per chapter.
        var repo = await _git.ListAsync(ct);

        // Reuses the indexer's Drive walk rather than repeating it, so the two cannot drift on what
        // counts as a chapter file.
        var found = await _chapters.ListChaptersAsync(accessToken, booksRootFolderId, ct);

        var planned = new List<PlannedChapter>();
        var unmatched = new List<PlannedChapter>();

        foreach (var chapter in found)
        {
            ct.ThrowIfCancellationRequested();

            var docx = await _drive.DownloadAsync(accessToken, chapter.DriveFileId, ct);
            var markdown = _markdown.ToMarkdown(docx);
            var sha = GitBlobSha.Of(markdown);
            var id = ChapterIdentity.For(chapter.DriveFileId);
            var previous = manifest.Find(id);

            var markdownPath = ChapterRepoPaths.Markdown(chapter.Book, chapter.Name);
            var docxPath = ChapterRepoPaths.Docx(chapter.Book, chapter.Name);

            // Word rewrites a .docx on every save, so the rendered prose decides what changed --
            // comparing the original bytes would report an edit every time the file was opened.
            var action =
                previous is null ? Adopt(repo, markdownPath, sha)
                : sha != previous.MarkdownSha ? ChapterSyncAction.Updated
                : markdownPath != previous.MarkdownPath ? ChapterSyncAction.Renamed
                : previous.Number != chapter.Number ? ChapterSyncAction.Reordered
                : ChapterSyncAction.Unchanged;

            var item = new PlannedChapter
            {
                Id = id,
                Book = chapter.Book,
                Number = chapter.Number,
                Title = chapter.Name,
                DriveFileId = chapter.DriveFileId,
                Action = action,
                MarkdownPath = markdownPath,
                DocxPath = docxPath,
                Markdown = markdown,
                Docx = docx,
                MarkdownSha = sha,
                Previous = previous
            };

            planned.Add(item);

            // Only chapters with no file of their own are candidates for split detection. An adopted
            // chapter already has its history in the repository.
            if (previous is null && action == ChapterSyncAction.Added) unmatched.Add(item);
        }

        if (unmatched.Count > 0)
            await ClassifyAsync(unmatched, manifest, ct);

        foreach (var previous in manifest.Chapters)
        {
            if (planned.Any(p => p.Id == previous.Id)) continue;

            planned.Add(new PlannedChapter
            {
                Id = previous.Id,
                Book = previous.Book,
                Number = previous.Number,
                Title = previous.Title,
                DriveFileId = "",
                Action = ChapterSyncAction.Removed,
                MarkdownPath = previous.MarkdownPath,
                DocxPath = previous.DocxPath,
                Previous = previous
            });
        }

        planned.AddRange(Drift(planned, repo));
        await ProposeRenamesAsync(planned, ct);

        return new ChapterSyncPlan
        {
            Chapters = planned.OrderBy(c => c.Book, StringComparer.Ordinal).ThenBy(c => c.Number).ToList(),
            Manifest = manifest
        };
    }

    // Decides whether an unfamiliar chapter is new prose or part of something already committed.
    //
    // The comparison has to run against the *committed* markdown, not against what Drive holds now.
    // When a chapter is split, the original document keeps its id and shrinks to the first half, so
    // by the time the sync runs the two halves no longer overlap at all -- only the previous commit
    // still contains both.
    private async Task ClassifyAsync(List<PlannedChapter> unmatched, ChapterManifest manifest, CancellationToken ct)
    {
        var existing = new List<FingerprintedChapter>();
        foreach (var chapter in manifest.Chapters)
        {
            var committed = await _git.ReadTextAsync(chapter.MarkdownPath, ct);
            if (string.IsNullOrEmpty(committed)) continue;
            existing.Add(new FingerprintedChapter(Key(chapter.Book, chapter.Number, chapter.Title),
                ChapterSimilarity.Fingerprint(committed)));
        }

        if (existing.Count == 0) return;

        var incoming = unmatched
            .Select(c => new FingerprintedChapter(c.Id, ChapterSimilarity.Fingerprint(c.Markdown)))
            .ToList();

        var matches = ChapterSimilarity.Classify(incoming, existing).ToDictionary(m => m.Key);
        foreach (var chapter in unmatched)
            chapter.Match = matches.GetValueOrDefault(chapter.Id);
    }

    private static string Key(string book, int number, string title) => $"{book} - Chapter {number} - {title}";

    // What to call a chapter the manifest has never heard of.
    //
    // "Added" has to mean "no file at this path", not "no manifest entry" -- otherwise the first sync
    // after a hand-built history reports every chapter as new. Comparing git's blob id against the
    // markdown we just rendered settles it without downloading anything.
    private static ChapterSyncAction Adopt(IReadOnlyDictionary<string, string> repo, string markdownPath, string sha)
        => !repo.TryGetValue(markdownPath, out var committed) ? ChapterSyncAction.Added
            : committed == sha ? ChapterSyncAction.Unchanged
            : ChapterSyncAction.Updated;

    // Offers each addition the removals it might be a retitle of, ranked by how much prose they share.
    //
    // Ranking is only a hint. Across a wholesale rewrite the overlap collapses towards zero, so a
    // confident-looking score means little and a low one disproves nothing -- which is exactly why the
    // pairing is the author's to confirm. A lone addition facing a lone removal is pre-selected, since
    // that is nearly always the answer, and it can be cleared.
    private async Task ProposeRenamesAsync(List<PlannedChapter> planned, CancellationToken ct)
    {
        var additions = planned.Where(c => c.Action == ChapterSyncAction.Added).ToList();
        var removals = planned.Where(c => c.Action == ChapterSyncAction.Removed).ToList();
        if (additions.Count == 0 || removals.Count == 0) return;

        var fingerprints = new Dictionary<string, ChapterFingerprint>(StringComparer.Ordinal);
        foreach (var removal in removals)
        {
            var committed = await _git.ReadTextAsync(removal.MarkdownPath, ct);
            if (!string.IsNullOrEmpty(committed))
                fingerprints[removal.Id] = ChapterSimilarity.Fingerprint(committed);
        }

        foreach (var addition in additions)
        {
            var mine = ChapterSimilarity.Fingerprint(addition.Markdown);

            addition.RenameCandidates = removals
                .Where(r => r.Book == addition.Book)
                .Select(r => new RenameCandidate(r.Id, r.Title,
                    fingerprints.TryGetValue(r.Id, out var theirs) ? ChapterSimilarity.Jaccard(mine, theirs) : 0))
                .OrderByDescending(c => c.Similarity)
                .ThenBy(c => c.Title, StringComparer.Ordinal)
                .ToList();
        }

        // Pre-select only when the answer is unambiguous: one addition, one removal, one book.
        foreach (var book in additions.Select(a => a.Book).Distinct(StringComparer.Ordinal))
        {
            var added = additions.Where(a => a.Book == book).ToList();
            var gone = removals.Where(r => r.Book == book).ToList();
            if (added.Count == 1 && gone.Count == 1)
            {
                added[0].RenamedFrom = gone[0];
                added[0].RenameAutoSuggested = true;
                gone[0].PairedAway = true;
            }
        }
    }

    // Chapter files in the repository that nothing in Drive accounts for.
    //
    // Manifest-driven removals only catch chapters the tool committed itself. Anything else -- a
    // hand-built seed commit, a chapter renamed while the manifest was absent, a half-finished sync
    // -- would otherwise sit in the repository forever, since it never appears in a manifest to be
    // noticed later.
    private static List<PlannedChapter> Drift(List<PlannedChapter> planned, IReadOnlyDictionary<string, string> repo)
    {
        var accounted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chapter in planned)
        {
            accounted.Add(chapter.MarkdownPath);
            accounted.Add(chapter.DocxPath);

            // The path a retitled chapter moved away from is already being deleted as part of the
            // rename. Counting it as drift too would propose the same deletion twice.
            if (chapter.Previous is { } previous)
            {
                accounted.Add(previous.MarkdownPath);
                accounted.Add(previous.DocxPath);
            }
        }

        var found = new Dictionary<(string Book, string Title), (string? Markdown, string? Docx)>();
        foreach (var path in repo.Keys)
        {
            if (accounted.Contains(path)) continue;
            if (ChapterRepoPaths.Parse(path) is not { } parsed) continue;

            var key = (parsed.Book, parsed.Title);
            var entry = found.GetValueOrDefault(key);
            found[key] = parsed.IsMarkdown ? (path, entry.Docx) : (entry.Markdown, path);
        }

        return found.Select(pair => new PlannedChapter
        {
            // Not a real chapter identity: nothing should ever write this into the manifest.
            Id = $"drift:{pair.Key.Book}/{pair.Key.Title}",
            Book = pair.Key.Book,
            Number = 0,
            Title = pair.Key.Title,
            DriveFileId = "",
            Action = ChapterSyncAction.Removed,
            MarkdownPath = pair.Value.Markdown ?? ChapterRepoPaths.Markdown(pair.Key.Book, pair.Key.Title),
            DocxPath = pair.Value.Docx ?? ChapterRepoPaths.Docx(pair.Key.Book, pair.Key.Title),
            Previous = null
        }).ToList();
    }

    public async Task<ChapterSyncResult> ApplyAsync(ChapterSyncPlan plan, string? commitSubject = null, CancellationToken ct = default)
    {
        var approved = plan.Changes.Where(c => c.Approved).ToList();

        // Chapters recognised as already committed but absent from the manifest. Their files need no
        // writing, yet they must be recorded, or the manifest and index would describe only the delta
        // instead of the whole manuscript.
        var adopted = plan.Chapters
            .Where(c => c.Action == ChapterSyncAction.Unchanged && plan.Manifest.Find(c.Id) is null)
            .ToList();

        if (approved.Count == 0 && adopted.Count == 0) return new ChapterSyncResult(null, 0, 0, 0);

        // Paths are built from titles alone, so two chapters sharing a title in one book would
        // write to the same file and one would vanish silently. Better to refuse the whole sync.
        var collision = approved
            .Where(c => c.Action != ChapterSyncAction.Removed)
            .GroupBy(c => c.MarkdownPath, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (collision is not null)
            throw new InvalidOperationException(
                $"Two chapters would write to {collision.Key}: " +
                string.Join(", ", collision.Select(c => $"Chapter {c.Number} - {c.Title}")) +
                ". Give one of them a different title before syncing.");

        var files = new List<RepoFile>();
        var deletions = new List<string>();
        var manifest = plan.Manifest.Chapters.ToDictionary(c => c.Id, StringComparer.Ordinal);
        foreach (var chapter in adopted)
            manifest[chapter.Id] = chapter.ToManifestEntry();

        foreach (var chapter in approved)
        {
            if (chapter.Action == ChapterSyncAction.Removed)
            {
                // A removal paired into a rename is not deleted: the move already carried its file to
                // the new name. It still leaves the manifest, since the chapter now lives under the
                // renamed entry.
                if (!chapter.PairedAway)
                {
                    deletions.Add(chapter.MarkdownPath);
                    deletions.Add(chapter.DocxPath);
                }
                manifest.Remove(chapter.Id);
                continue;
            }

            files.Add(new RepoFile(chapter.MarkdownPath, Encoding.UTF8.GetBytes(chapter.Markdown)));
            files.Add(new RepoFile(chapter.DocxPath, chapter.Docx));

            // A renumber or retitle writes to new paths, so the old ones have to go or the chapter
            // would exist twice.
            if (chapter.Previous is { } previous)
            {
                if (previous.MarkdownPath != chapter.MarkdownPath) deletions.Add(previous.MarkdownPath);
                if (previous.DocxPath != chapter.DocxPath) deletions.Add(previous.DocxPath);
            }

            manifest[chapter.Id] = chapter.ToManifestEntry();
        }

        var updated = new ChapterManifest(manifest.Values.ToList());

        // index.md carries the chapter order, so it has to be rewritten for any book that changed
        // -- including a pure reorder, where it is the only prose-side evidence anything happened.
        foreach (var book in approved.Concat(adopted).Select(c => c.Book).Distinct(StringComparer.Ordinal))
        {
            var chapters = updated.Chapters.Where(c => c.Book == book).ToList();
            files.Add(new RepoFile(ChapterRepoPaths.Index(book),
                Encoding.UTF8.GetBytes(ChapterIndex.Render(book, chapters))));
        }

        var written = files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        files.Add(new RepoFile(ChapterRepoPaths.ManifestPath, Encoding.UTF8.GetBytes(updated.ToJson())));

        var commit = new RepoCommit(
            ChapterCommitMessage.For(approved, commitSubject),
            files,
            deletions.Where(p => !written.Contains(p)).Distinct(StringComparer.Ordinal).ToList());

        // The moves go in a commit of their own, ahead of any content change. Git records no renames,
        // so the only way to make one certain is a commit where the file's bytes are untouched: the
        // similarity match is then exact instead of a guess. Combining the two would drop the overlap
        // to near nothing on a rewritten chapter and the link would be lost.
        var renames = approved
            .Where(c => c.RenamedFrom is not null)
            .Select(c => c.RenamedFrom!)
            .ToList();

        string? renameSha = null;
        if (renames.Count > 0)
        {
            var moves = new List<RepoMove>();
            foreach (var chapter in approved.Where(c => c.RenamedFrom is not null))
            {
                moves.Add(new RepoMove(chapter.RenamedFrom!.MarkdownPath, chapter.MarkdownPath));
                moves.Add(new RepoMove(chapter.RenamedFrom!.DocxPath, chapter.DocxPath));
            }

            renameSha = await _git.CommitAsync(new RepoCommit(
                ChapterCommitMessage.ForRenames(approved.Where(c => c.RenamedFrom is not null).ToList()),
                Array.Empty<RepoFile>(), Array.Empty<string>(), moves), ct: ct);
        }

        // Commit first: a failure here leaves the index untouched rather than describing a state
        // the repository never reached.
        var sha = await _git.CommitAsync(commit, renameSha, ct);

        var reindexed = 0;
        var removed = 0;

        foreach (var chapter in approved)
        {
            ct.ThrowIfCancellationRequested();

            if (chapter.Action == ChapterSyncAction.Removed)
            {
                // Drift has no manifest entry, so its old chapter number is unknown -- and having
                // never been committed by this tool it was never indexed either. Nothing to clear.
                if (chapter.Previous is not null)
                    await _index.DeleteChapterAsync(chapter.Book, chapter.Number, ct);
                removed++;
                continue;
            }

            // Chunk ids carry the book and chapter number, so a chapter that moved leaves its old
            // passages behind. Without this the index keeps answering under the number it used to
            // have -- right prose, wrong chapter.
            if (chapter.Previous is { } previous &&
                (previous.Number != chapter.Number || previous.Book != chapter.Book))
                await _index.DeleteChapterAsync(previous.Book, previous.Number, ct);

            // A paired rename inherits the old chapter's indexed passages, which are keyed by its
            // number. Drift pairings have no known number, so there is nothing to clear.
            if (chapter.RenamedFrom is { Previous: { } inherited })
                await _index.DeleteChapterAsync(inherited.Book, inherited.Number, ct);

            // Indexes the plain text, exactly as the standalone indexing page does, so both paths
            // put the same content in the index.
            await _index.IndexChapterAsync(chapter.Book, chapter.Number, chapter.Title,
                ChapterChunker.Chunk(_text.Extract(chapter.Docx)), ct);
            reindexed++;
        }

        return new ChapterSyncResult(sha, approved.Count - removed, reindexed, removed, renameSha);
    }
}
