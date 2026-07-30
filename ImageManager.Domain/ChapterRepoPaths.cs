using System.Text.RegularExpressions;

namespace ImageManager.Domain;

// Where a chapter lives inside the version repository:
//
//   <Book>/index.md              chapter order, one line per chapter
//   <Book>/Chapters/Armor.md     the diffable prose
//   <Book>/WordDocs/Armor.docx   the untouched original, kept as a backup
//
// Paths carry no chapter number on purpose. Numbers move constantly -- inserting one chapter
// renumbers everything after it -- and if the number were part of the path, every one of those
// chapters would look like a rename despite its prose never changing. With title-only paths a
// reorder touches nothing but index.md, and a genuine retitle becomes a real git rename that
// content similarity can follow.
//
// The number still exists; it just lives in the Drive filename and the manifest instead.
public static class ChapterRepoPaths
{
    public const string ManifestPath = "manifest.json";

    public static string Index(string book) => $"{Sanitize(book)}/index.md";

    public static string Markdown(string book, string title) => $"{Sanitize(book)}/Chapters/{Sanitize(title)}.md";

    public static string Docx(string book, string title) => $"{Sanitize(book)}/WordDocs/{Sanitize(title)}.docx";

    // The on-disk form of a chapter title, so an index entry can link to the file it names.
    public static string FileTitle(string title) => Sanitize(title);

    // Reads a chapter path back into its book and title, or null when the path is something else
    // (the index, the manifest, a readme). Used to spot files the manuscript no longer accounts for.
    public static (string Book, string Title, bool IsMarkdown)? Parse(string path)
    {
        var parts = path.Split('/');
        if (parts.Length != 3) return null;

        var (book, folder, file) = (parts[0], parts[1], parts[2]);

        if (folder == "Chapters" && file.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            return (book, file[..^3], true);

        if (folder == "WordDocs" && file.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
            return (book, file[..^5], false);

        return null;
    }

    private static readonly char[] Invalid = { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };

    // Book and chapter titles come from Drive, where a slash or a colon is perfectly legal.
    private static string Sanitize(string value)
    {
        var cleaned = new string(value.Select(ch => Invalid.Contains(ch) || char.IsControl(ch) ? '-' : ch).ToArray());
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim(' ', '.');
        return cleaned.Length == 0 ? "Untitled" : cleaned;
    }
}
