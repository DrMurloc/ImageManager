namespace ImageManager.Domain;

// A formatting-homogeneous stretch of text inside a Word paragraph.
public sealed record DocRun(string Text, bool Bold = false, bool Italic = false);

// A Word paragraph reduced to what markdown can carry. HeadingLevel 0 is body text.
public sealed record DocParagraph(IReadOnlyList<DocRun> Runs, int HeadingLevel = 0);
