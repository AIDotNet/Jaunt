using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Jaunt.Compiler;

internal sealed class TypeScriptEraseException(string code, string message, int offset) : Exception(message)
{
    internal string Code { get; } = code;
    internal int Offset { get; } = offset;
}

/// <summary>
/// Recognizes a subset of erasable TypeScript, not a second JavaScript parser. Delimiter pairs let us
/// inspect bindings and signatures without interpreting their JS expressions. Lookahead is read-only:
/// in ambiguous positions (notably angle brackets and arrow heads) don't edit until the shape is confirmed.
/// Acornima validates the remaining program and stays responsible for its semantics.
/// </summary>
internal sealed class TypeScriptEraser
{
    private readonly string _source;
    private readonly bool _module;
    private readonly Action<int> _checkpoint;
    private readonly int _maxDepth, _maxNodes;
    private readonly List<TypeScriptToken> _tokens;
    private readonly int[] _pair, _parent;
    private readonly bool[] _lineBefore;
    private readonly Dictionary<int, int> _skip = new();
    private readonly HashSet<int> _parameters = new();
    private char[]? _output;
    private Dictionary<int, int>? _functionStarts, _expressionEnds;
    private List<(int Start, int End)>? _shiftedStrings;
    private long _nodes;
    private uint _work;

    private TypeScriptEraser(string source, bool module, Action<int> checkpoint, int maxDepth, int maxNodes)
    {
        _source = source;
        _module = module;
        _checkpoint = checkpoint;
        _maxDepth = maxDepth;
        _maxNodes = maxNodes;
        // Delimiters, separators and speculative lookahead are not AST nodes. Allow them headroom but
        // bound the token buffer even for an input that consists almost entirely of punctuation.
        long maxTokens = Math.Max(1024L, 16L * maxNodes);
        long tokens = 0;
        _tokens = TypeScriptTokenReader.Read(source, module, offset =>
        {
            if (++tokens > maxTokens) throw BudgetError("TooManyNodes", $"Source exceeds the node budget of {maxNodes}.", offset);
        }, checkpoint: () => checkpoint(0));
        _pair = new int[_tokens.Count];
        _parent = new int[_tokens.Count];
        _lineBefore = new bool[_tokens.Count];
        Array.Fill(_pair, -1);
        int parent = -1, depth = 0;
        for (int i = 0; i < _tokens.Count; i++)
        {
            Work(i);
            _lineBefore[i] = HasLineBreak(End(i - 1), Start(i));
            if (parent >= 0 && Matches(parent, i))
            {
                _pair[parent] = i;
                _pair[i] = parent;
                parent = _parent[parent];
                depth--;
                _parent[i] = parent;
            }
            else
            {
                _parent[i] = parent;
                if (Opens(i))
                {
                    if (++depth > maxDepth) throw DepthError(i);
                    parent = i;
                }
            }
        }
    }

    internal static string Erase(string source, bool module, Action<int> checkpoint, int maxDepth, int maxNodes,
        out Dictionary<int, int>? functionStarts, out Dictionary<int, int>? expressionEnds,
        out List<(int Start, int End)>? shiftedStrings)
    {
        checkpoint(0);
        var eraser = new TypeScriptEraser(source, module, checkpoint, maxDepth, maxNodes);
        eraser.Run();
        checkpoint(source.Length);
        functionStarts = eraser._functionStarts;
        expressionEnds = eraser._expressionEnds;
        shiftedStrings = eraser._shiftedStrings;
        return eraser._output is { } output ? new string(output) : source;
    }

    private int Count => _tokens.Count;
    private int Start(int i) => i < Count ? _tokens[i].Start : _source.Length;
    private int End(int i) => i < 0 ? 0 : i < Count ? _tokens[i].End : _source.Length;
    private bool At(int i, string text) => (Kind(i, TypeScriptTokenKind.Identifier) || Kind(i, TypeScriptTokenKind.Punctuator))
        && _tokens[i].Is(_source, text);
    private bool Kind(int i, TypeScriptTokenKind kind) => (uint)i < (uint)Count && _tokens[i].Kind == kind;
    private bool Name(int i) => Kind(i, TypeScriptTokenKind.Identifier);
    private bool String(int i) => Kind(i, TypeScriptTokenKind.String);
    private bool LineBefore(int i) => i < Count && _lineBefore[i];
    private static bool IsLineBreak(char c) => c is '\r' or '\n' or '\u2028' or '\u2029';

    private bool HasLineBreak(int begin, int end)
    {
        for (int p = begin; p < end; p++)
        {
            if ((p & 4095) == 0) _checkpoint(p);
            if (IsLineBreak(_source[p])) return true;
        }
        return false;
    }

    private bool Opens(int i) => At(i, "(") || At(i, "[") || At(i, "{")
        || Kind(i, TypeScriptTokenKind.TemplateStart) || Kind(i, TypeScriptTokenKind.TemplateExpressionStart);

    private bool Matches(int open, int close) => At(open, "(") ? At(close, ")")
        : At(open, "[") ? At(close, "]")
        : At(open, "{") ? At(close, "}") && !Kind(close, TypeScriptTokenKind.TemplateExpressionEnd)
        : Kind(open, TypeScriptTokenKind.TemplateStart) ? Kind(close, TypeScriptTokenKind.TemplateEnd)
        : Kind(close, TypeScriptTokenKind.TemplateExpressionEnd);

    private int PastGroup(int i) => _pair[i] > i ? _pair[i] + 1 : i + 1;

    private void Work(int i)
    {
        if ((++_work & 255) == 0) _checkpoint(Start(i));
    }

    private static TypeScriptEraseException BudgetError(string code, string text, int offset) => new(code, text, offset);
    private TypeScriptEraseException DepthError(int i) => BudgetError("NestingTooDeep", "Source nesting is too deep to compile safely.", Start(i));
    private TypeScriptEraseException UnsupportedType(int i) => BudgetError("SyntaxError", "Unsupported TypeScript type syntax.", i < Count ? Start(i) : _source.Length);

    private void Account(int nodes, int i)
    {
        Work(i);
        if ((_nodes += nodes) > _maxNodes)
            throw BudgetError("TooManyNodes", $"Source exceeds the node budget of {_maxNodes}.", Start(i));
    }

    private void Blank(int begin, int end, bool keepLines = true, char first = ' ')
    {
        var output = _output ??= _source.ToCharArray();
        for (int p = begin; p < end; p++)
        {
            if ((p & 4095) == 0) _checkpoint(p);
            if (!keepLines || !IsLineBreak(_source[p])) output[p] = ' ';
        }
        if (begin < end && first != ' ') output[begin] = first;
    }

    // `Greater` alone may peel one closing angle from a compound JS token. All other matching
    // uses complete tokens (or the remaining suffix after such a peel); JS shifts stay untouched.
    private struct Cursor(int index)
    {
        internal int Index = index;
        internal int Part;
        internal int Nodes;
    }

    private int Position(Cursor c) => c.Part == 0 ? End(c.Index - 1) : Start(c.Index) + c.Part;
    private int NextToken(Cursor c) => c.Index + (c.Part == 0 ? 0 : 1);
    private bool At(Cursor c, string text) => (Kind(c.Index, TypeScriptTokenKind.Identifier) || Kind(c.Index, TypeScriptTokenKind.Punctuator))
        && _tokens[c.Index].Text(_source)[c.Part..].SequenceEqual(text);

    private bool Eat(ref Cursor c, string text)
    {
        if (!At(c, text)) return false;
        Next(ref c);
        return true;
    }

    private static void Next(ref Cursor c)
    {
        c.Index++;
        c.Part = 0;
    }

    private bool Greater(ref Cursor c)
    {
        if (c.Index >= Count || _source[Start(c.Index) + c.Part] != '>') return false;
        if (Start(c.Index) + ++c.Part == End(c.Index)) Next(ref c);
        return true;
    }

    private bool EatName(ref Cursor c)
    {
        if (c.Part != 0 || !Name(c.Index)) return false;
        Next(ref c);
        return true;
    }

    private bool Type(ref Cursor c, int depth, bool assertion = false)
    {
        Work(c.Index);
        if (depth > _maxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw DepthError(c.Index);
        bool leading = At(c, "|") || At(c, "&");
        if (leading) Next(ref c);
        int atom = c.Index;
        if (!TypeAtom(ref c, depth, assertion))
        {
            if (assertion && leading) throw UnsupportedType(atom);
            return false;
        }
        while (At(c, "|") || At(c, "&"))
        {
            var tail = c;
            Next(ref tail);
            atom = tail.Index;
            if (!TypeAtom(ref tail, depth, assertion))
            {
                // In an assertion `|`/`&` cannot fall back to JavaScript operators: leaving
                // the RHS would turn unsupported type syntax into executable code.
                if (assertion) throw UnsupportedType(atom);
                return false;
            }
            c = tail;
            Work(c.Index);
        }
        return true;
    }

    private bool TypeAtom(ref Cursor c, int depth, bool assertion)
    {
        Work(c.Index);
        if (c.Index >= Count || c.Part != 0) return false;
        c.Nodes++;
        if (At(c, "keyof") || At(c, "readonly") || At(c, "typeof"))
        {
            Next(ref c);
            int operand = c.Index;
            // Prefix chains are a recursion source independently of delimiter nesting.
            if (depth >= _maxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw DepthError(c.Index);
            if (!TypeAtom(ref c, depth + 1, assertion))
            {
                if (assertion) throw UnsupportedType(operand);
                return false;
            }
        }
        else if (Eat(ref c, "-"))
        {
            if (!Kind(c.Index, TypeScriptTokenKind.Number)) return false;
            Next(ref c);
        }
        else if (String(c.Index) || Kind(c.Index, TypeScriptTokenKind.Number)) Next(ref c);
        else if (Eat(ref c, "("))
        {
            var signature = c;
            if (TypeSignature(ref signature, depth + 1) && Eat(ref signature, "=>"))
            {
                if (!Type(ref signature, depth + 1)) return false;
                c = signature;
            }
            else if (!Type(ref c, depth + 1) || !Eat(ref c, ")")) return false;
        }
        else if (Eat(ref c, "["))
        {
            while (!Eat(ref c, "]"))
            {
                Work(c.Index);
                Eat(ref c, "...");
                int start = c.Index;
                if (Name(start) && (At(start + 1, ":") || At(start + 1, "?") && At(start + 2, ":")))
                {
                    c.Index += At(start + 1, "?") ? 3 : 2;
                }
                if (!Type(ref c, depth + 1)) return false;
                Eat(ref c, "?");
                if (!Eat(ref c, ","))
                {
                    if (!Eat(ref c, "]")) return false;
                    break;
                }
            }
        }
        else if (Eat(ref c, "{"))
        {
            if (!TypeMembers(ref c, depth + 1)) return false;
        }
        else if (Kind(c.Index, TypeScriptTokenKind.TemplateStart))
        {
            if (!TemplateType(ref c, depth)) return false;
        }
        else if (At(c, "unique"))
        {
            var unique = c;
            Next(ref unique);
            if (!EatName(ref unique) || !_tokens[unique.Index - 1].Is(_source, "symbol")) return false;
            c = unique;
        }
        else if (At(c, "import") || At(c, "new") || At(c, "infer")
            || At(c, "abstract") && At(c.Index + 1, "new"))
        {
            return false;
        }
        else
        {
            int name = c.Index;
            if (!EatName(ref c)) return false;
            bool qualified = false;
            while (Eat(ref c, "."))
            {
                Work(c.Index);
                c.Nodes++;
                if (!EatName(ref c)) return false;
                qualified = true;
            }
            bool primitive = !qualified && IsPrimitiveTypeName(_tokens[name].Text(_source));
            if (!primitive && At(c, "<") && !(assertion && LineBefore(c.Index)))
            {
                var args = c;
                if (!TypeArguments(ref args, depth + 1))
                {
                    if (assertion) throw UnsupportedType(c.Index);
                    return false;
                }
                c = args;
            }
        }
        while (At(c, "[") && !LineBefore(c.Index))
        {
            Work(c.Index);
            var index = c;
            Next(ref index);
            if (!Eat(ref index, "]") && (!Type(ref index, depth + 1) || !Eat(ref index, "]")))
            {
                if (assertion) throw UnsupportedType(c.Index);
                break;
            }
            index.Nodes++;
            c = index;
        }
        return true;
    }

    private bool TemplateType(ref Cursor c, int depth)
    {
        int start = c.Index;
        if (start >= Count || !Kind(start, TypeScriptTokenKind.TemplateStart)) return false;
        int end = _pair[start];
        if (end <= start || !Kind(end, TypeScriptTokenKind.TemplateEnd)) return false;
        int nodes = 0;
        int p = start + 1;
        while (p < end)
        {
            Work(p);
            if (Kind(p, TypeScriptTokenKind.TemplateExpressionStart))
            {
                int close = _pair[p];
                if (close <= p || close >= end) return false;
                var inner = new Cursor(p + 1);
                if (!Type(ref inner, depth + 1) || inner.Part != 0 || inner.Index != close) return false;
                nodes += inner.Nodes;
                p = close + 1;
            }
            else if (Kind(p, TypeScriptTokenKind.TemplateText))
            {
                p++;
            }
            else
            {
                return false;
            }
        }
        if (p != end) return false;
        c.Index = end + 1;
        c.Part = 0;
        c.Nodes += nodes;
        return true;
    }

    private static bool IsPrimitiveTypeName(ReadOnlySpan<char> name) => name is "any" or "unknown" or "never" or "void"
        or "null" or "undefined" or "boolean" or "number" or "string" or "bigint" or "symbol" or "object"
        or "this" or "true" or "false";

    // Starts just inside `(`, consumes `)`; these are type signatures, not executable parameter lists.
    private bool TypeSignature(ref Cursor c, int depth)
    {
        while (!Eat(ref c, ")"))
        {
            Eat(ref c, "...");
            if (!EatName(ref c)) return false;
            Eat(ref c, "?");
            if (!Eat(ref c, ":") || !Type(ref c, depth)) return false;
            if (!Eat(ref c, ",")) return Eat(ref c, ")");
        }
        return true;
    }

    private bool TypeMembers(ref Cursor c, int depth)
    {
        while (!Eat(ref c, "}"))
        {
            Work(c.Index);
            c.Nodes++;
            if (At(c, "readonly") && !At(c.Index + 1, ":") && !At(c.Index + 1, "?")) Next(ref c);
            if (Eat(ref c, "["))
            {
                if (!EatName(ref c) || !Eat(ref c, ":") || !Type(ref c, depth) || !Eat(ref c, "]")) return false;
            }
            else if (!At(c, "(") && !At(c, "<"))
            {
                if (String(c.Index) || Kind(c.Index, TypeScriptTokenKind.Number)) Next(ref c);
                else if (!EatName(ref c)) return false;
                Eat(ref c, "?");
            }
            if (At(c, "<") && (!TypeParameters(ref c, depth) || !At(c, "("))) return false;
            if (Eat(ref c, "(") && !TypeSignature(ref c, depth)) return false;
            if (!Eat(ref c, ":") || !Type(ref c, depth)) return false;
            if (!Eat(ref c, ";") && !Eat(ref c, ",") && !At(c, "}") && !LineBefore(c.Index)) return false;
        }
        return true;
    }

    private bool TypeArguments(ref Cursor c, int depth)
    {
        if (!Eat(ref c, "<") || !Type(ref c, depth)) return false;
        while (Eat(ref c, ","))
        {
            if (Greater(ref c)) return true;
            if (!Type(ref c, depth)) return false;
        }
        return Greater(ref c);
    }

    private bool TypeParameters(ref Cursor c, int depth = 1)
    {
        if (!Eat(ref c, "<")) return false;
        do
        {
            Work(c.Index);
            if (!EatName(ref c)) return false;
            c.Nodes++;
            if (Eat(ref c, "extends") && !Type(ref c, depth)) return false;
            if (Eat(ref c, "=") && !Type(ref c, depth)) return false;
            if (Greater(ref c)) return true;
            if (!Eat(ref c, ",")) return false;
            if (Greater(ref c)) return true;
        } while (true);
    }

    private bool CanEndExpression(int i)
    {
        if ((uint)i >= (uint)Count || _tokens[i].EndsStatement) return false;
        if (Name(i)) return !_tokens[i].IsKeyword || _tokens[i].Text(_source) is "async" or "as" or "satisfies";
        return String(i) || Kind(i, TypeScriptTokenKind.Number) || Kind(i, TypeScriptTokenKind.Regex)
            || Kind(i, TypeScriptTokenKind.TemplateEnd) || At(i, ")") || At(i, "]") || At(i, "}")
            || At(i, "++") || At(i, "--");
    }

    private bool MemberAccess(int i) => At(i - 1, ".") || At(i - 1, "?.");
    private bool StatementList(int parent) => parent < 0 || At(parent, "{");

    private bool DeclarationStart(int i, int prev) => StatementList(_parent[i]) &&
        (prev == _parent[i] || At(prev, ";") || At(prev, "}") && _tokens[prev].EndsStatement
            || LineBefore(i) && (CanEndExpression(prev) || At(prev, "break") || At(prev, "continue") || At(prev, "return") || At(prev, "debugger")));

    private void EraseDeclaration(int i, int end, int prev, int nodes)
    {
        Account(nodes + 1, i);
        // Keep existing directive prologues. Only add a separator when it can terminate a
        // preceding statement; without it `f()\ntype T = U\n(g)()` becomes one expression.
        char separator = prev != _parent[i] && !At(prev, ";") ? ';' : ' ';
        Blank(Start(i), End(end - 1), first: separator);
    }

    private bool TypeDeclaration(int i, out int end, out int nodes)
    {
        end = i;
        nodes = 0;
        if (!(At(i, "type") || At(i, "interface")) || !Name(i + 1) || LineBefore(i + 1)) return false;
        var c = new Cursor(i + 2);
        if (At(c, "<") && !TypeParameters(ref c)) return false;
        if (At(i, "interface"))
        {
            if (Eat(ref c, "extends"))
            {
                do { if (!TypeAtom(ref c, 1, false)) return false; } while (Eat(ref c, ","));
            }
            if (!Eat(ref c, "{") || !TypeMembers(ref c, 1)) return false;
        }
        else if (!Eat(ref c, "=") || !Type(ref c, 1)
            || !(c.Index == Count || At(c, ";") || At(c, "}") || c.Part == 0 && LineBefore(c.Index))) return false;
        Eat(ref c, ";");
        end = c.Index;
        nodes = c.Nodes;
        return true;
    }

    private bool Binding(ref int i)
    {
        if (Name(i) && !At(i, "this")) { i++; return true; }
        if ((At(i, "{") || At(i, "[")) && _pair[i] > i) { i = _pair[i] + 1; return true; }
        return false;
    }

    private readonly record struct Edit(int StartToken, Cursor End, bool KeepLines = true, int BlankFrom = -1);

    private void Apply(Edit edit)
    {
        Account(edit.End.Nodes, edit.StartToken);
        Blank(edit.BlankFrom >= 0 ? edit.BlankFrom : Start(edit.StartToken), Position(edit.End), edit.KeepLines);
        _skip[edit.StartToken] = NextToken(edit.End);
    }

    private bool VariableBinding(int i)
    {
        if (!Binding(ref i)) return false;
        if (!At(i, ":")) return true;
        var c = new Cursor(i + 1);
        if (!Type(ref c, 1) || !(At(c, "=") || At(c, ",") || At(c, ";") || At(c, ")")
            || At(c, "in") || At(c, "of") || At(c, "}") || c.Index == Count || c.Part == 0 && LineBefore(c.Index))) return false;
        Apply(new Edit(i, c, KeepLines: false));
        return true;
    }

    private bool FunctionHead(int before)
    {
        if (At(before, "function")) return !MemberAccess(before);
        if (Name(before)) before--;
        if (At(before, "*")) before--;
        return At(before, "function") && !MemberAccess(before);
    }

    private bool MethodHead(int before, int parent)
    {
        if (!At(parent, "{") || before <= parent || MemberAccess(before)) return false;
        if (At(before, "]") && _pair[before] > parent) before = _pair[before];
        else if (!Name(before) && !String(before) && !Kind(before, TypeScriptTokenKind.Number)) return false;
        if (At(before - 1, "#")) before--;
        while (At(before - 1, "static") || At(before - 1, "get") || At(before - 1, "set") || At(before - 1, "async") || At(before - 1, "*")) before--;
        return before - 1 == parent || At(before - 1, ",") || At(before - 1, "}") || At(before - 1, ";") || LineBefore(before);
    }

    private bool Parameters(int open, int close, bool arrow, List<Edit> edits)
    {
        int first = open + 1;
        // A TS pseudo-parameter `this: T` describes the receiver, not a positional argument.
        if (!arrow && At(first, "this") && At(first + 1, ":"))
        {
            var receiver = new Cursor(first + 2);
            if (!Type(ref receiver, 1) || receiver.Part != 0 || !(Eat(ref receiver, ",") || receiver.Index == close)) return false;
            edits.Add(new Edit(first, receiver, KeepLines: false));
            first = receiver.Index;
        }
        for (int i = first; i < close;)
        {
            Work(i);
            bool rest = At(i, "...");
            if (rest) i++;
            if (!Binding(ref i)) return false;
            int begin = i;
            bool optional = At(i, "?");
            if (optional)
            {
                if (rest) return false;
                i++;
            }
            if (At(i, ":"))
            {
                var c = new Cursor(i + 1);
                if (!Type(ref c, 1)) return false;
                edits.Add(new Edit(begin, c, KeepLines: false));
                i = c.Index;
                if (c.Part != 0 && !At(c, "=")) return false;
                if (c.Part != 0)
                {
                    if (rest || optional) return false;
                    i = SkipInitializer(i + 1, close);
                }
            }
            else if (optional) edits.Add(new Edit(begin, new Cursor(i) { Nodes = 1 }, KeepLines: false));
            if (At(i, "="))
            {
                if (rest || optional) return false;
                i = SkipInitializer(i + 1, close);
            }
            if (i == close) return true;
            if (rest || !At(i, ",")) return false;
            i++;
        }
        return true;
    }

    private int SkipInitializer(int i, int close)
    {
        while (i < close && !At(i, ","))
        {
            Work(i);
            if (At(i, "<"))
            {
                bool prefix = !CanEndExpression(i - 1);
                if (prefix)
                {
                    var parameters = new Cursor(i);
                    if (TypeParameters(ref parameters, 1) && parameters.Part == 0
                        && parameters.Index < close && At(parameters, "("))
                    {
                        i = parameters.Index;
                        continue;
                    }
                    var angleAssertion = new Cursor(i + 1);
                    if (Type(ref angleAssertion, 1) && Greater(ref angleAssertion) && angleAssertion.Part == 0
                        && angleAssertion.Index < close && ExpressionStart(angleAssertion.Index))
                    {
                        i = angleAssertion.Index;
                        continue;
                    }
                }
                else
                {
                    var args = new Cursor(i);
                    if (TypeArguments(ref args, 1) && args.Part == 0
                        && args.Index < close && At(args, "("))
                    {
                        i = args.Index;
                        continue;
                    }
                }
            }
            else if ((At(i, "as") || At(i, "satisfies")) && CanEndExpression(i - 1) && !LineBefore(i))
            {
                var type = new Cursor(i + 1);
                if (Type(ref type, 1, assertion: true) && type.Part == 0 && type.Index <= close)
                {
                    i = type.Index;
                    continue;
                }
            }
            else if (At(i, "(") && _pair[i] > i)
            {
                // A nested arrow/function can have a return type with generic commas before
                // its `=>` or body. Those commas do not separate outer parameters.
                int after = _pair[i] + 1;
                if (At(after, ":"))
                {
                    var returnType = new Cursor(after + 1);
                    if (Type(ref returnType, 1) && returnType.Part == 0 && returnType.Index < close
                        && (At(returnType, "=>") || At(returnType, "{")))
                    {
                        i = returnType.Index;
                        continue;
                    }
                }
            }
            i = PastGroup(i);
        }
        return i;
    }

    private bool Signature(int open, int before, bool inConditional, bool requireArrow = false)
    {
        if (!At(open, "(") || _pair[open] <= open) return false;
        if (_parameters.Contains(open)) return true;
        int close = _pair[open], after = close + 1;
        bool function = !requireArrow && FunctionHead(before);
        if (_tokens[close].EndsStatement && !function) return false;
        var type = new Cursor(after);
        bool annotated = Eat(ref type, ":");
        if (annotated && !Type(ref type, 1)) return false;
        bool arrow = At(type, "=>") && type.Part == 0 && !LineBefore(type.Index);
        bool method = !requireArrow && !function && At(type, "{") && MethodHead(before, _parent[open]);
        if (!(arrow || !requireArrow && At(type, "{") && (function || method))) return false;
        var edits = new List<Edit>();
        if (!Parameters(open, close, arrow, edits)) return false;
        // `cond ? (x) : y => y` already has a JS interpretation; leave its colon alone.
        if (arrow && annotated && inConditional && !requireArrow && edits.Count == 0) return false;
        foreach (var edit in edits) Apply(edit);
        if (annotated) Apply(new Edit(after, type, KeepLines: false, BlankFrom: End(close)));
        _parameters.Add(open);
        return true;
    }

    private bool Angle(int i, int prev, out int next, out bool prefix)
    {
        next = i;
        prefix = false;
        bool async = At(prev, "async") && !MemberAccess(prev) && !LineBefore(i);
        bool declaration = FunctionHead(prev) || MethodHead(prev, _parent[i]);
        if (declaration || async || !CanEndExpression(prev))
        {
            var parameters = new Cursor(i);
            if (TypeParameters(ref parameters) && parameters.Part == 0 && At(parameters, "(")
                && Signature(parameters.Index, prev, false, requireArrow: !declaration))
            {
                Account(parameters.Nodes, i);
                Blank(Start(i), Start(parameters.Index), keepLines: false);
                if (!async && !FunctionHead(prev))
                    (_functionStarts ??= new())[Start(parameters.Index)] = Start(i);
                next = parameters.Index;
                return true;
            }
        }
        Cursor c;
        if (CanEndExpression(prev) || At(prev, "?."))
        {
            c = new Cursor(i);
            if (!TypeArguments(ref c, 1) || c.Part != 0 || !At(c, "(")) return false;
        }
        else
        {
            // Unlike a type-argument list, an angle assertion contains exactly one type.
            c = new Cursor(i + 1);
            if (At(prev, ".") || !Type(ref c, 1) || !Greater(ref c) || c.Part != 0 || !ExpressionStart(c.Index)) return false;
            prefix = true;
        }
        Account(c.Nodes, i);
        Blank(Start(i), prefix ? Start(c.Index) : Position(c), keepLines: false);
        next = c.Index;
        return true;
    }

    private bool ExpressionStart(int i) => Name(i) || String(i) || Kind(i, TypeScriptTokenKind.Number)
        || Kind(i, TypeScriptTokenKind.Regex) || Kind(i, TypeScriptTokenKind.TemplateStart)
        || At(i, "(") || At(i, "[") || At(i, "{") || At(i, "+") || At(i, "-") || At(i, "!") || At(i, "~") || At(i, "<");

    private void RecordExpressionEnd(int previous, int end) => (_expressionEnds ??= new())[End(previous)] = end;

    private void PreserveNonDirective(int literal, int assertion)
    {
        if (!String(literal) || !DeclarationStart(literal, literal - 1)) return;
        int start = Start(literal), end = Start(assertion);
        var ranges = _shiftedStrings ??= new();
        if (ranges.Count != 0 && ranges[^1].Start == start) return;
        // A type assertion is not a directive. Move one erased character to before the
        // literal, so e.g. `'use strict'!` becomes `;'use strict'` without growing the source.
        // Rotate only the literal and intervening trivia; the source map restores these offsets.
        var output = _output!;
        Array.Copy(output, start, output, start + 1, end - start);
        output[start] = ';';
        ranges.Add((start, end));
    }

    private bool Assertion(int i, int previous, out int next)
    {
        var c = new Cursor(i + 1);
        if (At(i, "as") && Eat(ref c, "const")) c.Nodes++;
        else
        {
            int first = c.Index;
            if (!Type(ref c, 1, assertion: true))
            {
                if (IsUnsupportedTypeStart(first)) throw UnsupportedType(first);
                next = i;
                return false;
            }
            if (At(c, "extends")) throw UnsupportedType(c.Index);
        }
        if (!ValidAssertionContinuation(c, out int bad)) throw UnsupportedType(bad);
        Apply(new Edit(i, c, KeepLines: false));
        PreserveNonDirective(previous, i);
        int end = Position(c);
        // `as`/`satisfies` sit outside the left-hand-side grammar. On the next line a
        // call, subscript, or template can start a new statement rather than attach to
        // the asserted value. After erasure the line break alone would no longer suffice.
        if (c.Part == 0 && LineBefore(c.Index)
            && (At(c, "(") || At(c, "[") || Kind(c.Index, TypeScriptTokenKind.TemplateStart)))
            _output![end - 1] = ';';
        RecordExpressionEnd(previous, end);
        next = NextToken(c);
        return true;
    }

    private bool IsUnsupportedTypeStart(int index)
    {
        if ((uint)index >= (uint)Count) return false;
        if (At(index, "import") || At(index, "new") || At(index, "infer")
            || At(index, "keyof") || At(index, "readonly") || At(index, "typeof")
            || At(index, "abstract") && At(index + 1, "new")
            || At(index, "unique") && !At(index + 1, "symbol")
            || At(index, "{") || Kind(index, TypeScriptTokenKind.TemplateStart))
            return true;
        return false;
    }

    private bool ValidAssertionContinuation(Cursor c, out int bad)
    {
        int index = c.Index;
        bad = index;
        if ((uint)index >= (uint)Count) return true;
        if (c.Part != 0)
        {
            // A closing `>` can be peeled from a compound token such as `>=` or `>>=`.
            // Validate the remaining suffix as the operator that follows the assertion.
            var suffix = _tokens[index].Text(_source)[c.Part..];
            if (suffix.SequenceEqual(">") || suffix.SequenceEqual(">=") || suffix.SequenceEqual(">>") || suffix.SequenceEqual(">>>"))
                return true;
            if (!suffix.SequenceEqual("=")) return false;
            int next = index + 1;
            if ((uint)next >= (uint)Count) return false;
            var text = _tokens[next].Text(_source);
            if (text.Length is < 1 or > 2) return false;
            for (int p = 0; p < text.Length; p++)
            {
                if (text[p] != '=') return false;
            }
            return true;
        }
        if (At(index, "=") || At(index, "+=") || At(index, "-=") || At(index, "*=") || At(index, "/=")
            || At(index, "%=") || At(index, "**=") || At(index, "<<=") || At(index, ">>=") || At(index, ">>>=")
            || At(index, "&=") || At(index, "|=") || At(index, "^=") || At(index, "&&=") || At(index, "||=")
            || At(index, "??=") || At(index, "=>") || At(index, ".") || At(index, "?."))
            return false;
        if (LineBefore(index)) return true;
        if (At(index, "(") || At(index, "[") || Kind(index, TypeScriptTokenKind.TemplateStart)
            || At(index, "++") || At(index, "--"))
            return false;
        return true;
    }

    private bool ModuleName(int i) => Name(i) || String(i);

    private readonly record struct Specifier(int Start, int End, int Comma, bool TypeOnly);

    private bool NamedSpecifiers(ref int i, List<Specifier> items)
    {
        if (!At(i++, "{")) return false;
        while (!At(i, "}"))
        {
            Work(i);
            int begin = i;
            bool typeOnly = At(i, "type") && ModuleName(i + 1)
                && (!At(i + 1, "as") || At(i + 2, "as") && ModuleName(i + 3) || !ModuleName(i + 2));
            if (typeOnly) i++;
            if (!ModuleName(i)) return false;
            i++;
            if (At(i, "as"))
            {
                if (!ModuleName(++i)) return false;
                i++;
            }
            int end = i;
            int comma = At(i, ",") ? i++ : -1;
            items.Add(new Specifier(begin, end, comma, typeOnly));
            if (comma < 0 && !At(i, "}")) return false;
        }
        i++;
        return true;
    }

    private bool ModuleDeclaration(int start, int prev, out int next, out bool deleted)
    {
        next = start;
        deleted = false;
        bool import = At(start, "import");
        int i = start + 1;
        bool typeOnly = At(i, "type") && (At(i + 1, "{") || At(i + 1, "*")
            || import && Name(i + 1) && !At(i + 1, "from"));
        if (typeOnly) i++;
        var items = new List<Specifier>();
        if (import && !typeOnly && String(i)) i++;
        else
        {
            if (import && Name(i))
            {
                i++;
                if (!At(i, ",")) goto source;
                i++;
            }
            if (At(i, "*"))
            {
                i++;
                if (At(i, "as") && ModuleName(i + 1)) i += 2;
                else if (import) return false;
            }
            else if (!NamedSpecifiers(ref i, items)) return false;
        source:
            if (At(i, "from") && String(i + 1)) i += 2;
            else if (import || items.Count == 0 && !At(i - 1, "}")) return false;
        }
        if (At(i, "with") && At(i + 1, "{") && _pair[i + 1] > i) i = _pair[i + 1] + 1;
        if (At(i, ";")) i++;
        else if (i < Count && !LineBefore(i)) return false;
        next = i;
        if (typeOnly)
        {
            EraseDeclaration(start, i, prev, items.Count);
            deleted = true;
            return true;
        }
        int lastValue = items.FindLastIndex(s => !s.TypeOnly);
        for (int p = 0; p < items.Count; p++)
        {
            var item = items[p];
            Work(item.Start);
            if (item.TypeOnly)
            {
                Account(1, item.Start);
                Blank(Start(item.Start), End(item.End - 1));
            }
            if (item.Comma >= 0 && (item.TypeOnly || p == lastValue && p < items.Count - 1))
                Blank(Start(item.Comma), End(item.Comma));
        }
        return true;
    }

    private void Run()
    {
        var variables = new HashSet<int>();
        var conditional = new Dictionary<int, int>();
        int prev = -1, deletedEnd = -1;
        bool separated = false;
        for (int i = 0; i < Count;)
        {
            Work(i);
            if (_skip.TryGetValue(i, out int skip)) { i = skip; continue; }
            int parent = _parent[i];
            bool pending = conditional.TryGetValue(parent, out int question) && question > 0;
            if (i == deletedEnd || DeclarationStart(i, prev))
            {
                bool exported = _module && parent < 0 && At(i, "export");
                if (TypeDeclaration(exported ? i + 1 : i, out int end, out int nodes))
                {
                    EraseDeclaration(i, end, separated ? parent : prev, nodes);
                    variables.Remove(parent);
                    conditional.Remove(parent);
                    separated = true;
                    i = deletedEnd = end;
                    continue;
                }
                if (_module && parent < 0 && (exported || At(i, "import")) && ModuleDeclaration(i, separated ? parent : prev, out end, out bool deleted))
                {
                    if (deleted) { i = deletedEnd = end; separated = true; }
                    else { prev = end - 1; i = end; separated = false; }
                    variables.Remove(parent);
                    conditional.Remove(parent);
                    continue;
                }
            }
            if (At(i, "<") && Angle(i, separated ? -1 : prev, out int angleEnd, out bool prefix))
            {
                if (prefix && String(angleEnd) && (separated || DeclarationStart(i, prev))) _output![Start(i)] = ';';
                i = angleEnd;
                continue;
            }
            if (!separated && !LineBefore(i) && CanEndExpression(prev) && !At(prev, ".") && !At(prev, "?."))
            {
                if ((At(i, "as") || At(i, "satisfies")) && Assertion(i, prev, out int assertionEnd)) { i = assertionEnd; continue; }
                if (At(i, "!"))
                {
                    Account(1, i);
                    Blank(Start(i), End(i));
                    PreserveNonDirective(prev, i);
                    RecordExpressionEnd(prev, End(i));
                    i++;
                    continue;
                }
            }
            if (At(i, "(") && !_parameters.Contains(i)) Signature(i, prev, pending);
            if ((At(i, "var") || At(i, "let") || At(i, "const")) && !MemberAccess(i))
            {
                if (VariableBinding(i + 1)) variables.Add(parent);
            }
            else if (At(i, ",") && variables.Contains(parent) && !pending)
            {
                if (!VariableBinding(i + 1)) variables.Remove(parent);
            }
            if (At(i, "?")) conditional[parent] = question + 1;
            else if (At(i, ":") && pending) conditional[parent] = question - 1;
            if (At(i, ";") || At(i, "in") || At(i, "of"))
            {
                variables.Remove(parent);
                conditional.Remove(parent);
            }
            if (_pair[i] >= 0 && _pair[i] < i)
            {
                variables.Remove(_pair[i]);
                conditional.Remove(_pair[i]);
            }
            prev = i++;
            separated = false;
        }
    }
}
