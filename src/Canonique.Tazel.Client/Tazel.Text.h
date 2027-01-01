/* SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

#pragma once

#include <stdbool.h>
#include <stddef.h>

/* The most that the daemon takes as one request. */
#define TAZEL_TEXT_MAX (4U * 1024U * 1024U)

/* Bytes that grow. A failure is noted in it, so that only the end has to look. */
typedef struct Tazel_Text_Text
{
        char*  pData;
        size_t size;
        size_t capacity;
        bool   hasFailed;
} Tazel_Text_tText;

/**
 * @brief Appends bytes to a text; a failure is noted in it.
 *
 * @param[in,out] aInOut_pText The text.
 * @param[in]     aIn_pData    The bytes.
 * @param[in]     aSize        Their number.
 */
void
Tazel_Text_AppendBytes(Tazel_Text_tText* aInOut_pText, const char* aIn_pData, size_t aSize);

/**
 * @brief Appends a string and the NUL that ends it.
 *
 * @param[in,out] aInOut_pText The text.
 * @param[in]     aIn_pString  The string.
 */
void
Tazel_Text_AppendString(Tazel_Text_tText* aInOut_pText, const char* aIn_pString);

/**
 * @brief Appends a number in decimal digits and a NUL.
 *
 * @param[in,out] aInOut_pText The text.
 * @param[in]     aNumber      The number.
 */
void
Tazel_Text_AppendNumber(Tazel_Text_tText* aInOut_pText, unsigned int aNumber);

/**
 * @brief Puts texts one after the other, such as the parts of a path.
 *
 * @param[out] aOut_pJoined The whole, with a NUL at its end.
 * @param[in]  aSize        The size of its buffer.
 * @param[in]  aIn_ppParts  The parts, up to a @c NULL.
 * @return false when they do not fit.
 */
bool
Tazel_Text_Join(char* aOut_pJoined, size_t aSize, const char* const* aIn_ppParts);
