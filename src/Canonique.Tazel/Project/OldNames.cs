// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Canonique.Tazel.Project;

/// <summary>
/// The names of Tazel's namespaces before 0.8.0, <c>Progmasoft.Tazel</c>, in project files. As renamed options, they keep
/// working through 0.8.x and 0.9.x with a warning, and are removed in 1.0.0.
/// </summary>
internal static class OldNames
{
    private const string Before = "Progmasoft";
    private const string Now = "Canonique";

    /// <summary>
    /// Whether <paramref name="code"/> has the old name anywhere, a comment included: a look at the text, so that a file
    /// whose compiled form is kept does not start the compiler.
    /// </summary>
    public static bool In(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        for (var at = code.IndexOf(Before, StringComparison.Ordinal); at >= 0;
             at = code.IndexOf(Before, at + Before.Length, StringComparison.Ordinal))
        {
            // C# allows white space around the dot of a name.
            var rest = code.AsSpan(at + Before.Length).TrimStart();
            if (rest.StartsWith(".") && rest[1..].TrimStart().StartsWith("Tazel", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <paramref name="code"/> with <c>Progmasoft.Tazel</c> written as <c>Canonique.Tazel</c> wherever it is a name of the
    /// code; strings, comments and a member <c>Tazel</c> of something the file itself calls <c>Progmasoft</c> stay as they
    /// are. No line moves.
    /// </summary>
    public static string Rewrite(string code)
    {
        if (!In(code))
        {
            return code;
        }

        var root = CSharpSyntaxTree.ParseText(code, CSharpParseOptions.Default.WithKind(SourceCodeKind.Script)).GetRoot();
        var named = root.DescendantTokens().Where(token => token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText == Before).ToList();
        // An identifier that is not a use of a name declares one: a variable, a parameter, a method.
        var declared = named.Exists(token => token.Parent is not IdentifierNameSyntax);
        var changes = named
            .Where(token => !(declared && token.Parent?.Parent is MemberAccessExpressionSyntax) &&
                !token.GetPreviousToken().IsKind(SyntaxKind.DotToken) &&
                token.GetNextToken() is var dot && dot.IsKind(SyntaxKind.DotToken) && dot.GetNextToken().ValueText == "Tazel")
            .Select(token => new TextChange(token.Span, Now));
        return SourceText.From(code).WithChanges(changes).ToString();
    }
}
