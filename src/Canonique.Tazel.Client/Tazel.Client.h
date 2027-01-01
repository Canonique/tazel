/* SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

#pragma once

/**
 * @brief Runs Tazel: in the daemon that runs already, or else as the .NET program.
 *
 * @param[in] aIn_ppWords The words of the command line, the program's name first, up to a @c NULL.
 * @return The exit status of the command.
 */
int
Tazel_Client_Run(char** aIn_ppWords);
