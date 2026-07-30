using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ImageManager.Application;
using ImageManager.Domain;

namespace ImageManager.Infrastructure;

// Reads a .docx into the Domain's paragraph/run model and renders it as markdown. Every judgement
// call about what markdown should look like lives in ChapterMarkdown; this type only walks the XML.
public sealed class OpenXmlDocxMarkdownConverter : IDocxMarkdownConverter
{
    public string ToMarkdown(byte[] docx)
    {
        using var stream = new MemoryStream(docx);
        using var document = WordprocessingDocument.Open(stream, false);

        var body = document.MainDocumentPart?.Document?.Body;
        if (body is null) return "";

        return ChapterMarkdown.Render(body.Descendants<Paragraph>().Select(Read).ToList());
    }

    private static DocParagraph Read(Paragraph paragraph)
    {
        var runs = new List<DocRun>();

        foreach (var run in paragraph.Descendants<Run>())
        {
            var text = Text(run);
            if (text.Length == 0) continue;

            var properties = run.RunProperties;
            runs.Add(new DocRun(text, IsOn(properties?.Bold), IsOn(properties?.Italic)));
        }

        return new DocParagraph(runs, HeadingLevel(paragraph));
    }

    // Tabs and soft line breaks read as spaces. Tracked deletions carry their text as w:delText,
    // which maps to DeletedText rather than Text, so they drop out here without special handling.
    private static string Text(Run run)
    {
        var sb = new StringBuilder();

        foreach (var child in run.Descendants())
        {
            switch (child)
            {
                case Text text:
                    sb.Append(text.Text);
                    break;
                case TabChar or Break:
                    sb.Append(' ');
                    break;
            }
        }

        return sb.ToString();
    }

    // Word style ids are "Heading1".."Heading9", though some documents carry the display name
    // "heading 1" instead. "Title" is what Word applies to a document title, which reads as the
    // top-level heading here. Anything past level 6 has no markdown equivalent.
    private static int HeadingLevel(Paragraph paragraph)
    {
        var style = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        if (string.IsNullOrEmpty(style)) return 0;

        var compact = style.Replace(" ", "");
        if (compact.Equals("Title", StringComparison.OrdinalIgnoreCase)) return 1;
        if (!compact.StartsWith("heading", StringComparison.OrdinalIgnoreCase)) return 0;

        var digits = new string(compact.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var level) && level is >= 1 and <= 6 ? level : 0;
    }

    // An absent element means "off"; a present one means "on" unless it says otherwise.
    private static bool IsOn(OnOffType? property)
        => property is not null && (property.Val is null || property.Val.Value);
}
