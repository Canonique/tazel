// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using Canonique.Tazel.INI;
using CsCheck;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Unit and property tests for <c>Canonique.Tazel.INI</c>.</summary>
public sealed class IniParserTests
{
    [Fact]
    public void ParsesDottedSectionsKeysRepeatedEntriesCommentsAndQuotes()
    {
        const string Input = """
            # Top comment
            [Sandbox] # inline header comment
            Enabled=True
            Network=False

            [Compilation.LocalResources]
            CPU=host-cpus
            Memory=512M # explicit M suffix (unsuffixed is bytes)

            [Compilation]
            WorkingSet=src/app
            WorkingSet=libs/core

            [SetShellOutputs]
            Cmd="sh -c \"echo #1 \\ path\"" # comment after double quote
            Raw='C:\Users\dev\tool.exe # not comment' # comment after single quote
            Empty=""
            EmptySingle=''
            Url=https://example.com/a#frag
            """;

        var doc = IniParser.Parse(Input, "tazel_settings.txt");
        Assert.Equal("tazel_settings.txt", doc.FileName);
        Assert.Equal("\n", doc.LineEnding);
        Assert.Equal(4, doc.Sections.Count);

        var sandbox = doc.FindSection("Sandbox");
        Assert.NotNull(sandbox);
        Assert.True(IniValues.ParseBoolean(sandbox.GetSingle("Enabled", doc.FileName)!.Value, doc.FileName, "Enabled"));
        Assert.False(IniValues.ParseBoolean(sandbox.GetSingle("Network", doc.FileName)!.Value, doc.FileName, "Network"));
        Assert.Null(sandbox.GetSingle("Missing", doc.FileName));
        Assert.Null(doc.FindSection("NoSuchSection"));

        var comp = doc.FindSection("Compilation")!;
        Assert.Equal(["src/app", "libs/core"], comp.GetAll("WorkingSet").Select(e => e.Value.Text));
        var dupErr = Assert.Throws<IniException>(() => comp.GetSingle("WorkingSet", doc.FileName));
        Assert.Contains("given twice", dupErr.Reason, StringComparison.Ordinal);

        var shell = doc.FindSection("SetShellOutputs")!;
        Assert.Equal("sh -c \"echo #1 \\ path\"", shell.GetSingle("Cmd", doc.FileName)!.Value.Text);
        Assert.True(shell.GetSingle("Cmd", doc.FileName)!.Value.WasQuoted);
        Assert.Equal('"', shell.GetSingle("Cmd", doc.FileName)!.Value.QuoteChar);
        Assert.Equal(@"C:\Users\dev\tool.exe # not comment", shell.GetSingle("Raw", doc.FileName)!.Value.Text);
        Assert.Equal('\'', shell.GetSingle("Raw", doc.FileName)!.Value.QuoteChar);
        Assert.Equal("", shell.GetSingle("Empty", doc.FileName)!.Value.Text);
        Assert.Equal("", shell.GetSingle("EmptySingle", doc.FileName)!.Value.Text);
        Assert.Equal("https://example.com/a#frag", shell.GetSingle("Url", doc.FileName)!.Value.Text);
        Assert.False(shell.GetSingle("Url", doc.FileName)!.Value.WasQuoted);
    }

    [Fact]
    public void HandlesEmptyFileCrlfAndDuplicateSectionOptions()
    {
        var empty = IniParser.Parse("", "empty.txt");
        Assert.Empty(empty.Sections);
        Assert.Empty(empty.RawLines);

        var crlf = IniParser.Parse("[A]\r\nK=1\r\n[A]\r\nK=2\r\n", "dup.txt", new IniParseOptions(AllowDuplicateSections: true));
        Assert.Equal("\r\n", crlf.LineEnding);
        Assert.Equal(2, crlf.Sections.Count);

        var err = Assert.Throws<IniException>(() => IniParser.Parse("[A]\nK=1\n[a]\nK=2\n", "ci.txt",
            new IniParseOptions(AllowDuplicateSections: false, SectionNameComparer: StringComparer.OrdinalIgnoreCase)));
        Assert.Equal(3, err.Line);
        Assert.Contains("appears more than once", err.Reason, StringComparison.Ordinal);

        Assert.Equal("", new IniException().Reason);
        Assert.Equal("bad", new IniException("bad").Reason);
        var inner = new InvalidOperationException("root");
        var wrapped = new IniException("bad", inner);
        Assert.Same(inner, wrapped.InnerException);
    }

    [Theory]
    [InlineData("Key=Value", 1, "before the first section")]
    [InlineData("[Unclosed", 1, "no closing ]")]
    [InlineData("[A] garbage", 1, "unexpected text after section header")]
    [InlineData("[]", 1, "no name")]
    [InlineData("[bad[name]", 1, "control characters")]
    [InlineData("[bad=name]", 1, "control characters")]
    [InlineData("[A]\nnot a key value", 2, "neither a section header nor Key=Value")]
    [InlineData("[A]\n=val", 2, "missing key name")]
    [InlineData("[A]\nbad key=val", 2, "invalid key")]
    [InlineData("[A]\nbad#key=val", 2, "invalid key")]
    [InlineData("[A]\nKey=", 2, "has no value")]
    [InlineData("[A]\nKey=   # only comment", 2, "has no value")]
    [InlineData("[A]\nKey=\"unclosed", 2, "no closing \"")]
    [InlineData("[A]\nKey='unclosed", 2, "no closing '")]
    [InlineData("[A]\nKey=\"ok\" trailing", 2, "unexpected text after")]
    [InlineData("[A]\nKey='ok' trailing", 2, "unexpected text after")]
    [InlineData("[A]\nKey=\"bad\\n\"", 2, "unsupported escape")]
    [InlineData("[A]\nKey=\"trail\\", 2, "unterminated escape")]
    public void RejectsMalformedSyntaxWithLineAndReason(string input, int expectedLine, string expectedReason)
    {
        var error = Assert.Throws<IniException>(() => IniParser.Parse(input, "bad.txt"));
        Assert.Equal("bad.txt", error.File);
        Assert.Equal(expectedLine, error.Line);
        Assert.True(error.Column >= 1);
        Assert.True(error.Length >= 1);
        Assert.NotNull(error.Help);
        Assert.Contains(expectedReason, error.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsEmptyQuotedValuesWhenDisallowedAndEnforcesSizeLimits()
    {
        var strict = new IniParseOptions(AllowEmptyQuotedValues: false);
        Assert.Throws<IniException>(() => IniParser.Parse("[A]\nK=\"\"", "s.txt", strict));
        Assert.Throws<IniException>(() => IniParser.Parse("[A]\nK=''", "s.txt", strict));

        var tooManyLines = new string('\n', IniParser.MaxLineCount + 1);
        var lineErr = Assert.Throws<IniException>(() => IniParser.Parse(tooManyLines, "huge.txt"));
        Assert.Contains("line limit", lineErr.Reason, StringComparison.Ordinal);

        var tooLarge = new string('a', IniParser.MaxTextLength + 1);
        var sizeErr = Assert.Throws<IniException>(() => IniParser.Parse(tooLarge, "giant.txt"));
        Assert.Contains("size limit", sizeErr.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("True", true)]
    [InlineData("False", false)]
    public void ParsesCaseSensitiveBooleans(string raw, bool expected)
    {
        var value = new IniValue(raw, false, '\0', 2, 5, raw.Length);
        Assert.Equal(expected, IniValues.ParseBoolean(value, "f.txt", "Enabled"));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("TRUE")]
    [InlineData("yes")]
    [InlineData("1")]
    public void RejectsWrongCaseOrInvalidBooleans(string raw)
    {
        var value = new IniValue(raw, false, '\0', 2, 5, raw.Length);
        var error = Assert.Throws<IniException>(() => IniValues.ParseBoolean(value, "f.txt", "Enabled"));
        Assert.Contains("True or False", error.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("512", 512L)]
    [InlineData("512M", 512L * 1024 * 1024)]
    [InlineData("512m", 512L * 1024 * 1024)]
    [InlineData("10B", 10L)]
    [InlineData("4K", 4L * 1024)]
    [InlineData("2G", 2L * 1024 * 1024 * 1024)]
    [InlineData("1T", 1024L * 1024 * 1024 * 1024)]
    public void ParsesSizesWithDefaultBytesAndSuffixes(string raw, long expectedBytes)
    {
        var value = new IniValue(raw, false, '\0', 3, 8, raw.Length);
        Assert.Equal(expectedBytes, IniValues.ParseSizeBytes(value, "f.txt", "Memory"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("M")]
    [InlineData("-5M")]
    [InlineData("12X")]
    [InlineData("abc")]
    [InlineData("9999999999999999999T")]
    public void RejectsInvalidOrOverflowingSizes(string raw)
    {
        var value = new IniValue(raw, false, '\0', 3, 8, Math.Max(1, raw.Length));
        Assert.Throws<IniException>(() => IniValues.ParseSizeBytes(value, "f.txt", "Memory"));
    }

    [Fact]
    public void ValidatesSizeAndIntRangesAndFormatsSizesAndRelativePaths()
    {
        var small = new IniValue("1K", false, '\0', 1, 1, 2);
        Assert.Throws<IniException>(() => IniValues.ParseSizeBytes(small, "f.txt", "Memory", minBytes: 2048));
        Assert.Throws<IniException>(() => IniValues.ParseSizeBytes(small, "f.txt", "Memory", maxBytes: 512));

        var okInt = new IniValue("42", false, '\0', 1, 1, 2);
        Assert.Equal(42, IniValues.ParseInt(okInt, "f.txt", "Priority", 0, 100));
        var badInt = new IniValue("101", false, '\0', 1, 1, 3);
        Assert.Throws<IniException>(() => IniValues.ParseInt(badInt, "f.txt", "Priority", 0, 100));

        Assert.Equal("0B", IniValues.FormatSize(0));
        Assert.Equal("7B", IniValues.FormatSize(7));
        Assert.Equal("3K", IniValues.FormatSize(3 * 1024L));
        Assert.Equal("5M", IniValues.FormatSize(5 * 1024L * 1024));
        Assert.Equal("2G", IniValues.FormatSize(2 * 1024L * 1024 * 1024));
        Assert.Equal("1T", IniValues.FormatSize(1024L * 1024 * 1024 * 1024));

        Assert.True(IniValues.IsRelativePath("registries/ours.list"));
        Assert.True(IniValues.IsRelativePath("./registries/ours.list"));
        Assert.True(IniValues.IsRelativePath("../registry"));
        Assert.False(IniValues.IsRelativePath(""));
        Assert.False(IniValues.IsRelativePath("https://registry.tazel.net"));
        Assert.False(IniValues.IsRelativePath("file:///tmp/reg"));
        Assert.False(IniValues.IsRelativePath("/tmp/reg"));

        var baseDir = Path.GetTempPath();
        Assert.Equal(
            IniValues.ResolveRelativePath("registries/ours.list", baseDir),
            IniValues.ResolveRelativePath("./registries/ours.list", baseDir));
        Assert.Throws<ArgumentException>(() => IniValues.ResolveRelativePath("https://registry.tazel.net", baseDir));
        Assert.Throws<ArgumentException>(() => IniValues.ResolveRelativePath("/etc/passwd", baseDir));
    }

    [Fact]
    public void ASemicolonBeginsACommentOnlyAtTheStartOfALine()
    {
        var document = IniParser.Parse("; first\n[A]\n  ; indented\nPath=/a;/b ; c\nOnly=;\n", "s.txt");

        var section = Assert.Single(document.Sections);
        Assert.Equal(["/a;/b ; c", ";"], section.Entries.Select(entry => entry.Value.Text));
        Assert.Throws<IniException>(() => IniParser.Parse("[A] ; no comment\n", "s.txt"));
        Assert.Throws<IniException>(() => IniParser.Parse("[A]\na;b=1\n", "s.txt"));
    }

    [Fact]
    public void EditorPreservesCommentsOrderAndSupportsAllMutations()
    {
        const string Original = """
            # User settings
            [Sandbox]
            Enabled=False # keep comment
            Network=False

            # Compilation block
            [Compilation]
            WorkingSet=src/a
            WorkingSet=src/b
            """;

        var editor = IniEditor.From(IniParser.Parse(Original, "tazel_settings.txt"));
        editor.Set("Sandbox", "Enabled", "True");
        editor.Set("Sandbox", "Extra", "hello # world");
        editor.Add("Compilation", "WorkingSet", "src/c");
        editor.Set("Compilation", "WorkingSet", "src/only");
        Assert.True(editor.Remove("Sandbox", "Network"));
        Assert.False(editor.Remove("Sandbox", "Missing"));
        Assert.False(editor.Remove("MissingSection", "Key"));
        editor.Add("NewSection", "Item", "\"quoted\" \\ value");
        editor.Add("NewSection", "Item", "second");
        Assert.True(editor.Remove("NewSection", "Item", "second"));
        Assert.True(editor.RenameSection("NewSection", "RenamedSection"));
        Assert.False(editor.RenameSection("NoSuch", "Other"));

        var rendered = editor.Render();
        Assert.Contains("# User settings", rendered, StringComparison.Ordinal);
        Assert.Contains("Enabled=True # keep comment", rendered, StringComparison.Ordinal);
        Assert.Contains("# Compilation block", rendered, StringComparison.Ordinal);

        var reparsed = IniParser.Parse(rendered, "tazel_settings.txt");
        Assert.Equal("True", reparsed.FindSection("Sandbox")!.GetSingle("Enabled", "f")!.Value.Text);
        Assert.Equal("hello # world", reparsed.FindSection("Sandbox")!.GetSingle("Extra", "f")!.Value.Text);
        Assert.Null(reparsed.FindSection("Sandbox")!.GetSingle("Network", "f"));
        Assert.Equal(["src/only"], reparsed.FindSection("Compilation")!.GetAll("WorkingSet").Select(e => e.Value.Text));
        Assert.Equal(["\"quoted\" \\ value"], reparsed.FindSection("RenamedSection")!.GetAll("Item").Select(e => e.Value.Text));

        Assert.True(editor.DeleteSection("Sandbox"));
        Assert.False(editor.DeleteSection("Sandbox"));
        var afterDelete = editor.Render();
        Assert.Contains("# Compilation block", afterDelete, StringComparison.Ordinal);
        Assert.Null(IniParser.Parse(afterDelete, "tazel_settings.txt").FindSection("Sandbox"));

        var fromEmpty = IniEditor.Empty("new.txt");
        Assert.Equal("", fromEmpty.Render());
        fromEmpty.Set("Daemon", "AutoStart", "True");
        Assert.Equal("True", IniParser.Parse(fromEmpty.Render(), "new.txt").FindSection("Daemon")!.GetSingle("AutoStart", "new.txt")!.Value.Text);
    }

    [Fact]
    public void EditorValidatesInputsPreventsInjectionAndHandlesDuplicateSections()
    {
        var editor = IniEditor.Empty("guard.txt");
        Assert.Throws<ArgumentException>(() => IniEditor.FormatValue("ok\nInjected=True"));
        Assert.Throws<ArgumentException>(() => editor.Set("S", "K", "bad\r\nline"));
        Assert.Throws<IniException>(() => editor.Set("S", "bad=key", "val"));
        Assert.Throws<IniException>(() => editor.Add("S", "bad key", "val"));

        // Case-insensitive document comparer and collision check on rename.
        var ciOptions = new IniParseOptions(AllowDuplicateSections: false, SectionNameComparer: StringComparer.OrdinalIgnoreCase);
        var ciDoc = IniParser.Parse("[Alpha]\nK=\"v\"#tight\n[Beta]\nK=2\n", "ci.txt", ciOptions);
        Assert.NotNull(ciDoc.FindSection("alpha"));
        Assert.NotNull(ciDoc.FindSection("ALPHA", StringComparer.OrdinalIgnoreCase));

        var ciEditor = IniEditor.From(ciDoc, ciOptions);
        ciEditor.Set(" alpha ", "K", "next");
        Assert.Contains("K=next #tight", ciEditor.Render(), StringComparison.Ordinal);
        Assert.Equal("next", IniParser.Parse(ciEditor.Render(), "ci.txt", ciOptions).FindSection("alpha")!.GetSingle("K", "ci.txt")!.Value.Text);
        Assert.Throws<IniException>(() => ciEditor.RenameSection("alpha", "BETA"));

        // Duplicate sections enabled: Set and Remove apply across all matching blocks.
        var dupOptions = new IniParseOptions(AllowDuplicateSections: true);
        var dupEditor = IniEditor.From(IniParser.Parse("[Dup]\nK=1\n[Dup]\nK=2\n", "dup.txt", dupOptions), dupOptions);
        dupEditor.Set("Dup", "K", "only");
        Assert.Equal(["only"], IniParser.Parse(dupEditor.Render(), "dup.txt", dupOptions).Sections.SelectMany(s => s.GetAll("K")).Select(e => e.Value.Text));
        Assert.True(dupEditor.Remove("Dup", "K"));
        Assert.False(dupEditor.Remove("Dup", "K"));
        Assert.False(dupEditor.Remove("Missing", "K"));
        Assert.Empty(IniParser.Parse(dupEditor.Render(), "dup.txt", dupOptions).Sections.SelectMany(s => s.GetAll("K")));
    }

    [Fact]
    public void CoversExceptionsSizesLimitsAndEditorBranches()
    {
        // IniException standard constructors
        var emptyEx = new IniException();
        Assert.Equal("", emptyEx.File);
        Assert.Equal("", emptyEx.Reason);
        var msgEx = new IniException("bad");
        Assert.Equal("bad", msgEx.Reason);
        Assert.Equal("", new IniException((string)null!).Reason);
        var inner = new InvalidOperationException("boom");
        var wrapEx = new IniException("wrapped", inner);
        Assert.Same(inner, wrapEx.InnerException);
        Assert.Equal("", new IniException(null!, inner).Reason);

        // Size formatting & error branches (empty, digits-only-missing, overflow, upper bound)
        Assert.Equal("0B", IniValues.FormatSize(0));
        Assert.Equal("0B", IniValues.FormatSize(-10));
        Assert.Equal("1T", IniValues.FormatSize(1024L * 1024 * 1024 * 1024));
        Assert.Equal("2G", IniValues.FormatSize(2L * 1024 * 1024 * 1024));
        Assert.Equal("3M", IniValues.FormatSize(3L * 1024 * 1024));
        Assert.Equal("4K", IniValues.FormatSize(4L * 1024));
        Assert.Equal("7B", IniValues.FormatSize(7));

        var sizeDoc = IniParser.Parse("[S]\nEmpty=\"\"\nNoDigits=M\nOverflow=9999999999999T\nTooBig=2G\n", "sz.txt");
        var s = sizeDoc.FindSection("S")!;
        Assert.Throws<IniException>(() => IniValues.ParseSizeBytes(s.GetSingle("Empty", "sz.txt")!.Value, "sz.txt", "Empty"));
        Assert.Throws<IniException>(() => IniValues.ParseSizeBytes(s.GetSingle("NoDigits", "sz.txt")!.Value, "sz.txt", "NoDigits"));
        Assert.Throws<IniException>(() => IniValues.ParseSizeBytes(s.GetSingle("Overflow", "sz.txt")!.Value, "sz.txt", "Overflow"));
        Assert.Throws<IniException>(() => IniValues.ParseSizeBytes(s.GetSingle("TooBig", "sz.txt")!.Value, "sz.txt", "TooBig", maxBytes: 1024));

        // Parser guardrails & remaining syntax branches
        Assert.Throws<IniException>(() => IniParser.Parse(new string('a', IniParser.MaxTextLength + 1), "huge.txt"));
        Assert.Throws<IniException>(() => IniParser.Parse(new string('\n', IniParser.MaxLineCount + 1), "many.txt"));
        Assert.Throws<IniException>(() => IniParser.Parse("[S]\nK=\"abc\\", "esc.txt"));
        Assert.Throws<IniException>(() => IniParser.Parse("[S]\nK=''", "empty.txt", new IniParseOptions(AllowEmptyQuotedValues: false)));
        Assert.Throws<IniException>(() => IniParser.Parse("[A\u0001B]\nK=1\n", "ctrl.txt"));
        Assert.Throws<IniException>(() => IniParser.Parse("[S]\nK#1=1\n", "key.txt"));

        // Editor branches: Add creates section, Add inserts into empty/new-key section, Set adds new key,
        // RenameSection preserves header comment and handles missing/same-name, DeleteSection trims leading blanks & last section.
        var editor = IniEditor.Empty("ed.txt");
        editor.Add("First", "Item", "'quoted-start");
        editor.Add("First", "Other", "#hash-start");
        editor.Set("First", "NewKey", "has # comment");
        editor.Set("First", "EmptyVal", "");
        Assert.False(editor.RenameSection("Nope", "StillNope"));
        Assert.False(editor.DeleteSection("Nope"));

        var commented = IniEditor.From(IniParser.Parse("\n\n[Keep] # header note\n\n[Drop]\nA=1\n# belongs to Tail\n\n[Tail]\nB=2\n", "ed2.txt"));
        commented.Add("Keep", "X", "1");
        Assert.True(commented.RenameSection("Keep", "Keep"));
        Assert.True(commented.RenameSection("Keep", "Kept"));
        Assert.Contains("[Kept] # header note", commented.Render(), StringComparison.Ordinal);
        Assert.True(commented.DeleteSection("Drop"));
        Assert.Contains("# belongs to Tail", commented.Render(), StringComparison.Ordinal);
        Assert.True(commented.DeleteSection("Tail"));
        Assert.DoesNotContain("[Tail]", commented.Render(), StringComparison.Ordinal);
    }

    [Fact]
    public void FormatValueRoundTripsArbitraryPrintableStrings()
    {
        var safeChar = Gen.Char.Where(ch => !char.IsControl(ch) && !char.IsSurrogate(ch));
        safeChar.Array[0, 40].Sample(chars =>
        {
            var value = new string(chars);
            var line = $"[S]\nK={IniEditor.FormatValue(value)}\n";
            var parsed = IniParser.Parse(line, "prop.txt");
            Assert.Equal(value, parsed.FindSection("S")!.GetSingle("K", "prop.txt")!.Value.Text);
        });
    }
}
