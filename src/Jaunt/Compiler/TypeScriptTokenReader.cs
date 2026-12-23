using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

namespace Jaunt.Compiler;

internal enum TypeScriptTokenKind : byte
{
    Identifier, Number, String, Regex, TemplateStart, TemplateText,
    TemplateExpressionStart, TemplateExpressionEnd, TemplateEnd, Punctuator
}

internal readonly record struct TypeScriptToken(TypeScriptTokenKind Kind, int Start, int End)
{
    public bool EndsStatement { get; init; }
    public bool IsKeyword { get; init; }
    public ReadOnlySpan<char> Text(string source) => source.AsSpan(Start, End - Start);
    public bool Is(string source, string text) => Text(source).SequenceEqual(text);
}

/// <summary>Finds raw token boundaries for type erasure, not syntax validation. Acornima parses the result.</summary>
internal sealed class TypeScriptTokenReader
{
    private enum GroupKind : byte
    {
        Parens, Control, For, Bracket, Object, Block, FunctionDeclaration, FunctionExpression,
        ClassDeclaration, ClassExpression, TypeDeclaration, Template, Interpolation
    }

    private readonly record struct Group(GroupKind Kind, bool OldAwait = false, bool OldYield = false,
        bool AsyncParameters = false, bool FunctionParameters = false, int OpenToken = -1);
    private readonly record struct Body(int Depth, bool Class, bool Declaration, bool Async, bool Generator = false,
        bool ParametersClosed = false, bool Interface = false);
    private readonly record struct Angle(int Depth, bool Prefix);

    private readonly string _source;
    private readonly bool _isModule;
    private readonly Action<int>? _onToken;
    private readonly CancellationToken _cancellationToken;
    private readonly Action? _checkpoint;
    private readonly List<TypeScriptToken> _tokens = [];
    private readonly List<Group> _groups = [];
    private readonly List<Body> _bodies = [];
    private readonly List<Angle> _angles = [];
    private readonly List<int> _questions = [];
    private int _position;
    private int _nextPoll = 4096;
    private int _assertionDepth = -1;
    private int _asyncParametersDepth = -1;
    private int _asyncArrowDepth = -1;
    private int _caseDepth = -1;
    private int _failedRegexUntil;
    private int _lastClosedBracketStart = -1;
    private int _restrictedStatementTokens;
    private bool _asyncWasDeclaration;
    private bool _canStartExpression = true;
    private bool _statementStart = true;
    private bool _previousWasLabel;
    private bool _previousWasKeyword;
    private bool _allowAwait;
    private bool _allowYield;

    private TypeScriptTokenReader(string source, bool isModule, Action<int>? onToken, CancellationToken cancellationToken, Action? checkpoint)
    {
        _source = source;
        _isModule = _allowAwait = isModule;
        _onToken = onToken;
        _cancellationToken = cancellationToken;
        _checkpoint = checkpoint;
    }

    /// <param name="source">Original source, indexed in UTF-16 code units.</param>
    /// <param name="isModule">Whether the input is an ECMAScript module (no Annex B HTML comments).</param>
    /// <param name="onToken">Called once per token (excluding trivia and EOF), with its UTF-16 start offset.</param>
    /// <param name="cancellationToken">Checked during the scan, including inside trivia and long literals.</param>
    /// <param name="checkpoint">Optional additional budget check, including when no tokens are emitted.</param>
    public static List<TypeScriptToken> Read(string source, bool isModule, Action<int>? onToken = null,
        CancellationToken cancellationToken = default, Action? checkpoint = null) =>
        new TypeScriptTokenReader(source, isModule, onToken, cancellationToken, checkpoint).ReadAll();

    private List<TypeScriptToken> ReadAll()
    {
        Checkpoint();
        while (_position < _source.Length)
        {
            if (Top == GroupKind.Template)
            {
                ReadTemplate();
                continue;
            }

            bool lineBreak = SkipTrivia();
            if (_position == _source.Length) break;
            if (_restrictedStatementTokens > 0)
            {
                if (lineBreak) _canStartExpression = _statementStart = true;
                _restrictedStatementTokens = lineBreak ? 0 : _restrictedStatementTokens - 1;
            }
            int start = _position;
            char ch = At(start);
            var previous = _tokens.Count == 0 ? default : _tokens[^1];
            var before = previous.Text(_source);
            bool beforeKeyword = _previousWasKeyword;
            bool labelBefore = _previousWasLabel;
            _previousWasKeyword = _previousWasLabel = false;

            if (ch is '\'' or '"')
            {
                ReadString(ch);
                EndExpression();
                Emit(TypeScriptTokenKind.String, start);
            }
            else if (IsDigit(ch) || ch == '.' && IsDigit(At(start + 1)))
            {
                ReadNumber();
                EndExpression();
                Emit(TypeScriptTokenKind.Number, start);
            }
            else if (IdentifierWidth(start, first: true) > 0 || ch == '#' && IdentifierWidth(start + 1, first: true) > 0)
            {
                if (ch == '#') Advance();
                ReadIdentifier();
                UpdateWord(_source.AsSpan(start, _position - start), before, beforeKeyword, lineBreak);
                Emit(TypeScriptTokenKind.Identifier, start);
            }
            else if (ch == '`')
            {
                Advance();
                _groups.Add(new(GroupKind.Template));
                Emit(TypeScriptTokenKind.TemplateStart, start);
            }
            else if (ch == '}' && Top == GroupKind.Interpolation)
            {
                Advance();
                Pop();
                Emit(TypeScriptTokenKind.TemplateExpressionEnd, start);
            }
            else if (ch == '/' && _canStartExpression && start >= _failedRegexUntil && TryReadRegex())
            {
                EndExpression();
                Emit(TypeScriptTokenKind.Regex, start);
            }
            else
            {
                Advance(PunctuatorWidth(start));
                UpdatePunctuator(_source.AsSpan(start, _position - start), before, beforeKeyword, labelBefore, lineBreak);
                Emit(TypeScriptTokenKind.Punctuator, start);
            }
        }
        Checkpoint();
        return _tokens;
    }

    private GroupKind? Top => _groups.Count == 0 ? null : _groups[^1].Kind;
    private bool StatementLevel => Top is null or GroupKind.Block or GroupKind.FunctionDeclaration or GroupKind.FunctionExpression;

    private void Emit(TypeScriptTokenKind kind, int start)
    {
        _tokens.Add(new(kind, start, _position)
        {
            EndsStatement = kind == TypeScriptTokenKind.Punctuator && _statementStart && At(start) is ')' or '}',
            IsKeyword = kind == TypeScriptTokenKind.Identifier && _previousWasKeyword
                && _source.AsSpan(start, _position - start) is not ("async" or "abstract" or "declare" or "interface")
        });
        _onToken?.Invoke(start);
    }

    private void Advance(int count = 1)
    {
        _position += count;
        Poll(_position);
    }

    private void Poll(int position)
    {
        if (position < _nextPoll) return;
        _nextPoll = position > int.MaxValue - 4096 ? int.MaxValue : position + 4096;
        Checkpoint();
    }

    private void Checkpoint()
    {
        _cancellationToken.ThrowIfCancellationRequested();
        _checkpoint?.Invoke();
    }

    private char At(int position) => (uint)position < (uint)_source.Length ? _source[position] : '\0';
    private bool Starts(string value) => _source.AsSpan(_position).StartsWith(value, StringComparison.Ordinal);
    private static bool IsLineBreak(char ch) => ch is '\n' or '\r' or '\u2028' or '\u2029';
    private static bool IsDigit(char ch) => ch is >= '0' and <= '9';
    private static int Hex(char ch) => IsDigit(ch) ? ch - '0' : (ch | 32) is >= 'a' and <= 'f' ? (ch | 32) - 'a' + 10 : -1;

    private bool SkipTrivia()
    {
        bool lineBreak = false;
        while (_position < _source.Length)
        {
            char ch = At(_position);
            if (IsLineBreak(ch))
            {
                lineBreak = true;
                Advance();
            }
            else if (ch is ' ' or '\t' or '\v' or '\f' or '\uFEFF' || char.GetUnicodeCategory(ch) == UnicodeCategory.SpaceSeparator)
            {
                Advance();
            }
            else if (ch == '/' && At(_position + 1) == '*')
            {
                Advance(2);
                while (_position < _source.Length)
                {
                    if (At(_position) == '*' && At(_position + 1) == '/')
                    {
                        Advance(2);
                        break;
                    }
                    lineBreak |= IsLineBreak(At(_position));
                    Advance();
                }
            }
            else if (ch == '/' && At(_position + 1) == '/' || _position == 0 && ch == '#' && At(1) == '!'
                || !_isModule && (ch == '<' && Starts("<!--") || ch == '-' && (lineBreak || _tokens.Count == 0) && Starts("-->")))
            {
                do { Advance(); } while (_position < _source.Length && !IsLineBreak(At(_position)));
            }
            else break;
        }
        return lineBreak;
    }

    private void ReadString(char quote)
    {
        Advance();
        while (_position < _source.Length)
        {
            char ch = At(_position);
            // ES2019 permits literal U+2028 and U+2029 in strings; CR and LF need a line continuation.
            if (ch is '\n' or '\r') break;
            Advance();
            if (ch == quote) break;
            if (ch == '\\') ReadEscapedCodeUnit();
        }
    }

    private void ReadEscapedCodeUnit()
    {
        if (_position < _source.Length) Advance(At(_position) == '\r' && At(_position + 1) == '\n' ? 2 : 1);
    }

    private void ReadTemplate()
    {
        int start = _position;
        while (_position < _source.Length)
        {
            char ch = At(_position);
            if (ch == '`' || ch == '$' && At(_position + 1) == '{') break;
            Advance();
            if (ch == '\\') ReadEscapedCodeUnit();
        }
        if (_position != start) Emit(TypeScriptTokenKind.TemplateText, start);
        if (_position == _source.Length) return;
        start = _position;
        _previousWasKeyword = _previousWasLabel = false;
        if (At(_position) == '`')
        {
            Advance();
            Pop();
            EndExpression();
            Emit(TypeScriptTokenKind.TemplateEnd, start);
        }
        else
        {
            Advance(2);
            _groups.Add(new(GroupKind.Interpolation));
            _statementStart = false;
            _canStartExpression = true;
            Emit(TypeScriptTokenKind.TemplateExpressionStart, start);
        }
    }

    private void ReadNumber()
    {
        if (At(_position) == '0')
        {
            int radix = (At(_position + 1) | 32) switch { 'x' => 16, 'b' => 2, 'o' => 8, _ => 0 };
            if (radix != 0)
            {
                Advance(2);
                ReadDigits(radix);
                if (At(_position) == 'n') Advance();
                return;
            }
        }

        ReadDigits(10);
        if (At(_position) == 'n')
        {
            Advance();
            return;
        }
        if (At(_position) == '.')
        {
            Advance();
            ReadDigits(10);
        }
        if (At(_position) is 'e' or 'E')
        {
            Advance();
            if (At(_position) is '+' or '-') Advance();
            ReadDigits(10);
        }
    }

    private void ReadDigits(int radix)
    {
        while (At(_position) == '_' || (uint)Hex(At(_position)) < (uint)radix) Advance();
    }

    private void ReadIdentifier()
    {
        Advance(IdentifierWidth(_position, first: true));
        while (IdentifierWidth(_position, first: false) is int width && width != 0) Advance(width);
    }

    private int IdentifierWidth(int position, bool first)
    {
        char ch = At(position);
        if (ch is '_' or '$' or >= 'a' and <= 'z' or >= 'A' and <= 'Z' || !first && IsDigit(ch)) return 1;
        if (ch == '\\')
        {
            if (At(position + 1) != 'u') return 0;
            int i = position + 2;
            int value = 0;
            if (At(i) == '{')
            {
                int digits = ++i;
                while (Hex(At(i)) is int digit && digit >= 0)
                {
                    value = value * 16 + digit;
                    if (value > 0x10FFFF) return 0;
                    Poll(++i);
                }
                if (i == digits || At(i++) != '}') return 0;
            }
            else
            {
                for (int end = i + 4; i < end; i++)
                {
                    int digit = Hex(At(i));
                    if (digit < 0) return 0;
                    value = value * 16 + digit;
                }
            }
            return Rune.TryCreate(value, out Rune escaped) && IsIdentifierRune(escaped, first) ? i - position : 0;
        }
        if (ch < 0x80) return 0;
        return Rune.TryGetRuneAt(_source, position, out Rune rune) && IsIdentifierRune(rune, first) ? rune.Utf16SequenceLength : 0;
    }

    private static bool IsIdentifierRune(Rune rune, bool first)
    {
        int value = rune.Value;
        if (value is '_' or '$' or 0x1885 or 0x1886 or 0x2118 or 0x212E or 0x309B or 0x309C) return true;
        if (value == 0x2E2F) return false; // Pattern_Syntax, despite its Letter category.
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber) return true;
        return !first && (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation
            || value is 0x00B7 or 0x0387 or >= 0x1369 and <= 0x1371 or 0x19DA or 0x200C or 0x200D or 0x30FB or 0xFF65);
    }

    private bool TryReadRegex()
    {
        bool inClass = false;
        int i = _position + 1;
        while (i < _source.Length)
        {
            Poll(i);
            char ch = At(i);
            if (IsLineBreak(ch)) break;
            i++;
            if (ch == '\\')
            {
                if (IsLineBreak(At(i))) break;
                if (i < _source.Length) i++;
            }
            else if (ch == '[') inClass = true;
            else if (ch == ']') inClass = false;
            else if (ch == '/' && !inClass)
            {
                // Consume the complete flag word; illegal flags are the parser's responsibility.
                while (IdentifierWidth(i, first: false) is int width && width != 0)
                {
                    i += width;
                    Poll(i);
                }
                _position = i;
                return true;
            }
        }
        // A failed speculation cannot become a second unbounded lookahead on the same span.
        _failedRegexUntil = i;
        return false;
    }

    private int PunctuatorWidth(int start)
    {
        char a = At(start), b = At(start + 1), c = At(start + 2), d = At(start + 3);
        return a switch
        {
            '.' when b == '.' && c == '.' => 3,
            '?' when b == '.' && !IsDigit(c) => 2,
            '=' when b == '>' => 2,
            '=' or '!' when b == '=' => c == '=' ? 3 : 2,
            '>' when b == '>' && c == '>' => d == '=' ? 4 : 3,
            '<' or '>' or '&' or '|' or '?' or '*' when a == b => c == '=' ? 3 : 2,
            '+' or '-' when a == b => 2,
            '+' or '-' or '*' or '/' or '%' or '<' or '>' or '&' or '|' or '^' when b == '=' => 2,
            _ => 1,
        };
    }

    private void EndExpression() => _statementStart = _canStartExpression = false;

    private void UpdateWord(ReadOnlySpan<char> word, ReadOnlySpan<char> before, bool beforeKeyword, bool lineBreak)
    {
        bool atStatement = _statementStart || (lineBreak && StatementLevel && !_canStartExpression);
        if (before is "." or "?.")
        {
            EndExpression();
            return;
        }

        if (before is "interface" && beforeKeyword && !lineBreak)
        {
            _bodies.Add(new(_groups.Count, Class: true, Declaration: true, Async: false, Interface: true));
            EndExpression();
            return;
        }

        _previousWasKeyword = true;
        _previousWasLabel = atStatement;
        _statementStart = false;
        switch (word)
        {
            case "function":
            case "class":
                bool async = word is "function" && before is "async" && beforeKeyword && !lineBreak;
                _bodies.Add(new(_groups.Count, word is "class", atStatement || beforeKeyword && before is "export" or "default" or "abstract" or "declare"
                    || async && _asyncWasDeclaration, async));
                _canStartExpression = false;
                break;
            case "async":
                _asyncWasDeclaration = atStatement || beforeKeyword && before is "export" or "default";
                _canStartExpression = false;
                break;
            case "abstract" or "declare" or "interface" when atStatement || beforeKeyword && before is "export" or "default" or "declare":
                _canStartExpression = false;
                break;
            case "await" when _allowAwait || _asyncArrowDepth >= 0:
            case "yield" when _allowYield:
            case "return": case "throw": case "delete": case "void": case "typeof": case "new":
            case "in": case "instanceof": case "extends": case "default":
                _canStartExpression = true;
                break;
            case "break" or "continue" or "debugger" when atStatement:
                _restrictedStatementTokens = word is "debugger" ? 1 : 2;
                _canStartExpression = false;
                break;
            case "of" when Top == GroupKind.For && !_canStartExpression:
                _canStartExpression = true;
                break;
            case "as" or "satisfies" when !_canStartExpression && !lineBreak:
                _assertionDepth = _groups.Count;
                break;
            case "case" when StatementLevel:
                _caseDepth = _groups.Count;
                _canStartExpression = true;
                break;
            case "else": case "do": case "try": case "finally":
                _statementStart = _canStartExpression = true;
                break;
            default:
                _previousWasKeyword = false;
                // These words determine the lexical role of the next paren or brace, not a value position.
                if (word is "if" or "while" or "for" or "with" or "switch" or "catch" or "export") _previousWasKeyword = true;
                _canStartExpression = false;
                break;
        }
        if (before is "async" && beforeKeyword && !lineBreak) _asyncParametersDepth = _groups.Count;
    }

    private void UpdatePunctuator(ReadOnlySpan<char> text, ReadOnlySpan<char> before, bool beforeKeyword, bool labelBefore, bool lineBreak)
    {
        bool expressionBefore = _canStartExpression;
        bool statementBefore = _statementStart;
        _statementStart = false;
        _canStartExpression = true;
        int depth = _groups.Count;
        switch (text)
        {
            case "(":
                var parens = beforeKeyword && before is "if" or "while" or "with" or "switch" or "catch" ? GroupKind.Control
                    : (beforeKeyword && before is "for" || before is "await" && _tokens.Count > 1 && _tokens[^2].Is(_source, "for")) ? GroupKind.For : GroupKind.Parens;
                bool functionParameters = parens == GroupKind.Parens && _bodies.Count > 0
                    && _bodies[^1] is { Class: false, ParametersClosed: false } pending && pending.Depth == depth;
                if (!functionParameters && Top is GroupKind.Object or GroupKind.ClassDeclaration or GroupKind.ClassExpression
                    && TryGetMethod(before, depth, out Body method))
                {
                    _bodies.Add(method);
                    functionParameters = true;
                    parens = GroupKind.Parens;
                }
                _groups.Add(new(parens, AsyncParameters: !lineBreak && (beforeKeyword && before is "async"
                    || _asyncParametersDepth == depth && before is ">" or ">>" or ">>>"), FunctionParameters: functionParameters));
                break;
            case ")":
                var top = Top;
                if (top is GroupKind.Parens or GroupKind.Control or GroupKind.For)
                {
                    var group = Pop();
                    if (group.AsyncParameters) _asyncParametersDepth = _groups.Count;
                    if (group.FunctionParameters && _bodies.Count > 0 && _bodies[^1].Depth == _groups.Count)
                        _bodies[^1] = _bodies[^1] with { ParametersClosed = true };
                }
                _canStartExpression = _statementStart = top is GroupKind.Control or GroupKind.For;
                break;
            case "[": _groups.Add(new(GroupKind.Bracket, OpenToken: _tokens.Count)); break;
            case "]":
                _lastClosedBracketStart = Top == GroupKind.Bracket ? Pop().OpenToken : -1;
                EndExpression();
                break;
            case "{":
                if (_bodies.Count > 0 && _bodies[^1] is var body && body.Depth == depth
                    && (_angles.Count == 0 || _angles[^1].Depth != depth)
                    && (body.Class || body.ParametersClosed && before is not (":" or "=>" or "|" or "&" or "?")))
                {
                    _bodies.RemoveAt(_bodies.Count - 1);
                    var kind = body.Interface ? GroupKind.TypeDeclaration
                        : body.Class ? (body.Declaration ? GroupKind.ClassDeclaration : GroupKind.ClassExpression)
                        : body.Declaration ? GroupKind.FunctionDeclaration : GroupKind.FunctionExpression;
                    _groups.Add(new(kind, _allowAwait, _allowYield));
                    if (!body.Class) { _allowAwait = body.Async; _allowYield = body.Generator; }
                    _statementStart = !body.Class;
                }
                else if (before is "=>")
                {
                    _groups.Add(new(GroupKind.FunctionExpression, _allowAwait, _allowYield));
                    _allowAwait = _asyncArrowDepth == depth;
                    _allowYield = false;
                    _asyncArrowDepth = -1;
                    _statementStart = true;
                }
                else
                {
                    _statementStart = statementBefore || beforeKeyword && (before is "catch" || before is "return" && lineBreak)
                        || before is ")" || lineBreak && StatementLevel && !expressionBefore;
                    _groups.Add(new(_statementStart ? GroupKind.Block : GroupKind.Object));
                }
                break;
            case "}":
                if (Top is GroupKind.Block or GroupKind.Object or GroupKind.ClassDeclaration or GroupKind.ClassExpression
                    or GroupKind.FunctionDeclaration or GroupKind.FunctionExpression or GroupKind.TypeDeclaration)
                {
                    var group = Pop();
                    if (group.Kind is GroupKind.ClassDeclaration or GroupKind.ClassExpression or GroupKind.FunctionDeclaration or GroupKind.FunctionExpression)
                    {
                        _allowAwait = group.OldAwait;
                        _allowYield = group.OldYield;
                    }
                    if (group.Kind is GroupKind.Object or GroupKind.ClassExpression or GroupKind.FunctionExpression) EndExpression();
                    else _statementStart = true;
                }
                break;
            case ".": case "?.":
                _canStartExpression = false;
                break;
            case "!": case "++": case "--":
                // Same-line ! can be a TS non-null assertion, just as ++/-- can be postfix in JS.
                _canStartExpression = expressionBefore || lineBreak;
                break;
            case "<": case "<<":
                bool asyncGeneric = beforeKeyword && before is "async" && !lineBreak;
                if (asyncGeneric) _asyncParametersDepth = depth;
                if (expressionBefore || asyncGeneric || _assertionDepth == depth || _angles.Count != 0 && _angles[^1].Depth <= depth
                    || _bodies.Count != 0 && _bodies[^1].Depth == depth)
                {
                    _angles.Add(new(depth, expressionBefore));
                    if (text.Length == 2) _angles.Add(new(depth, false));
                }
                break;
            case ">": case ">>": case ">>>":
                int count = text.Length;
                while (count-- > 0 && _angles.Count > 0 && _angles[^1].Depth == depth)
                {
                    _canStartExpression = _angles[^1].Prefix || count > 0;
                    _angles.RemoveAt(_angles.Count - 1);
                }
                break;
            case "?":
                _questions.Add(depth);
                break;
            case ":":
                if (_questions.Count > 0 && _questions[^1] == depth) _questions.RemoveAt(_questions.Count - 1);
                else
                {
                    _statementStart = labelBefore || _caseDepth == depth;
                    if (_caseDepth == depth) _caseDepth = -1;
                }
                break;
            case "=>":
                _asyncArrowDepth = _asyncParametersDepth == depth ? depth : -1;
                _asyncParametersDepth = -1;
                break;
            case "*":
                if (beforeKeyword && before is "function" && _bodies.Count > 0) _bodies[^1] = _bodies[^1] with { Generator = true };
                break;
            case ";": case ",": case "=":
                if (text is ";")
                {
                    _statementStart = StatementLevel;
                    while (_angles.Count > 0 && _angles[^1].Depth >= depth) _angles.RemoveAt(_angles.Count - 1);
                    while (_bodies.Count > 0 && _bodies[^1].Depth >= depth) _bodies.RemoveAt(_bodies.Count - 1);
                    while (_questions.Count > 0 && _questions[^1] >= depth) _questions.RemoveAt(_questions.Count - 1);
                    _restrictedStatementTokens = 0;
                }
                if (_asyncParametersDepth >= depth && (_angles.Count == 0 || _angles[^1].Depth < depth)) _asyncParametersDepth = -1;
                if (_asyncArrowDepth >= depth) _asyncArrowDepth = -1;
                if (_assertionDepth >= depth) _assertionDepth = -1;
                break;
            case "/": case "/=": case "+": case "-": case "%": case "==": case "===": case "!=": case "!==":
            case "&&": case "||": case "??":
                if (_assertionDepth >= depth) _assertionDepth = -1;
                break;
        }
    }

    private bool TryGetMethod(ReadOnlySpan<char> previous, int depth, out Body body)
    {
        body = default;
        int name = previous is "]" ? _lastClosedBracketStart : _tokens.Count - 1;
        if (name < 0 || _tokens[name].Kind is not (TypeScriptTokenKind.Identifier or TypeScriptTokenKind.String or TypeScriptTokenKind.Number)
            && previous is not "]") return false;
        int start = name - 1;
        bool generator = start >= 0 && _tokens[start].Is(_source, "*");
        if (generator) start--;
        bool async = start >= 0 && _tokens[start].Is(_source, "async");
        if (async || start >= 0 && _tokens[start].Text(_source) is "get" or "set" or "accessor") start--;
        if (start >= 0 && _tokens[start].Is(_source, "static")) start--;
        if (start >= 0 && _tokens[start].Text(_source) is not ("{" or "}" or ";" or ",")) return false;
        body = new(depth, Class: false, Declaration: false, async, generator);
        return true;
    }

    private Group Pop()
    {
        var group = _groups[^1];
        _groups.RemoveAt(_groups.Count - 1);
        int depth = _groups.Count;
        while (_angles.Count > 0 && _angles[^1].Depth > depth) _angles.RemoveAt(_angles.Count - 1);
        while (_bodies.Count > 0 && _bodies[^1].Depth > depth) _bodies.RemoveAt(_bodies.Count - 1);
        while (_questions.Count > 0 && _questions[^1] > depth) _questions.RemoveAt(_questions.Count - 1);
        if (_assertionDepth > depth) _assertionDepth = -1;
        if (_asyncParametersDepth > depth) _asyncParametersDepth = -1;
        if (_asyncArrowDepth > depth) _asyncArrowDepth = -1;
        if (_caseDepth > depth) _caseDepth = -1;
        return group;
    }
}
