// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Canonique.Tazel.Driver;

/// <summary>What a compiler sees of a C, C++ or Objective-C file.</summary>
/// <param name="Digest">The digest of the code and of where each part of it stands, whatever its comments say.</param>
/// <param name="ReadsBytes">Whether the file may take others in as bytes, with <c>#embed</c> or in assembly.</param>
internal readonly record struct CodeDigest(string Digest, bool ReadsBytes);

/// <summary>
/// Tells a change of the comments of a file from one of its code. Two texts have the same digest only when every token
/// is on the same line and column in both, so <c>__LINE__</c>, assertions and debug information are the same too.
/// </summary>
/// <remarks>
/// A compilation left out wrongly is worse than one too many. So this gives no answer for a text it cannot be sure to
/// read as every compiler does, such as one with an unfinished literal, and the bytes of such a file count.
/// </remarks>
internal static class CodeText
{
    private const byte Space = (byte)' ';

    private static readonly SearchValues<byte> Names =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_$"u8);

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The digest of the code of <paramref name="text"/>; null when only its bytes can be compared.</summary>
    public static CodeDigest? Of(ReadOnlySpan<byte> text)
    {
        // Trigraphs, which only some language versions have, __TIMESTAMP__, and a line end that only some compilers see.
        if (text.IndexOf("??/"u8) >= 0 || text.IndexOf("__TIMESTAMP__"u8) >= 0 || text.IndexOf((byte)0) >= 0 || HasLoneReturn(text) ||
            !IsUtf8(text))
        {
            return null;
        }

        var code = text.ToArray();
        var readsBytes = text.IndexOf(".incbin"u8) >= 0;
        if (!Blank(text, code, ref readsBytes))
        {
            return null;
        }

        var length = WithoutLineEnds(code);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(code, 0, length);
        // Some compilers warn about a last line without an end.
        hash.AppendData([text.IsEmpty || text[^1] == '\n' ? (byte)1 : (byte)0]);
        return new CodeDigest(Convert.ToHexStringLower(hash.GetHashAndReset()), readsBytes);
    }

    // Writes spaces over the comments; false when the text cannot be read for sure.
    private static bool Blank(ReadOnlySpan<byte> text, Span<byte> code, ref bool readsBytes)
    {
        var at = 0;
        while (at < text.Length)
        {
            var end = text[at] switch
            {
                (byte)'"' or (byte)'\'' => LiteralEnd(text, at),
                (byte)'/' => AfterSlash(text, code, at),
                (byte)'\\' when SplitsAWord(text, at) => -1,
                >= (byte)'0' and <= (byte)'9' => NumberEnd(text, at),
                var other when IsName(other) => WordEnd(text, at, ref readsBytes),
                _ => at + 1,
            };
            if (end < 0)
            {
                return false;
            }

            at = end;
        }

        return true;
    }

    private static bool IsName(byte value) => value >= 0x80 || Names.Contains(value);

    private static byte At(ReadOnlySpan<byte> text, int index) => (uint)index < (uint)text.Length ? text[index] : (byte)0;

    private static bool HasLoneReturn(ReadOnlySpan<byte> text)
    {
        while (text.IndexOf((byte)'\r') is >= 0 and var at)
        {
            if (At(text, at + 1) != '\n')
            {
                return true;
            }

            text = text[(at + 2)..];
        }

        return false;
    }

    private static bool IsUtf8(ReadOnlySpan<byte> text)
    {
        try
        {
            Strict.GetCharCount(text);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    // After the quote that closes the literal at start, on the same line; -1 without one.
    private static int LiteralEnd(ReadOnlySpan<byte> text, int start)
    {
        var at = start + 1;
        while (at < text.Length && text[at] != '\n')
        {
            if (text[at] == text[start])
            {
                return at + 1;
            }

            // What follows a backslash closes nothing, and a line end after one goes on with the literal.
            at += text[at] == '\\' ? 2 : 1;
        }

        return -1;
    }

    // A number, with ' between its digits.
    private static int NumberEnd(ReadOnlySpan<byte> text, int start)
    {
        var at = start + 1;
        while (IsName(At(text, at)) || At(text, at) == '.' || (At(text, at) == '\'' && IsName(At(text, at + 1))))
        {
            at++;
        }

        return at;
    }

    private static int WordEnd(ReadOnlySpan<byte> text, int start, ref bool readsBytes)
    {
        var end = start + 1;
        while (IsName(At(text, end)))
        {
            end++;
        }

        var word = text[start..end];
        if (word is [.., (byte)'R'] && word.Length <= 3 && At(text, end) is (byte)'"' or (byte)'\\')
        {
            return RawStringEnd(text, end);
        }

        // An assembler takes a file in with .incbin, which may be put together from several literals.
        readsBytes |= word.SequenceEqual("embed"u8) || word.IndexOf("asm"u8) >= 0 || word.IndexOf("ASM"u8) >= 0;
        return word.SequenceEqual("include"u8) || word.SequenceEqual("include_next"u8) || word.SequenceEqual("import"u8) ||
            word.SequenceEqual("embed"u8) || word.StartsWith("__has_"u8)
            ? HeaderNameEnd(text, end)
            : end;
    }

    // Older languages know no raw strings and read R"(...)" as a name and a string. Where both end alike it is no question.
    private static int RawStringEnd(ReadOnlySpan<byte> text, int quote)
    {
        var end = At(text, quote) == '"' ? LiteralEnd(text, quote) : -1;
        if (end < 0)
        {
            return -1;
        }

        var inside = text[(quote + 1)..(end - 1)];
        var open = inside.IndexOf((byte)'(');
        return open >= 0 && inside.IndexOf((byte)'\\') < 0 && inside.EndsWith(inside[..open]) &&
            At(inside, inside.Length - open - 1) == ')'
            ? end
            : -1;
    }

    // Two slashes in <a//b> are no comment, but only where a header is named. Such names are not worth telling apart, nor is
    // a name that a comment or a line end keeps from the word before it.
    private static int HeaderNameEnd(ReadOnlySpan<byte> text, int start)
    {
        var line = text[start..];
        var end = line.IndexOf((byte)'\n');
        line = (end < 0 ? line : line[..end]).TrimEnd(" \t\r"u8);
        if (line is [.., (byte)'\\'] || line.TrimStart(" \t("u8).StartsWith("/*"u8))
        {
            return -1;
        }

        var open = line.IndexOf((byte)'<');
        if (open < 0)
        {
            return start;
        }

        var name = line[open..];
        var close = name.IndexOf((byte)'>');
        name = close < 0 ? name : name[..close];
        return name.IndexOfAny("\"'"u8) >= 0 || name.IndexOf("//"u8) >= 0 || name.IndexOf("/*"u8) >= 0 ? -1 : start;
    }

    // Whether the backslash at joins the two halves of a word across a line end.
    private static bool SplitsAWord(ReadOnlySpan<byte> text, int at)
    {
        var after = text[(at + 1)..].TrimStart(" \t\r"u8);
        return at > 0 && IsName(text[at - 1]) && after is [(byte)'\n', var next, ..] && (IsName(next) || next is (byte)'"' or (byte)'\\');
    }

    // Blanks the comment at start, if it is one, and says where to go on.
    private static int AfterSlash(ReadOnlySpan<byte> text, Span<byte> code, int start)
    {
        int length;
        switch (At(text, start + 1))
        {
            case (byte)'/':
                length = text[start..].IndexOf((byte)'\n');
                length = length < 0 ? text.Length - start : length;
                // A backslash at its end makes the next line a comment too, for some compilers even with spaces after it.
                if (text.Slice(start, length).TrimEnd(" \t\r"u8) is [.., (byte)'\\'])
                {
                    return -1;
                }

                break;
            case (byte)'*':
                length = text[(start + 2)..].IndexOf("*/"u8);
                if (length < 0 || text.Slice(start + 2, length).IndexOf("*\\"u8) >= 0)
                {
                    return -1;
                }

                length += 4;
                break;
            case (byte)'\\':
                return -1;
            default:
                return start + 1;
        }

        var comment = text.Slice(start, length);
        if (!IsReadByCompilers(comment) && !JoinsLines(text, start, start + length))
        {
            for (var at = start; at < start + length; at++)
            {
                if (text[at] is not ((byte)'\n' or (byte)'\r'))
                {
                    code[at] = Space;
                }
            }
        }

        return start + length;
    }

    // A comment over a line end joins what stands before and after it to one line, and a directive ends with its line. With
    // spaces and a line end in its place the text could mean something else, so such a comment stays as it is.
    private static bool JoinsLines(ReadOnlySpan<byte> text, int start, int end)
    {
        if (text[start..end].IndexOf((byte)'\n') < 0)
        {
            return false;
        }

        var after = text[end..];
        var next = after.IndexOf((byte)'\n');
        if ((next < 0 ? after : after[..next]).Trim(" \t\r"u8).IsEmpty)
        {
            return false;
        }

        var line = text[..start].LastIndexOf((byte)'\n') + 1;
        return !text[line..start].Trim(" \t"u8).IsEmpty || (line > 0 && text[..(line - 1)].TrimEnd(" \t\r"u8) is [.., (byte)'\\']);
    }

    // Compilers look for "fall through" in comments and warn about /* in one and about text that shows itself in another
    // order than it has. With -Werror such a comment decides whether the file compiles.
    private static bool IsReadByCompilers(ReadOnlySpan<byte> comment)
    {
        if (comment[2..].IndexOf("/*"u8) >= 0)
        {
            return true;
        }

        for (var at = 0; at + 4 <= comment.Length; at++)
        {
            if ((comment[at] | 0x20) == 'f' && (comment[at + 1] | 0x20) == 'a' && (comment[at + 2] | 0x20) == 'l' && (comment[at + 3] | 0x20) == 'l')
            {
                return true;
            }
        }

        // U+061C, U+200E, U+200F, U+202A to U+202E and U+2066 to U+2069.
        for (var at = 0; at + 2 < comment.Length; at++)
        {
            if ((comment[at], comment[at + 1], comment[at + 2]) is (0xD8, 0x9C, _) or (0xE2, 0x80, 0x8E or 0x8F or (>= 0xAA and <= 0xAE)) or
                (0xE2, 0x81, >= 0xA6 and <= 0xA9))
            {
                return true;
            }
        }

        return false;
    }

    // Takes the spaces before each line end and the empty lines at the end away, in place; the length that is left.
    private static int WithoutLineEnds(Span<byte> code)
    {
        var length = 0;
        foreach (var value in code)
        {
            if (value == '\n')
            {
                length = Trimmed(code, length);
            }

            code[length++] = value;
        }

        length = Trimmed(code, length);
        while (length > 0 && code[length - 1] is (byte)'\n' or (byte)'\r')
        {
            length = Trimmed(code, length - 1);
        }

        return length;
    }

    // A backslash before the spaces joins two lines for some compilers, so those spaces stay.
    private static int Trimmed(ReadOnlySpan<byte> code, int length)
    {
        var end = length;
        while (end > 0 && code[end - 1] is Space or (byte)'\t' or (byte)'\r')
        {
            end--;
        }

        return end > 0 && code[end - 1] == '\\' ? length : end;
    }

    /// <summary>
    /// Whether <paramref name="command"/> writes the same object whenever its files have the same code: no debug information
    /// or coverage that says what the source is, no output that keeps comments, and nothing that hands them on.
    /// </summary>
    public static bool IsEnoughFor(IReadOnlyList<string> command, bool isClang)
    {
        ArgumentNullException.ThrowIfNull(command);
        for (var at = 0; at < command.Count; at++)
        {
            var argument = command[at];
            var innerOption = argument == SourceDigests.Off[0] && at + 1 < command.Count && command[at + 1] == SourceDigests.Off[1];
            if (!innerOption &&
                (Array.Exists(Refused, option => argument.StartsWith(option, StringComparison.Ordinal)) || argument is "-C" or "-CC" or "-E"))
            {
                return false;
            }
        }

        return !isClang || !SourceDigests.AreIn(command);
    }

    private static readonly string[] Refused =
    [
        "@", "-Xclang", "-fplugin", "-Wp,", "-Xpreprocessor", "--coverage", "-coverage", "-fprofile", "-ftest-coverage", "-fcoverage",
        "-save-temps", "--save-temps", "-gembed-source", "-traditional", "-Wdocumentation", "-Weverything", "-fparse-all-comments",
        "-Wtrailing-whitespace", "-Wleading-whitespace", "-fmodules", "-fcxx-modules", "-include-pch", "-emit-",
    ];
}
