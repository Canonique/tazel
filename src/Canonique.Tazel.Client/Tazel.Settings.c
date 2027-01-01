/* SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "Tazel.Platform.h"
#include "Tazel.Settings.h"

/**
 * @brief Whether command-line options disable reading the user's @c tazel_settings.txt.
 *
 * @param[in] aIn_ppWords The words after the program's name, up to a @c NULL.
 * @return true when @c --nooptions or @c --nouser-options appears before @c --.
 */
static bool
SkipsUserSettings(char* const* aIn_ppWords)
{
        for(size_t index = 0U;
            aIn_ppWords[ index ] != NULL && strcmp(aIn_ppWords[ index ], "--") != 0;
            index++)
        {
                if(strcmp(aIn_ppWords[ index ], "--nooptions") == 0
                   || strcmp(aIn_ppWords[ index ], "--nouser-options") == 0)
                        return (true);
        }

        return (false);
}

/**
 * @brief Parses a Tazel size value (unsuffixed = bytes; B, K, M, G, T) into bytes.
 *
 * @param[in]  aIn_pText   The value text.
 * @param[out] aOut_pBytes Parsed byte count.
 * @return true on a valid non-overflowing size.
 */
static bool
ParseSizeBytes(const char* aIn_pText, uint64_t* aOut_pBytes)
{
        size_t length = strlen(aIn_pText);

        if(length == 0U)
                return (false);

        uint64_t multiplier = 1ULL;
        char     last       = aIn_pText[ length - 1U ];

        if(last == 'B' || last == 'b')
        {
                multiplier = 1ULL;
                length--;
        } else if(last == 'K' || last == 'k')
        {
                multiplier = 1024ULL;
                length--;
        } else if(last == 'M' || last == 'm')
        {
                multiplier = 1024ULL * 1024ULL;
                length--;
        } else if(last == 'G' || last == 'g')
        {
                multiplier = 1024ULL * 1024ULL * 1024ULL;
                length--;
        } else if(last == 'T' || last == 't')
        {
                multiplier = 1024ULL * 1024ULL * 1024ULL * 1024ULL;
                length--;
        }

        if(length == 0U)
                return (false);

        uint64_t value = 0ULL;

        for(size_t index = 0U; index < length; index++)
        {
                char ch = aIn_pText[ index ];

                if(ch < '0' || ch > '9')
                        return (false);

                uint64_t digit = (uint64_t) (ch - '0');

                if(value > (UINT64_MAX - digit) / 10ULL)
                        return (false);

                value = value * 10ULL + digit;
        }

        if(value > UINT64_MAX / multiplier)
                return (false);

        *aOut_pBytes = value * multiplier;
        return (true);
}

/**
 * @brief Whether a character is a space or a tab.
 *
 * @param[in] aCharacter The character.
 * @return true for a space or a tab.
 */
static bool
IsBlank(char aCharacter)
{
        return (aCharacter == ' ' || aCharacter == '\t');
}

/**
 * @brief Copies a quoted INI value without its quotes; a backslash escapes in double quotes only.
 *
 * @param[in]  aIn_pRaw    The text after the first quote.
 * @param[in]  aQuote      The quote that ends the value.
 * @param[out] aOut_pValue Output buffer.
 * @param[in]  aSize       Output buffer capacity.
 */
static void
CopyQuoted(const char* aIn_pRaw, char aQuote, char* aOut_pValue, size_t aSize)
{
        size_t out = 0U;

        while(*aIn_pRaw != '\x00' && *aIn_pRaw != aQuote && out + 1U < aSize)
        {
                if(aQuote == '"' && *aIn_pRaw == '\\'
                   && (aIn_pRaw[ 1 ] == '"' || aIn_pRaw[ 1 ] == '\\'))
                        aIn_pRaw++;

                aOut_pValue[ out++ ] = *aIn_pRaw++;
        }

        aOut_pValue[ out ] = '\x00';
}

/**
 * @brief Extracts an INI value (handling quotes and inline @c # comments after whitespace).
 *
 * @param[in]  aIn_pRaw    Raw text after @c =.
 * @param[out] aOut_pValue Output buffer.
 * @param[in]  aSize       Output buffer capacity.
 */
static void
ExtractIniValue(const char* aIn_pRaw, char* aOut_pValue, size_t aSize)
{
        while(IsBlank(*aIn_pRaw))
                aIn_pRaw++;

        if(*aIn_pRaw == '"' || *aIn_pRaw == '\'')
        {
                CopyQuoted(aIn_pRaw + 1, *aIn_pRaw, aOut_pValue, aSize);
                return;
        }

        size_t out = 0U;

        while(aIn_pRaw[ out ] != '\x00' && aIn_pRaw[ out ] != '\r' && aIn_pRaw[ out ] != '\n'
              && out + 1U < aSize)
        {
                if(aIn_pRaw[ out ] == '#' && out > 0U && IsBlank(aIn_pRaw[ out - 1U ]))
                        break;

                aOut_pValue[ out ] = aIn_pRaw[ out ];
                out++;
        }

        while(out > 0U && IsBlank(aOut_pValue[ out - 1U ]))
                out--;

        aOut_pValue[ out ] = '\x00';
}

/**
 * @brief Sets a @c DOTNET_* GC heap environment variable from @c [DotNET] if not already set.
 *
 * @param[in] aIn_pKey   Setting key under @c [DotNET].
 * @param[in] aIn_pValue Parsed value text.
 */
static void
ApplyDotnetSetting(const char* aIn_pKey, const char* aIn_pValue)
{
        static const char* const spByteKeys[] = {
                "GCHeapHardLimit",
                "GCHeapHardLimitSOH",
                "GCHeapHardLimitLOH",
                "GCHeapHardLimitPOH",
        };
        static const char* const spPercentKeys[] = {
                "GCHeapHardLimitPercent",
                "GCHeapHardLimitSOHPercent",
                "GCHeapHardLimitLOHPercent",
                "GCHeapHardLimitPOHPercent",
        };

        char envName[ 64 ];
        char hexValue[ 32 ];

        for(size_t index = 0U; index < sizeof(spByteKeys) / sizeof(*spByteKeys); index++)
        {
                if(strcmp(aIn_pKey, spByteKeys[ index ]) != 0)
                        continue;

                uint64_t bytes = 0ULL;

                if(ParseSizeBytes(aIn_pValue, &bytes))
                {
                        (void) snprintf(envName, sizeof(envName), "DOTNET_%s", spByteKeys[ index ]);
                        (void) snprintf(hexValue,
                                        sizeof(hexValue),
                                        "%llX",
                                        (unsigned long long) bytes);
                        Tazel_Platform_SetDefault(envName, hexValue);
                }

                return;
        }

        for(size_t index = 0U; index < sizeof(spPercentKeys) / sizeof(*spPercentKeys); index++)
        {
                if(strcmp(aIn_pKey, spPercentKeys[ index ]) != 0)
                        continue;

                char*              pEnd    = NULL;
                unsigned long long percent = strtoull(aIn_pValue, &pEnd, 10);

                if(pEnd != aIn_pValue && *pEnd == '\x00' && percent >= 1ULL && percent <= 100ULL)
                {
                        (void) snprintf(envName,
                                        sizeof(envName),
                                        "DOTNET_%s",
                                        spPercentKeys[ index ]);
                        (void) snprintf(hexValue, sizeof(hexValue), "%llX", percent);
                        Tazel_Platform_SetDefault(envName, hexValue);
                }

                return;
        }
}

/** The sections of @c tazel_settings.txt that the client reads. */
enum SettingsSection
{
        SETTINGS_SECTION_OTHER,
        SETTINGS_SECTION_DOTNET,
        SETTINGS_SECTION_DAEMON,
};

/**
 * @brief Finds the directory of the user's own settings, @c $TAZEL_HOME/User.
 *
 * @param[out] aOut_pDirectory Output buffer of @c TAZEL_PLATFORM_PATH bytes.
 * @return The length of the path, or 0 when there is none that fits.
 */
static size_t
FindUserDirectory(char* aOut_pDirectory)
{
        const char* pBase = Tazel_Platform_FindVariable("TAZEL_HOME");
        const char* pRest = TAZEL_PLATFORM_SEPARATOR "User";

        if(pBase == NULL)
        {
                pBase = Tazel_Platform_FindVariable(TAZEL_PLATFORM_HOME);
                pRest = TAZEL_PLATFORM_SEPARATOR ".Tazel" TAZEL_PLATFORM_SEPARATOR "User";
        }

        if(pBase == NULL || !Tazel_Platform_IsAbsolute(pBase))
                return (0U);

        const char* const parts[] = { pBase, pRest, NULL };

        return (Tazel_Text_Join(aOut_pDirectory, TAZEL_PLATFORM_PATH, parts)
                        ? strlen(aOut_pDirectory)
                        : 0U);
}

/**
 * @brief Cuts the text at an end character, and the blanks before that off.
 *
 * @param[in,out] aInOut_pText The text.
 * @param[in]     aEnd         The character it is cut at.
 * @return What stands after the end character, or @c NULL when it is not there.
 */
static char*
CutAt(char* aInOut_pText, char aEnd)
{
        char* pEnd = strchr(aInOut_pText, aEnd);

        if(pEnd == NULL)
                return (NULL);

        char* pAfter = pEnd + 1;

        while(pEnd > aInOut_pText && IsBlank(pEnd[ -1 ]))
                pEnd--;

        *pEnd = '\x00';
        return (pAfter);
}

/**
 * @brief Reads the header of a section.
 *
 * @param[in,out] aInOut_pName The text after the opening bracket.
 * @return The section.
 */
static enum SettingsSection
ReadSection(char* aInOut_pName)
{
        while(IsBlank(*aInOut_pName))
                aInOut_pName++;

        if(CutAt(aInOut_pName, ']') == NULL)
                return (SETTINGS_SECTION_OTHER);

        if(strcmp(aInOut_pName, "DotNET") == 0)
                return (SETTINGS_SECTION_DOTNET);

        return (strcmp(aInOut_pName, "Daemon") == 0 ? SETTINGS_SECTION_DAEMON
                                                    : SETTINGS_SECTION_OTHER);
}

/**
 * @brief Keeps the directory of the daemon; one that does not fit counts as none.
 *
 * @param[in] aIn_pUserDirectory The directory of the settings, which a relative one starts at.
 * @param[in] aLength            The length of that directory.
 * @param[in] aIn_pValue         The value of @c Directory.
 * @param[out] aOut_pKept        The directory, in a buffer of @c TAZEL_PLATFORM_PATH bytes.
 */
static void
KeepDaemonDirectory(const char* aIn_pUserDirectory,
                    size_t      aLength,
                    const char* aIn_pValue,
                    char*       aOut_pKept)
{
        size_t length = strlen(aIn_pValue);
        size_t before = Tazel_Platform_IsAbsolute(aIn_pValue) ? 0U : aLength + 1U;

        aOut_pKept[ 0 ] = '\x00';

        if(length == 0U || before + length >= TAZEL_PLATFORM_PATH)
                return;

        if(before > 0U)
        {
                memcpy(aOut_pKept, aIn_pUserDirectory, aLength);
                aOut_pKept[ aLength ] = TAZEL_PLATFORM_SEPARATOR[ 0 ];
        }

        memcpy(aOut_pKept + before, aIn_pValue, length + 1U);
}

/**
 * @brief Pre-reads @c [DotNET] and @c [Daemon] from @c $TAZEL_HOME/User/tazel_settings.txt
 *        before connecting to the daemon or spawning @c tazel-net.
 *
 * @param[in]  aIn_ppWords           The words after the program's name, up to a @c NULL.
 * @param[out] aOut_pDaemonDirectory The directory of the daemon, empty when none is set, in a
 *                                   buffer of @c TAZEL_PLATFORM_PATH bytes.
 */
void
Tazel_Settings_Read(char* const* aIn_ppWords, char* aOut_pDaemonDirectory)
{
        char directory[ TAZEL_PLATFORM_PATH ];
        char path[ TAZEL_PLATFORM_PATH + sizeof("/tazel_settings.txt") ];
        char line[ 2048 ];
        char value[ 1024 ];

        size_t length = SkipsUserSettings(aIn_ppWords) ? 0U : FindUserDirectory(directory);

        aOut_pDaemonDirectory[ 0 ] = '\x00';

        if(length == 0U)
                return;

        (void) snprintf(path, sizeof(path), "%s/tazel_settings.txt", directory);

        FILE* pFile = Tazel_Platform_Open(path);

        if(pFile == NULL)
                return;

        enum SettingsSection section = SETTINGS_SECTION_OTHER;

        while(fgets(line, (int) sizeof(line), pFile) != NULL)
        {
                char* pText = line;

                while(IsBlank(*pText))
                        pText++;

                if(*pText == '#' || *pText == ';')
                        continue;

                if(*pText == '[')
                {
                        section = ReadSection(pText + 1);
                        continue;
                }

                const char* pRaw = CutAt(pText, '=');

                if(pRaw == NULL || section == SETTINGS_SECTION_OTHER)
                        continue;

                ExtractIniValue(pRaw, value, sizeof(value));

                if(section == SETTINGS_SECTION_DOTNET)
                        ApplyDotnetSetting(pText, value);
                else if(strcmp(pText, "Directory") == 0)
                        KeepDaemonDirectory(directory, length, value, aOut_pDaemonDirectory);
        }

        (void) fclose(pFile);
}
