/* SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
 * SPDX-License-Identifier: MIT */

/* What Tazel.Platform.h asks for, on Linux and macOS. */

#ifdef __APPLE__
#    define _DARWIN_C_SOURCE
#else
#    define _DEFAULT_SOURCE
#endif

#include <errno.h>
#include <limits.h>
#include <signal.h>
#include <stdbool.h>
#include <stddef.h>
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

#include "Tazel.Client.h"
#include "Tazel.Platform.h"

#define TAZEL_POSIX_BLOCKED_LIMIT 3000
#define TAZEL_POSIX_POLL_STEP     250
#define TAZEL_POSIX_INTERRUPTS    3

#ifdef __APPLE__
#    define TAZEL_POSIX_NANOSECONDS(dA_State) ((dA_State).st_mtimespec.tv_nsec)
#else
#    define TAZEL_POSIX_NANOSECONDS(dA_State) ((dA_State).st_mtim.tv_nsec)
#endif

_Static_assert(TAZEL_PLATFORM_PATH >= PATH_MAX, "realpath writes up to PATH_MAX bytes");

extern char** environ;

/* What the signal handler needs. */
static volatile sig_atomic_t gsSocket       = -1;
static volatile sig_atomic_t gsWasCancelled = 0;
static volatile sig_atomic_t gsInterrupts   = 0;

/* What was done with the signals before. */
static struct sigaction gsInterrupt;
static struct sigaction gsQuit;
static struct sigaction gsBrokenPipe;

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

        if(gsInterrupts >= TAZEL_POSIX_INTERRUPTS)
        {
                struct pollfd ready = { STDERR_FILENO, POLLOUT, 0 };

                /* Only when it does not block: whoever reads it may have stopped too. */
                if(poll(&ready, 1U, 0) == 1
                   && write(STDERR_FILENO, sStopped, sizeof(sStopped) - 1U) < 0)
                {
                        /* Nobody reads it. */
                }

                _exit(TAZEL_PLATFORM_CANCELLED);
        }

        /* Without waiting: a daemon that hangs does not read. */
        if(gsSocket >= 0 && send(gsSocket, "C", 1U, MSG_DONTWAIT) < 0)
        {
                /* The command ended in the meantime. */
        }

        errno = savedError;
}

bool
Tazel_Platform_FindProgram(char* aOut_pPath, char* aOut_pDirectory)
{
#ifdef __APPLE__
        char     path[ PATH_MAX ];
        uint32_t size = sizeof(path);

        if(_NSGetExecutablePath(path, &size) != 0 || realpath(path, aOut_pPath) == NULL)
                return (false);
#else
        if(realpath("/proc/self/exe", aOut_pPath) == NULL)
                return (false);
#endif

        (void) memcpy(aOut_pDirectory, aOut_pPath, strlen(aOut_pPath) + 1U);
        *strrchr(aOut_pDirectory, '/') = '\x00';
        return (true);
}

bool
Tazel_Platform_FindWorkingDirectory(char* aOut_pPath)
{
        return (getcwd(aOut_pPath, TAZEL_PLATFORM_PATH) != NULL);
}

bool
Tazel_Platform_FindDaemonDirectory(char* aOut_pPath)
{
#ifdef __APPLE__
        const char* pBase = Tazel_Platform_FindVariable("HOME");
        const char* pRest = "/Library/Application Support/Tazel/Daemon";
#else
        const char* pBase = Tazel_Platform_FindVariable("XDG_DATA_HOME");
        const char* pRest = "/Tazel/Daemon";

        if(pBase == NULL)
        {
                pBase = Tazel_Platform_FindVariable("HOME");
                pRest = "/.local/share/Tazel/Daemon";
        }
#endif

        if(pBase == NULL)
                return (false);

        const char* const parts[] = { pBase, pRest, NULL };

        return (Tazel_Text_Join(aOut_pPath, TAZEL_PLATFORM_PATH, parts));
}

bool
Tazel_Platform_IsAbsolute(const char* aIn_pPath)
{
        return (aIn_pPath[ 0 ] == '/');
}

const char*
Tazel_Platform_FindVariable(const char* aIn_pName)
{
        const char* pValue = getenv(aIn_pName);

        return (pValue != NULL && pValue[ 0 ] != '\x00' ? pValue : NULL);
}

void
Tazel_Platform_SetDefault(const char* aIn_pName, const char* aIn_pValue)
{
        (void) setenv(aIn_pName, aIn_pValue, 0);
}

void
Tazel_Platform_AppendEnvironment(Tazel_Text_tText* aInOut_pText)
{
        for(char** ppEntry = environ; *ppEntry != NULL; ppEntry++)
        {
                const char* pValue = strchr(*ppEntry, '=');

                if(pValue == NULL || pValue == *ppEntry)
                        continue;

                Tazel_Text_AppendBytes(aInOut_pText, *ppEntry, (size_t) (pValue - *ppEntry));
                Tazel_Text_AppendString(aInOut_pText, "");
                Tazel_Text_AppendString(aInOut_pText, pValue + 1);
        }
}

FILE*
Tazel_Platform_Open(const char* aIn_pPath)
{
        return (fopen(aIn_pPath, "rb"));
}

bool
Tazel_Platform_FindState(const char* aIn_pPath, Tazel_Platform_tFileState* aOut_pState)
{
        struct stat state;

        if(stat(aIn_pPath, &state) != 0)
                return (false);

        aOut_pState->size  = (long long) state.st_size;
        aOut_pState->ticks = (long long) state.st_mtime * 10000000LL
                + TAZEL_POSIX_NANOSECONDS(state) / 100;
        return (true);
}

void
Tazel_Platform_FindTerminal(Tazel_Platform_tTerminal* aOut_pTerminal)
{
        struct winsize window = { 0 };

        aOut_pTerminal->isTerminal = isatty(STDOUT_FILENO) == 1;

        if(aOut_pTerminal->isTerminal)
                (void) ioctl(STDOUT_FILENO, TIOCGWINSZ, &window);

        aOut_pTerminal->columns = window.ws_col > 0U ? window.ws_col : 80U;
        aOut_pTerminal->rows    = window.ws_row > 0U ? window.ws_row : 24U;
}

bool
Tazel_Platform_IsOnItsOwn(void)
{
        return ((geteuid() == 0 && Tazel_Platform_FindVariable("SUDO_UID") != NULL)
                || getpriority(PRIO_PROCESS, 0) != 0);
}

bool
Tazel_Platform_IsUtf8(void)
{
        static const char* const spNames[] = { "LC_ALL", "LC_MESSAGES", "LANG" };

        for(size_t index = 0U; index < sizeof(spNames) / sizeof(*spNames); index++)
        {
                const char* pLocale = Tazel_Platform_FindVariable(spNames[ index ]);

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

Tazel_Platform_tConnection
Tazel_Platform_Connect(const char* aIn_pPath)
{
        struct sockaddr_un address = { 0 };

        size_t length = strlen(aIn_pPath);

        if(length >= sizeof(address.sun_path))
                return (TAZEL_PLATFORM_NO_CONNECTION);

        address.sun_family = AF_UNIX;
        memcpy(address.sun_path, aIn_pPath, length + 1U);

        int descriptor = socket(AF_UNIX, SOCK_STREAM, 0);

        if(descriptor < 0)
                return (TAZEL_PLATFORM_NO_CONNECTION);

        (void) fcntl(descriptor, F_SETFD, FD_CLOEXEC);

        if(connect(descriptor, (const struct sockaddr*) &address, sizeof(address)) != 0)
        {
                (void) close(descriptor);
                return (TAZEL_PLATFORM_NO_CONNECTION);
        }

        return (descriptor);
}

void
Tazel_Platform_Disconnect(Tazel_Platform_tConnection aConnection)
{
        (void) close(aConnection);
}

bool
Tazel_Platform_Send(Tazel_Platform_tConnection aConnection, const char* aIn_pData, size_t aSize)
{
        while(aSize > 0U)
        {
                ssize_t written = write(aConnection, aIn_pData, aSize);

                if(written < 0 && errno == EINTR)
                        continue;

                if(written <= 0)
                        return (false);

                aIn_pData += written;
                aSize     -= (size_t) written;
        }

        return (true);
}

bool
Tazel_Platform_Receive(Tazel_Platform_tConnection aConnection, char* aOut_pData, size_t aSize)
{
        while(aSize > 0U)
        {
                ssize_t got = read(aConnection, aOut_pData, aSize);

                if(got < 0 && errno == EINTR)
                        continue;

                if(got <= 0)
                        return (false);

                aOut_pData += got;
                aSize      -= (size_t) got;
        }

        return (true);
}

bool
Tazel_Platform_Forward(bool aIsError, const char* aIn_pData, size_t aSize)
{
        int descriptor = aIsError ? STDERR_FILENO : STDOUT_FILENO;
        int blocked    = 0;

        while(aSize > 0U)
        {
                struct pollfd ready = { descriptor, POLLOUT, 0 };

                /* In steps, since a signal may arrive between a look at the flag and the wait. */
                int count = poll(&ready, 1U, TAZEL_POSIX_POLL_STEP);

                if(count <= 0)
                {
                        if(gsWasCancelled)
                                blocked += TAZEL_POSIX_POLL_STEP;

                        if(blocked >= TAZEL_POSIX_BLOCKED_LIMIT)
                                return (false);

                        continue;
                }

                /* A pipe that is ready takes this much without blocking. */
                ssize_t written = write(descriptor, aIn_pData, aSize < PIPE_BUF ? aSize : PIPE_BUF);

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

void
Tazel_Platform_BeginInterrupts(void)
{
        struct sigaction action = { 0 };

        action.sa_handler = HandleInterrupt;
        (void) sigemptyset(&action.sa_mask);
        (void) sigaction(SIGINT, &action, &gsInterrupt);
        (void) sigaction(SIGQUIT, &action, &gsQuit);
        action.sa_handler = SIG_IGN;
        (void) sigaction(SIGPIPE, &action, &gsBrokenPipe);
}

void
Tazel_Platform_PassInterrupts(Tazel_Platform_tConnection aConnection)
{
        gsSocket = aConnection;

        if(gsWasCancelled)
                (void) Tazel_Platform_Send(aConnection, "C", 1U);
}

void
Tazel_Platform_EndInterrupts(void)
{
        gsSocket = -1;
        (void) sigaction(SIGINT, &gsInterrupt, NULL);
        (void) sigaction(SIGQUIT, &gsQuit, NULL);
        (void) sigaction(SIGPIPE, &gsBrokenPipe, NULL);
}

bool
Tazel_Platform_WasCancelled(void)
{
        return (gsWasCancelled != 0);
}

int
Tazel_Platform_RunTazel(const char* aIn_pDirectory, char** aIn_ppWords)
{
        char self[ TAZEL_PLATFORM_PATH + sizeof("/tazel-net") ];

        (void) snprintf(self, sizeof(self), "%s/tazel-net", aIn_pDirectory);
        (void) execv(self, aIn_ppWords);
        (void) fprintf(stderr, "tazel: cannot start %s: %s\n", self, strerror(errno));
        return (1);
}

/**
 * @brief Runs Tazel.
 *
 * @param[in] aCount      The number of words.
 * @param[in] aIn_ppWords The words, the program's name first.
 * @return The exit status of the command.
 */
int
main(int aCount, char** aIn_ppWords)
{
        return (aCount < 1 ? 1 : Tazel_Client_Run(aIn_ppWords));
}
