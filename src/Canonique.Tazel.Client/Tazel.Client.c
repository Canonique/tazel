/* SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

/*
 * The program that a user starts as `tazel` on Linux and macOS. It hands a command to the daemon
 * that runs already, and passes on what comes back. Everything else, and whatever the daemon does
 * not take, is for Tazel itself: the .NET program `tazel-net` in the same directory, which then
 * takes the place of this process. The other side is in src/Canonique.Tazel/Daemon:
 * DaemonRunRequest and DaemonFrames.
 */

#ifdef __APPLE__
#    define _DARWIN_C_SOURCE
#else
#    define _DEFAULT_SOURCE
#endif

#include <errno.h>
#include <limits.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <fcntl.h>
#include <poll.h>
#include <strings.h>
#include <sys/ioctl.h>
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>

#ifdef __APPLE__
#    include <mach-o/dyld.h>
#endif

#include "Tazel.Sha256.h"

#define TAZEL_CLIENT_VERSION       "1"
#define TAZEL_CLIENT_MAX_REQUEST   (4U * 1024U * 1024U)
#define TAZEL_CLIENT_MAX_FRAME     (1024U * 1024U)
#define TAZEL_CLIENT_HEADER        5U
#define TAZEL_CLIENT_HEAD          1024U
#define TAZEL_CLIENT_CHUNK         4096U
#define TAZEL_CLIENT_BLOCKED_LIMIT 3000
#define TAZEL_CLIENT_POLL_STEP     250
#define TAZEL_CLIENT_CANCELLED     130
#define TAZEL_CLIENT_INTERRUPTS    3

#ifdef __APPLE__
#    define TAZEL_CLIENT_NANOSECONDS(dA_State) ((dA_State).st_mtimespec.tv_nsec)
#else
#    define TAZEL_CLIENT_NANOSECONDS(dA_State) ((dA_State).st_mtim.tv_nsec)
#endif

typedef enum FrameKind
{
        kFrameOutput   = 1,
        kFrameError    = 2,
        kFrameExit     = 3,
        kFrameWaiting  = 4,
        kFrameDeclined = 5,
        kFrameAccepted = 6,
} tFrameKind;

typedef struct Text
{
        char*  pData;
        size_t size;
        size_t capacity;
        bool   hasFailed;
} tText;

extern char** environ;

/* What the signal handler needs. */
static volatile sig_atomic_t gsSocket       = -1;
static volatile sig_atomic_t gsWasCancelled = 0;
static volatile sig_atomic_t gsInterrupts   = 0;

/* Optional [Daemon] Directory read from $TAZEL_HOME/User/tazel_settings.txt before startup. */
static char gsDaemonDirectory[ PATH_MAX ] = { 0 };

/**
 * @brief Asks the daemon to cancel the command, and ends this process at the third signal.
 *
 * The daemon may hang, and then nothing would answer. It is left alone: it may work for others.
 *
 * @param[in] aSignal The signal; not used.
 */
static void
HandleInterrupt(int aSignal)
{
        static const char sStopped[]
                = "\ntazel: stopped waiting for the daemon after three interrupts\n";

        int savedError = errno;

        (void) aSignal;
        gsWasCancelled = 1;
        gsInterrupts   = gsInterrupts + 1;

        if(gsInterrupts >= TAZEL_CLIENT_INTERRUPTS)
        {
                struct pollfd ready = { STDERR_FILENO, POLLOUT, 0 };

                /* Only when it does not block: whoever reads it may have stopped too. */
                if(poll(&ready, 1U, 0) == 1
                   && write(STDERR_FILENO, sStopped, sizeof(sStopped) - 1U) < 0)
                {
                        /* Nobody reads it. */
                }

                _exit(TAZEL_CLIENT_CANCELLED);
        }

        /* Without waiting: a daemon that hangs does not read. */
        if(gsSocket >= 0 && send(gsSocket, "C", 1U, MSG_DONTWAIT) < 0)
        {
                /* The command ended in the meantime. */
        }

        errno = savedError;
}

/**
 * @brief Appends bytes to a text; a failure is noted in it.
 *
 * @param[in,out] aInOut_pText The text.
 * @param[in]     aIn_pData    The bytes.
 * @param[in]     aSize        Their number.
 */
static void
AppendBytes(tText* aInOut_pText, const char* aIn_pData, size_t aSize)
{
        if(aInOut_pText->hasFailed || aSize > TAZEL_CLIENT_MAX_REQUEST - aInOut_pText->size)
        {
                aInOut_pText->hasFailed = true;
                return;
        }

        if(aInOut_pText->size + aSize > aInOut_pText->capacity)
        {
                size_t newCapacity = 2U * (aInOut_pText->size + aSize) + TAZEL_CLIENT_CHUNK;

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
static void
AppendString(tText* aInOut_pText, const char* aIn_pString)
{
        AppendBytes(aInOut_pText, aIn_pString, strlen(aIn_pString) + 1U);
}

/**
 * @brief Appends a number in decimal digits and a NUL.
 *
 * @param[in,out] aInOut_pText The text.
 * @param[in]     aNumber      The number.
 */
static void
AppendNumber(tText* aInOut_pText, unsigned int aNumber)
{
        char digits[ 16 ];

        (void) snprintf(digits, sizeof(digits), "%u", aNumber);
        AppendString(aInOut_pText, digits);
}

/**
 * @brief Sends all bytes.
 *
 * @param[in] aDescriptor Where to.
 * @param[in] aIn_pData   The bytes.
 * @param[in] aSize       Their number.
 * @return true when all were sent.
 */
static bool
WriteAll(int aDescriptor, const char* aIn_pData, size_t aSize)
{
        while(aSize > 0U)
        {
                ssize_t written = write(aDescriptor, aIn_pData, aSize);

                if(written < 0 && errno == EINTR)
                        continue;

                if(written <= 0)
                        return (false);

                aIn_pData += written;
                aSize     -= (size_t) written;
        }

        return (true);
}

/**
 * @brief Reads exactly the given number of bytes.
 *
 * @param[in]  aDescriptor Where from.
 * @param[out] aOut_pData  The bytes.
 * @param[in]  aSize       Their number.
 * @return true when all were read, false when the connection ended or failed before.
 */
static bool
ReadAll(int aDescriptor, char* aOut_pData, size_t aSize)
{
        while(aSize > 0U)
        {
                ssize_t got = read(aDescriptor, aOut_pData, aSize);

                if(got < 0 && errno == EINTR)
                        continue;

                if(got <= 0)
                        return (false);

                aOut_pData += got;
                aSize      -= (size_t) got;
        }

        return (true);
}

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
 * @brief Writes output of the command.
 *
 * A reader that is gone is no failure: the daemon ends the command as it sees fit. After a
 * cancellation a reader that has stopped, such as a pager, is not waited for without end.
 *
 * @param[in] aDescriptor Standard output or standard error.
 * @param[in] aIn_pData   The bytes.
 * @param[in] aSize       Their number.
 * @return false when the reader did not go on in time after a cancellation.
 */
static bool
ForwardOutput(int aDescriptor, const char* aIn_pData, size_t aSize)
{
        int blocked = 0;

        while(aSize > 0U)
        {
                struct pollfd ready = { aDescriptor, POLLOUT, 0 };

                /* In steps, since a signal may arrive between a look at the flag and the wait. */
                int count = poll(&ready, 1U, TAZEL_CLIENT_POLL_STEP);

                if(count <= 0)
                {
                        if(gsWasCancelled)
                                blocked += TAZEL_CLIENT_POLL_STEP;

                        if(blocked >= TAZEL_CLIENT_BLOCKED_LIMIT)
                                return (false);

                        continue;
                }

                /* A pipe that is ready takes this much without blocking. */
                ssize_t written = write(aDescriptor,
                                        aIn_pData,
                                        aSize < PIPE_BUF ? aSize : PIPE_BUF);

                if(written < 0 && (errno == EINTR || errno == EAGAIN))
                        continue;

                if(written < 0)
                        return (true);

                blocked    = 0;
                aIn_pData += written;
                aSize     -= (size_t) written;
        }

        return (true);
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
 * @brief The value of a variable, or @c NULL when it is missing or empty.
 *
 * @param[in] aIn_pName The name.
 * @return The value, which belongs to the environment.
 */
static const char*
FindVariable(const char* aIn_pName)
{
        const char* pValue = getenv(aIn_pName);

        return (pValue != NULL && pValue[ 0 ] != '\x00' ? pValue : NULL);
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

        const char* pMode = FindVariable("TAZEL_DAEMON");

        if(pMode == NULL)
                return (false);

        pMode += strspn(pMode, sSpaces);

        return (strncasecmp(pMode, "off", 3U) == 0
                && pMode[ 3U + strspn(pMode + 3, sSpaces) ] == '\x00');
}

/**
 * @brief Whether a daemon would not do what this process was started to do.
 *
 * It runs as the user who started it and with the priority it was started with, so a command under @c sudo or @c nice
 * would get neither. @c DaemonStart.IsOnItsOwn says the same.
 *
 * @return true when the command has to run in a process of its own.
 */
static bool
IsOnItsOwn(void)
{
        return ((geteuid() == 0 && FindVariable("SUDO_UID") != NULL)
                || getpriority(PRIO_PROCESS, 0) != 0);
}

/**
 * @brief Whether the locale's characters are UTF-8, as they are when it names none.
 *
 * @return true for UTF-8.
 */
static bool
IsUtf8(void)
{
        static const char* const spNames[] = { "LC_ALL", "LC_MESSAGES", "LANG" };

        for(size_t index = 0U; index < sizeof(spNames) / sizeof(*spNames); index++)
        {
                const char* pLocale = FindVariable(spNames[ index ]);

                if(pLocale == NULL)
                        continue;

                const char* pSet = strchr(pLocale, '.');

                if(pSet == NULL)
                        return (true);

                size_t length = strcspn(pSet + 1, "@");

                return ((length == 5U && strncasecmp(pSet + 1, "utf-8", length) == 0)
                        || (length == 4U && strncasecmp(pSet + 1, "utf8", length) == 0));
        }

        return (true);
}

/**
 * @brief Finds the path of the socket that the daemon of this installation listens on.
 *
 * @param[in]  aIn_pProgram  The absolute path of this program.
 * @param[out] aOut_pAddress The address with the path.
 * @return false when there is no such path, or none that fits; Tazel itself then decides.
 */
static bool
FindSocket(const char* aIn_pProgram, struct sockaddr_un* aOut_pAddress)
{
        static const char sDigits[] = "0123456789abcdef";

        uint8_t digest[ TAZEL_SHA256_BYTES ];

        char name[ 17 ] = { 0 };

        const char* pBase = FindVariable("TAZEL_DAEMON_DIR");
        const char* pRest = "";

        if(pBase == NULL && gsDaemonDirectory[ 0 ] != '\x00')
                pBase = gsDaemonDirectory;

        if(pBase == NULL)
        {
                pBase = FindVariable("TAZEL_HOME");
                pRest = "/Daemon";
        }

#ifdef __APPLE__
        if(pBase == NULL)
        {
                pBase = FindVariable("HOME");
                pRest = "/Library/Application Support/Tazel/Daemon";
        }
#else
        if(pBase == NULL)
        {
                pBase = FindVariable("XDG_DATA_HOME");
                pRest = "/Tazel/Daemon";
        }

        if(pBase == NULL)
        {
                pBase = FindVariable("HOME");
                pRest = "/.local/share/Tazel/Daemon";
        }
#endif

        /* Tazel itself makes other paths absolute. */
        if(pBase == NULL || pBase[ 0 ] != '/')
                return (false);

        Tazel_Sha256_Compute((const uint8_t*) aIn_pProgram, strlen(aIn_pProgram), digest);

        for(size_t index = 0U; index < 8U; index++)
        {
                name[ 2U * index ]      = sDigits[ digest[ index ] >> 4 ];
                name[ 2U * index + 1U ] = sDigits[ digest[ index ] & 0x0FU ];
        }

        memset(aOut_pAddress, 0, sizeof(*aOut_pAddress));
        aOut_pAddress->sun_family = AF_UNIX;

        int length = snprintf(aOut_pAddress->sun_path,
                              sizeof(aOut_pAddress->sun_path),
                              "%s%s/%s.sock",
                              pBase,
                              pRest,
                              name);

        return (length > 0 && (size_t) length < sizeof(aOut_pAddress->sun_path));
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

        int descriptor = open(aIn_pPath, O_RDONLY | O_CLOEXEC);

        if(descriptor < 0)
                return (0U);

        ssize_t got = read(descriptor, header, sizeof(header));

        (void) close(descriptor);

        if(got < (ssize_t) sizeof(header))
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
        struct stat state;

        char path[ PATH_MAX ];

        int length = snprintf(path, sizeof(path), "%s/tazel.dll", aIn_pDirectory);

        if(length < 0 || (size_t) length >= sizeof(path) || stat(path, &state) != 0)
                return (false);

        /* .NET counts time in steps of 100 ns. */
        long long ticks = (long long) state.st_mtime * 10000000LL
                + TAZEL_CLIENT_NANOSECONDS(state) / 100;

        length = snprintf(aOut_pBuild,
                          aSize,
                          "%lld-%lld-%lu",
                          (long long) state.st_size,
                          ticks,
                          (unsigned long) ReadHeaderStamp(path));
        return (length > 0 && (size_t) length < aSize);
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
AppendRequest(tText* aInOut_pText, const char* aIn_pBuild, char* const* aIn_ppWords)
{
        struct winsize window = { 0 };

        char directory[ PATH_MAX ];

        unsigned int count      = 0U;
        bool         isTerminal = isatty(STDOUT_FILENO) == 1;

        if(getcwd(directory, sizeof(directory)) == NULL)
                return (false);

        if(isTerminal)
                (void) ioctl(STDOUT_FILENO, TIOCGWINSZ, &window);

        while(aIn_ppWords[ count ] != NULL)
                count++;

        AppendString(aInOut_pText, aIn_pBuild);
        AppendString(aInOut_pText, directory);
        AppendString(aInOut_pText, isTerminal ? "1" : "0");
        AppendNumber(aInOut_pText, window.ws_col > 0U ? window.ws_col : 80U);
        AppendNumber(aInOut_pText, window.ws_row > 0U ? window.ws_row : 24U);
        AppendNumber(aInOut_pText, count);

        for(unsigned int index = 0U; index < count; index++)
                AppendString(aInOut_pText, aIn_ppWords[ index ]);

        for(char** ppEntry = environ; *ppEntry != NULL; ppEntry++)
        {
                const char* pValue = strchr(*ppEntry, '=');

                if(pValue == NULL || pValue == *ppEntry)
                        continue;

                AppendBytes(aInOut_pText, *ppEntry, (size_t) (pValue - *ppEntry));
                AppendString(aInOut_pText, "");
                AppendString(aInOut_pText, pValue + 1);
        }

        return (!aInOut_pText->hasFailed);
}

/**
 * @brief Passes on what the daemon sends until the command has ended.
 *
 * @param[in]  aSocket     The connection.
 * @param[out] aOut_pStatus The exit status of the command.
 * @return false when the daemon did nothing, and Tazel itself has to run the command.
 */
static bool
FollowCommand(int aSocket, int* aOut_pStatus)
{
        static const char sWaiting[] = "tazel: waiting for another command in the daemon\n";
        static const char sEnded[]
                = "tazel: the daemon ended while it ran this command; run it again\n";
        static char sPayload[ TAZEL_CLIENT_MAX_FRAME ];

        unsigned char header[ TAZEL_CLIENT_HEADER ];

        bool wasAccepted = false;

        while(ReadAll(aSocket, (char*) header, sizeof(header)))
        {
                uint32_t size = ReadNumber(header + 1);

                if(size > sizeof(sPayload) || !ReadAll(aSocket, sPayload, size))
                        break;

                bool isForwarded = true;

                switch((tFrameKind) header[ 0 ])
                {
                case kFrameOutput:
                        isForwarded = ForwardOutput(STDOUT_FILENO, sPayload, size);
                        break;

                case kFrameError:
                        isForwarded = ForwardOutput(STDERR_FILENO, sPayload, size);
                        break;

                case kFrameExit:
                        /* The low byte is all that a parent process sees of it. */
                        *aOut_pStatus = size > 0U ? (unsigned char) sPayload[ 0 ] : 1;
                        return (true);

                case kFrameWaiting:
                        isForwarded = ForwardOutput(STDERR_FILENO, sWaiting, sizeof(sWaiting) - 1U);
                        break;

                case kFrameDeclined:
                        /* After Ctrl+C it must not run here instead. */
                        *aOut_pStatus = TAZEL_CLIENT_CANCELLED;
                        return (gsWasCancelled != 0);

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

        *aOut_pStatus = gsWasCancelled ? TAZEL_CLIENT_CANCELLED : 1;

        if(gsWasCancelled)
                return (true);

        if(wasAccepted)
                (void) WriteAll(STDERR_FILENO, sEnded, sizeof(sEnded) - 1U);

        return (wasAccepted);
}

/**
 * @brief Runs a command in the daemon.
 *
 * @param[in]  aIn_pProgram   The absolute path of this program.
 * @param[in]  aIn_pDirectory Its directory.
 * @param[in]  aIn_ppWords    The words of the command line, up to a @c NULL.
 * @param[out] aOut_pStatus   The exit status of the command.
 * @return false when the daemon did nothing, and Tazel itself has to run the command.
 */
static bool
TryDaemon(const char*  aIn_pProgram,
          const char*  aIn_pDirectory,
          char* const* aIn_ppWords,
          int*         aOut_pStatus)
{
        struct sockaddr_un address;
        struct sigaction   action = { 0 };
        struct sigaction   interrupt;
        struct sigaction   quit;
        struct sigaction   brokenPipe;

        tText text = { 0 };

        char build[ 64 ];
        char line[ 48 ];

        bool wasRun = false;

        if(IsDaemonOff() || IsOnItsOwn() || !CanDaemonTake(aIn_ppWords) || !IsUtf8()
           || !FindSocket(aIn_pProgram, &address)
           || !FindBuild(aIn_pDirectory, build, sizeof(build)))
                return (false);

        int descriptor = socket(AF_UNIX, SOCK_STREAM, 0);

        if(descriptor < 0)
                return (false);

        (void) fcntl(descriptor, F_SETFD, FD_CLOEXEC);

        int length = 0;

        if(connect(descriptor, (const struct sockaddr*) &address, sizeof(address)) != 0
           || !AppendRequest(&text, build, aIn_ppWords))
                goto gotoClose;

        action.sa_handler = HandleInterrupt;
        (void) sigemptyset(&action.sa_mask);
        (void) sigaction(SIGINT, &action, &interrupt);
        (void) sigaction(SIGQUIT, &action, &quit);
        action.sa_handler = SIG_IGN;
        (void) sigaction(SIGPIPE, &action, &brokenPipe);

        length = snprintf(line, sizeof(line), "run " TAZEL_CLIENT_VERSION " %zu\n", text.size);

        if(WriteAll(descriptor, line, (size_t) length)
           && WriteAll(descriptor, text.pData, text.size))
        {
                /* Only now: a cancellation must not land inside the request. */
                gsSocket = descriptor;

                if(gsWasCancelled)
                        (void) WriteAll(descriptor, "C", 1U);

                wasRun = FollowCommand(descriptor, aOut_pStatus);
        }

        gsSocket = -1;
        (void) sigaction(SIGINT, &interrupt, NULL);
        (void) sigaction(SIGQUIT, &quit, NULL);
        (void) sigaction(SIGPIPE, &brokenPipe, NULL);

gotoClose:
        free(text.pData);
        (void) close(descriptor);
        return (wasRun);
}

/**
 * @brief Finds the absolute path of this program, with no symbolic link in it.
 *
 * @param[out] aOut_pPath The path, in a buffer of @c PATH_MAX bytes.
 * @return false when the system does not tell.
 */
static bool
FindProgram(char* aOut_pPath)
{
#ifdef __APPLE__
        char     path[ PATH_MAX ];
        uint32_t size = sizeof(path);

        return (_NSGetExecutablePath(path, &size) == 0 && realpath(path, aOut_pPath) != NULL);
#else
        return (realpath("/proc/self/exe", aOut_pPath) != NULL);
#endif
}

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
 * @brief Extracts an INI value (handling quotes and inline @c # comments after whitespace).
 *
 * @param[in]  aIn_pRaw    Raw text after @c =.
 * @param[out] aOut_pValue Output buffer.
 * @param[in]  aSize       Output buffer capacity.
 */
static void
ExtractIniValue(const char* aIn_pRaw, char* aOut_pValue, size_t aSize)
{
        while(*aIn_pRaw == ' ' || *aIn_pRaw == '\t')
                aIn_pRaw++;

        size_t out = 0U;

        if(*aIn_pRaw == '"')
        {
                aIn_pRaw++;

                while(*aIn_pRaw != '\x00' && *aIn_pRaw != '"' && out + 1U < aSize)
                {
                        if(*aIn_pRaw == '\\' && (aIn_pRaw[ 1 ] == '"' || aIn_pRaw[ 1 ] == '\\'))
                                aIn_pRaw++;

                        aOut_pValue[ out++ ] = *aIn_pRaw++;
                }

                aOut_pValue[ out ] = '\x00';
                return;
        }

        if(*aIn_pRaw == '\'')
        {
                aIn_pRaw++;

                while(*aIn_pRaw != '\x00' && *aIn_pRaw != '\'' && out + 1U < aSize)
                        aOut_pValue[ out++ ] = *aIn_pRaw++;

                aOut_pValue[ out ] = '\x00';
                return;
        }

        for(size_t index = 0U; aIn_pRaw[ index ] != '\x00' && out + 1U < aSize; index++)
        {
                if(aIn_pRaw[ index ] == '\r' || aIn_pRaw[ index ] == '\n')
                        break;

                if(aIn_pRaw[ index ] == '#' && index > 0U
                   && (aIn_pRaw[ index - 1U ] == ' ' || aIn_pRaw[ index - 1U ] == '\t'))
                        break;

                aOut_pValue[ out++ ] = aIn_pRaw[ index ];
        }

        while(out > 0U && (aOut_pValue[ out - 1U ] == ' ' || aOut_pValue[ out - 1U ] == '\t'))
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
                        (void) setenv(envName, hexValue, 0);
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
                        (void) setenv(envName, hexValue, 0);
                }

                return;
        }
}

/**
 * @brief Pre-reads @c [DotNET] and @c [Daemon] from @c $TAZEL_HOME/User/tazel_settings.txt
 *        before connecting to the daemon or spawning @c tazel-net.
 *
 * @param[in] aIn_ppWords The words after the program's name, up to a @c NULL.
 */
static void
PreReadUserSettings(char* const* aIn_ppWords)
{
        if(SkipsUserSettings(aIn_ppWords))
                return;

        char userDir[ PATH_MAX ];
        char path[ PATH_MAX + sizeof("/tazel_settings.txt") ];

        const char* pTazelHome = FindVariable("TAZEL_HOME");
        int         dirLength  = -1;

        if(pTazelHome != NULL)
        {
                if(pTazelHome[ 0 ] != '/')
                        return;

                dirLength = snprintf(userDir, sizeof(userDir), "%s/User", pTazelHome);
        } else
        {
                const char* pHome = FindVariable("HOME");

                if(pHome == NULL || pHome[ 0 ] != '/')
                        return;

                dirLength = snprintf(userDir, sizeof(userDir), "%s/.Tazel/User", pHome);
        }

        if(dirLength <= 0 || (size_t) dirLength >= sizeof(userDir))
                return;

        int pathLength = snprintf(path, sizeof(path), "%s/tazel_settings.txt", userDir);

        if(pathLength <= 0 || (size_t) pathLength >= sizeof(path))
                return;

        FILE* pFile = fopen(path, "r");

        if(pFile == NULL)
                return;

        char line[ 2048 ];
        char value[ 1024 ];
        int  section = 0; /* 0 = other, 1 = DotNET, 2 = Daemon */

        while(fgets(line, (int) sizeof(line), pFile) != NULL)
        {
                char* pCursor = line;

                while(*pCursor == ' ' || *pCursor == '\t')
                        pCursor++;

                if(*pCursor == '\x00' || *pCursor == '\r' || *pCursor == '\n' || *pCursor == '#')
                        continue;

                if(*pCursor == '[')
                {
                        char* pClose = strchr(pCursor + 1, ']');

                        if(pClose == NULL)
                        {
                                section = 0;
                                continue;
                        }

                        *pClose = '\x00';

                        char* pName = pCursor + 1;

                        while(*pName == ' ' || *pName == '\t')
                                pName++;

                        size_t nameLength = strlen(pName);

                        while(nameLength > 0U
                              && (pName[ nameLength - 1U ] == ' '
                                  || pName[ nameLength - 1U ] == '\t'))
                                pName[ --nameLength ] = '\x00';

                        if(strcmp(pName, "DotNET") == 0)
                                section = 1;
                        else if(strcmp(pName, "Daemon") == 0)
                                section = 2;
                        else
                                section = 0;

                        continue;
                }

                if(section == 0)
                        continue;

                char* pEquals = strchr(pCursor, '=');

                if(pEquals == NULL)
                        continue;

                *pEquals = '\x00';

                size_t keyLength = strlen(pCursor);

                while(keyLength > 0U
                      && (pCursor[ keyLength - 1U ] == ' ' || pCursor[ keyLength - 1U ] == '\t'))
                        pCursor[ --keyLength ] = '\x00';

                ExtractIniValue(pEquals + 1, value, sizeof(value));

                if(section == 1)
                {
                        ApplyDotnetSetting(pCursor, value);
                } else if(section == 2 && strcmp(pCursor, "Directory") == 0 && value[ 0 ] != '\x00')
                {
                        size_t valueLength = strlen(value);

                        if(value[ 0 ] == '/')
                        {
                                if(valueLength < sizeof(gsDaemonDirectory))
                                {
                                        memcpy(gsDaemonDirectory, value, valueLength + 1U);
                                } else
                                {
                                        gsDaemonDirectory[ 0 ] = '\x00';
                                }
                        } else
                        {
                                size_t userDirLength = (size_t) dirLength;

                                if(userDirLength + 1U + valueLength < sizeof(gsDaemonDirectory))
                                {
                                        memcpy(gsDaemonDirectory, userDir, userDirLength);
                                        gsDaemonDirectory[ userDirLength ] = '/';
                                        memcpy(gsDaemonDirectory + userDirLength + 1U,
                                               value,
                                               valueLength + 1U);
                                } else
                                {
                                        gsDaemonDirectory[ 0 ] = '\x00';
                                }
                        }
                }
        }

        (void) fclose(pFile);
}

/**
 * @brief Runs Tazel.
 *
 * @param[in] aCount   The number of words.
 * @param[in] aIn_ppWords The words, the program's name first.
 * @return The exit status of the command.
 */
int
main(int aCount, char** aIn_ppWords)
{
        char program[ PATH_MAX ];
        char directory[ PATH_MAX ];
        char self[ PATH_MAX + sizeof("/tazel-net") ];

        int status = 1;

        if(aCount < 1 || !FindProgram(program))
        {
                (void) fputs("tazel: cannot find its own directory\n", stderr);
                return (1);
        }

        (void) memcpy(directory, program, sizeof(directory));
        *strrchr(directory, '/') = '\x00';

        PreReadUserSettings(aIn_ppWords + 1);

        if(TryDaemon(program, directory, aIn_ppWords + 1, &status))
                return (status);

        (void) snprintf(self, sizeof(self), "%s/tazel-net", directory);
        (void) execv(self, aIn_ppWords);
        (void) fprintf(stderr, "tazel: cannot start %s: %s\n", self, strerror(errno));
        return (1);
}
