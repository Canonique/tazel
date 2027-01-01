/* SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

#include <stdbool.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "Tazel.Text.h"

#define TAZEL_TEXT_CHUNK 4096U

/**
 * @brief Appends bytes to a text; a failure is noted in it.
 *
 * @param[in,out] aInOut_pText The text.
 * @param[in]     aIn_pData    The bytes.
 * @param[in]     aSize        Their number.
 */
void
Tazel_Text_AppendBytes(Tazel_Text_tText* aInOut_pText, const char* aIn_pData, size_t aSize)
{
        if(aInOut_pText->hasFailed || aSize > TAZEL_TEXT_MAX - aInOut_pText->size)
        {
                aInOut_pText->hasFailed = true;
                return;
        }

        if(aInOut_pText->size + aSize > aInOut_pText->capacity)
        {
                size_t newCapacity = 2U * (aInOut_pText->size + aSize) + TAZEL_TEXT_CHUNK;

                char* pTemporary = realloc(aInOut_pText->pData, newCapacity);

                if(pTemporary == NULL)
                {
                        aInOut_pText->hasFailed = true;
                        return;
                }

                aInOut_pText->pData    = pTemporary;
                aInOut_pText->capacity = newCapacity;
        }

        if(aSize > 0U)
                memcpy(aInOut_pText->pData + aInOut_pText->size, aIn_pData, aSize);

        aInOut_pText->size += aSize;
}

/**
 * @brief Appends a string and the NUL that ends it.
 *
 * @param[in,out] aInOut_pText The text.
 * @param[in]     aIn_pString  The string.
 */
void
Tazel_Text_AppendString(Tazel_Text_tText* aInOut_pText, const char* aIn_pString)
{
        Tazel_Text_AppendBytes(aInOut_pText, aIn_pString, strlen(aIn_pString) + 1U);
}

/**
 * @brief Appends a number in decimal digits and a NUL.
 *
 * @param[in,out] aInOut_pText The text.
 * @param[in]     aNumber      The number.
 */
void
Tazel_Text_AppendNumber(Tazel_Text_tText* aInOut_pText, unsigned int aNumber)
{
        char digits[ 16 ];

        (void) snprintf(digits, sizeof(digits), "%u", aNumber);
        Tazel_Text_AppendString(aInOut_pText, digits);
}

bool
Tazel_Text_Join(char* aOut_pJoined, size_t aSize, const char* const* aIn_ppParts)
{
        size_t at = 0U;

        for(; *aIn_ppParts != NULL; aIn_ppParts++)
        {
                size_t length = strlen(*aIn_ppParts);

                if(length >= aSize - at)
                        return (false);

                memcpy(aOut_pJoined + at, *aIn_ppParts, length);
                at += length;
        }

        aOut_pJoined[ at ] = '\x00';
        return (true);
}
