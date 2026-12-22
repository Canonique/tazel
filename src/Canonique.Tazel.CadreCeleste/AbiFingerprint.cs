// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Canonique.Tazel.CadreCeleste;

/// <summary>
/// Conservative C/C++/Objective-C ABI-aware fingerprinting helpers for early cutoff:
/// strips comments and insignificant whitespace from headers while preserving string/char literals,
/// preprocessor directives, macros, <c>inline</c>/<c>constexpr</c>/<c>template</c> definitions, and type layouts.
/// </summary>
public static class AbiFingerprint
{
    /// <summary>
    /// Computes a deterministic 128-bit <see cref="ContentHash"/> over the comment- and whitespace-normalized token
    /// stream of a C/C++/Objective-C header. Any non-comment, non-whitespace token change produces a different hash.
    /// </summary>
    public static ContentHash HashHeaderTokens(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ContentHash.FromString(NormalizeHeaderTokens(source));
    }

    /// <summary>
    /// Computes an order-independent 128-bit <see cref="ContentHash"/> over exported ABI symbol signatures.
    /// </summary>
    public static ContentHash HashExportedSymbols(IEnumerable<string> symbols)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        var sb = new StringBuilder();
        foreach (var sym in symbols.OrderBy(s => s, StringComparer.Ordinal))
        {
            sb.Append(sym);
            sb.Append('\n');
        }

        return ContentHash.FromString(sb.ToString());
    }

    /// <summary>Normalizes a C/C++ header by removing comments and collapsing insignificant whitespace.</summary>
    public static string NormalizeHeaderTokens(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var sb = new StringBuilder(source.Length);
        var i = 0;
        var pendingSpace = false;

        while (i < source.Length)
        {
            i = StepNormalize(source, i, sb, ref pendingSpace);
        }

        return sb.ToString().TrimEnd('\n', ' ');
    }

    private static int StepNormalize(string source, int i, StringBuilder sb, ref bool pendingSpace)
    {
        var ch = source[i];
        if (TrySkipComment(source, ref i))
        {
            pendingSpace = NeedsSpaceSeparator(sb);
            return i;
        }

        if (ch is '\r' or '\n')
        {
            AppendNewlineIfNeeded(sb);
            pendingSpace = false;
            return i + 1;
        }

        if (char.IsWhiteSpace(ch))
        {
            pendingSpace = NeedsSpaceSeparator(sb);
            return i + 1;
        }

        if (pendingSpace)
        {
            sb.Append(' ');
            pendingSpace = false;
        }

        if (TryCopyVerbatim(source, ref i, sb))
        {
            return i;
        }

        sb.Append(ch);
        return i + 1;
    }

    /// <summary>
    /// Copies, unchanged, a token whose text is never a comment and whose spacing matters: a raw string, a header name
    /// of an include line, or a string or character literal. Returns false when the character at
    /// <paramref name="i"/> starts none of them.
    /// </summary>
    private static bool TryCopyVerbatim(string source, ref int i, StringBuilder sb)
    {
        var ch = source[i];
        if (ch == '"' && IsRawStringStart(source, i))
        {
            CopyRawStringLiteral(source, ref i, sb);
            return true;
        }

        if (ch == '<' && IsIncludeLine(sb))
        {
            CopyHeaderName(source, ref i, sb);
            return true;
        }

        if (ch == '"' || (ch == '\'' && !IsDigitSeparator(source, i)))
        {
            CopyQuotedLiteral(source, ref i, ch, sb);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Whether the <c>"</c> at <paramref name="quote"/> opens a C++ raw string literal: it follows <c>R</c>, itself
    /// preceded by an encoding prefix (<c>u8</c>, <c>u</c>, <c>U</c>, <c>L</c>) or by no identifier character.
    /// </summary>
    private static bool IsRawStringStart(string source, int quote)
    {
        if (quote == 0 || source[quote - 1] != 'R')
        {
            return false;
        }

        var start = quote - 1;
        while (start > 0 && IsIdentifierChar(source[start - 1]))
        {
            start--;
        }

        return source.AsSpan(start, quote - start) is "R" or "u8R" or "uR" or "UR" or "LR";
    }

    /// <summary>
    /// Whether the <c>'</c> at <paramref name="quote"/> is a C++14 digit separator: it lies inside a pp-number, a
    /// token that starts with a digit, and is followed by a digit or letter.
    /// </summary>
    private static bool IsDigitSeparator(string source, int quote)
    {
        if (quote == 0 || quote + 1 >= source.Length || !char.IsAsciiLetterOrDigit(source[quote + 1]))
        {
            return false;
        }

        var start = quote;
        while (start > 0 && (IsIdentifierChar(source[start - 1]) || source[start - 1] is '\'' or '.'))
        {
            start--;
        }

        return start < quote && char.IsAsciiDigit(source[start]);
    }

    private static bool IsIdentifierChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    /// <summary>Whether the normalized line so far is <c>#include</c>, <c>#include_next</c> or <c>#import</c>.</summary>
    private static bool IsIncludeLine(StringBuilder sb)
    {
        var lineStart = sb.Length;
        while (lineStart > 0 && sb[lineStart - 1] != '\n')
        {
            lineStart--;
        }

        var line = sb.ToString(lineStart, sb.Length - lineStart).Replace(" ", string.Empty, StringComparison.Ordinal);
        return line is "#include" or "#include_next" or "#import";
    }

    /// <summary>Copies a <c>&lt;header-name&gt;</c> verbatim, so <c>//</c> or spaces inside it are kept.</summary>
    private static void CopyHeaderName(string source, ref int i, StringBuilder sb)
    {
        while (i < source.Length && source[i] is not ('>' or '\n'))
        {
            sb.Append(source[i++]);
        }

        if (i < source.Length && source[i] == '>')
        {
            sb.Append(source[i++]);
        }
    }

    /// <summary>
    /// Copies a raw string literal <c>"delim( ... )delim"</c> verbatim: nothing inside it is a comment, whitespace in it
    /// is significant, and a <c>"</c> inside it does not end it.
    /// </summary>
    private static void CopyRawStringLiteral(string source, ref int i, StringBuilder sb)
    {
        var open = source.IndexOf('(', i + 1);
        if (open < 0 || open - (i + 1) > 16)
        {
            // Not a well-formed raw string (the delimiter is at most 16 characters): copy the rest unchanged, which can
            // only make the fingerprint more sensitive, never less.
            sb.Append(source, i, source.Length - i);
            i = source.Length;
            return;
        }

        var terminator = ")" + source[(i + 1)..open] + "\"";
        var close = source.IndexOf(terminator, open + 1, StringComparison.Ordinal);
        var end = close < 0 ? source.Length : close + terminator.Length;
        sb.Append(source, i, end - i);
        i = end;
    }

    private static bool NeedsSpaceSeparator(StringBuilder sb) => sb.Length > 0 && sb[^1] != '\n';

    private static void AppendNewlineIfNeeded(StringBuilder sb)
    {
        if (NeedsSpaceSeparator(sb))
        {
            sb.Append('\n');
        }
    }

    private static bool TrySkipComment(string source, ref int i)
    {
        if (source[i] != '/' || i + 1 >= source.Length)
        {
            return false;
        }

        if (source[i + 1] == '/')
        {
            i = SkipLineComment(source, i + 2);
            return true;
        }

        if (source[i + 1] == '*')
        {
            i = SkipBlockComment(source, i + 2);
            return true;
        }

        return false;
    }

    private static int SkipLineComment(string source, int i)
    {
        while (i < source.Length && source[i] != '\n')
        {
            i++;
        }

        return i;
    }

    private static int SkipBlockComment(string source, int i)
    {
        while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/'))
        {
            i++;
        }

        return i + 1 < source.Length ? i + 2 : source.Length;
    }

    private static void CopyQuotedLiteral(string source, ref int i, char quote, StringBuilder sb)
    {
        sb.Append(source[i++]);
        while (i < source.Length)
        {
            var c = source[i++];
            sb.Append(c);
            if (c == '\\' && i < source.Length)
            {
                sb.Append(source[i++]);
            }
            else if (c == quote)
            {
                break;
            }
        }
    }
}
