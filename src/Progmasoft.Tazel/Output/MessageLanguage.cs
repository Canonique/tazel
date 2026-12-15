// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Progmasoft.Tazel.Output;

/// <summary>
/// The language of Tazel's user-facing messages (<c>--message-language</c> and <c>message-language</c> in
/// <c>tazel_options.txt</c>): <c>auto</c> or one of Progmaweb's eight decided languages.
/// </summary>
public enum MessageLanguage
{
    /// <summary>Resolve from the host system locale, falling back to <see cref="EnUs"/>.</summary>
    Auto,

    /// <summary>English (United States), canonical fallback.</summary>
    EnUs,

    /// <summary>French (France).</summary>
    FrFr,

    /// <summary>Portuguese (Brazil).</summary>
    PtBr,

    /// <summary>German (Germany).</summary>
    DeDe,

    /// <summary>Korean (South Korea); requires a UTF-8 terminal with CJK glyph support.</summary>
    KoKr,

    /// <summary>isiZulu (South Africa).</summary>
    ZuZa,

    /// <summary>English (Australia).</summary>
    EnAu,

    /// <summary>Russian (Russia); requires a UTF-8 terminal with Cyrillic glyph support.</summary>
    RuRu,
}

/// <summary>Localized labels used by <see cref="Reporter"/> in rich terminal output.</summary>
/// <param name="Error">Label for error headings.</param>
/// <param name="Warning">Label for warning headings.</param>
/// <param name="Help">Label for help/hint lines.</param>
/// <param name="Success">Label for success headings.</param>
internal sealed record MessageLabels(string Error, string Warning, string Help, string Success);

/// <summary>
/// Parsing, system-locale resolution, terminal capability checks, and localized labels for
/// <see cref="MessageLanguage"/>.
/// </summary>
public static class MessageLanguages
{
    private static readonly Dictionary<string, MessageLanguage> ByTag = new(StringComparer.Ordinal)
    {
        ["auto"] = MessageLanguage.Auto,
        ["en-us"] = MessageLanguage.EnUs,
        ["fr-fr"] = MessageLanguage.FrFr,
        ["pt-br"] = MessageLanguage.PtBr,
        ["de-de"] = MessageLanguage.DeDe,
        ["ko-kr"] = MessageLanguage.KoKr,
        ["zu-za"] = MessageLanguage.ZuZa,
        ["en-au"] = MessageLanguage.EnAu,
        ["ru-ru"] = MessageLanguage.RuRu,
    };

    private static readonly Dictionary<MessageLanguage, string> TagsByLanguage = new()
    {
        [MessageLanguage.Auto] = "auto",
        [MessageLanguage.EnUs] = "en-us",
        [MessageLanguage.FrFr] = "fr-fr",
        [MessageLanguage.PtBr] = "pt-br",
        [MessageLanguage.DeDe] = "de-de",
        [MessageLanguage.KoKr] = "ko-kr",
        [MessageLanguage.ZuZa] = "zu-za",
        [MessageLanguage.EnAu] = "en-au",
        [MessageLanguage.RuRu] = "ru-ru",
    };

    private static readonly Dictionary<string, MessageLanguage> ByPrimarySubtag = new(StringComparer.Ordinal)
    {
        ["en"] = MessageLanguage.EnUs,
        ["fr"] = MessageLanguage.FrFr,
        ["pt"] = MessageLanguage.PtBr,
        ["de"] = MessageLanguage.DeDe,
        ["ko"] = MessageLanguage.KoKr,
        ["zu"] = MessageLanguage.ZuZa,
        ["ru"] = MessageLanguage.RuRu,
    };

    private static readonly MessageLabels DefaultLabels = new("error", "warning", "help", "success");

    private static readonly Dictionary<MessageLanguage, MessageLabels> LabelsByLanguage = new()
    {
        [MessageLanguage.FrFr] = new("erreur", "avertissement", "aide", "succès"),
        [MessageLanguage.PtBr] = new("erro", "aviso", "ajuda", "sucesso"),
        [MessageLanguage.DeDe] = new("Fehler", "Warnung", "Hilfe", "Erfolg"),
        [MessageLanguage.KoKr] = new("오류", "경고", "도움말", "성공"),
        [MessageLanguage.ZuZa] = new("iphutha", "isixwayiso", "usizo", "impumelelo"),
        [MessageLanguage.EnAu] = DefaultLabels,
        [MessageLanguage.RuRu] = new("ошибка", "предупреждение", "справка", "успех"),
    };

    /// <summary>Accepted values for <c>--message-language</c> and <c>message-language</c> in <c>tazel_options.txt</c>.</summary>
    public static IReadOnlyList<string> CliValues { get; } =
        ["auto", "en-us", "fr-fr", "pt-br", "de-de", "ko-kr", "zu-za", "en-au", "ru-ru"];

    /// <summary>The canonical lowercase tag of <paramref name="language"/>.</summary>
    public static string Tag(MessageLanguage language) =>
        TagsByLanguage.GetValueOrDefault(language, "en-us");

    /// <summary>Parses a case-insensitive language tag (<c>auto</c>, <c>en-us</c>, <c>fr-FR</c>, <c>pt_BR</c>, etc.).</summary>
    public static bool TryParse(string? text, out MessageLanguage language)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            language = default;
            return false;
        }

        var normalized = text.Trim().Replace('_', '-').ToLowerInvariant();
        return ByTag.TryGetValue(normalized, out language);
    }

    /// <summary>
    /// Resolves a concrete language (never <see cref="MessageLanguage.Auto"/>) from system locale variables
    /// following UsineTazel's rules, with <see cref="MessageLanguage.EnUs"/> as the fallback for <c>C</c>/<c>POSIX</c>
    /// and any unsupported locale.
    /// </summary>
    public static MessageLanguage ResolveFromSystemLocale(
        string? lcAll, string? lcMessages, string? lang, string? uiCultureName)
    {
        var raw = FirstNonEmpty(lcAll, lcMessages, lang, uiCultureName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return MessageLanguage.EnUs;
        }

        var cleaned = StripLocaleSuffixes(raw.Trim());
        if (cleaned.Length == 0 ||
            string.Equals(cleaned, "c", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleaned, "posix", StringComparison.OrdinalIgnoreCase))
        {
            return MessageLanguage.EnUs;
        }

        var normalized = cleaned.Replace('_', '-').ToLowerInvariant();
        if (TryParse(normalized, out var exact) && exact != MessageLanguage.Auto)
        {
            return exact;
        }

        var dash = normalized.IndexOf('-', StringComparison.Ordinal);
        var primary = dash >= 0 ? normalized[..dash] : normalized;
        return ByPrimarySubtag.GetValueOrDefault(primary, MessageLanguage.EnUs);
    }

    /// <summary>Whether <paramref name="language"/> uses a non-Latin script (Hangul or Cyrillic).</summary>
    public static bool RequiresNonLatinScript(MessageLanguage language) =>
        language is MessageLanguage.KoKr or MessageLanguage.RuRu;

    /// <summary>
    /// Checks whether the output target can render <paramref name="language"/> without mojibake.
    /// Structured formats (<c>jsonl</c>, <c>xml</c>) are always UTF-8; non-Latin languages on plain terminals
    /// require UTF-8 output encoding and a non-dumb terminal (and for <c>ko-kr</c>, not the basic Linux VT).
    /// </summary>
    public static bool TerminalSupportsLanguage(
        MessageLanguage language, bool isUtf8Encoding, string? term, bool isStructuredFormat)
    {
        if (isStructuredFormat || !RequiresNonLatinScript(language))
        {
            return true;
        }

        if (!isUtf8Encoding)
        {
            return false;
        }

        if (string.Equals(term, "dumb", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (language == MessageLanguage.KoKr && string.Equals(term, "linux", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves the effective concrete <see cref="MessageLanguage"/> (never <see cref="MessageLanguage.Auto"/>),
    /// applying precedence: CLI <c>--message-language</c> &gt; <c>tazel_options.txt</c> <c>message-language</c>
    /// &gt; system locale, then falling back to <see cref="MessageLanguage.EnUs"/> if the terminal cannot render
    /// the script.
    /// </summary>
    internal static MessageLanguage ResolveEffective(
        MessageLanguage? cliChoice,
        MessageLanguage? optionsChoice,
        MessageFormat format,
        Func<string, string?>? getEnv = null,
        bool? isUtf8Encoding = null,
        string? uiCultureName = null)
    {
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        MessageLanguage chosen;
        if (cliChoice is { } fromCli)
        {
            chosen = fromCli == MessageLanguage.Auto
                ? ResolveFromSystemLocale(env("LC_ALL"), env("LC_MESSAGES"), env("LANG"), uiCultureName ?? CultureInfo.CurrentUICulture.Name)
                : fromCli;
        }
        else if (optionsChoice is { } fromOptions && fromOptions != MessageLanguage.Auto)
        {
            chosen = fromOptions;
        }
        else
        {
            chosen = ResolveFromSystemLocale(env("LC_ALL"), env("LC_MESSAGES"), env("LANG"), uiCultureName ?? CultureInfo.CurrentUICulture.Name);
        }

        var structured = format is MessageFormat.Jsonl or MessageFormat.Xml;
        var utf8 = isUtf8Encoding ?? (Console.OutputEncoding.CodePage == Encoding.UTF8.CodePage);
        return TerminalSupportsLanguage(chosen, utf8, env("TERM"), structured)
            ? chosen
            : MessageLanguage.EnUs;
    }

    /// <summary>Returns localized rich-stdio labels for <paramref name="language"/>.</summary>
    internal static MessageLabels LabelsFor(MessageLanguage language) =>
        LabelsByLanguage.GetValueOrDefault(language, DefaultLabels);

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string StripLocaleSuffixes(string locale)
    {
        var cut = locale.IndexOfAny(['.', '@']);
        return cut >= 0 ? locale[..cut] : locale;
    }
}
