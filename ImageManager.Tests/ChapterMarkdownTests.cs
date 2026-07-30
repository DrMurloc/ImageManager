using ImageManager.Domain;

namespace ImageManager.Tests;

public class ChapterMarkdownTests
{
    private static string Render(params DocParagraph[] paragraphs) => ChapterMarkdown.Render(paragraphs);

    private static DocParagraph Body(params DocRun[] runs) => new(runs);

    [Fact]
    public void EmptyDocument_RendersNothing()
        => Assert.Equal("", ChapterMarkdown.Render(Array.Empty<DocParagraph>()));

    [Fact]
    public void PlainParagraphs_AreSeparatedByOneBlankLine()
    {
        var markdown = Render(Body(new DocRun("First.")), Body(new DocRun("Second.")));

        Assert.Equal("First.\n\nSecond.\n", markdown);
    }

    [Fact]
    public void MergesFragmentedRuns_SoOnePhraseGetsOnePairOfMarkers()
    {
        // Word splits a single italic phrase at arbitrary points; unmerged this emits "*so**me*".
        var markdown = Render(Body(new DocRun("so", Italic: true), new DocRun("me", Italic: true)));

        Assert.Equal("*some*\n", markdown);
    }

    [Fact]
    public void SameProse_RendersIdentically_HoweverWordFragmentedIt()
    {
        var oneRun = Render(Body(new DocRun("Hello world", Italic: true)));
        var threeRuns = Render(Body(
            new DocRun("Hel", Italic: true),
            new DocRun("lo wor", Italic: true),
            new DocRun("ld", Italic: true)));

        Assert.Equal(oneRun, threeRuns);
    }

    [Fact]
    public void HoistsTrailingSpaceOutOfEmphasis()
    {
        // "*word * next" would not render as emphasis at all.
        var markdown = Render(Body(new DocRun("word ", Italic: true), new DocRun("next")));

        Assert.Equal("*word* next\n", markdown);
    }

    [Fact]
    public void BoldAndItalicTogether_UseThreeMarkers()
        => Assert.Equal("***loud***\n", Render(Body(new DocRun("loud", Bold: true, Italic: true))));

    [Fact]
    public void BoldAlone_UsesTwoMarkers()
        => Assert.Equal("**firm**\n", Render(Body(new DocRun("firm", Bold: true))));

    [Fact]
    public void WhitespaceOnlyRun_KeepsTheGapWithoutMarkers()
    {
        var markdown = Render(Body(new DocRun("a"), new DocRun(" ", Italic: true), new DocRun("b")));

        Assert.Equal("a b\n", markdown);
    }

    [Fact]
    public void Headings_UseTheirLevel_AndDropStyleEmphasis()
    {
        // Word's heading styles carry bold themselves, so "## **Title**" would be noise.
        var markdown = ChapterMarkdown.Render(new[]
        {
            new DocParagraph(new[] { new DocRun("Title", Bold: true) }, 2)
        });

        Assert.Equal("## Title\n", markdown);
    }

    [Fact]
    public void HeadingsDeeperThanMarkdownAllows_AreClamped()
    {
        var markdown = ChapterMarkdown.Render(new[]
        {
            new DocParagraph(new[] { new DocRun("Deep") }, 9)
        });

        Assert.Equal("###### Deep\n", markdown);
    }

    [Fact]
    public void SpacerParagraphs_DoNotBecomeBlankLines()
    {
        var markdown = Render(Body(new DocRun("A")), Body(new DocRun("   ")), Body(new DocRun("B")));

        Assert.Equal("A\n\nB\n", markdown);
    }

    [Fact]
    public void NonBreakingSpacesAndTabs_BecomeOrdinarySpaces()
    {
        var markdown = Render(Body(new DocRun("a\u00A0\u00A0b\tc")));

        Assert.Equal("a b c\n", markdown);
    }

    [Fact]
    public void ZeroWidthCharacters_AreDropped()
        => Assert.Equal("ab\n", Render(Body(new DocRun("a\u200Bb"))));

    [Fact]
    public void MarkdownSyntaxInProse_IsEscaped()
        => Assert.Equal("2 \\* 3 and snake\\_case\n", Render(Body(new DocRun("2 * 3 and snake_case"))));

    [Fact]
    public void ParagraphOpeningLikeAHeading_IsEscaped()
        => Assert.Equal("\\# Not a heading\n", Render(Body(new DocRun("# Not a heading"))));

    [Fact]
    public void ParagraphOpeningLikeAListItem_IsEscaped()
        => Assert.Equal("\\- Not a list\n", Render(Body(new DocRun("- Not a list"))));

    [Fact]
    public void EmphasisedParagraph_IsNotMistakenForAListItem()
    {
        // The leading "*" here is a marker, not prose, so it must survive unescaped.
        var markdown = Render(Body(new DocRun("Whole line", Italic: true)));

        Assert.Equal("*Whole line*\n", markdown);
    }

    [Fact]
    public void Output_EndsWithExactlyOneNewline()
    {
        var markdown = Render(Body(new DocRun("Only paragraph.")));

        Assert.EndsWith(".\n", markdown);
        Assert.DoesNotContain("\n\n\n", markdown);
        Assert.DoesNotContain("\r", markdown);
    }
}
