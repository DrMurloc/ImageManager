using System.Text;
using ImageManager.Domain;

namespace ImageManager.Application;

public sealed record SeedSnapshot(string Name, int Chapters);

public sealed record SeedResult(IReadOnlyList<SeedSnapshot> Snapshots, int Commits, IReadOnlyList<string> Skipped);

public interface IChapterSeedImporter
{
    Task<IReadOnlyList<DriveFolderRef>> ListSnapshotsAsync(string accessToken, string seedRootFolderId, CancellationToken ct = default);

    Task<SeedResult> SeedAsync(string accessToken, string seedRootFolderId, CancellationToken ct = default);
}

// Lays down the history the manuscript grew out of, one commit per archived draft, so the repository
// starts at "where we came from" rather than at today.
//
// Expects a Drive folder per snapshot, each holding a folder per book:
//
//   <SeedRoot>/2019-01 first draft/Connected/Chapter 1 - Opening.docx
//   <SeedRoot>/2021-06 rewrite/Connected/Chapter 1 - Opening.docx
//
// Snapshots commit in folder-name order, so name them so they sort chronologically.
//
// Seeding deliberately writes no manifest. These are archived files, not the live Drive documents,
// and claiming their identities would make the first real sync think every chapter had vanished.
// The first re-sync writes the manifest and diffs against whatever the seed left behind.
public sealed class ChapterSeedImporter : IChapterSeedImporter
{
    private readonly IDriveUploader _drive;
    private readonly IDocxMarkdownConverter _markdown;
    private readonly IGitPublisher _git;

    public ChapterSeedImporter(IDriveUploader drive, IDocxMarkdownConverter markdown, IGitPublisher git)
    {
        _drive = drive;
        _markdown = markdown;
        _git = git;
    }

    public async Task<IReadOnlyList<DriveFolderRef>> ListSnapshotsAsync(string accessToken, string seedRootFolderId, CancellationToken ct = default)
        => (await _drive.ListFoldersAsync(accessToken, seedRootFolderId, ct))
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .ToList();

    public async Task<SeedResult> SeedAsync(string accessToken, string seedRootFolderId, CancellationToken ct = default)
    {
        var snapshots = await ListSnapshotsAsync(accessToken, seedRootFolderId, ct);
        var summaries = new List<SeedSnapshot>();
        var skipped = new List<string>();
        var commits = 0;

        foreach (var snapshot in snapshots)
        {
            ct.ThrowIfCancellationRequested();

            var files = new List<RepoFile>();
            var order = new List<ManifestChapter>();
            var chapters = 0;

            foreach (var book in await _drive.ListFoldersAsync(accessToken, snapshot.Id, ct))
            {
                foreach (var file in await _drive.ListFilesAsync(accessToken, book.Id, ct))
                {
                    if (ChapterFiles.ParseTarget(file.Name) is not { } parsed)
                    {
                        // Reported rather than dropped: a mis-named archive file would otherwise
                        // just quietly not appear in the history.
                        skipped.Add($"{snapshot.Name}/{book.Name}/{file.Name}");
                        continue;
                    }

                    var docx = await _drive.DownloadAsync(accessToken, file.Id, ct);
                    var markdown = _markdown.ToMarkdown(docx);

                    files.Add(new RepoFile(
                        ChapterRepoPaths.Markdown(book.Name, parsed.Name),
                        Encoding.UTF8.GetBytes(markdown)));
                    files.Add(new RepoFile(
                        ChapterRepoPaths.Docx(book.Name, parsed.Name),
                        docx));

                    order.Add(new ManifestChapter("", book.Name, parsed.Number, parsed.Name, "", "", ""));
                    chapters++;
                }
            }

            // Each snapshot records its own chapter order, so the index diff shows the running
            // order changing from one draft to the next.
            foreach (var book in order.Select(c => c.Book).Distinct(StringComparer.Ordinal))
            {
                var listing = order.Where(c => c.Book == book).ToList();
                files.Add(new RepoFile(ChapterRepoPaths.Index(book),
                    Encoding.UTF8.GetBytes(ChapterIndex.Render(book, listing))));
            }

            summaries.Add(new SeedSnapshot(snapshot.Name, chapters));
            if (chapters == 0) continue;

            var message = $"Seed: {snapshot.Name}\n\n{chapters} chapter{(chapters == 1 ? "" : "s")} from an archived draft.\n";
            if (await _git.CommitAsync(new RepoCommit(message, files, Array.Empty<string>()), ct: ct) is not null)
                commits++;
        }

        return new SeedResult(summaries, commits, skipped);
    }
}
