/* SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

#pragma once

/**
 * @brief Pre-reads @c [DotNET] and @c [Daemon] from @c $TAZEL_HOME/User/tazel_settings.txt
 *        before connecting to the daemon or spawning @c tazel-net.
 *
 * @param[in]  aIn_ppWords           The words after the program's name, up to a @c NULL.
 * @param[out] aOut_pDaemonDirectory The directory of the daemon, empty when none is set, in a
 *                                   buffer of @c TAZEL_PLATFORM_PATH bytes.
 */
void
Tazel_Settings_Read(char* const* aIn_ppWords, char* aOut_pDaemonDirectory);
