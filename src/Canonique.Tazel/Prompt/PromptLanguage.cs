// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Canonique.Tazel.Prompt;

/// <summary>When a command of an entry runs.</summary>
internal enum PromptLink
{
    /// <summary>After what stands before it, as after <c>;</c> and a new line.</summary>
    Always,

    /// <summary>When the last command that ran succeeded, after <c>&amp;&amp;</c>.</summary>
    IfSucceeded,

    /// <summary>When the last command that ran failed, after <c>||</c>.</summary>
    IfFailed,
}

/// <summary>Where a redirection leads.</summary>
internal enum PromptTarget
{
    /// <summary>To a file that is made new.</summary>
    File,

    /// <summary>To the end of a file.</summary>
    EndOfFile,

    /// <summary>To where standard output leads at this point.</summary>
    Output,

    /// <summary>To where standard error leads at this point.</summary>
    Errors,
}

/// <summary>A redirection of standard output, of standard error, or of both.</summary>
internal sealed record PromptRedirection(bool OfOutput, bool OfErrors, PromptTarget To, string File = "");

/// <summary>A command of an entry: its words, and where its output goes, in the order written.</summary>
internal sealed record PromptCommandLine(PromptLink Link, IReadOnlyList<string> Words, IReadOnlyList<PromptRedirection> Redirections)
{
    /// <summary>Whether it is one of the prompt's own, such as <c>:cd</c>.</summary>
    public bool IsOwn => Words[0].StartsWith(':');
}

/// <summary>The word that an unfinished entry ends in, for completion.</summary>
/// <param name="Words">The words of its command that stand before it.</param>
/// <param name="Word">What is there of it, without quotes.</param>
/// <param name="Start">Where it begins in the entry, its quotes included.</param>
/// <param name="Quote">The quote that is still open, if one is.</param>
/// <param name="IsFile">Whether it is the file of a redirection.</param>
internal sealed record PromptPlace(IReadOnlyList<string> Words, string Word, int Start, char? Quote, bool IsFile);

/// <summary>An entry that the prompt cannot take.</summary>
/// <param name="message">What is wrong, or what is missing.</param>
/// <param name="isIncomplete">Whether more text can complete it.</param>
internal sealed class PromptException(string message, bool isIncomplete = false) : Exception(message)
{
    public bool IsIncomplete { get; } = isIncomplete;
}

/// <summary>
/// Reads an entry of <c>tazel prompt</c>. The operators are those of <c>sh</c> on every platform; the quotes are those of
/// <c>tazel_custom.txt</c>, which have no escapes, so the paths of Windows need none.
/// </summary>
internal sealed class PromptLanguage
{
    private readonly string _text;
    private readonly List<PromptCommandLine> _commands = [];
    private readonly StringBuilder _word = new();
    private List<string> _words = [];
    private List<PromptRedirection> _redirections = [];
    private int _at;
    private bool _inWord;
    private bool _isQuoted;
    private PromptLink _link;

    // What the next word is for, when it is the file of a redirection; and the operator, for messages.
    private PromptRedirection? _open;
    private string _operator = "";

    // For completion: where the word begins, the quote that is open, and whether the entry ends in a comment.
    private int _begin;
    private char? _quote;
    private bool _isInComment;
    private bool _isUnfinished;

    private PromptLanguage(string text) => _text = text;

    /// <summary>The commands of <paramref name="entry"/>; none for an empty one and for one that has comments alone.</summary>
    public static IReadOnlyList<PromptCommandLine> Parse(string entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new PromptLanguage(entry).Entry();
    }

    /// <summary>The word that <paramref name="entry"/> ends in; null where no word can be completed.</summary>
    public static PromptPlace? PlaceAtEnd(string entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var language = new PromptLanguage(entry) { _isUnfinished = true };
        try
        {
            language.Scan();
        }
        catch (PromptException)
        {
            return null;
        }

        return language._isInComment ? null : new PromptPlace(language._words, language._word.ToString(),
            language._inWord ? language._begin : entry.Length, language._quote, language._open is not null);
    }

    private void Scan()
    {
        while (_at < _text.Length)
        {
            var letter = _text[_at];
            if (letter is '\n')
            {
                EndLine();
            }
            else if (char.IsWhiteSpace(letter))
            {
                EndWord();
                _at++;
            }
            else if (letter is '#' && !_inWord)
            {
                var end = _text.IndexOf('\n', _at);
                _at = end < 0 ? _text.Length : end;
                _isInComment = end < 0;
            }
            else if (letter is '"' or '\'' or '`')
            {
                Quoted(letter);
            }
            else if (letter is ';' or '&' or '|' or '<' or '>')
            {
                Operator(letter);
            }
            else
            {
                BeginWord();
                _word.Append(letter);
                _at++;
            }
        }
    }

    private List<PromptCommandLine> Entry()
    {
        Scan();
        EndWord();
        if (_open is not null)
        {
            throw new PromptException($"{_operator} needs the name of a file after it", isIncomplete: true);
        }

        if (_words.Count == 0 && _redirections.Count == 0 && _link != PromptLink.Always)
        {
            throw new PromptException($"{Name(_link)} needs a command after it", isIncomplete: true);
        }

        EndCommand(PromptLink.Always, "");
        return _commands;
    }

    private void BeginWord()
    {
        _begin = _inWord ? _begin : _at;
        _inWord = true;
    }

    private void Quoted(char quote)
    {
        BeginWord();
        var end = _text.IndexOf(quote, _at + 1);
        if (end < 0)
        {
            if (_isUnfinished)
            {
                _quote = quote;
                _word.Append(_text, _at + 1, _text.Length - _at - 1);
                _at = _text.Length;
                return;
            }

            throw new PromptException($"a closing {quote} is missing", isIncomplete: true);
        }

        _word.Append(_text, _at + 1, end - _at - 1);
        _isQuoted = true;
        _at = end + 1;
    }

    // A new line ends a command as ; does, but && and || go on behind it, and an empty line is nothing.
    private void EndLine()
    {
        EndWord();
        if (_open is not null)
        {
            throw new PromptException($"{_operator} needs the name of a file in the same line");
        }

        _at++;
        if (_words.Count > 0 || _redirections.Count > 0)
        {
            EndCommand(PromptLink.Always, "");
        }
    }

    private void Operator(char letter)
    {
        var rest = _text.AsSpan(_at);
        if (letter is '>' || rest.StartsWith("&>"))
        {
            Redirection(both: letter is '&');
            return;
        }

        EndWord();
        var link = rest.StartsWith("&&") ? PromptLink.IfSucceeded
            : rest.StartsWith("||") ? PromptLink.IfFailed
            : letter is ';' ? PromptLink.Always
            : throw new PromptException($"the prompt has no {letter}; exec '…' gives the line to a shell, and quotes make {letter} a part of a word");
        if (_open is not null)
        {
            throw new PromptException($"{_operator} needs the name of a file, and {Name(link)} stands there");
        }

        EndCommand(link, Name(link));
        _at += link == PromptLink.Always ? 1 : 2;
    }

    private void Redirection(bool both)
    {
        if (both)
        {
            EndWord();
        }

        var (output, errors) = both ? (true, true) : Redirected();
        if (_open is not null)
        {
            throw new PromptException($"{_operator} needs the name of a file, and > stands there");
        }

        var begin = _at;
        _at += both ? 2 : 1;
        var appends = _at < _text.Length && _text[_at] is '>';
        if (appends)
        {
            _at++;
        }

        _operator = (errors && !output ? "2" : "") + _text[begin.._at];
        if (_at >= _text.Length || _text[_at] is not '&')
        {
            _open = new PromptRedirection(output, errors, appends ? PromptTarget.EndOfFile : PromptTarget.File);
            return;
        }

        var to = both || appends || _at + 1 == _text.Length ? ' ' : _text[_at + 1];
        if (to is not ('1' or '2') || (_at + 2 < _text.Length && !EndsWord(_text[_at + 2])))
        {
            throw new PromptException($"{_operator}& takes 1 for standard output or 2 for standard error, as 2>&1 does");
        }

        _at += 2;
        _redirections.Add(new PromptRedirection(output, errors, to is '1' ? PromptTarget.Output : PromptTarget.Errors));
    }

    // Which output a > is about: a number right before it says so, and any other word ends there.
    private (bool Output, bool Errors) Redirected()
    {
        if (!_inWord || _isQuoted || !_word.ToString().All(char.IsAsciiDigit))
        {
            EndWord();
            return (true, false);
        }

        var number = _word.ToString();
        _word.Clear();
        _inWord = false;
        return number switch
        {
            "1" => (true, false),
            "2" => (false, true),
            _ => throw new PromptException($"{number}> leads nowhere: 1 is standard output and 2 is standard error"),
        };
    }

    private static bool EndsWord(char letter) => char.IsWhiteSpace(letter) || letter is ';' or '&' or '|' or '<' or '>';

    private void EndWord()
    {
        if (!_inWord)
        {
            return;
        }

        var word = _word.ToString();
        if (_open is null)
        {
            _words.Add(word);
        }
        else if (word.Length == 0)
        {
            throw new PromptException($"{_operator} needs the name of a file, and this one is empty");
        }
        else
        {
            _redirections.Add(_open with { File = word });
            _open = null;
        }

        _word.Clear();
        _inWord = false;
        _isQuoted = false;
    }

    private void EndCommand(PromptLink next, string before)
    {
        if (_words.Count == 0)
        {
            if (_redirections.Count > 0)
            {
                throw new PromptException("a redirection needs a command, whose output it takes");
            }

            if (before.Length > 0)
            {
                throw new PromptException($"there is no command before {before}");
            }

            return;
        }

        if (_words[0].Length == 0)
        {
            throw new PromptException("the name of the command is empty");
        }

        _commands.Add(new PromptCommandLine(_link, _words, _redirections));
        _words = [];
        _redirections = [];
        _link = next;
    }

    private static string Name(PromptLink link) => link switch
    {
        PromptLink.IfSucceeded => "&&",
        PromptLink.IfFailed => "||",
        _ => ";",
    };
}
