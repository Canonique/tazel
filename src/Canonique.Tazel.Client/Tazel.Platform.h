/* SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

/*
 * What differs between the systems. Each has a file of its own: Tazel.Platform.Posix.c for Linux
 * and macOS, and Tazel.Platform.Windows.c. That file also has the function that the system starts,
 * which calls Tazel_Client_Run. All text is UTF-8.
 */

#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>

#include "Tazel.Text.h"

/* The room for a path, with the NUL at its end. */
#define TAZEL_PLATFORM_PATH 4096U

/* The variable with the home directory of the user, and what stands between two directories. */
#ifdef _WIN32
#    define TAZEL_PLATFORM_HOME      "USERPROFILE"
#    define TAZEL_PLATFORM_SEPARATOR "\\"
#else
#    define TAZEL_PLATFORM_HOME      "HOME"
#    define TAZEL_PLATFORM_SEPARATOR "/"
#endif

/* The exit status of a command that the user stopped. */
#define TAZEL_PLATFORM_CANCELLED 130

/* A connection to the daemon: a socket of the system. */
#ifdef _WIN32
typedef uintptr_t Tazel_Platform_tConnection;

#    define TAZEL_PLATFORM_NO_CONNECTION UINTPTR_MAX
#else
typedef int Tazel_Platform_tConnection;

#    define TAZEL_PLATFORM_NO_CONNECTION (-1)
#endif

/* Standard output as the command of the daemon sees it. */
typedef struct Tazel_Platform_Terminal
{
        bool         isTerminal;
        unsigned int columns;
        unsigned int rows;
} Tazel_Platform_tTerminal;

/* What tells a file from another version of it. */
typedef struct Tazel_Platform_FileState
{
        long long size;
        /* In steps of 100 ns since 1970, as .NET counts. */
        long long ticks;
} Tazel_Platform_tFileState;

/**
 * @brief Finds the absolute path of this program, with no symbolic link in it.
 *
 * @param[out] aOut_pPath      The path, in a buffer of @c TAZEL_PLATFORM_PATH bytes.
 * @param[out] aOut_pDirectory Its directory, in a buffer of the same size.
 * @return false when the system does not tell.
 */
bool
Tazel_Platform_FindProgram(char* aOut_pPath, char* aOut_pDirectory);

/**
 * @brief Finds the working directory.
 *
 * @param[out] aOut_pPath The path, in a buffer of @c TAZEL_PLATFORM_PATH bytes.
 * @return false when it is gone.
 */
bool
Tazel_Platform_FindWorkingDirectory(char* aOut_pPath);

/**
 * @brief Finds the directory in which Tazel keeps its daemon when nobody names one.
 *
 * It is that of .NET's LocalApplicationData with Tazel/Daemon below it, as in DaemonConfig.
 *
 * @param[out] aOut_pPath The path, in a buffer of @c TAZEL_PLATFORM_PATH bytes.
 * @return false when there is none, or none that fits.
 */
bool
Tazel_Platform_FindDaemonDirectory(char* aOut_pPath);

/**
 * @brief Whether a path is absolute.
 *
 * @param[in] aIn_pPath The path.
 * @return true when it is.
 */
bool
Tazel_Platform_IsAbsolute(const char* aIn_pPath);

/**
 * @brief The value of a variable, or @c NULL when it is missing or empty.
 *
 * @param[in] aIn_pName The name.
 * @return The value, which belongs to the environment.
 */
const char*
Tazel_Platform_FindVariable(const char* aIn_pName);

/**
 * @brief Sets a variable that is not set yet, for the program that this one starts.
 *
 * @param[in] aIn_pName  The name.
 * @param[in] aIn_pValue The value.
 */
void
Tazel_Platform_SetDefault(const char* aIn_pName, const char* aIn_pValue);

/**
 * @brief Appends the name and the value of every variable.
 *
 * @param[in,out] aInOut_pText The text.
 */
void
Tazel_Platform_AppendEnvironment(Tazel_Text_tText* aInOut_pText);

/**
 * @brief Opens a file to read it.
 *
 * @param[in] aIn_pPath The path.
 * @return The file, or @c NULL.
 */
FILE*
Tazel_Platform_Open(const char* aIn_pPath);

/**
 * @brief Finds the size and the time of a file.
 *
 * @param[in]  aIn_pPath   The path.
 * @param[out] aOut_pState Both.
 * @return false when there is no such file.
 */
bool
Tazel_Platform_FindState(const char* aIn_pPath, Tazel_Platform_tFileState* aOut_pState);

/**
 * @brief Looks at standard output.
 *
 * @param[out] aOut_pTerminal What it is; 80 columns and 24 rows when nobody knows.
 */
void
Tazel_Platform_FindTerminal(Tazel_Platform_tTerminal* aOut_pTerminal);

/**
 * @brief Whether a daemon would not do what this process was started to do.
 *
 * It runs as the user who started it and with the priority it was started with, so a command under @c sudo or @c nice
 * would get neither. @c DaemonStart.IsOnItsOwn says the same.
 *
 * @return true when the command has to run in a process of its own.
 */
bool
Tazel_Platform_IsOnItsOwn(void);

/**
 * @brief Whether the locale's characters are UTF-8, as they are when it names none.
 *
 * @return true for UTF-8.
 */
bool
Tazel_Platform_IsUtf8(void);

/**
 * @brief Connects to the socket of the daemon.
 *
 * @param[in] aIn_pPath The path of the socket.
 * @return The connection, or @c TAZEL_PLATFORM_NO_CONNECTION.
 */
Tazel_Platform_tConnection
Tazel_Platform_Connect(const char* aIn_pPath);

/**
 * @brief Ends a connection.
 *
 * @param[in] aConnection The connection.
 */
void
Tazel_Platform_Disconnect(Tazel_Platform_tConnection aConnection);

/**
 * @brief Sends all bytes.
 *
 * @param[in] aConnection Where to.
 * @param[in] aIn_pData   The bytes.
 * @param[in] aSize       Their number.
 * @return true when all were sent.
 */
bool
Tazel_Platform_Send(Tazel_Platform_tConnection aConnection, const char* aIn_pData, size_t aSize);

/**
 * @brief Reads exactly the given number of bytes.
 *
 * @param[in]  aConnection Where from.
 * @param[out] aOut_pData  The bytes.
 * @param[in]  aSize       Their number.
 * @return true when all were read, false when the connection ended or failed before.
 */
bool
Tazel_Platform_Receive(Tazel_Platform_tConnection aConnection, char* aOut_pData, size_t aSize);

/**
 * @brief Writes output of the command to standard output or standard error.
 *
 * A reader that is gone is no failure: the daemon ends the command as it sees fit. After a
 * cancellation a reader that has stopped, such as a pager, is not waited for without end.
 *
 * @param[in] aIsError  Whether it is for standard error.
 * @param[in] aIn_pData The bytes.
 * @param[in] aSize     Their number.
 * @return false when the reader did not go on in time after a cancellation.
 */
bool
Tazel_Platform_Forward(bool aIsError, const char* aIn_pData, size_t aSize);

/**
 * @brief From now on Ctrl+C does not end this process, and is remembered.
 */
void
Tazel_Platform_BeginInterrupts(void);

/**
 * @brief Passes interrupts on to the daemon, one that came before too.
 *
 * At the third one this process ends: the daemon may hang, and then nothing would answer.
 *
 * @param[in] aConnection The connection, on which the whole request was sent.
 */
void
Tazel_Platform_PassInterrupts(Tazel_Platform_tConnection aConnection);

/**
 * @brief Ends what @c Tazel_Platform_BeginInterrupts began.
 */
void
Tazel_Platform_EndInterrupts(void);

/**
 * @brief Whether the user stopped the command.
 *
 * @return true after an interrupt.
 */
bool
Tazel_Platform_WasCancelled(void);

/**
 * @brief Runs Tazel itself, the .NET program @c tazel-net, in place of this one.
 *
 * @param[in] aIn_pDirectory The directory of the program.
 * @param[in] aIn_ppWords    The words of the command line, the program's name first.
 * @return The exit status, when this process is still there to have one.
 */
int
Tazel_Platform_RunTazel(const char* aIn_pDirectory, char** aIn_ppWords);
