namespace ImageManager.Application;

// Writes chapter chunks into the search index. Implemented over Azure AI Search.
public interface ISearchIndex
{
    // Creates or updates the index definition. Safe to call repeatedly.
    Task EnsureIndexAsync(CancellationToken ct = default);

    // Replaces all indexed chunks for a chapter with the supplied ones.
    Task IndexChapterAsync(string book, int chapterNumber, string chapterName, IReadOnlyList<string> chunks, CancellationToken ct = default);

    // Drops every chunk indexed under a book and chapter number. Needed when a chapter is
    // renumbered or deleted, since chunk ids are built from the number and would otherwise linger.
    Task DeleteChapterAsync(string book, int chapterNumber, CancellationToken ct = default);
}
