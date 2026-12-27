/* SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

#include <string.h>

#include "Tazel.Sha256.h"

#define TAZEL_SHA256_BLOCK 64U

static const uint32_t gsRounds[ 64 ] = {
        0x428A2F98U, 0x71374491U, 0xB5C0FBCFU, 0xE9B5DBA5U, 0x3956C25BU, 0x59F111F1U, 0x923F82A4U,
        0xAB1C5ED5U, 0xD807AA98U, 0x12835B01U, 0x243185BEU, 0x550C7DC3U, 0x72BE5D74U, 0x80DEB1FEU,
        0x9BDC06A7U, 0xC19BF174U, 0xE49B69C1U, 0xEFBE4786U, 0x0FC19DC6U, 0x240CA1CCU, 0x2DE92C6FU,
        0x4A7484AAU, 0x5CB0A9DCU, 0x76F988DAU, 0x983E5152U, 0xA831C66DU, 0xB00327C8U, 0xBF597FC7U,
        0xC6E00BF3U, 0xD5A79147U, 0x06CA6351U, 0x14292967U, 0x27B70A85U, 0x2E1B2138U, 0x4D2C6DFCU,
        0x53380D13U, 0x650A7354U, 0x766A0ABBU, 0x81C2C92EU, 0x92722C85U, 0xA2BFE8A1U, 0xA81A664BU,
        0xC24B8B70U, 0xC76C51A3U, 0xD192E819U, 0xD6990624U, 0xF40E3585U, 0x106AA070U, 0x19A4C116U,
        0x1E376C08U, 0x2748774CU, 0x34B0BCB5U, 0x391C0CB3U, 0x4ED8AA4AU, 0x5B9CCA4FU, 0x682E6FF3U,
        0x748F82EEU, 0x78A5636FU, 0x84C87814U, 0x8CC70208U, 0x90BEFFFAU, 0xA4506CEBU, 0xBEF9A3F7U,
        0xC67178F2U,
};

/**
 * @brief Rotates a word to the right.
 *
 * @param[in] aValue The word.
 * @param[in] aBits  The number of bits, 1 to 31.
 * @return The rotated word.
 */
static uint32_t
RotateRight(uint32_t aValue, unsigned int aBits)
{
        return ((aValue >> aBits) | (aValue << (32U - aBits)));
}

/**
 * @brief Takes one block into the state.
 *
 * @param[in,out] aInOut_pState The eight words of the state.
 * @param[in]     aIn_pBlock    The block, 64 bytes.
 */
static void
AddBlock(uint32_t* aInOut_pState, const uint8_t* aIn_pBlock)
{
        uint32_t words[ 64 ];
        uint32_t state[ 8 ];

        for(size_t index = 0U; index < 16U; index++)
        {
                const uint8_t* pWord = aIn_pBlock + index * 4U;

                words[ index ] = (uint32_t) pWord[ 0 ] << 24 | (uint32_t) pWord[ 1 ] << 16
                        | (uint32_t) pWord[ 2 ] << 8 | pWord[ 3 ];
        }

        for(size_t index = 16U; index < 64U; index++)
        {
                uint32_t early = words[ index - 15U ];
                uint32_t late  = words[ index - 2U ];

                early          = RotateRight(early, 7U) ^ RotateRight(early, 18U) ^ early >> 3;
                late           = RotateRight(late, 17U) ^ RotateRight(late, 19U) ^ late >> 10;
                words[ index ] = words[ index - 16U ] + early + words[ index - 7U ] + late;
        }

        memcpy(state, aInOut_pState, sizeof(state));

        for(size_t index = 0U; index < 64U; index++)
        {
                uint32_t e      = state[ 4 ];
                uint32_t a      = state[ 0 ];
                uint32_t choice = (e & state[ 5 ]) ^ (~e & state[ 6 ]);
                uint32_t most   = (a & state[ 1 ]) ^ (a & state[ 2 ]) ^ (state[ 1 ] & state[ 2 ]);
                uint32_t first  = state[ 7 ]
                        + (RotateRight(e, 6U) ^ RotateRight(e, 11U) ^ RotateRight(e, 25U)) + choice
                        + gsRounds[ index ] + words[ index ];
                uint32_t second = (RotateRight(a, 2U) ^ RotateRight(a, 13U) ^ RotateRight(a, 22U))
                        + most;

                memmove(state + 1, state, 7U * sizeof(*state));
                state[ 4 ] += first;
                state[ 0 ]  = first + second;
        }

        for(size_t index = 0U; index < 8U; index++)
                aInOut_pState[ index ] += state[ index ];
}

/**
 * @brief Computes the SHA-256 digest of a short text.
 *
 * @param[in]  aIn_pData    The bytes to digest.
 * @param[in]  aSize        Their number.
 * @param[out] aOut_pDigest The digest, @c TAZEL_SHA256_BYTES bytes.
 */
void
Tazel_Sha256_Compute(const uint8_t* aIn_pData, size_t aSize, uint8_t* aOut_pDigest)
{
        uint32_t state[ 8 ] = { 0x6A09E667U, 0xBB67AE85U, 0x3C6EF372U, 0xA54FF53AU,
                                0x510E527FU, 0x9B05688CU, 0x1F83D9ABU, 0x5BE0CD19U };

        uint8_t last[ 2U * TAZEL_SHA256_BLOCK ] = { 0 };

        size_t whole = aSize - aSize % TAZEL_SHA256_BLOCK;
        size_t rest  = aSize - whole;
        size_t end = rest < TAZEL_SHA256_BLOCK - 8U ? TAZEL_SHA256_BLOCK : 2U * TAZEL_SHA256_BLOCK;
        uint64_t bits = (uint64_t) aSize * 8U;

        for(size_t at = 0U; at < whole; at += TAZEL_SHA256_BLOCK)
                AddBlock(state, aIn_pData + at);

        if(rest > 0U)
                memcpy(last, aIn_pData + whole, rest);

        last[ rest ] = 0x80U;

        for(size_t index = 0U; index < 8U; index++)
                last[ end - 1U - index ] = (uint8_t) (bits >> (8U * index));

        for(size_t at = 0U; at < end; at += TAZEL_SHA256_BLOCK)
                AddBlock(state, last + at);

        for(size_t index = 0U; index < TAZEL_SHA256_BYTES; index++)
                aOut_pDigest[ index ] = (uint8_t) (state[ index / 4U ]
                                                   >> (24U - 8U * (index % 4U)));
}
