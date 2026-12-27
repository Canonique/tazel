/* SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

#pragma once

#include <stddef.h>
#include <stdint.h>

#define TAZEL_SHA256_BYTES 32U

/**
 * @brief Computes the SHA-256 digest of a short text.
 *
 * @param[in]  aIn_pData   The bytes to digest.
 * @param[in]  aSize       Their number.
 * @param[out] aOut_pDigest The digest, @c TAZEL_SHA256_BYTES bytes.
 */
void
Tazel_Sha256_Compute(const uint8_t* aIn_pData, size_t aSize, uint8_t* aOut_pDigest);
