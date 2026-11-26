namespace ProxyGuy.Helpers;

// Lexical review only: no DOM, entity expansion, grammar execution, or resource loading.
internal readonly struct CodeSyntax
{
    internal const int TokenLimit = 1_200;
    internal const int FoldLimit = 384;
    private const int NestingLimit = 128;
    private readonly List<CodeToken>? _tokens;
    private readonly List<CodeFold>? _folds;
    internal IReadOnlyList<CodeToken> Tokens => _tokens is not null ? _tokens : [];
    internal IReadOnlyList<CodeFold> Folds => _folds is not null ? _folds : [];
    internal bool Limited { get; }

    private CodeSyntax(List<CodeToken>? tokens, List<CodeFold>? folds, bool limited)
    {
        _tokens = tokens;
        _folds = folds;
        Limited = limited;
    }

    internal static CodeLanguage Detect(string source, string? contentType)
    {
        var mime = contentType.AsSpan();
        var parameter = mime.IndexOf(';');
        if (parameter >= 0) mime = mime[..parameter];
        mime = mime.Trim();
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (mime.Equals("message/http", comparison)) return CodeLanguage.Http;
        if (mime.Equals("application/json", comparison) || mime.Equals("text/json", comparison) || mime.EndsWith("+json", comparison)) return CodeLanguage.Json;
        if (mime.Equals("text/html", comparison)) return CodeLanguage.Html;
        if (mime.Equals("application/xml", comparison) || mime.Equals("text/xml", comparison) || mime.EndsWith("+xml", comparison)) return CodeLanguage.Xml;
        if (mime.EndsWith("/javascript", comparison) || mime.EndsWith("/x-javascript", comparison) || mime.EndsWith("/ecmascript", comparison)) return CodeLanguage.JavaScript;
        if (mime.Equals("text/css", comparison)) return CodeLanguage.Css;
        if (mime.Length > 0 && !mime.Equals("text/plain", comparison)) return CodeLanguage.Plain;

        var leading = source.AsSpan(0, Math.Min(source.Length, 512)).TrimStart();
        if (!leading.IsEmpty && leading[0] == '\uFEFF') leading = leading[1..].TrimStart();
        if (leading.IsEmpty) return CodeLanguage.Plain;
        if (leading[0] is '{' or '[') return CodeLanguage.Json;
        if (leading.StartsWith("<!doctype html", comparison) || leading.StartsWith("<html", comparison) ||
            leading.StartsWith("<script", comparison) || leading.StartsWith("<style", comparison)) return CodeLanguage.Html;
        return leading.Length > 1 && leading[0] == '<' && (IsNameStart(leading[1]) || leading[1] is '!' or '?')
            ? CodeLanguage.Xml : CodeLanguage.Plain;
    }

    internal static CodeSyntax Parse(string source, CodeLanguage language)
    {
        if (source.Length == 0 || language == CodeLanguage.Plain) return default;
        List<CodeToken>? tokens = null;
        List<CodeFold>? folds = null;
        Stack<Opening>? stack = null;
        var limited = false;
        var exceededNesting = false;
        var i = 0;
        if (language is CodeLanguage.Xml or CodeLanguage.Html) Markup();
        else if (language == CodeLanguage.Http) Http();
        else LexCode();
        folds?.Sort(static (left, right) => left.OpenStart.CompareTo(right.OpenStart));
        return new(tokens, folds, limited);

        void LexCode()
        {
            var json = language == CodeLanguage.Json;
            var css = language == CodeLanguage.Css;
            while (i < source.Length)
            {
                var start = i;
                var c = source[i++];
                if (char.IsWhiteSpace(c)) continue;
                if (c == '/' && !json && i < source.Length && (source[i] == '*' || (!css && source[i] == '/')))
                {
                    i = source[i] == '*' ? Through(i + 1, "*/") : LineEnd(i + 1);
                    Emit(start, i, CodeTone.Comment);
                }
                else if (c == '"' || (!json && (c == '\'' || (!css && c == '`'))))
                {
                    i = Quote(i, c, escape: true);
                    Emit(start, i, json && FollowedByColon(i) ? CodeTone.Key : CodeTone.String);
                }
                else if (char.IsAsciiDigit(c) || c == '-' && i < source.Length && char.IsAsciiDigit(source[i]))
                {
                    while (i < source.Length && (char.IsAsciiLetterOrDigit(source[i]) || source[i] is '.' or '_' or '%'
                        || (source[i] is '+' or '-' && source[i - 1] is 'e' or 'E'))) i++;
                    Emit(start, i, CodeTone.Number);
                }
                else if (IsNameStart(c) || c == '$' || (css && c is '-' or '@' or '#' or '.'))
                {
                    while (i < source.Length && (IsNameStart(source[i]) || char.IsAsciiDigit(source[i]) || source[i] == '$' || (css && source[i] == '-'))) i++;
                    var word = source.AsSpan(start, i - start);
                    if (css)
                    {
                        if (c is '@' or '.' or '#') Emit(start, i, CodeTone.Tag);
                        else if (FollowedByColon(i)) Emit(start, i, CodeTone.Key);
                    }
                    else if (json ? word is "true" or "false" or "null" : IsJsKeyword(word))
                        Emit(start, i, CodeTone.Keyword);
                }
                else if (c is '{' or '}' or '[' or ']' or '(' or ')' or ',' or ':' or ';')
                {
                    Emit(start, i, CodeTone.Punctuation);
                    if (!json) continue;
                    if (c is '{' or '[') Push(new(start, i, start, 1));
                    else if (c is '}' or ']')
                    {
                        if (stack?.TryPeek(out var open) == true && source[open.NameStart] == (c == '}' ? '{' : '[')) Close(start);
                        else stack?.Clear();
                    }
                }
            }
        }

        void Markup()
        {
            var xml = language == CodeLanguage.Xml;
            while (i < source.Length)
            {
                var relative = source.AsSpan(i).IndexOf('<');
                if (relative < 0) break;
                i += relative;
                var start = i++;
                var rest = source.AsSpan(i);
                if (rest.StartsWith("!--", StringComparison.Ordinal))
                {
                    i = Through(i + 3, "-->");
                    Emit(start, i, CodeTone.Comment);
                    continue;
                }
                if (rest.StartsWith("![CDATA[", StringComparison.Ordinal))
                {
                    i = Through(i + 8, "]]>");
                    Emit(start, i, CodeTone.String);
                    continue;
                }
                if (!rest.IsEmpty && rest[0] is '?' or '!')
                {
                    i = rest[0] == '?' ? Through(i + 1, "?>") : Declaration(i + 1);
                    Emit(start, i, CodeTone.Comment);
                    continue;
                }

                var closing = i < source.Length && source[i] == '/';
                if (closing) i++;
                var name = i;
                if (i == source.Length || !IsNameStart(source[i])) continue;
                while (i < source.Length && IsTagName(source[i])) i++;
                var nameEnd = i;
                Emit(start, i, CodeTone.Tag);
                var selfClosing = false;
                while (i < source.Length && source[i] != '>')
                {
                    var attribute = i;
                    var c = source[i++];
                    if (c is '"' or '\'')
                    {
                        i = Quote(i, c, escape: false);
                        Emit(attribute, i, CodeTone.String);
                    }
                    else if (c == '/' && i < source.Length && source[i] == '>') selfClosing = true;
                    else if (c == '<') { i--; break; }
                    else if (IsNameStart(c))
                    {
                        while (i < source.Length && IsTagName(source[i])) i++;
                        Emit(attribute, i, CodeTone.Attribute);
                    }
                }
                if (i == source.Length) break;
                if (source[i] != '>') { stack?.Clear(); continue; }
                Emit(selfClosing ? i - 1 : i, ++i, CodeTone.Tag);
                var tag = source.AsSpan(name, nameEnd - name);
                if (xml)
                {
                    if (closing)
                    {
                        if (stack?.TryPeek(out var open) == true && tag.SequenceEqual(source.AsSpan(open.NameStart, open.NameLength))) Close(start);
                        else stack?.Clear();
                    }
                    else if (!selfClosing) Push(new(start, i, name, nameEnd - name));
                }
                else if (!closing && !selfClosing)
                {
                    // '<' inside HTML raw-text elements is not the start of a tag.
                    if (tag.Equals("script", StringComparison.OrdinalIgnoreCase)) i = RawTextEnd(i, "</script");
                    else if (tag.Equals("style", StringComparison.OrdinalIgnoreCase)) i = RawTextEnd(i, "</style");
                }
            }
        }

        void Http()
        {
            var firstEnd = LineEnd(0);
            Emit(0, firstEnd, CodeTone.Keyword);
            i = firstEnd;
            while (i < source.Length)
            {
                if (source[i++] == '\r' && i < source.Length && source[i] == '\n') i++;
                var end = LineEnd(i);
                if (end == i) break;
                var colon = source.AsSpan(i, end - i).IndexOf(':');
                if (colon > 0) Emit(i, i + colon, CodeTone.Key);
                i = end;
            }
        }

        void Push(Opening open)
        {
            if (exceededNesting) return;
            stack ??= new();
            if (stack.Count == NestingLimit)
            {
                stack.Clear();
                exceededNesting = limited = true;
            }
            else stack.Push(open);
        }

        void Close(int end)
        {
            var open = stack!.Pop();
            if (end <= open.InteriorStart) return;
            folds ??= [];
            if (folds.Count >= FoldLimit) limited = true;
            else folds.Add(new(open.Start, open.InteriorStart, end));
        }

        void Emit(int start, int end, CodeTone tone)
        {
            if (start >= end) return;
            tokens ??= [];
            if (tokens.Count >= TokenLimit) limited = true;
            else tokens.Add(new(start, end - start, tone));
        }

        bool FollowedByColon(int pos)
        {
            while (pos < source.Length && char.IsWhiteSpace(source[pos])) pos++;
            return pos < source.Length && source[pos] == ':';
        }

        int LineEnd(int pos)
        {
            var relative = source.AsSpan(pos).IndexOfAny('\r', '\n');
            return relative < 0 ? source.Length : pos + relative;
        }

        int Quote(int pos, char delimiter, bool escape)
        {
            while (pos < source.Length)
            {
                var c = source[pos++];
                if (c == delimiter) break;
                if (escape && c == '\\' && pos < source.Length) pos++;
            }
            return pos;
        }

        int Through(int pos, string delimiter)
        {
            var relative = source.AsSpan(pos).IndexOf(delimiter, StringComparison.Ordinal);
            return relative < 0 ? source.Length : pos + relative + delimiter.Length;
        }

        int RawTextEnd(int pos, string tag)
        {
            while (pos < source.Length)
            {
                var relative = source.AsSpan(pos).IndexOf(tag, StringComparison.OrdinalIgnoreCase);
                if (relative < 0) break;
                var match = pos + relative;
                pos = match + tag.Length;
                if (pos < source.Length && (char.IsWhiteSpace(source[pos]) || source[pos] is '>' or '/')) return match;
            }
            return source.Length;
        }

        int Declaration(int pos)
        {
            var subsetDepth = 0;
            while (pos < source.Length)
            {
                var c = source[pos++];
                if (c is '"' or '\'') pos = Quote(pos, c, escape: false);
                else if (c == '<' && source.AsSpan(pos).StartsWith("!--", StringComparison.Ordinal)) pos = Through(pos + 3, "-->");
                else if (c == '[') subsetDepth++;
                else if (c == ']' && subsetDepth > 0) subsetDepth--;
                else if (c == '>' && subsetDepth == 0) break;
            }
            return pos;
        }
    }

    private static bool IsNameStart(char c) => char.IsLetter(c) || c == '_';
    private static bool IsTagName(char c) => IsNameStart(c) || char.IsDigit(c) || c is ':' or '.' or '-';

    private static bool IsJsKeyword(ReadOnlySpan<char> word) => word is
        "async" or "await" or "break" or "case" or "catch" or "class" or "const" or "continue" or "debugger" or
        "default" or "delete" or "do" or "else" or "export" or "extends" or "false" or "finally" or "for" or
        "function" or "if" or "import" or "in" or "instanceof" or "let" or "new" or "null" or "of" or "return" or
        "super" or "switch" or "this" or "throw" or "true" or "try" or "typeof" or "undefined" or "var" or "void" or
        "while" or "with" or "yield";

    private readonly record struct Opening(int Start, int InteriorStart, int NameStart, int NameLength);
}
