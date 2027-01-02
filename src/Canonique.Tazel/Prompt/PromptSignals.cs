// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Canonique.Tazel.Prompt;

/// <summary>Ctrl+C for programs that the terminal does not send it to, as the editor has the keys.</summary>
internal static partial class PromptSignals
{
    private const int Interrupted = 2;
    private const uint CtrlC = 0;
    private const uint EveryProgram = 0;

    [UnsupportedOSPlatform("windows")]
    public static void Interrupt(int process) => _ = Kill(process, Interrupted);

    [SupportedOSPlatform("windows")]
    public static void InterruptConsole() => _ = GenerateConsoleCtrlEvent(CtrlC, EveryProgram);

    [LibraryImport("libc", EntryPoint = "kill")]
    private static partial int Kill(int process, int signal);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GenerateConsoleCtrlEvent(uint kind, uint group);
}
