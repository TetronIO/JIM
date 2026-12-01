// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text;
using System.Text.RegularExpressions;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// Finds the places a Connector hands an administrator plain English rather than a message from its catalogue (#3103):
/// a string literal in the text of an export failure, a progress narration, or an import error or warning. Reads C#
/// source as text, so it knows strings and comments apart and follows a call's argument across lines, but nothing more:
/// a literal assigned to a variable first and passed on later is not seen.
/// </summary>
public static partial class ConnectorTextScanner
{
    /// <summary>A comment on the line, or one of the three above it, that says why the text stays plain English.</summary>
    public const string Marker = "connector-text:";

    /// <summary>A place the Connector writes plain English, by its 1-based line and what it is.</summary>
    public sealed record Finding(int Line, string Where);

    // The call, and which of its arguments carries the text (0-based).
    private static readonly (Regex Call, int Argument, string Name)[] Calls =
    [
        (ExportFailedCall(), 0, "ConnectedSystemExportResult.Failed"),
        (ValueAlreadyInUseCall(), 0, "ConnectedSystemExportResult.ValueAlreadyInUse"),
        (ReportCall(), 0, "IConnectorProgress.ReportAsync"),
        (EnterPhaseCall(), 1, "IConnectorProgress.EnterPhaseAsync")
    ];

    /// <summary>Every place in <paramref name="source"/> that writes plain English without saying why.</summary>
    public static IReadOnlyList<Finding> Scan(string source)
    {
        var code = Blank(source, blankStrings: false);
        var codeOnly = Blank(source, blankStrings: true);
        var lines = source.Split('\n');
        var findings = new List<Finding>();

        foreach (var (call, argumentIndex, name) in Calls)
        {
            foreach (Match match in call.Matches(codeOnly))
            {
                var argument = Argument(code, codeOnly, match.Index + match.Length, argumentIndex);
                if (argument != null && HasStringLiteral(argument))
                    Add(match.Index, name);
            }
        }

        foreach (Match match in MessageAssignment().Matches(codeOnly))
        {
            var start = match.Index + match.Length;
            var end = ExpressionEnd(codeOnly, start);
            if (HasStringLiteral(code[start..end]))
                Add(match.Index, match.Groups["property"].Value + " assignment");
        }

        return findings.OrderBy(f => f.Line).ToList();

        void Add(int index, string where)
        {
            var line = LineOf(source, index);
            var context = lines.Skip(Math.Max(0, line - 4)).Take(Math.Min(line, 4));
            if (!context.Any(l => l.Contains("// " + Marker, StringComparison.Ordinal)))
                findings.Add(new Finding(line, where));
        }
    }

    /// <summary>Whether <paramref name="expression"/> (comments already blanked) contains a string literal.</summary>
    public static bool HasStringLiteral(string expression) => expression.Contains('"');

    // The argument at argumentIndex of the call whose '(' ends just before openIndex, or null where there is none.
    private static string? Argument(string code, string codeOnly, int afterOpen, int argumentIndex)
    {
        var depth = 0;
        var current = 0;
        var start = afterOpen;
        for (var i = afterOpen; i < codeOnly.Length; i++)
        {
            var c = codeOnly[i];
            if (c is '(' or '[' or '{')
                depth++;
            else if (c is ')' or ']' or '}')
            {
                if (depth == 0)
                    return current == argumentIndex ? code[start..i] : null;
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                if (current == argumentIndex)
                    return code[start..i];
                current++;
                start = i + 1;
            }
        }

        return null;
    }

    // Where the assigned expression starting at start ends: a ';', or a ',' or '}' closing an object initialiser member.
    private static int ExpressionEnd(string codeOnly, int start)
    {
        var depth = 0;
        for (var i = start; i < codeOnly.Length; i++)
        {
            var c = codeOnly[i];
            if (c is '(' or '[' or '{')
                depth++;
            else if (c is ')' or ']' or '}')
            {
                if (depth == 0)
                    return i;
                depth--;
            }
            else if ((c == ';' || c == ',') && depth == 0)
                return i;
        }

        return codeOnly.Length;
    }

    private static int LineOf(string source, int index) => source.AsSpan(0, index).Count('\n') + 1;

    /// <summary>
    /// The source with comments replaced by spaces and, where asked, the contents of string literals too (their quotes
    /// stay, so a literal is still seen), keeping every character's position. An interpolated string's holes are code.
    /// </summary>
    public static string Blank(string source, bool blankStrings)
    {
        var result = new StringBuilder(source);
        var i = 0;
        while (i < source.Length)
        {
            if (source[i] == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                while (i < source.Length && source[i] != '\n')
                    result[i++] = ' ';
            }
            else if (source[i] == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                while (i < source.Length && !(source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/'))
                {
                    if (source[i] != '\n')
                        result[i] = ' ';
                    i++;
                }

                if (i < source.Length)
                {
                    result[i] = ' ';
                    result[i + 1] = ' ';
                    i += 2;
                }
            }
            else if (source[i] == '\'' )
            {
                // a character literal, which may be a quote
                var end = source.IndexOf('\'', i + (i + 1 < source.Length && source[i + 1] == '\\' ? 3 : 2));
                i = end < 0 ? source.Length : end + 1;
            }
            else if (StringStart(source, i) is { } literal)
            {
                i = SkipString(source, result, i, literal, blankStrings);
            }
            else
            {
                i++;
            }
        }

        return result.ToString();
    }

    private sealed record Literal(int Prefix, bool Interpolated, bool Verbatim, int Quotes);

    // A string literal starting at i: its $ and @ prefix, and how many quotes open it (three or more for a raw string).
    private static Literal? StringStart(string source, int i)
    {
        var j = i;
        var interpolated = false;
        var verbatim = false;
        while (j < source.Length && source[j] is '$' or '@')
        {
            interpolated |= source[j] == '$';
            verbatim |= source[j] == '@';
            j++;
        }

        if (j >= source.Length || source[j] != '"')
            return null;
        if (j > i && i > 0 && (char.IsLetterOrDigit(source[i - 1]) || source[i - 1] == '_'))
            return null;

        var quotes = 0;
        while (j + quotes < source.Length && source[j + quotes] == '"')
            quotes++;

        // "" is an empty string, not the start of a raw string
        return new Literal(j - i, interpolated, verbatim, quotes >= 3 ? quotes : 1);
    }

    private static int SkipString(string source, StringBuilder result, int start, Literal literal, bool blank)
    {
        var i = start + literal.Prefix + literal.Quotes;
        var closing = new string('"', literal.Quotes);
        while (i < source.Length)
        {
            if (literal.Quotes == 1 && !literal.Verbatim && source[i] == '\\')
            {
                Blank(i, 2);
                i += 2;
                continue;
            }

            if (literal.Quotes == 1 && literal.Verbatim && source[i] == '"' && i + 1 < source.Length && source[i + 1] == '"')
            {
                Blank(i, 2);
                i += 2;
                continue;
            }

            if (string.CompareOrdinal(source, i, closing, 0, closing.Length) == 0)
                return i + closing.Length;

            if (literal.Interpolated && source[i] == '{')
            {
                if (i + 1 < source.Length && source[i + 1] == '{')
                {
                    Blank(i, 2);
                    i += 2;
                    continue;
                }

                i = SkipHole(source, result, i + 1, blank);
                continue;
            }

            if (literal.Quotes == 1 && source[i] == '\n' && !literal.Verbatim)
                return i;

            Blank(i, 1);
            i++;
        }

        return i;

        void Blank(int at, int count)
        {
            if (!blank)
                return;
            for (var k = at; k < Math.Min(at + count, source.Length); k++)
                if (source[k] != '\n')
                    result[k] = ' ';
        }
    }

    // The code inside an interpolation hole, up to its closing brace, which may itself hold strings.
    private static int SkipHole(string source, StringBuilder result, int i, bool blank)
    {
        var depth = 0;
        while (i < source.Length)
        {
            if (StringStart(source, i) is { } nested)
            {
                i = SkipString(source, result, i, nested, blank);
                continue;
            }

            if (source[i] == '{')
                depth++;
            else if (source[i] == '}')
            {
                if (depth == 0)
                    return i + 1;
                depth--;
            }

            i++;
        }

        return i;
    }

    [GeneratedRegex(@"\bConnectedSystemExportResult\s*\.\s*Failed\s*\(")]
    private static partial Regex ExportFailedCall();

    [GeneratedRegex(@"\bConnectedSystemExportResult\s*\.\s*ValueAlreadyInUse\s*\(")]
    private static partial Regex ValueAlreadyInUseCall();

    [GeneratedRegex(@"\.\s*ReportAsync\s*\(")]
    private static partial Regex ReportCall();

    [GeneratedRegex(@"\.\s*EnterPhaseAsync\s*\(")]
    private static partial Regex EnterPhaseCall();

    [GeneratedRegex(@"\b(?<property>ErrorMessage|WarningMessage)\s*(\?\?=|=(?![=>]))")]
    private static partial Regex MessageAssignment();
}
