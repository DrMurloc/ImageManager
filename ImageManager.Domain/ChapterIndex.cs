using System.Text;

namespace ImageManager.Domain;

// Renders a book's chapter order as index.md.
//
// Since chapter numbers are deliberately absent from filenames, this file is the only place the
// order is recorded -- which makes it the one place a reorder shows up as a diff. Positions are
// implied by line order rather than written out: inserting a chapter is then a single added line,
// where explicit numbering would rewrite every line below the insertion and bury what changed.
public static class ChapterIndex
{
    public static string Render(string book, IEnumerable<ManifestChapter> chapters)
    {
        var sb = new StringBuilder();
        sb.Append($"# {book}\n\n");

        foreach (var chapter in chapters.OrderBy(c => c.Number).ThenBy(c => c.Title, StringComparer.Ordinal))
        {
            // Angle brackets round the target so titles containing spaces still resolve, without
            // percent-escaping that would make the raw line hard to read.
            var file = ChapterRepoPaths.FileTitle(chapter.Title);
            sb.Append($"- [{chapter.Title}](<Chapters/{file}.md>)\n");
        }

        return sb.ToString();
    }
}
