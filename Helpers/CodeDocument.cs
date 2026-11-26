using System.Text;

namespace ProxyGuy.Helpers;

internal enum CodeLanguage { Plain, Json, Xml, Html, JavaScript, Css, Http }
internal enum CodeTone { Key, String, Number, Keyword, Comment, Tag, Attribute, Punctuation }
internal readonly record struct CodeToken(int Start, int Length, CodeTone Tone);
internal readonly record struct CodeFold(int OpenStart, int InteriorStart, int InteriorEnd);
internal readonly record struct CodePage(int Start, int End, int FirstLine);
internal readonly record struct CodeLine(int Number, int DisplayStart, int FoldIndex);
internal readonly record struct CodeSubstitution(int SourceStart, int SourceEnd, int DisplayStart, int DisplayEnd);

internal sealed class CodeDocument
{
    internal const int PageCharacters = 48 * 1024;
    internal const int PageLines = 1200;
    internal const int FindLimit = 256;

    private CodeDocument(string source, CodeLanguage language, CodePage[] pages, CodeSyntax syntax, bool plainPreview)
    {
        Source = source;
        Language = language;
        Pages = pages;
        Tokens = syntax.Tokens;
        Folds = syntax.Folds;
        AnalysisLimited = plainPreview || syntax.Limited;
    }

    internal string Source { get; }
    internal CodeLanguage Language { get; }
    internal CodePage[] Pages { get; }
    internal IReadOnlyList<CodeToken> Tokens { get; }
    internal IReadOnlyList<CodeFold> Folds { get; }
    internal bool AnalysisLimited { get; }

    internal static CodeDocument Create(string source, string? contentType, int analysisLimit, CancellationToken cancellationToken = default)
    {
        var language = CodeSyntax.Detect(source, contentType);
        var pages = new List<CodePage>();
        var line = 1;
        for (var start = 0; start < source.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var limit = start + Math.Min(PageCharacters, source.Length - start);
            var firstLine = line;
            var end = start;
            var lastLineEnd = start;
            while (end < limit && line - firstLine < PageLines)
            {
                if (source[end] is '\r' or '\n')
                {
                    end += NewlineLength(source, end);
                    lastLineEnd = end;
                    line++;
                }
                else end++;
            }
            if (end < source.Length && lastLineEnd > start && end != lastLineEnd)
                end = lastLineEnd; // Keep a logical line together whenever it fits in a page.
            if (end < source.Length && char.IsHighSurrogate(source[end - 1]) && char.IsLowSurrogate(source[end]))
                end--;
            pages.Add(new(start, end, firstLine));
            start = end;
        }
        if (pages.Count == 0) pages.Add(new(0, 0, 1));

        var plainPreview = language != CodeLanguage.Plain && (pages.Count > 1 || source.Length > analysisLimit);
        var syntax = plainPreview ? default : CodeSyntax.Parse(source, language);
        return new(source, language, pages.ToArray(), syntax, plainPreview);
    }

    internal int PageAt(int sourceOffset)
    {
        var lo = 0;
        var hi = Pages.Length;
        while (lo + 1 < hi)
        {
            var mid = (lo + hi) / 2;
            if (Pages[mid].Start <= sourceOffset) lo = mid;
            else hi = mid;
        }
        return lo;
    }

    internal int Find(string query, int current, bool forward)
    {
        if (query.Length is 0 or > FindLimit) return -1;
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var text = Source.AsSpan();
        if (forward)
        {
            var start = current < 0 ? 0 : current + 1;
            var next = text[start..].IndexOf(query, comparison);
            return next >= 0 ? start + next : start == 0 ? -1 : text.IndexOf(query, comparison);
        }
        var end = current < 0 ? text.Length : current + query.Length - 1;
        var previous = text[..end].LastIndexOf(query, comparison);
        return previous >= 0 || end == text.Length ? previous : text.LastIndexOf(query, comparison);
    }

    internal CodeProjection Project(int pageIndex, IReadOnlySet<int> collapsed, int revealThrough = 0)
    {
        var page = Pages[pageIndex];
        // A selected match touching a page edge can extend the projection by at most FindLimit characters.
        if (revealThrough > page.End)
        {
            var end = Math.Min(Source.Length, Math.Min(revealThrough, page.End + FindLimit));
            if (end < Source.Length && ((Source[end - 1] == '\r' && Source[end] == '\n') ||
                (char.IsHighSurrogate(Source[end - 1]) && char.IsLowSurrogate(Source[end])))) end++;
            page = page with { End = end };
        }
        List<CodeSubstitution>? substitutions = null;
        var lines = new List<CodeLine>();
        StringBuilder? text = null;
        var pending = page.Start;
        var delta = -page.Start;
        var foldCursor = 0;
        var hidden = -1;
        var line = page.FirstLine;
        var visualLine = line;
        var lineStart = 0;
        var lineFold = -1;
        var i = page.Start;
        Span<char> controlPicture = stackalloc char[1];
        while (i < page.End)
        {
            while (foldCursor < Folds.Count && Folds[foldCursor].OpenStart <= i)
            {
                if (Folds[foldCursor].OpenStart == i)
                {
                    if (lineFold < 0) lineFold = foldCursor;
                    if (hidden < 0 && collapsed.Contains(foldCursor)) hidden = foldCursor;
                }
                foldCursor++;
            }
            if (hidden >= 0 && i == Folds[hidden].InteriorStart)
            {
                var end = Folds[hidden].InteriorEnd;
                Replace(i, end, " … ", fold: true);
                while (i < end)
                {
                    if (Source[i] is '\r' or '\n')
                    {
                        i += NewlineLength(Source, i);
                        line++;
                    }
                    else i++;
                }
                hidden = -1;
                continue;
            }
            var c = Source[i];
            if (c is '\r' or '\n')
            {
                lines.Add(new(visualLine, lineStart, lineFold));
                var next = i + NewlineLength(Source, i);
                if (c != '\r' || next - i > 1) Replace(i, next, "\r");
                i = next;
                visualLine = ++line;
                lineStart = i + delta;
                lineFold = -1;
                continue;
            }
            // Plain text only. Show embedded controls visibly instead of feeding them to the native editor.
            if (c < ' ' && c != '\t' || c is '\u007f' or '\u0085' or '\u2028' or '\u2029')
            {
                controlPicture[0] = c < ' ' ? (char)('\u2400' + c) : c == '\u007f' ? '\u2421' : '\u2424';
                Replace(i, i + 1, controlPicture);
            }
            i++;
        }
        if (lineStart != page.End + delta || (page.End == Source.Length && page.End != 0))
            lines.Add(new(visualLine, lineStart, lineFold));
        var display = text is not null ? text.Append(Source, pending, page.End - pending).ToString() :
            page.Start == 0 && page.End == Source.Length ? Source : Source[page.Start..page.End];
        return new(display, page, lines.ToArray(), substitutions?.ToArray() ?? []);

        void Replace(int start, int end, ReadOnlySpan<char> replacement, bool fold = false)
        {
            text ??= new StringBuilder(page.End - page.Start);
            text.Append(Source, pending, start - pending).Append(replacement);
            var offset = start + delta;
            pending = end;
            delta += replacement.Length - (end - start);
            if (fold || end - start != replacement.Length)
                (substitutions ??= []).Add(new(start, end, offset, offset + replacement.Length));
        }
    }

    private static int NewlineLength(string source, int i) =>
        source[i] == '\r' && i + 1 < source.Length && source[i + 1] == '\n' ? 2 : 1;
}

internal sealed class CodeProjection(string text, CodePage page, CodeLine[] lines, CodeSubstitution[] substitutions)
{
    internal string Text { get; } = text;
    internal CodeLine[] Lines { get; } = lines;
    internal CodePage Page { get; } = page;

    internal int ToDisplay(int sourceOffset) => Map(Math.Clamp(sourceOffset, Page.Start, Page.End), toDisplay: true, end: false);
    internal int ToSource(int displayOffset, bool end = false) => Map(Math.Clamp(displayOffset, 0, Text.Length), toDisplay: false, end);

    internal int LineAt(int displayOffset)
    {
        var lo = 0;
        var hi = Lines.Length;
        while (lo + 1 < hi)
        {
            var mid = (lo + hi) / 2;
            if (Lines[mid].DisplayStart <= displayOffset) lo = mid;
            else hi = mid;
        }
        return lo;
    }

    private int Map(int offset, bool toDisplay, bool end)
    {
        var lo = -1;
        var hi = substitutions.Length;
        while (lo + 1 < hi)
        {
            var mid = (lo + hi) / 2;
            var start = toDisplay ? substitutions[mid].SourceStart : substitutions[mid].DisplayStart;
            if (start <= offset) lo = mid;
            else hi = mid;
        }
        if (lo < 0) return offset + (toDisplay ? -Page.Start : Page.Start);
        var change = substitutions[lo];
        var replacedEnd = toDisplay ? change.SourceEnd : change.DisplayEnd;
        var targetEnd = toDisplay ? change.DisplayEnd : change.SourceEnd;
        if (offset >= replacedEnd) return targetEnd + offset - replacedEnd;
        var replacedStart = toDisplay ? change.SourceStart : change.DisplayStart;
        var targetStart = toDisplay ? change.DisplayStart : change.SourceStart;
        return end && offset > replacedStart ? targetEnd : targetStart;
    }
}
