using ProxyGuy.Helpers;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class CodeDocumentTests
{
    private static readonly IReadOnlySet<int> Expanded = new HashSet<int>();

    [Theory]
    [InlineData("application/vnd.example+json; charset=utf-8", "Json")]
    [InlineData("application/xhtml+xml", "Xml")]
    [InlineData("TEXT/HTML ", "Html")]
    [InlineData("application/javascript", "JavaScript")]
    [InlineData("text/css", "Css")]
    [InlineData("message/http", "Http")]
    [InlineData("application/octet-stream", "Plain")]
    public void ContentTypeResolvesToKnownPassiveLanguage(string mime, string expected) =>
        Assert.Equal(expected, CodeSyntax.Detect("{\"hint\":true}", mime).ToString());

    [Fact]
    public void CollapsingJsonKeepsDelimitersSourceOffsetsAndRealLineNumbers()
    {
        const string source = "{\r\n  \"items\": [\n    {\"brace\":\"quote \\\" ][ }\"}\n  ],\r\n  \"next\": true\r\n}\n";
        var document = Open(source);
        Assert.Equal(3, document.Folds.Count);
        Assert.Contains(document.Tokens, t => t.Tone == CodeTone.Key && source.AsSpan(t.Start, t.Length).SequenceEqual("\"items\""));
        var folded = document.Project(0, new HashSet<int> { 1 });
        Assert.Equal("{\r  \"items\": [ … ],\r  \"next\": true\r}\r", folded.Text);
        Assert.Equal(new[] { 1, 2, 5, 6, 7 }, folded.Lines.Select(line => line.Number));
        var mark = folded.Text.IndexOf('…');
        Assert.Equal(document.Folds[1].InteriorStart, folded.ToSource(mark));
        Assert.Equal(document.Folds[1].InteriorEnd, folded.ToSource(mark + 1, end: true));
        var next = source.IndexOf("\"next\"", StringComparison.Ordinal);
        Assert.Equal(next, folded.ToSource(folded.ToDisplay(next)));
    }

    [Fact]
    public void NestedCollapseIsRetainedWhenTheParentExpands()
    {
        var document = Open("{\"obj\":[1,2]}");
        Assert.Equal("{ … }", document.Project(0, new HashSet<int> { 0, 1 }).Text);
        Assert.Equal("{\"obj\":[ … ]}", document.Project(0, new HashSet<int> { 1 }).Text);
        Assert.Equal(document.Source, document.Project(0, Expanded).Text);
        Assert.Empty(Open("{\"wrong\":[1}\n]").Folds);
    }

    [Fact]
    public void XmlScannerIgnoresDeclarationsCommentsCdataAndQuotedDelimiters()
    {
        const string source = "<!DOCTYPE x [<!ENTITY ext SYSTEM 'https://example.invalid/external'>]><x v=\">\"><!-- <bad/> --><![CDATA[</x>]]><p:item>&ext;</p:item><empty /></x>";
        var document = Open(source, "text/xml");
        Assert.Equal(2, document.Folds.Count);
        Assert.Equal("<p:item>", source[document.Folds[1].OpenStart..document.Folds[1].InteriorStart]);
        Assert.EndsWith("<x v=\">\"> … </x>", document.Project(0, new HashSet<int> { 0, 1 }).Text);
        Assert.Contains(document.Tokens, t => t.Tone == CodeTone.Comment && source.AsSpan(t.Start, t.Length).StartsWith("<!--"));
        Assert.Empty(Open("<x><Bad>not the same</bad></x>", "text/xml").Folds);
    }

    [Fact]
    public void HtmlIsLiteralAndNoFoldIsCreatedFromScriptText()
    {
        const string source = "<html><script>const value = '<fake>'; if (value < 3) fetch('https://example.invalid');</script><a href='https://example.invalid'>link</a></html>";
        var document = Open(source, "text/html");
        Assert.Empty(document.Folds);
        Assert.Equal(source, document.Project(0, Expanded).Text);
        Assert.Contains(document.Tokens, t => t.Tone == CodeTone.Attribute && source.AsSpan(t.Start, t.Length).SequenceEqual("href"));
        Assert.DoesNotContain(document.Tokens, t => t.Tone == CodeTone.Tag && source.AsSpan(t.Start, t.Length).SequenceEqual("<fake"));
    }

    [Fact]
    public void ScriptAndStyleContentProduceLanguageSpecificTokens()
    {
        var script = Open("// comment\nconst x = `literal`; return 10;", "text/javascript");
        Assert.Contains(script.Tokens, t => t.Tone == CodeTone.Comment);
        Assert.Contains(script.Tokens, t => t.Tone == CodeTone.String);
        Assert.Contains(script.Tokens, t => t.Tone == CodeTone.Keyword);
        var css = Open("/* comment */ .foo { color: #444; width: 10px; }", "text/css");
        Assert.Contains(css.Tokens, t => t.Tone == CodeTone.Tag);
        Assert.Contains(css.Tokens, t => t.Tone == CodeTone.Key);
        Assert.Contains(css.Tokens, t => t.Tone == CodeTone.Number);
    }

    [Fact]
    public void NormalizingNewlinesAndControlsPreservesTheCopyRange()
    {
        var document = Open("a\r\nb\n\0c\u2028d\r\t");
        var projection = document.Project(0, Expanded);
        Assert.Equal("a\rb\r␀c␤d\r\t", projection.Text);
        Assert.Equal(new[] { 0, 2, 4, 9 }, projection.Lines.Select(line => line.DisplayStart));
        Assert.Equal("\r\nb\n\0", document.Source[projection.ToSource(1)..projection.ToSource(5, end: true)]);
    }

    [Fact]
    public void PageBoundariesNeverSplitCrLfOrUtf16Surrogates()
    {
        var withNewline = Open(new string('x', CodeDocument.PageCharacters - 1) + "\r\nb");
        Assert.Equal(2, withNewline.Pages.Length);
        Assert.Equal(CodeDocument.PageCharacters + 1, withNewline.Pages[0].End);
        Assert.Equal(2, withNewline.Pages[1].FirstLine);
        var withSurrogate = Open(new string('x', CodeDocument.PageCharacters - 1) + "🌍b");
        Assert.Equal(2, withSurrogate.Pages.Length);
        Assert.Equal(CodeDocument.PageCharacters - 1, withSurrogate.Pages[0].End);
        Assert.Equal("🌍b", withSurrogate.Project(1, Expanded).Text);
        Assert.Equal(1, withSurrogate.Pages[1].FirstLine);
    }

    [Fact]
    public void FindWrapsAndRevealsMatchesCrossingAPageBoundary()
    {
        var document = Open(new string('x', CodeDocument.PageCharacters - 2) + "MaTcH match");
        var first = document.Find("match", -1, forward: true);
        var second = document.Find("match", first, forward: true);
        Assert.Equal(CodeDocument.PageCharacters - 2, first);
        Assert.Equal(first + 6, second);
        Assert.Equal(first, document.Find("match", second, forward: true));
        Assert.Equal(second, document.Find("match", first, forward: false));
        Assert.Equal(-1, document.Find("absent", -1, forward: true));
        Assert.Equal(0, document.PageAt(first));
        Assert.Equal(1, document.PageAt(second));
        var revealed = document.Project(0, Expanded, first + "match".Length);
        Assert.EndsWith("MaTcH", revealed.Text);
    }

    [Fact]
    public void BothFindDirectionsVisitOverlappingMatchesInTheSameOrder()
    {
        var document = Open("aaa");
        Assert.Equal(0, document.Find("aa", -1, forward: true));
        Assert.Equal(1, document.Find("aa", 0, forward: true));
        Assert.Equal(0, document.Find("aa", 1, forward: false));
        Assert.Equal(1, document.Find("aa", 0, forward: false));
    }

    [Fact]
    public void LargeDocumentsRemainFullyNavigableWithinRenderAndSyntaxBudgets()
    {
        var source = "[" + string.Concat(Enumerable.Repeat("1,\n", CodeDocument.PageLines + 2)) + "2]";
        var document = Open(source);
        Assert.True(document.AnalysisLimited);
        Assert.Empty(document.Tokens);
        Assert.Empty(document.Folds);
        Assert.Equal(2, document.Pages.Length);
        Assert.Equal(CodeDocument.PageLines + 1, document.Project(1, Expanded).Lines[0].Number);
        Assert.Equal(source.Length - 2, document.Find("2]", -1, forward: true));
        Assert.Same(source, document.Source);

        var manyTokens = Open("[" + string.Concat(Enumerable.Repeat("1,", CodeSyntax.TokenLimit)) + "1]");
        Assert.True(manyTokens.AnalysisLimited);
        Assert.Equal(CodeSyntax.TokenLimit, manyTokens.Tokens.Count);
        Assert.True(CodeDocument.Create("[1]", "text/json", analysisLimit: 2).AnalysisLimited);
    }

    private static CodeDocument Open(string source, string? mime = null) =>
        CodeDocument.Create(source, mime, CodeDocument.PageCharacters);
}
