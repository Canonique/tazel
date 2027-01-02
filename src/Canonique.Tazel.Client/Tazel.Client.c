/* SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

/*
 * The program that a user starts as `tazel`. It hands a command to the daemon
 * that runs already, and passes on what comes back. Everything else, and whatever the daemon does
 * not take, is for Tazel itself: the .NET program `tazel-net` in the same directory, which then
 * takes the place of this process. The other side is in src/Canonique.Tazel/Daemon:
 * DaemonRunRequest and DaemonFrames. What differs between the systems is behind Tazel.Platform.h.
 */

#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "Tazel.Client.h"
#include "Tazel.Platform.h"
#include "Tazel.Settings.h"
#include "Tazel.Sha256.h"
#include "Tazel.Text.h"

#define TAZEL_CLIENT_VERSION   "1"
#define TAZEL_CLIENT_MAX_FRAME (1024U * 1024U)
#define TAZEL_CLIENT_HEADER    5U
#define TAZEL_CLIENT_HEAD      1024U

typedef enum FrameKind
{
        kFrameOutput   = 1,
        kFrameError    = 2,
        kFrameExit     = 3,
        kFrameWaiting  = 4,
        kFrameDeclined = 5,
        kFrameAccepted = 6,
} tFrameKind;

/**
 * @brief Reads four bytes as a number, the lowest first.
 *
 * @param[in] aIn_pBytes The bytes.
 * @return The number.
 */
static uint32_t
ReadNumber(const unsigned char* aIn_pBytes)
{
        return ((uint32_t) aIn_pBytes[ 0 ] | (uint32_t) aIn_pBytes[ 1 ] << 8
                | (uint32_t) aIn_pBytes[ 2 ] << 16 | (uint32_t) aIn_pBytes[ 3 ] << 24);
}

/**
 * @brief Whether a word is a command that the daemon runs.
 *
 * @param[in] aIn_pWord The word.
 * @return true for such a command.
 */
static bool
IsCommand(const char* aIn_pWord)
{
        return (strcmp(aIn_pWord, "build") == 0 || strcmp(aIn_pWord, "test") == 0
                || strcmp(aIn_pWord, "query") == 0);
}

/**
 * @brief Whether the daemon may take a command line; it declines what it does not run.
 *
 * @param[in] aIn_ppWords The words after the program's name, up to a @c NULL.
 * @return true when it may.
 */
static bool
CanDaemonTake(char* const* aIn_ppWords)
{
        bool hasCommand = false;

        if(aIn_ppWords[ 0 ] == NULL
           || (!IsCommand(aIn_ppWords[ 0 ]) && aIn_ppWords[ 0 ][ 0 ] != '-'))
                return (false);

        for(size_t index = 0U;
            aIn_ppWords[ index ] != NULL && strcmp(aIn_ppWords[ index ], "--") != 0;
            index++)
        {
                if(strncmp(aIn_ppWords[ index ], "--dotnet-settings", strlen("--dotnet-settings"))
                   == 0)
                        return (false);

                hasCommand = hasCommand || IsCommand(aIn_ppWords[ index ]);
        }

        return (hasCommand);
}

/**
 * @brief Whether @c TAZEL_DAEMON says @c off, with or without spaces around it.
 *
 * Any other word means as much as none; @c start without a daemon is for Tazel itself.
 *
 * @return true for @c off.
 */
static bool
IsDaemonOff(void)
{
        static const char sSpaces[] = " \t\r\n\v\f";

        const char* pMode = Tazel_Platform_FindVariable("TAZEL_DAEMON");

        if(pMode == NULL)
                return (false);

        pMode += strspn(pMode, sSpaces);

        /* Without regard to case; the third comparison only when there are so many characters. */
        return ((pMode[ 0 ] == 'o' || pMode[ 0 ] == 'O') && (pMode[ 1 ] == 'f' || pMode[ 1 ] == 'F')
                && (pMode[ 2 ] == 'f' || pMode[ 2 ] == 'F')
                && pMode[ 3U + strspn(pMode + 3, sSpaces) ] == '\x00');
}

/**
 * @brief Finds the path of the socket that the daemon of this installation listens on.
 *
 * @param[in]  aIn_pProgram         The absolute path of this program.
 * @param[in]  aIn_pDaemonDirectory The directory that the user's settings name, or an empty text.
 * @param[out] aOut_pPath           The path, in a buffer of @c TAZEL_PLATFORM_PATH bytes.
 * @return false when there is no such path, or none that fits; Tazel itself then decides.
 */
static bool
FindSocket(const char* aIn_pProgram, const char* aIn_pDaemonDirectory, char* aOut_pPath)
{
        static const char sDigits[] = "0123456789abcdef";

        uint8_t digest[ TAZEL_SHA256_BYTES ];

        char own[ TAZEL_PLATFORM_PATH ];
        char name[ 17 ] = { 0 };

        const char* pBase = Tazel_Platform_FindVariable("TAZEL_DAEMON_DIR");
        const char* pRest = "";

        if(pBase == NULL && aIn_pDaemonDirectory[ 0 ] != '\x00')
                pBase = aIn_pDaemonDirectory;

        if(pBase == NULL)
        {
                pBase = Tazel_Platform_FindVariable("TAZEL_HOME");
                pRest = TAZEL_PLATFORM_SEPARATOR "Daemon";
        }

        if(pBase == NULL && Tazel_Platform_FindDaemonDirectory(own))
        {
                pBase = own;
                pRest = "";
        }

        /* Tazel itself makes other paths absolute. */
        if(pBase == NULL || !Tazel_Platform_IsAbsolute(pBase))
                return (false);

        Tazel_Sha256_Compute((const uint8_t*) aIn_pProgram, strlen(aIn_pProgram), digest);

        for(size_t index = 0U; index < 8U; index++)
        {
                name[ 2U * index ]      = sDigits[ digest[ index ] >> 4 ];
                name[ 2U * index + 1U ] = sDigits[ digest[ index ] & 0x0FU ];
        }

        const char* const parts[] = { pBase, pRest, TAZEL_PLATFORM_SEPARATOR, name, ".sock", NULL };

        return (Tazel_Text_Join(aOut_pPath, TAZEL_PLATFORM_PATH, parts));
}

/**
 * @brief Reads the time stamp in the header of an assembly.
 *
 * The C# compiler writes a hash of the assembly there, not a time.
 *
 * @param[in] aIn_pPath The path of the assembly.
 * @return The stamp, or 0 when the file has no such header.
 */
static uint32_t
ReadHeaderStamp(const char* aIn_pPath)
{
        unsigned char header[ TAZEL_CLIENT_HEAD ];

        FILE* pFile = Tazel_Platform_Open(aIn_pPath);

        if(pFile == NULL)
                return (0U);

        size_t got = fread(header, 1U, sizeof(header), pFile);

        (void) fclose(pFile);

        if(got < sizeof(header))
                return (0U);

        /* The DOS header says where the PE header begins; the stamp is 8 bytes into that. */
        uint32_t at = ReadNumber(header + 0x3C);

        if(at > sizeof(header) - 12U || memcmp(header + at, "PE\x00", 4U) != 0)
                return (0U);

        return (ReadNumber(header + at + 8U));
}

/**
 * @brief Tells the installed build of Tazel from others by the size, time and header of its
 *        assembly, @c tazel.dll.
 *
 * DaemonConfig.StampOf gives the daemon the same text for the assembly it was started from.
 *
 * @param[in]  aIn_pDirectory The directory of the program.
 * @param[out] aOut_pBuild    The build, as a string.
 * @param[in]  aSize          The size of its buffer.
 * @return false when there is no such file.
 */
static bool
FindBuild(const char* aIn_pDirectory, char* aOut_pBuild, size_t aSize)
{
        Tazel_Platform_tFileState state;

        char path[ TAZEL_PLATFORM_PATH ];

        const char* const parts[] = { aIn_pDirectory, TAZEL_PLATFORM_SEPARATOR "tazel.dll", NULL };

        if(!Tazel_Text_Join(path, sizeof(path), parts) || !Tazel_Platform_FindState(path, &state))
                return (false);

        int length = snprintf(aOut_pBuild,
                              aSize,
                              "%lld-%lld-%lu",
                              state.size,
                              state.ticks,
                              (unsigned long) ReadHeaderStamp(path));
        return (length > 0 && (size_t) length < aSize);
}

/**
 * @brief Takes the terminal that @c tazel @c prompt shows the output on, when standard output is a pipe to it.
 *
 * @c TAZEL_PROMPT_TERMINAL has its columns and rows, as @c 120x40.
 *
 * @param[in,out] aInOut_pTerminal What standard output is.
 */
static void
FindTerminalOfPrompt(Tazel_Platform_tTerminal* aInOut_pTerminal)
{
        const char* pSize = Tazel_Platform_FindVariable("TAZEL_PROMPT_TERMINAL");

        char* pEnd = NULL;

        unsigned long columns = 0UL;
        unsigned long rows    = 0UL;

        if(pSize == NULL)
                return;

        columns = strtoul(pSize, &pEnd, 10);

        if(*pEnd == 'x')
                rows = strtoul(pEnd + 1, NULL, 10);

        if(columns == 0UL || rows == 0UL || columns > UINT16_MAX || rows > UINT16_MAX)
                return;

        aInOut_pTerminal->isTerminal = true;
        aInOut_pTerminal->columns    = (unsigned int) columns;
        aInOut_pTerminal->rows       = (unsigned int) rows;
}

/**
 * @brief Makes the strings of a request to run a command.
 *
 * @param[in,out] aInOut_pText The text to append them to.
 * @param[in]     aIn_pBuild   The build of this Tazel.
 * @param[in]     aIn_ppWords  The words of the command line, up to a @c NULL.
 * @return false when the working directory is gone or the memory is short.
 */
static bool
AppendRequest(Tazel_Text_tText* aInOut_pText, const char* aIn_pBuild, char* const* aIn_ppWords)
{
        Tazel_Platform_tTerminal terminal;

        char directory[ TAZEL_PLATFORM_PATH ];

        unsigned int count = 0U;

        if(!Tazel_Platform_FindWorkingDirectory(directory))
                return (false);

        Tazel_Platform_FindTerminal(&terminal);
        FindTerminalOfPrompt(&terminal);

        while(aIn_ppWords[ count ] != NULL)
                count++;

        Tazel_Text_AppendString(aInOut_pText, aIn_pBuild);
        Tazel_Text_AppendString(aInOut_pText, directory);
        Tazel_Text_AppendString(aInOut_pText, terminal.isTerminal ? "1" : "0");
        Tazel_Text_AppendNumber(aInOut_pText, terminal.columns);
        Tazel_Text_AppendNumber(aInOut_pText, terminal.rows);
        Tazel_Text_AppendNumber(aInOut_pText, count);

        for(unsigned int index = 0U; index < count; index++)
                Tazel_Text_AppendString(aInOut_pText, aIn_ppWords[ index ]);

        Tazel_Platform_AppendEnvironment(aInOut_pText);
        return (!aInOut_pText->hasFailed);
}

/**
 * @brief Passes on what the daemon sends until the command has ended.
 *
 * @param[in]  aConnection  The connection.
 * @param[out] aOut_pStatus The exit status of the command.
 * @return false when the daemon did nothing, and Tazel itself has to run the command.
 */
static bool
FollowCommand(Tazel_Platform_tConnection aConnection, int* aOut_pStatus)
{
        static const char sWaiting[] = "tazel: waiting for another command in the daemon\n";
        static const char sEnded[]
                = "tazel: the daemon ended while it ran this command; run it again\n";
        static char sPayload[ TAZEL_CLIENT_MAX_FRAME ];

        unsigned char header[ TAZEL_CLIENT_HEADER ];

        bool wasAccepted = false;

        while(Tazel_Platform_Receive(aConnection, (char*) header, sizeof(header)))
        {
                uint32_t size = ReadNumber(header + 1);

                if(size > sizeof(sPayload) || !Tazel_Platform_Receive(aConnection, sPayload, size))
                        break;

                bool isForwarded = true;

                switch((tFrameKind) header[ 0 ])
                {
                case kFrameOutput:
                        isForwarded = Tazel_Platform_Forward(false, sPayload, size);
                        break;

                case kFrameError:
                        isForwarded = Tazel_Platform_Forward(true, sPayload, size);
                        break;

                case kFrameExit:
                        /* The low byte is all that a parent process sees of it. */
                        *aOut_pStatus = size > 0U ? (unsigned char) sPayload[ 0 ] : 1;
                        return (true);

                case kFrameWaiting:
                        isForwarded = Tazel_Platform_Forward(true, sWaiting, sizeof(sWaiting) - 1U);
                        break;

                case kFrameDeclined:
                        /* After Ctrl+C it must not run here instead. */
                        *aOut_pStatus = TAZEL_PLATFORM_CANCELLED;
                        return (Tazel_Platform_WasCancelled());

                case kFrameAccepted:
                        wasAccepted = true;
                        break;

                default:
                        size = UINT32_MAX;
                        break;
                }

                if(!isForwarded || size == UINT32_MAX)
                        break;
        }

        *aOut_pStatus = Tazel_Platform_WasCancelled() ? TAZEL_PLATFORM_CANCELLED : 1;

        if(Tazel_Platform_WasCancelled())
                return (true);

        if(wasAccepted)
                (void) Tazel_Platform_Forward(true, sEnded, sizeof(sEnded) - 1U);

        return (wasAccepted);
}

/**
 * @brief Runs a command in the daemon.
 *
 * @param[in]  aIn_pProgram         The absolute path of this program.
 * @param[in]  aIn_pDirectory       Its directory.
 * @param[in]  aIn_pDaemonDirectory The directory that the user's settings name, or an empty text.
 * @param[in]  aIn_ppWords          The words of the command line, up to a @c NULL.
 * @param[out] aOut_pStatus         The exit status of the command.
 * @return false when the daemon did nothing, and Tazel itself has to run the command.
 */
static bool
TryDaemon(const char*  aIn_pProgram,
          const char*  aIn_pDirectory,
          const char*  aIn_pDaemonDirectory,
          char* const* aIn_ppWords,
          int*         aOut_pStatus)
{
        Tazel_Text_tText text = { 0 };

        char path[ TAZEL_PLATFORM_PATH ];
        char build[ 64 ];

        bool wasRun = false;

        if(IsDaemonOff() || Tazel_Platform_IsOnItsOwn() || !CanDaemonTake(aIn_ppWords)
           || !Tazel_Platform_IsUtf8() || !FindSocket(aIn_pProgram, aIn_pDaemonDirectory, path)
           || !FindBuild(aIn_pDirectory, build, sizeof(build)))
                return (false);

        Tazel_Platform_tConnection connection = Tazel_Platform_Connect(path);

        if(connection == TAZEL_PLATFORM_NO_CONNECTION)
                return (false);

        if(AppendRequest(&text, build, aIn_ppWords))
        {
                char line[ 48 ];

                int length = snprintf(line,
                                      sizeof(line),
                                      "run " TAZEL_CLIENT_VERSION " %zu\n",
                                      text.size);

                Tazel_Platform_BeginInterrupts();

                if(Tazel_Platform_Send(connection, line, (size_t) length)
                   && Tazel_Platform_Send(connection, text.pData, text.size))
                {
                        /* Only now: a cancellation must not land inside the request. */
                        Tazel_Platform_PassInterrupts(connection);
                        wasRun = FollowCommand(connection, aOut_pStatus);
                }

                Tazel_Platform_EndInterrupts();
        }

        free(text.pData);
        Tazel_Platform_Disconnect(connection);
        return (wasRun);
}

int
Tazel_Client_Run(char** aIn_ppWords)
{
        char program[ TAZEL_PLATFORM_PATH ];
        char directory[ TAZEL_PLATFORM_PATH ];
        char daemonDirectory[ TAZEL_PLATFORM_PATH ];

        int status = 1;

        if(!Tazel_Platform_FindProgram(program, directory))
        {
                (void) fputs("tazel: cannot find its own directory\n", stderr);
                return (1);
        }

        Tazel_Settings_Read(aIn_ppWords + 1, daemonDirectory);

        if(TryDaemon(program, directory, daemonDirectory, aIn_ppWords + 1, &status))
                return (status);

        return (Tazel_Platform_RunTazel(directory, aIn_ppWords));
}
