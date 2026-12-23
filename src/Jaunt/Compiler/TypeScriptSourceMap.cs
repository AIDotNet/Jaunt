using System;
using System.Collections.Generic;

namespace Jaunt.Compiler;

/// <summary>
/// Maps Acornima locations back to the caller's source for diagnostics and bytecode. Erasure may suppress line
/// terminators and shift an individual literal by one column to prevent it from becoming a directive.
/// </summary>
internal sealed class TypeScriptSourceMap(string originalSource, string erasedSource, Action checkpoint,
    Dictionary<int, int>? functionStarts = null, Dictionary<int, int>? expressionEnds = null,
    List<(int Start, int End)>? shiftedStrings = null)
{
    private List<int>? _originalLines;
    private List<int>? _erasedLines;

    // A generic arrow's type parameter list and a concise body's final assertion can be outside its erased AST range.
    public int ArrowStart(int offset) => functionStarts is not null && functionStarts.TryGetValue(offset, out int start) ? start : offset;
    public int ArrowExpressionEnd(int offset) => expressionEnds is not null && expressionEnds.TryGetValue(offset, out int end) ? end : offset;

    public (int Line, int Column) OriginalPosition(int offset)
    {
        if ((uint)offset > (uint)originalSource.Length) return (0, 0);
        offset = MapOffset(offset);
        var lines = _originalLines ??= LineStarts(originalSource);
        int index = lines.BinarySearch(offset);
        if (index < 0) index = ~index - 1;
        return (index + 1, offset - lines[index] + 1);
    }

    /// <summary>Maps one-based erased-source coordinates when an absolute offset is not available.</summary>
    public (int Line, int Column) OriginalPosition(int line, int column)
    {
        if (line <= 0 || column <= 0) return (0, 0);
        var lines = _erasedLines ??= LineStarts(erasedSource);
        return line <= lines.Count ? OriginalPosition(lines[line - 1] + column - 1) : (0, 0);
    }

    private int MapOffset(int offset)
    {
        if (shiftedStrings is null) return offset;
        // Each half-open span of a literal and its following trivia was shifted right by one UTF-16 code unit.
        int left = 0, right = shiftedStrings.Count - 1;
        while (left <= right)
        {
            int middle = left + ((right - left) >> 1);
            var (start, end) = shiftedStrings[middle];
            if (offset <= start) right = middle - 1;
            else if (offset > end) left = middle + 1;
            else return offset - 1;
        }
        return offset;
    }

    private List<int> LineStarts(string source)
    {
        var lines = new List<int> { 0 };
        int nextCheckpoint = 0;
        for (int i = 0; i < source.Length; i++)
        {
            if (i >= nextCheckpoint)
            {
                checkpoint();
                nextCheckpoint = i + 4096;
            }
            char c = source[i];
            if (c == '\r' && i + 1 < source.Length && source[i + 1] == '\n') i++;
            if (c is '\r' or '\n' or '\u2028' or '\u2029') lines.Add(i + 1);
        }
        return lines;
    }
}
