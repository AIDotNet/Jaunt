using System;
using System.Collections.Generic;
using System.Text;
using Acornima;
using Acornima.Ast;

namespace Jaunt.Compiler;

/// <summary>Recognizes Jaunt's data/document conveniences only when the entire root input matches.</summary>
internal static class RootInputExtensions
{
    public static string Rewrite(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return source;
        if (TryJsonRoot(source, out var json)) return json;
        if (TryJsonLines(source, out var jsonl)) return jsonl;
        if (DocumentReader.TryRead(source, out var document)) return document;
        return source;
    }

    private static bool TryJsonRoot(string source, out string result)
    {
        result = source;
        var s = source.Trim();
        if (s.Length == 0 || !TryFirstSignificantChar(s, out char first)) return false;
        if (first is '{' or '[')
        {
            if (!TryParseRootExpression(s, out var program, out var expression)) return false;
            if (expression is not (ObjectExpression or ArrayExpression)) return false;
            string rewritten = RewriteProtoKeys(s, program, 1);
            result = "(" + rewritten + "\n)";
            return true;
        }
        if (first is '\'' or '"' or '+' or '-' or '.' or 'N' or 'I' or 'n' or 't' or 'f' || char.IsDigit(first))
        {
            if (!TryParseRootExpression(s, out _, out var expression)) return false;
            if (!IsScalarRootExpression(expression)) return false;
            result = "(" + s + "\n)";
            return true;
        }
        return false;
    }

    private static bool TryFirstSignificantChar(string s, out char first)
    {
        first = '\0';
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                i += 2;
                while (i < s.Length && !IsLineTerminator(s[i])) i++;
                continue;
            }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) return false;
                i = end + 2;
                continue;
            }
            first = c;
            return true;
        }
        return false;
    }

    private static bool TryParseRootExpression(string s, out Program program, out Expression expression)
    {
        program = null!;
        expression = null!;
        try
        {
            var parser = new Parser(new ParserOptions { EcmaVersion = EcmaVersion.Latest });
            var parsed = parser.ParseScript("(" + s + "\n)", "<root>", false);
            Expression? found = null;
            foreach (var statement in parsed.Body)
            {
                if (found != null) return false;
                if (statement is not ExpressionStatement es) return false;
                found = es.Expression;
            }
            if (found == null) return false;
            program = parsed;
            expression = found;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsScalarRootExpression(Expression expression)
    {
        if (expression is NumericLiteral or StringLiteral or BooleanLiteral or NullLiteral) return true;
        if (expression is Identifier { Name: "NaN" or "Infinity" }) return true;
        return expression is UnaryExpression
        {
            Operator: Operator.UnaryPlus or Operator.UnaryNegation,
            Argument: NumericLiteral or Identifier { Name: "NaN" or "Infinity" }
        };
    }

    private static string RewriteProtoKeys(string source, Program program, int sourceOffset)
    {
        List<(int Start, int End)>? ranges = null;
        var stack = new Stack<Node>();
        stack.Push(program);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is Property prop && !prop.Computed && prop.Kind == PropertyKind.Init && !prop.Method && !prop.Shorthand)
            {
                string? keyName = prop.Key switch
                {
                    Identifier id => id.Name,
                    StringLiteral sl => sl.Value,
                    _ => null,
                };
                if (keyName == "__proto__")
                {
                    int start = prop.Key.Start - sourceOffset;
                    int end = prop.Key.End - sourceOffset;
                    if (start >= 0 && end <= source.Length && start < end)
                        (ranges ??= new()).Add((start, end));
                }
            }
            foreach (var child in node.ChildNodes) stack.Push(child);
        }
        if (ranges == null) return source;
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        var builder = new StringBuilder(source.Length + ranges.Count * 4);
        int position = 0;
        foreach (var (start, end) in ranges)
        {
            if (start < position || end > source.Length) continue;
            builder.Append(source, position, start - position);
            builder.Append("[\"__proto__\"]");
            position = end;
        }
        builder.Append(source, position, source.Length - position);
        return builder.ToString();
    }

    private static bool TryJsonLines(string source, out string result)
    {
        result = source;
        var records = new List<string>();
        foreach (var line in source.Split('\n'))
        {
            string record = line.Trim();
            if (record.Length == 0 || record.StartsWith("//", StringComparison.Ordinal)) continue;
            // JSONL records are object lines. Scalars and arrays are also valid JavaScript
            // statements on their own lines, so rewriting them would change JavaScript semantics.
            if (record[0] != '{') return false;
            if (!TryParseRootExpression(record, out var program, out var expression) || expression is not ObjectExpression) return false;
            records.Add("(" + RewriteProtoKeys(record, program, 1) + "\n)");
        }
        if (records.Count < 2) return false;
        result = "[" + string.Join(",", records) + "]";
        return true;
    }

    private static bool IsLineTerminator(char c) => c is '\r' or '\n' or '\u2028' or '\u2029';

    private static bool HasLineBreak(string s, int start, int end)
    {
        if (start < 0) start = 0;
        if (end > s.Length) end = s.Length;
        for (int i = start; i < end; i++)
            if (IsLineTerminator(s[i])) return true;
        return false;
    }

    private sealed class DocumentReader
    {
        private readonly string _s;
        private int _i;
        private int _nodeDepth;
        private DocumentReader(string source) => _s = source;

        public static bool TryRead(string source, out string result)
        {
            result = source;
            try
            {
                var r = new DocumentReader(source);
                var roots = new List<string>();
                r.Skip();
                while (!r.End)
                {
                    roots.Add(r.Node(requireSameLineBody: true));
                    int endOfNode = r._i;
                    r.Skip();
                    if (r.TakeIf(';')) { r.Skip(); continue; }
                    if (r.End) break;
                    if (!HasLineBreak(r._s, endOfNode, r._i)) return false;
                }
                if (roots.Count == 0) return false;
                result = roots.Count == 1 ? roots[0] : "[" + string.Join(",", roots) + "]";
                return true;
            }
            catch { return false; }
        }

        private bool End => _i >= _s.Length;
        private string Node(bool requireSameLineBody)
        {
            if (_nodeDepth >= 128) throw new FormatException("document nesting limit exceeded");
            _nodeDepth++;
            try { return ParseNode(requireSameLineBody); }
            finally { _nodeDepth--; }
        }

        private string ParseNode(bool requireSameLineBody)
        {
            string type = DocumentType(); string? name = null;
            int headEnd = _i;
            Skip();
            if (TakeIf('.'))
            {
                int dotEnd = _i;
                Skip();
                if (HasLineBreak(_s, dotEnd, _i)) throw new FormatException();
                int tokenStart = _i;
                if (!End && _s[_i] is '\'' or '"')
                {
                    string quoted = Name();
                    int afterQuoted = _i;
                    int next = PeekNonTrivia(afterQuoted);
                    bool hasBody = next < _s.Length && (_s[next] == '{' || _s[next] is '\'' or '"');
                    if (hasBody)
                    {
                        name = quoted;
                        headEnd = afterQuoted;
                    }
                    else
                    {
                        // A lone quoted string after the dot is an unnamed node's value shorthand.
                        _i = tokenStart;
                    }
                }
                else
                {
                    name = Name();
                    headEnd = _i;
                }
                Skip();
            }
            var props = new List<string> { Pair("type", Quote(type)) };
            if (name != null) props.Add(Pair("name", Quote(name)));
            while (TryCliAttribute(out string key, out string value))
            {
                props.Add(Pair(key, Quote(value)));
                headEnd = _i;
            }
            Skip();
            if (!End && _s[_i] is '\'' or '"')
            {
                if (HasLineBreak(_s, headEnd, _i)) throw new FormatException();
                char q = _s[_i++];
                props.Add(Pair("value", Quote(ReadString(q))));
                return "({" + string.Join(",", props) + "})";
            }
            if (!End && _s[_i] == '{' && requireSameLineBody && HasLineBreak(_s, headEnd, _i))
                throw new FormatException();
            if (!TakeIf('{'))
            {
                if (props.Count == (name == null ? 1 : 2)) throw new FormatException();
                return "({" + string.Join(",", props) + "})";
            }
            Skip(); var entries = new List<string>(); var children = new List<string>(); bool childrenInserted = false;
            if (!End && _s[_i] != '}' && !LooksLikeNode() && !LooksLikeProperty())
            {
                entries.Add(Pair("value", ReadExpression()));
                Skip(); TakeIf(','); Skip();
            }
            else while (!End && _s[_i] != '}')
            {
                Skip(); if (_i < _s.Length && _s[_i] == '}') break;
                int save = _i;
                if (LooksLikeNode())
                {
                    children.Add(Node(requireSameLineBody: false));
                    if (!childrenInserted) { entries.Add("\u0001children\u0001"); childrenInserted = true; }
                }
                else
                {
                    _i = save;
                    string key = Name(); int keyEnd = _i; Skip();
                    if (key == "children") throw new FormatException();
                    if (TakeIf(':'))
                    {
                        entries.Add(Pair(key, LooksLikeNode() ? Node(requireSameLineBody: true) : ReadExpression()));
                    }
                    else if (TakeIf('\'') || TakeIf('"'))
                    {
                        char q = _s[_i - 1];
                        if (HasLineBreak(_s, keyEnd, _i - 1)) throw new FormatException();
                        entries.Add(Pair(key, Quote(ReadString(q))));
                    }
                    else throw new FormatException();
                }
                Skip(); if (TakeIf(',') || TakeIf(';')) { Skip(); continue; }
                if (_i >= _s.Length || _s[_i] != '}') throw new FormatException();
            }
            if (!TakeIf('}')) throw new FormatException();
            foreach (var entry in entries)
                props.Add(entry == "\u0001children\u0001" ? Pair("children", "[" + string.Join(",", children) + "]") : entry);
            return "({" + string.Join(",", props) + "})";
        }

        private int PeekNonTrivia(int index)
        {
            int save = _i;
            try { _i = index; Skip(); return _i; }
            catch { return _s.Length; }
            finally { _i = save; }
        }

        private bool LooksLikeProperty()
        {
            int start = _i;
            try { Name(); Skip(); return _i < _s.Length && (_s[_i] == ':' || _s[_i] == '\'' || _s[_i] == '"'); }
            catch { return false; }
            finally { _i = start; }
        }

        private bool LooksLikeNode()
        {
            int save = _i;
            try
            {
                Skip();
                DocumentType(); Skip();
                bool hasName = false;
                if (TakeIf('.'))
                {
                    Skip();
                    if (!End && _s[_i] is '\'' or '"')
                    {
                        Name();
                        return true;
                    }
                    Name(); Skip();
                    hasName = true;
                }
                if (!End && _s[_i] == '{') return true;
                if (hasName && !End && (_s[_i] is '\'' or '"')) return true;
                return TryCliAttribute(out _, out _);
            }
            catch { return false; }
            finally { _i = save; }
        }

        private bool TryCliAttribute(out string key, out string value)
        {
            key = value = ""; int save = _i;
            try { key = Name(); Skip(); if (_i >= _s.Length || _s[_i] is not ('\'' or '"')) { _i = save; return false; }
                char q = _s[_i++]; value = ReadString(q); return true; }
            catch { _i = save; return false; }
        }

        private string ReadExpression()
        {
            Skip();
            int start = _i;
            int par = 0, br = 0, sq = 0;
            bool canStartRegex = true;
            while (!End)
            {
                char c = _s[_i];
                char n = _i + 1 < _s.Length ? _s[_i + 1] : '\0';
                if (char.IsWhiteSpace(c)) { _i++; continue; }
                if (c == '/' && n == '/') { SkipLineComment(); continue; }
                if (c == '/' && n == '*') { SkipBlockComment(); continue; }
                if (c is '\'' or '"') { SkipStringLiteral(c); canStartRegex = false; continue; }
                if (c == '`') { SkipTemplateLiteral(); canStartRegex = false; continue; }
                if (c == '/')
                {
                    if (canStartRegex) { SkipRegexLiteral(); canStartRegex = false; }
                    else { _i++; canStartRegex = true; }
                    continue;
                }
                if (c is ',' or ';')
                {
                    if (par == 0 && br == 0 && sq == 0) break;
                    _i++; canStartRegex = true; continue;
                }
                if (c == '}')
                {
                    if (par == 0 && br == 0 && sq == 0) break;
                    if (sq == 0) throw new FormatException();
                    sq--; _i++; canStartRegex = false; continue;
                }
                if (c == ')') { if (par == 0) throw new FormatException(); par--; _i++; canStartRegex = false; continue; }
                if (c == ']') { if (br == 0) throw new FormatException(); br--; _i++; canStartRegex = false; continue; }
                if (c == '(') { par++; _i++; canStartRegex = true; continue; }
                if (c == '[') { br++; _i++; canStartRegex = true; continue; }
                if (c == '{') { sq++; _i++; canStartRegex = true; continue; }
                if (IsIdentifierStart(c) || c == '\\')
                {
                    int wordStart = _i;
                    while (!End && (_s[_i] == '\\' || IsIdentifierPart(_s[_i]))) _i++;
                    if (_i == wordStart) _i++;
                    canStartRegex = IsRegexPrecedingKeyword(_s[wordStart.._i]);
                    continue;
                }
                if (char.IsDigit(c) || (c == '.' && n != '\0' && char.IsDigit(n)))
                {
                    SkipNumberLiteral(); canStartRegex = false; continue;
                }
                if (c == '.') { _i++; canStartRegex = false; continue; }
                if (c is '+' or '-')
                {
                    if (n == c) _i += 2;
                    else { _i++; canStartRegex = true; }
                    continue;
                }
                _i++;
                canStartRegex = true;
            }
            string v = _s[start.._i].Trim();
            if (v.Length == 0) throw new FormatException();
            return "(" + v + "\n)";
        }

        private static bool IsRegexPrecedingKeyword(string word) => word is
            "await" or "case" or "delete" or "do" or "else" or "extends" or "in" or "instanceof" or "new" or "of" or
            "return" or "throw" or "typeof" or "void" or "yield";

        private void SkipNumberLiteral()
        {
            while (!End)
            {
                char c = _s[_i];
                if (char.IsLetterOrDigit(c) || c == '_' || c == '.') { _i++; continue; }
                if ((c == '+' || c == '-') && _i > 0 && (_s[_i - 1] is 'e' or 'E')) { _i++; continue; }
                break;
            }
        }

        private void SkipStringLiteral(char quote)
        {
            _i++;
            while (!End)
            {
                char c = _s[_i++];
                if (c == '\\')
                {
                    if (End) throw new FormatException();
                    if (_s[_i] == '\r')
                    {
                        _i++;
                        if (!End && _s[_i] == '\n') _i++;
                    }
                    else _i++;
                    continue;
                }
                if (c == quote) return;
                if (IsLineTerminator(c)) throw new FormatException();
            }
            throw new FormatException();
        }

        private void SkipLineComment()
        {
            _i += 2;
            while (!End && !IsLineTerminator(_s[_i])) _i++;
        }

        private void SkipBlockComment()
        {
            int end = _s.IndexOf("*/", _i + 2, StringComparison.Ordinal);
            if (end < 0) throw new FormatException();
            _i = end + 2;
        }

        private void SkipRegexLiteral()
        {
            _i++;
            bool inClass = false;
            while (!End)
            {
                char c = _s[_i++];
                if (c == '\\')
                {
                    if (End) throw new FormatException();
                    _i++;
                    continue;
                }
                if (IsLineTerminator(c)) throw new FormatException();
                if (c == '[') { inClass = true; continue; }
                if (c == ']') { inClass = false; continue; }
                if (c == '/' && !inClass)
                {
                    while (!End && IsIdentifierPart(_s[_i])) _i++;
                    return;
                }
            }
            throw new FormatException();
        }

        private void SkipTemplateLiteral()
        {
            _i++;
            while (!End)
            {
                char c = _s[_i];
                if (c == '\\')
                {
                    _i++;
                    if (!End)
                    {
                        if (_s[_i] == '\r')
                        {
                            _i++;
                            if (!End && _s[_i] == '\n') _i++;
                        }
                        else _i++;
                    }
                    continue;
                }
                if (c == '`') { _i++; return; }
                if (c == '$' && _i + 1 < _s.Length && _s[_i + 1] == '{')
                {
                    _i += 2;
                    SkipTemplateSubstitution();
                    continue;
                }
                _i++;
            }
            throw new FormatException();
        }

        private void SkipTemplateSubstitution()
        {
            int depth = 1;
            bool canStartRegex = true;
            while (!End)
            {
                char c = _s[_i];
                char n = _i + 1 < _s.Length ? _s[_i + 1] : '\0';
                if (char.IsWhiteSpace(c)) { _i++; continue; }
                if (c == '/' && n == '/') { SkipLineComment(); continue; }
                if (c == '/' && n == '*') { SkipBlockComment(); continue; }
                if (c is '\'' or '"') { SkipStringLiteral(c); canStartRegex = false; continue; }
                if (c == '`') { SkipTemplateLiteral(); canStartRegex = false; continue; }
                if (c == '/')
                {
                    if (canStartRegex) { SkipRegexLiteral(); canStartRegex = false; }
                    else { _i++; canStartRegex = true; }
                    continue;
                }
                if (c == '{') { depth++; _i++; canStartRegex = true; continue; }
                if (c == '}')
                {
                    depth--; _i++;
                    if (depth == 0) return;
                    canStartRegex = false; continue;
                }
                if (c == ')' || c == ']') { _i++; canStartRegex = false; continue; }
                if (c is '(' or '[' or ',' or ';' or ':') { _i++; canStartRegex = true; continue; }
                if (IsIdentifierStart(c) || c == '\\')
                {
                    int wordStart = _i;
                    while (!End && (_s[_i] == '\\' || IsIdentifierPart(_s[_i]))) _i++;
                    if (_i == wordStart) _i++;
                    canStartRegex = IsRegexPrecedingKeyword(_s[wordStart.._i]);
                    continue;
                }
                if (char.IsDigit(c) || (c == '.' && n != '\0' && char.IsDigit(n)))
                {
                    SkipNumberLiteral(); canStartRegex = false; continue;
                }
                if (c == '.') { _i++; canStartRegex = false; continue; }
                if (c is '+' or '-')
                {
                    if (n == c) _i += 2;
                    else { _i++; canStartRegex = true; }
                    continue;
                }
                _i++; canStartRegex = true;
            }
            throw new FormatException();
        }

        private string DocumentType()
        {
            Skip();
            if (End) throw new FormatException();
            if (_s[_i] is '\'' or '"') { char q = _s[_i++]; return ReadString(q); }
            string type = Name();
            if (IsReservedIdentifier(type)) throw new FormatException();
            return type;
        }

        private static bool IsReservedIdentifier(string value) => value is
            "await" or "break" or "case" or "catch" or "class" or "const" or "continue" or "debugger" or "default" or "delete" or
            "do" or "else" or "enum" or "export" or "extends" or "false" or "finally" or "for" or "function" or "if" or
            "import" or "in" or "instanceof" or "new" or "null" or "return" or "super" or "switch" or "this" or "throw" or
            "true" or "try" or "typeof" or "var" or "void" or "while" or "with" or "yield" or "let" or "static" or "implements" or "interface" or "package" or "private" or "protected" or "public";

        private string Name()
        {
            Skip(); if (End) throw new FormatException();
            if (_s[_i] is '\'' or '"') { char q = _s[_i++]; return ReadString(q); }
            int start = _i;
            while (!End && !char.IsWhiteSpace(_s[_i]) && "{}.,:;\"'".IndexOf(_s[_i]) < 0) _i++;
            if (_i == start) throw new FormatException();
            string identifier = DecodeIdentifier(_s[start.._i]);
            if (identifier.Length == 0 || !IsIdentifierStart(identifier[0])) throw new FormatException();
            for (int i = 1; i < identifier.Length; i++)
                if (!IsIdentifierPart(identifier[i])) throw new FormatException();
            return identifier;
        }

        private string ReadString(char quote)
        {
            var b = new StringBuilder(); bool esc = false;
            while (!End)
            {
                char c = _s[_i++];
                if (esc)
                {
                    esc = false;
                    switch (c)
                    {
                        case 'n': b.Append('\n'); break;
                        case 'r': b.Append('\r'); break;
                        case 't': b.Append('\t'); break;
                        case 'b': b.Append('\b'); break;
                        case 'f': b.Append('\f'); break;
                        case 'v': b.Append('\v'); break;
                        case '0': b.Append('\0'); break;
                        case '\\': b.Append('\\'); break;
                        case '\'': b.Append('\''); break;
                        case '"': b.Append('"'); break;
                        case '/': b.Append('/'); break;
                        case '\n': break;
                        case '\r':
                            if (!End && _s[_i] == '\n') _i++;
                            break;
                        case '\u2028':
                        case '\u2029': break;
                        case 'x':
                            if (!TryParseHex(_s.AsSpan(_i, Math.Min(2, _s.Length - _i)), 2, out int hex))
                                throw new FormatException();
                            b.Append((char)hex); _i += 2; break;
                        case 'u':
                            if (_i < _s.Length && _s[_i] == '{')
                            {
                                int close = _s.IndexOf('}', _i + 1);
                                if (close < 0 || close == _i + 1) throw new FormatException();
                                int cp = 0;
                                for (int k = _i + 1; k < close; k++)
                                {
                                    if (!TryHexDigit(_s[k], out int digit)) throw new FormatException();
                                    cp = cp * 16 + digit;
                                    if (cp > 0x10FFFF) throw new FormatException();
                                }
                                b.Append(char.ConvertFromUtf32(cp));
                                _i = close + 1;
                            }
                            else
                            {
                                if (_i + 4 > _s.Length || !TryParseHex(_s.AsSpan(_i, 4), 4, out int code))
                                    throw new FormatException();
                                b.Append((char)code); _i += 4;
                            }
                            break;
                        default: b.Append(c); break;
                    }
                    continue;
                }
                if (c == '\\') { esc = true; continue; }
                if (c == quote) return b.ToString();
                if (IsLineTerminator(c)) throw new FormatException();
                b.Append(c);
            }
            throw new FormatException();
        }

        private static bool TryParseHex(ReadOnlySpan<char> span, int length, out int value)
        {
            value = 0;
            if (span.Length < length) return false;
            for (int i = 0; i < length; i++)
            {
                if (!TryHexDigit(span[i], out int digit)) return false;
                value = value * 16 + digit;
            }
            return true;
        }

        private static bool TryHexDigit(char c, out int value)
        {
            if (c is >= '0' and <= '9') { value = c - '0'; return true; }
            if (c is >= 'a' and <= 'f') { value = c - 'a' + 10; return true; }
            if (c is >= 'A' and <= 'F') { value = c - 'A' + 10; return true; }
            value = 0;
            return false;
        }

        private static string DecodeIdentifier(string value)
        {
            if (!value.Contains("\\u", StringComparison.Ordinal)) return value;
            var b = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] == '\\' && i + 5 < value.Length && value[i + 1] == 'u' && ushort.TryParse(value.AsSpan(i + 2, 4), System.Globalization.NumberStyles.HexNumber, null, out ushort code))
                { b.Append((char)code); i += 5; }
                else b.Append(value[i]);
            }
            return b.ToString();
        }

        private static bool IsIdentifierStart(char c) => c is '_' or '$' || char.IsLetter(c) || c >= 0x80;
        private static bool IsIdentifierPart(char c) => IsIdentifierStart(c) || char.IsDigit(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.ConnectorPunctuation;

        private void Skip()
        {
            while (!End)
            {
                if (char.IsWhiteSpace(_s[_i])) { _i++; continue; }
                if (_s[_i] == '/' && _i + 1 < _s.Length && _s[_i + 1] == '/')
                { SkipLineComment(); continue; }
                if (_s[_i] == '/' && _i + 1 < _s.Length && _s[_i + 1] == '*')
                { SkipBlockComment(); continue; }
                break;
            }
        }
        private bool TakeIf(char c) { if (!End && _s[_i] == c) { _i++; return true; } return false; }
        private static string Pair(string key, string value) => (key == "__proto__" ? "[\"__proto__\"]" : Quote(key)) + ":" + value;
        private static string Quote(string s)
        {
            var b = new StringBuilder(s.Length + 2).Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': b.Append("\\\""); break;
                    case '\\': b.Append("\\\\"); break;
                    case '\b': b.Append("\\b"); break;
                    case '\f': b.Append("\\f"); break;
                    case '\n': b.Append("\\n"); break;
                    case '\r': b.Append("\\r"); break;
                    case '\t': b.Append("\\t"); break;
                    default: if (c < 0x20) b.Append("\\u").Append(((int)c).ToString("x4")); else b.Append(c); break;
                }
            }
            return b.Append('"').ToString();
        }
    }
}
