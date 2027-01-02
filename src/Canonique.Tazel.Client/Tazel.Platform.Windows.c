/* SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

/* What Tazel.Platform.h asks for, on Windows. The system speaks UTF-16; it is turned into UTF-8. */

#define WIN32_LEAN_AND_MEAN

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

/* Each needs the one before it. */
/* clang-format off */
#include <winsock2.h>
#include <ws2tcpip.h>
#include <afunix.h>
#include <windows.h>
/* clang-format on */

#include "Tazel.Client.h"
#include "Tazel.Platform.h"

/* From 1601, where Windows begins to count, to 1970, in steps of 100 ns. */
#define TAZEL_WINDOWS_EPOCH      116444736000000000LL
#define TAZEL_WINDOWS_INTERRUPTS 3
/* How long a reader that has stopped is waited for after an interrupt, and how often it is looked
 * at, in milliseconds. */
#define TAZEL_WINDOWS_BLOCKED_LIMIT 3000U
#define TAZEL_WINDOWS_WATCH_STEP    250U
#define TAZEL_WINDOWS_WIDE          ((int) TAZEL_PLATFORM_PATH)
/* The most bytes of output that are turned into UTF-16 at once. */
#define TAZEL_WINDOWS_CHUNK 4096

_Static_assert(sizeof(SOCKET) == sizeof(Tazel_Platform_tConnection), "a socket is a connection");

/* A part of a character that came at the end of a frame, for the one after it. */
typedef struct Rest
{
        char bytes[ 4 ];
        int  size;
} tRest;

/* What the handler of Ctrl+C needs; it runs in a thread of its own. */
static volatile LONG64 gsSocket     = (LONG64) -1;
static volatile LONG   gsInterrupts = 0;

/* Goes up when a write of output begins and when it ends, so it is odd during one. */
static volatile LONG gsWrites = 0;

static tRest gsRests[ 2 ];

/* The system starts it; no header declares it. */
int
wmain(int aCount, wchar_t** aIn_ppWords);

/**
 * @brief Turns UTF-16 into UTF-8 in new memory, which stays until this process ends.
 *
 * @param[in] aIn_pWide The text.
 * @return The text in UTF-8, or @c NULL without memory.
 */
static char*
CopyAsUtf8(const wchar_t* aIn_pWide)
{
        int size = WideCharToMultiByte(CP_UTF8, 0, aIn_pWide, -1, NULL, 0, NULL, NULL);

        char* pText = size > 0 ? malloc((size_t) size) : NULL;

        if(pText != NULL)
                (void) WideCharToMultiByte(CP_UTF8, 0, aIn_pWide, -1, pText, size, NULL, NULL);

        return (pText);
}

/**
 * @brief Turns UTF-16 into UTF-8.
 *
 * @param[in]  aIn_pWide The text.
 * @param[out] aOut_pText The text in UTF-8, in a buffer of @c TAZEL_PLATFORM_PATH bytes.
 * @return false when it does not fit.
 */
static bool
ToUtf8(const wchar_t* aIn_pWide, char* aOut_pText)
{
        return (WideCharToMultiByte(CP_UTF8,
                                    0,
                                    aIn_pWide,
                                    -1,
                                    aOut_pText,
                                    (int) TAZEL_PLATFORM_PATH,
                                    NULL,
                                    NULL)
                > 0);
}

/**
 * @brief Turns UTF-8 into UTF-16.
 *
 * @param[in]  aIn_pText  The text.
 * @param[out] aOut_pWide The text in UTF-16, in a buffer of @c TAZEL_WINDOWS_WIDE units.
 * @return false when it does not fit.
 */
static bool
ToWide(const char* aIn_pText, wchar_t* aOut_pWide)
{
        return (MultiByteToWideChar(CP_UTF8, 0, aIn_pText, -1, aOut_pWide, TAZEL_WINDOWS_WIDE) > 0);
}

/**
 * @brief Ends this process when output that nobody reads keeps it after an interrupt.
 *
 * A write to a pipe cannot be told to give up, so a thread of its own looks at it.
 *
 * @param[in] aIn_pNothing Not used.
 * @return Nothing: it ends with the process.
 */
static DWORD WINAPI
WatchOutput(LPVOID aIn_pNothing)
{
        LONG  last    = 0;
        DWORD blocked = 0U;

        (void) aIn_pNothing;

        while(blocked < TAZEL_WINDOWS_BLOCKED_LIMIT)
        {
                Sleep(TAZEL_WINDOWS_WATCH_STEP);

                LONG now = InterlockedCompareExchange(&gsWrites, 0, 0);

                blocked = now % 2 != 0 && now == last ? blocked + TAZEL_WINDOWS_WATCH_STEP : 0U;
                last    = now;
        }

        ExitProcess(TAZEL_PLATFORM_CANCELLED);
}

/**
 * @brief Ends this process soon.
 *
 * @param[in] aIn_pNothing Not used.
 * @return Nothing: it ends with the process.
 */
static DWORD WINAPI
EndSoon(LPVOID aIn_pNothing)
{
        (void) aIn_pNothing;
        Sleep(TAZEL_WINDOWS_WATCH_STEP);
        ExitProcess(TAZEL_PLATFORM_CANCELLED);
}

/**
 * @brief Runs a function in a thread of its own.
 *
 * @param[in] aIn_pFunction The function.
 */
static void
RunBeside(LPTHREAD_START_ROUTINE aIn_pFunction)
{
        HANDLE thread = CreateThread(NULL, 0U, aIn_pFunction, NULL, 0U, NULL);

        if(thread != NULL)
                (void) CloseHandle(thread);
}

/**
 * @brief Asks the daemon to cancel the command, and ends this process at the third interrupt.
 *
 * The daemon may hang, and then nothing would answer. It is left alone: it may work for others.
 *
 * @param[in] aEvent What happened.
 * @return TRUE for Ctrl+C and Ctrl+Break; the system ends this process for the others.
 */
static BOOL WINAPI
HandleInterrupt(DWORD aEvent)
{
        static const char sStopped[]
                = "\ntazel: stopped waiting for the daemon after three interrupts\n";

        if(aEvent != CTRL_C_EVENT && aEvent != CTRL_BREAK_EVENT)
                return (FALSE);

        LONG count = InterlockedIncrement(&gsInterrupts);

        if(count == 1)
                RunBeside(WatchOutput);

        if(count >= TAZEL_WINDOWS_INTERRUPTS)
        {
                DWORD written = 0U;

                /* Whoever reads it may have stopped too, and then the write below does not return. */
                RunBeside(EndSoon);
                (void) WriteFile(GetStdHandle(STD_ERROR_HANDLE),
                                 sStopped,
                                 (DWORD) (sizeof(sStopped) - 1U),
                                 &written,
                                 NULL);
                ExitProcess(TAZEL_PLATFORM_CANCELLED);
        }

        SOCKET connection = (SOCKET) InterlockedCompareExchange64(&gsSocket, 0, 0);

        /* One byte finds room even when a daemon that hangs does not read. */
        if(connection != INVALID_SOCKET)
                (void) send(connection, "C", 1, 0);

        return (TRUE);
}

/**
 * @brief Lets the daemon or Tazel itself answer Ctrl+C, and ends this process for neither.
 *
 * @param[in] aEvent What happened.
 * @return TRUE for Ctrl+C and Ctrl+Break.
 */
static BOOL WINAPI
IgnoreInterrupt(DWORD aEvent)
{
        return (aEvent == CTRL_C_EVENT || aEvent == CTRL_BREAK_EVENT);
}

bool
Tazel_Platform_FindProgram(char* aOut_pPath, char* aOut_pDirectory)
{
        static wchar_t sPath[ TAZEL_WINDOWS_WIDE ];
        static wchar_t sReal[ TAZEL_WINDOWS_WIDE ];

        DWORD length = GetModuleFileNameW(NULL, sPath, (DWORD) TAZEL_WINDOWS_WIDE);

        if(length == 0U || length >= (DWORD) TAZEL_WINDOWS_WIDE)
                return (false);

        const wchar_t* pFound = sPath;

        HANDLE file = CreateFileW(sPath,
                                  0,
                                  FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                  NULL,
                                  OPEN_EXISTING,
                                  0,
                                  NULL);

        if(file != INVALID_HANDLE_VALUE)
        {
                length = GetFinalPathNameByHandleW(file, sReal, (DWORD) TAZEL_WINDOWS_WIDE, 0);
                (void) CloseHandle(file);

                /* It begins with \\?\, and a path of a network with \\?\UNC\, which stays as it was. */
                if(length > 4U && length < (DWORD) TAZEL_WINDOWS_WIDE && sReal[ 5 ] == L':')
                        pFound = sReal + 4;
        }

        if(!ToUtf8(pFound, aOut_pPath))
                return (false);

        char* pEnd = strrchr(aOut_pPath, '\\');

        if(pEnd == NULL)
                return (false);

        size_t before = (size_t) (pEnd - aOut_pPath);

        memcpy(aOut_pDirectory, aOut_pPath, before);
        aOut_pDirectory[ before ] = '\x00';
        return (true);
}

bool
Tazel_Platform_FindWorkingDirectory(char* aOut_pPath)
{
        static wchar_t sPath[ TAZEL_WINDOWS_WIDE ];

        DWORD length = GetCurrentDirectoryW((DWORD) TAZEL_WINDOWS_WIDE, sPath);

        return (length > 0U && length < (DWORD) TAZEL_WINDOWS_WIDE && ToUtf8(sPath, aOut_pPath));
}

bool
Tazel_Platform_FindDaemonDirectory(char* aOut_pPath)
{
        const char* const parts[] = { Tazel_Platform_FindVariable("LOCALAPPDATA"),
                                      "\\Tazel\\Daemon",
                                      NULL };

        return (parts[ 0 ] != NULL && Tazel_Text_Join(aOut_pPath, TAZEL_PLATFORM_PATH, parts));
}

bool
Tazel_Platform_IsAbsolute(const char* aIn_pPath)
{
        bool hasDrive = ((aIn_pPath[ 0 ] >= 'A' && aIn_pPath[ 0 ] <= 'Z')
                         || (aIn_pPath[ 0 ] >= 'a' && aIn_pPath[ 0 ] <= 'z'))
                && aIn_pPath[ 1 ] == ':' && (aIn_pPath[ 2 ] == '\\' || aIn_pPath[ 2 ] == '/');

        return (hasDrive || (aIn_pPath[ 0 ] == '\\' && aIn_pPath[ 1 ] == '\\'));
}

const char*
Tazel_Platform_FindVariable(const char* aIn_pName)
{
        wchar_t name[ 64 ];

        if(MultiByteToWideChar(CP_UTF8, 0, aIn_pName, -1, name, 64) <= 0)
                return (NULL);

        DWORD size = GetEnvironmentVariableW(name, NULL, 0);

        /* With the NUL at its end: 1 is an empty one. */
        if(size <= 1U)
                return (NULL);

        wchar_t* pWide = malloc(size * sizeof(*pWide));

        if(pWide == NULL)
                return (NULL);

        const char* pValue = GetEnvironmentVariableW(name, pWide, size) == size - 1U
                ? CopyAsUtf8(pWide)
                : NULL;

        free(pWide);
        return (pValue);
}

void
Tazel_Platform_SetDefault(const char* aIn_pName, const char* aIn_pValue)
{
        wchar_t name[ 64 ];
        wchar_t value[ 64 ];

        if(MultiByteToWideChar(CP_UTF8, 0, aIn_pName, -1, name, 64) > 0
           && MultiByteToWideChar(CP_UTF8, 0, aIn_pValue, -1, value, 64) > 0
           && GetEnvironmentVariableW(name, NULL, 0) == 0U)
                (void) SetEnvironmentVariableW(name, value);
}

void
Tazel_Platform_AppendEnvironment(Tazel_Text_tText* aInOut_pText)
{
        wchar_t* pAll = GetEnvironmentStringsW();

        if(pAll == NULL)
        {
                aInOut_pText->hasFailed = true;
                return;
        }

        for(const wchar_t* pWide = pAll; *pWide != L'\x00'; pWide += wcslen(pWide) + 1U)
        {
                /* The working directory of each drive stands here too, as =C:=C:\directory. */
                if(*pWide == L'=')
                        continue;

                char* pEntry = CopyAsUtf8(pWide);
                char* pValue = pEntry != NULL ? strchr(pEntry, '=') : NULL;

                if(pValue != NULL)
                {
                        *pValue = '\x00';
                        Tazel_Text_AppendString(aInOut_pText, pEntry);
                        Tazel_Text_AppendString(aInOut_pText, pValue + 1);
                } else if(pEntry == NULL)
                        aInOut_pText->hasFailed = true;

                free(pEntry);
        }

        (void) FreeEnvironmentStringsW(pAll);
}

FILE*
Tazel_Platform_Open(const char* aIn_pPath)
{
        static wchar_t sPath[ TAZEL_WINDOWS_WIDE ];

        FILE* pFile = NULL;

        /* _SH_DENYNO would be the same: others may write it meanwhile. */
        return (ToWide(aIn_pPath, sPath) && _wfopen_s(&pFile, sPath, L"rb") == 0 ? pFile : NULL);
}

bool
Tazel_Platform_FindState(const char* aIn_pPath, Tazel_Platform_tFileState* aOut_pState)
{
        static wchar_t sPath[ TAZEL_WINDOWS_WIDE ];

        WIN32_FILE_ATTRIBUTE_DATA state;

        if(!ToWide(aIn_pPath, sPath) || !GetFileAttributesExW(sPath, GetFileExInfoStandard, &state))
                return (false);

        aOut_pState->size  = (long long) ((uint64_t) state.nFileSizeHigh << 32
                                          | (uint64_t) state.nFileSizeLow);
        aOut_pState->ticks = (long long) ((uint64_t) state.ftLastWriteTime.dwHighDateTime << 32
                                          | (uint64_t) state.ftLastWriteTime.dwLowDateTime)
                - TAZEL_WINDOWS_EPOCH;
        return (true);
}

void
Tazel_Platform_FindTerminal(Tazel_Platform_tTerminal* aOut_pTerminal)
{
        CONSOLE_SCREEN_BUFFER_INFO screen;

        HANDLE output = GetStdHandle(STD_OUTPUT_HANDLE);
        DWORD  mode   = 0U;

        aOut_pTerminal->isTerminal = GetConsoleMode(output, &mode) != 0;
        aOut_pTerminal->columns    = 80U;
        aOut_pTerminal->rows       = 24U;

        if(!aOut_pTerminal->isTerminal)
                return;

        /* The daemon sends colors and links as a terminal takes them. */
        (void) SetConsoleMode(output, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);

        if(GetConsoleScreenBufferInfo(output, &screen)
           && screen.srWindow.Right > screen.srWindow.Left
           && screen.srWindow.Bottom > screen.srWindow.Top)
        {
                aOut_pTerminal->columns = (unsigned int) (screen.srWindow.Right
                                                          - screen.srWindow.Left + 1);
                aOut_pTerminal->rows = (unsigned int) (screen.srWindow.Bottom - screen.srWindow.Top
                                                       + 1);
        }
}

bool
Tazel_Platform_IsOnItsOwn(void)
{
        return (false);
}

bool
Tazel_Platform_IsUtf8(void)
{
        /* Whatever the code page is: output goes to a console as UTF-16. */
        return (true);
}

Tazel_Platform_tConnection
Tazel_Platform_Connect(const char* aIn_pPath)
{
        struct sockaddr_un address = { 0 };
        WSADATA            library;

        size_t length = strlen(aIn_pPath);

        if(length >= sizeof(address.sun_path) || WSAStartup(MAKEWORD(2, 2), &library) != 0)
                return (TAZEL_PLATFORM_NO_CONNECTION);

        address.sun_family = AF_UNIX;
        memcpy(address.sun_path, aIn_pPath, length + 1U);

        SOCKET connection = WSASocketW(AF_UNIX,
                                       SOCK_STREAM,
                                       0,
                                       NULL,
                                       0,
                                       WSA_FLAG_OVERLAPPED | WSA_FLAG_NO_HANDLE_INHERIT);

        if(connection == INVALID_SOCKET)
                return (TAZEL_PLATFORM_NO_CONNECTION);

        if(connect(connection, (const struct sockaddr*) &address, (int) sizeof(address)) != 0)
        {
                (void) closesocket(connection);
                return (TAZEL_PLATFORM_NO_CONNECTION);
        }

        return ((Tazel_Platform_tConnection) connection);
}

void
Tazel_Platform_Disconnect(Tazel_Platform_tConnection aConnection)
{
        (void) closesocket((SOCKET) aConnection);
}

bool
Tazel_Platform_Send(Tazel_Platform_tConnection aConnection, const char* aIn_pData, size_t aSize)
{
        while(aSize > 0U)
        {
                int sent = send((SOCKET) aConnection,
                                aIn_pData,
                                aSize < (size_t) INT_MAX ? (int) aSize : INT_MAX,
                                0);

                if(sent <= 0)
                        return (false);

                aIn_pData += sent;
                aSize     -= (size_t) sent;
        }

        return (true);
}

/**
 * @brief Waits until there is something to read, which the end of the connection is too.
 *
 * A @c recv that waits by itself now and then never returns when a Unix socket is closed just as it begins: 5 of 1,500
 * connections on Windows Server 2025, and none of 60,000 with @c select before it.
 *
 * @param[in] aConnection The connection.
 * @return false when it cannot be asked.
 */
static bool
WaitForData(Tazel_Platform_tConnection aConnection)
{
        int ready = 0;

        while(ready == 0)
        {
                fd_set         sockets;
                struct timeval patience = { 1L, 0L };

                FD_ZERO(&sockets);
                FD_SET((SOCKET) aConnection, &sockets);
                ready = select(0, &sockets, NULL, NULL, &patience);
        }

        return (ready > 0);
}

bool
Tazel_Platform_Receive(Tazel_Platform_tConnection aConnection, char* aOut_pData, size_t aSize)
{
        while(aSize > 0U && WaitForData(aConnection))
        {
                int got = recv((SOCKET) aConnection,
                               aOut_pData,
                               aSize < (size_t) INT_MAX ? (int) aSize : INT_MAX,
                               0);

                if(got <= 0)
                        return (false);

                aOut_pData += got;
                aSize      -= (size_t) got;
        }

        return (aSize == 0U);
}

/**
 * @brief The bytes at the end of a text that begin a character and do not finish it.
 *
 * @param[in] aIn_pText The text.
 * @param[in] aSize     Its size.
 * @return Their number, from 0 to 3.
 */
static int
CountUnfinished(const char* aIn_pText, int aSize)
{
        for(int back = 1; back <= 3 && back <= aSize; back++)
        {
                unsigned char byte = (unsigned char) aIn_pText[ aSize - back ];

                if((byte & 0xC0U) == 0x80U)
                        continue;

                int length = byte >= 0xF0U ? 4 : byte >= 0xE0U ? 3 : byte >= 0xC0U ? 2 : 1;

                return (length > back ? back : 0);
        }

        return (0);
}

/**
 * @brief Writes UTF-8 to a console as UTF-16, whatever its code page is.
 *
 * @param[in]     aConsole      The console.
 * @param[in,out] aInOut_pRest  What the output before ended with, and then what this one does.
 * @param[in]     aIn_pData     The bytes.
 * @param[in]     aSize         Their number.
 */
static void
WriteConsoleText(HANDLE aConsole, tRest* aInOut_pRest, const char* aIn_pData, size_t aSize)
{
        char    text[ TAZEL_WINDOWS_CHUNK ];
        wchar_t wide[ TAZEL_WINDOWS_CHUNK ];

        while(aSize > 0U)
        {
                int before = aInOut_pRest->size;
                int room   = TAZEL_WINDOWS_CHUNK - before;
                int taken  = aSize < (size_t) room ? (int) aSize : room;

                memcpy(text, aInOut_pRest->bytes, (size_t) before);
                memcpy(text + before, aIn_pData, (size_t) taken);

                int size       = before + taken;
                int unfinished = CountUnfinished(text, size);

                aInOut_pRest->size = unfinished;
                memcpy(aInOut_pRest->bytes, text + size - unfinished, (size_t) unfinished);

                int units = MultiByteToWideChar(CP_UTF8,
                                                0,
                                                text,
                                                size - unfinished,
                                                wide,
                                                TAZEL_WINDOWS_CHUNK);

                DWORD written = 0U;

                if(units > 0)
                        (void) WriteConsoleW(aConsole, wide, (DWORD) units, &written, NULL);

                aIn_pData += taken;
                aSize     -= (size_t) taken;
        }
}

bool
Tazel_Platform_Forward(bool aIsError, const char* aIn_pData, size_t aSize)
{
        HANDLE output = GetStdHandle(aIsError ? STD_ERROR_HANDLE : STD_OUTPUT_HANDLE);
        DWORD  mode   = 0U;

        if(GetConsoleMode(output, &mode))
        {
                WriteConsoleText(output, &gsRests[ aIsError ? 1 : 0 ], aIn_pData, aSize);
                return (true);
        }

        while(aSize > 0U)
        {
                DWORD written = 0U;
                DWORD part    = aSize < (size_t) INT_MAX ? (DWORD) aSize : (DWORD) INT_MAX;

                (void) InterlockedIncrement(&gsWrites);

                BOOL wasWritten = WriteFile(output, aIn_pData, part, &written, NULL);

                (void) InterlockedIncrement(&gsWrites);

                if(!wasWritten || written == 0U)
                        return (true);

                aIn_pData += written;
                aSize     -= written;
        }

        return (true);
}

void
Tazel_Platform_BeginInterrupts(void)
{
        (void) SetConsoleCtrlHandler(HandleInterrupt, TRUE);
}

void
Tazel_Platform_PassInterrupts(Tazel_Platform_tConnection aConnection)
{
        (void) InterlockedExchange64(&gsSocket, (LONG64) aConnection);

        if(Tazel_Platform_WasCancelled())
                (void) Tazel_Platform_Send(aConnection, "C", 1U);
}

void
Tazel_Platform_EndInterrupts(void)
{
        (void) InterlockedExchange64(&gsSocket, (LONG64) -1);
        (void) SetConsoleCtrlHandler(HandleInterrupt, FALSE);
}

bool
Tazel_Platform_WasCancelled(void)
{
        return (InterlockedCompareExchange(&gsInterrupts, 0, 0) > 0);
}

/**
 * @brief Makes a job whose process ends when this one does.
 *
 * What that process starts is outside of it: a daemon has to live on.
 *
 * @return The job, or @c NULL.
 */
static HANDLE
MakeJob(void)
{
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = { 0 };

        HANDLE job = CreateJobObjectW(NULL, NULL);

        if(job == NULL)
                return (NULL);

        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                | JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK;
        (void) SetInformationJobObject(job,
                                       JobObjectExtendedLimitInformation,
                                       &limits,
                                       (DWORD) sizeof(limits));
        return (job);
}

int
Tazel_Platform_RunTazel(const char* aIn_pDirectory, char** aIn_ppWords)
{
        static wchar_t sProgram[ TAZEL_WINDOWS_WIDE ];

        STARTUPINFOW        start = { 0 };
        PROCESS_INFORMATION process;

        char path[ TAZEL_PLATFORM_PATH ];

        const char* const parts[] = { aIn_pDirectory, "\\tazel-net.exe", NULL };

        (void) aIn_ppWords;
        start.cb = (DWORD) sizeof(start);

        if(!Tazel_Text_Join(path, sizeof(path), parts) || !ToWide(path, sProgram))
        {
                (void) fputs("tazel: the path of tazel-net.exe is too long\n", stderr);
                return (1);
        }

        /* The command line is passed on as it came. CreateProcessW may write into it. */
        const wchar_t* pGiven = GetCommandLineW();

        size_t   size  = (wcslen(pGiven) + 1U) * sizeof(*pGiven);
        wchar_t* pLine = malloc(size);

        if(pLine == NULL)
                return (1);

        memcpy(pLine, pGiven, size);

        HANDLE job = MakeJob();

        /* Before it starts: from then on Ctrl+C is for it, and this process waits for its end. */
        (void) SetConsoleCtrlHandler(IgnoreInterrupt, TRUE);

        if(!CreateProcessW(sProgram,
                           pLine,
                           NULL,
                           NULL,
                           TRUE,
                           CREATE_SUSPENDED,
                           NULL,
                           NULL,
                           &start,
                           &process))
        {
                (void) fprintf(stderr,
                               "tazel: cannot start %s: error %lu\n",
                               path,
                               (unsigned long) GetLastError());
                return (1);
        }

        if(job != NULL)
                (void) AssignProcessToJobObject(job, process.hProcess);

        DWORD status = 1U;

        (void) ResumeThread(process.hThread);
        (void) WaitForSingleObject(process.hProcess, INFINITE);
        (void) GetExitCodeProcess(process.hProcess, &status);
        return ((int) status);
}

/**
 * @brief Runs Tazel.
 *
 * @param[in] aCount      The number of words.
 * @param[in] aIn_ppWords The words in UTF-16, the program's name first.
 * @return The exit status of the command.
 */
int
wmain(int aCount, wchar_t** aIn_ppWords)
{
        if(aCount < 1)
                return (1);

        char** ppWords = calloc((size_t) aCount + 1U, sizeof(*ppWords));

        if(ppWords == NULL)
                return (1);

        for(int index = 0; index < aCount; index++)
        {
                ppWords[ index ] = CopyAsUtf8(aIn_ppWords[ index ]);

                if(ppWords[ index ] == NULL)
                        return (1);
        }

        return (Tazel_Client_Run(ppWords));
}
