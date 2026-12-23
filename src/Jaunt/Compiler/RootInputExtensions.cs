using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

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
        if (s.Length == 0 || "{[\"'+-0123456789ntfNI.".IndexOf(s[0]) < 0) return false;
        // Acorn's expression grammar is a superset of JSON5 for values (comments, unquoted keys,
        // trailing commas, single quotes, hexadecimal and signed/leading-dot numbers). The caller
        // compiles the rewritten expression normally, so all compiler budgets still apply.
        if (!LooksLikeCompleteValue(s)) return false;
        result = "(" + s + ")";
        return true;
    }

    private static bool LooksLikeCompleteValue(string s)
    {
        char first = s[0];
        if (first is not ('{' or '[' or '\'' or '"') && !char.IsDigit(first) && first is not ('+' or '-' or '.'))
            return s is "true" or "false" or "null" or "NaN" or "Infinity";
        if (first is '{' or '[')
        {
            char close = first == '{' ? '}' : ']';
            int depth = 0; char quote = '\0'; bool escape = false; bool lineComment = false, blockComment = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i], n = i + 1 < s.Length ? s[i + 1] : '\0';
                if (lineComment) { if (c is '\r' or '\n') lineComment = false; continue; }
                if (blockComment) { if (c == '*' && n == '/') { blockComment = false; i++; } continue; }
                if (quote != '\0') { if (escape) escape = false; else if (c == '\\') escape = true; else if (c == quote) quote = '\0'; continue; }
                if (c == '/' && n == '/') { lineComment = true; i++; continue; }
                if (c == '/' && n == '*') { blockComment = true; i++; continue; }
                if (c is '\'' or '"') { quote = c; continue; }
                if (c == first) depth++;
                if (c == close && --depth == 0)
                {
                    if (!string.IsNullOrWhiteSpace(s[(i + 1)..])) return false;
                    if (first == '{')
                    {
                        string body = s[1..i].Trim();
                        if (body.Length == 0) return true;
                        bool hasTopColon = false; int nested = 0; quote = '\0'; escape = false;
                        foreach (char ch in body)
                        {
                            if (quote != '\0') { if (escape) escape = false; else if (ch == '\\') escape = true; else if (ch == quote) quote = '\0'; continue; }
                            if (ch is '\'' or '"') { quote = ch; continue; }
                            if (ch is '{' or '[' or '(') nested++;
                            else if (ch is '}' or ']' or ')') nested--;
                            else if (nested == 0 && ch == ':') hasTopColon = true;
                            else if (nested == 0 && ch == ';') return false;
                        }
                        if (!hasTopColon) return false;
                    }
                    return true;
                }
            }
            return false;
        }
        // Scalar values cannot have trailing JavaScript operators/statements.
        try
        {
            using var doc = JsonDocument.Parse(s);
            return true;
        }
        catch { }
        if (s is "NaN" or "Infinity" or "+Infinity" or "-Infinity") return true;
        if (first is '\'' or '"')
        {
            bool escaped = false;
            for (int i = 1; i < s.Length; i++)
            {
                if (escaped) escaped = false;
                else if (s[i] == '\\') escaped = true;
                else if (s[i] == first) return string.IsNullOrWhiteSpace(s[(i + 1)..]);
            }
            return false;
        }
        return System.Text.RegularExpressions.Regex.IsMatch(s,
            @"^[+-]?(?:0[xX][0-9a-fA-F]+|(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?)$");
    }

    private static bool TryJsonLines(string source, out string result)
    {
        result = source;
        var records = new List<string>();
        foreach (var line in source.Split('\n'))
        {
            string record = line.Trim();
            if (record.Length == 0 || record.StartsWith("//", StringComparison.Ordinal)) continue;
            if (!LooksLikeCompleteValue(record)) return false;
            records.Add("(" + record + ")");
        }
        if (records.Count < 2) return false;
        result = "[" + string.Join(",", records) + "]";
        return true;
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
                    roots.Add(r.Node());
                    int endOfNode = r._i;
                    r.Skip();
                    if (r.TakeIf(';')) { r.Skip(); continue; }
                    if (r.End) break;
                    if (!r._s.AsSpan(endOfNode, r._i - endOfNode).Contains('\n') && !r._s.AsSpan(endOfNode, r._i - endOfNode).Contains('\r')) return false;
                }
                if (roots.Count == 0) return false;
                result = roots.Count == 1 ? roots[0] : "[" + string.Join(",", roots) + "]";
                return true;
            }
            catch { return false; }
        }

        private bool End => _i >= _s.Length;
        private string Node()
        {
            if (_nodeDepth >= 128) throw new FormatException("document nesting limit exceeded");
            _nodeDepth++;
            try { return ParseNode(); }
            finally { _nodeDepth--; }
        }

        private string ParseNode()
        {
            string type = DocumentType(); string? name = null;
            Skip();
            if (TakeIf('.')) { Skip(); name = Name(); Skip(); }
            var props = new List<string> { Pair("type", Quote(type)) };
            if (name != null) props.Add(Pair("name", Quote(name)));
            while (TryCliAttribute(out string key, out string value)) props.Add(Pair(key, Quote(value)));
            if (TakeIf('\'' ) || TakeIf('"')) { char q = _s[_i - 1]; props.Add(Pair("value", Quote(ReadString(q)))); return "({" + string.Join(",", props) + "})"; }
            Skip();
            if (!TakeIf('{'))
            {
                if (props.Count == (name == null ? 1 : 2)) throw new FormatException();
                return "({" + string.Join(",", props) + "})";
            }
            Skip(); var entries = new List<string>(); var children = new List<string>(); bool childrenInserted = false;
            if (!End && _s[_i] != '}' && !LooksLikeNode() && !LooksLikeProperty())
            {
                entries.Add(Pair("value", ReadExpression()));
                Skip(); TakeIf(',');
            }
            else while (!End && _s[_i] != '}')
            {
                Skip(); if (_i < _s.Length && _s[_i] == '}') break;
                int save = _i;
                if (LooksLikeNode())
                {
                    children.Add(Node());
                    if (!childrenInserted) { entries.Add("\u0001children\u0001"); childrenInserted = true; }
                }
                else
                {
                    _i = save;
                    string key = Name(); Skip();
                    if (key == "children") throw new FormatException();
                    if (TakeIf(':')) entries.Add(Pair(key, ReadExpression()));
                    else if (TakeIf('\'' ) || TakeIf('"')) { char q = _s[_i - 1]; entries.Add(Pair(key, Quote(ReadString(q)))); }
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

        private bool LooksLikeProperty()
        {
            int start = _i;
            try { Name(); Skip(); return _i < _s.Length && (_s[_i] == ':' || _s[_i] == '\'' || _s[_i] == '"'); }
            catch { return false; }
            finally { _i = start; }
        }

        private bool LooksLikeNode()
        {
            int j = _i; Skip(); j = _i;
            try
            {
                DocumentType(); Skip();
                bool hasName = false;
                if (TakeIf('.')) { Skip(); Name(); Skip(); hasName = true; }
                if (_i < _s.Length && (_s[_i] == '{' || (hasName && (_s[_i] == '\'' || _s[_i] == '"')))) return true;
                return TryCliAttribute(out _, out _);
            }
            catch { _i = j; return false; }
            finally { _i = j; }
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
            Skip(); int start = _i, par = 0, br = 0, sq = 0; char quote = '\0'; bool esc = false;
            while (!End)
            {
                char c = _s[_i];
                if (quote != '\0') { _i++; if (esc) esc = false; else if (c == '\\') esc = true; else if (c == quote) quote = '\0'; continue; }
                if (c is '\'' or '"' or '`') { quote = c; _i++; continue; }
                if (c == '(') par++; else if (c == ')') par--; else if (c == '[') br++; else if (c == ']') br--; else if (c == '{') sq++; else if (c == '}') { if (sq == 0 && par == 0 && br == 0) break; sq--; }
                if ((c == ',' || c == ';') && par == 0 && br == 0 && sq == 0) break;
                _i++;
            }
            string v = _s[start.._i].Trim(); if (v.Length == 0) throw new FormatException(); return "(" + v + ")";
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
            while (!End) { char c = _s[_i++]; if (esc) { b.Append(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => c }); esc = false; } else if (c == '\\') esc = true; else if (c == quote) return b.ToString(); else b.Append(c); }
            throw new FormatException();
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
                { _i += 2; while (!End && _s[_i] is not ('\r' or '\n')) _i++; continue; }
                if (_s[_i] == '/' && _i + 1 < _s.Length && _s[_i + 1] == '*')
                { int end = _s.IndexOf("*/", _i + 2, StringComparison.Ordinal); if (end < 0) throw new FormatException(); _i = end + 2; continue; }
                break;
            }
        }
        private bool TakeIf(char c) { if (!End && _s[_i] == c) { _i++; return true; } return false; }
        private bool HasLineBreakBefore() => _i > 0 && (_s[_i - 1] is '\n' or '\r');
        private static string Pair(string key, string value) => Quote(key) + ":" + value;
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
