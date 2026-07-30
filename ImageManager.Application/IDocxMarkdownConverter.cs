namespace ImageManager.Application;

// Converts a Word chapter into the markdown that gets committed to the version repository.
public interface IDocxMarkdownConverter
{
    string ToMarkdown(byte[] docx);
}
