// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace Canonique.Tazel.Lock;

/// <summary>
/// Registers a <see cref="NativeLibrary"/> fallback resolver for <c>libz3</c> and exposes the minimal architecture-independent
/// Z3 C API bindings required by <see cref="Z3ModuleResolver"/> (works on x64 and arm64 across Linux, macOS, Windows, and BSDs).
/// </summary>
internal static class Z3Native
{
    internal const int LFalse = -1;
    internal const int LUndef = 0;
    internal const int LTrue = 1;

    private static int _initialized;

    private static readonly string[] LinuxAndBsdCandidates =
    [
        "libz3.so.4",
        "libz3.so",
        "/usr/lib/x86_64-linux-gnu/libz3.so.4",
        "/usr/lib/aarch64-linux-gnu/libz3.so.4",
        "/usr/lib/libz3.so.4",
        "/usr/lib/libz3.so",
        "/usr/local/lib/libz3.so",
    ];

    private static readonly string[] MacOsCandidates =
    [
        "/opt/homebrew/lib/libz3.dylib",
        "/usr/local/lib/libz3.dylib",
        "libz3.dylib",
    ];

    internal static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }

        NativeLibrary.SetDllImportResolver(typeof(Z3Native).Assembly, Resolve);
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!libraryName.Contains("z3", StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var handle))
        {
            return handle;
        }

        var candidates = OperatingSystem.IsMacOS()
            ? MacOsCandidates
            : OperatingSystem.IsWindows()
                ? Array.Empty<string>()
                : LinuxAndBsdCandidates;

        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    internal static extern IntPtr Z3_mk_config();

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    internal static extern void Z3_del_config(IntPtr c);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    internal static extern void Z3_set_param_value(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string paramId, [MarshalAs(UnmanagedType.LPUTF8Str)] string paramValue);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_context(IntPtr c);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_del_context(IntPtr c);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_int_sort(IntPtr c);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_bool_sort(IntPtr c);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_string_symbol(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string s);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_const(IntPtr c, IntPtr sym, IntPtr sort);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_int(IntPtr c, int v, IntPtr sort);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_false(IntPtr c);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_eq(IntPtr c, IntPtr l, IntPtr r);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_ge(IntPtr c, IntPtr t1, IntPtr t2);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_le(IntPtr c, IntPtr t1, IntPtr t2);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_gt(IntPtr c, IntPtr t1, IntPtr t2);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_ite(IntPtr c, IntPtr t1, IntPtr t2, IntPtr t3);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_implies(IntPtr c, IntPtr t1, IntPtr t2);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_add(IntPtr c, uint numArgs, IntPtr[] args);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_or(IntPtr c, uint numArgs, IntPtr[] args);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_optimize(IntPtr c);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_optimize_inc_ref(IntPtr c, IntPtr o);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_optimize_dec_ref(IntPtr c, IntPtr o);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_optimize_assert(IntPtr c, IntPtr o, IntPtr a);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint Z3_optimize_minimize(IntPtr c, IntPtr o, IntPtr t);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint Z3_optimize_maximize(IntPtr c, IntPtr o, IntPtr t);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Z3_optimize_check(IntPtr c, IntPtr o, uint numAssumptions, IntPtr[]? assumptions);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_optimize_get_model(IntPtr c, IntPtr o);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_model_inc_ref(IntPtr c, IntPtr m);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_model_dec_ref(IntPtr c, IntPtr m);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool Z3_model_eval(IntPtr c, IntPtr m, IntPtr t, [MarshalAs(UnmanagedType.I1)] bool modelCompletion, out IntPtr v);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool Z3_get_numeral_int(IntPtr c, IntPtr v, out int i);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_solver(IntPtr c);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_solver_inc_ref(IntPtr c, IntPtr s);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_solver_dec_ref(IntPtr c, IntPtr s);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_mk_params(IntPtr c);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_params_inc_ref(IntPtr c, IntPtr p);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_params_dec_ref(IntPtr c, IntPtr p);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_params_set_bool(IntPtr c, IntPtr p, IntPtr k, [MarshalAs(UnmanagedType.I1)] bool v);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_solver_set_params(IntPtr c, IntPtr s, IntPtr p);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_solver_assert(IntPtr c, IntPtr s, IntPtr a);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Z3_solver_check_assumptions(IntPtr c, IntPtr s, uint numAssumptions, IntPtr[] assumptions);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_solver_get_unsat_core(IntPtr c, IntPtr s);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_ast_vector_inc_ref(IntPtr c, IntPtr v);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void Z3_ast_vector_dec_ref(IntPtr c, IntPtr v);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint Z3_ast_vector_size(IntPtr c, IntPtr v);

    [DllImport("libz3", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr Z3_ast_vector_get(IntPtr c, IntPtr v, uint i);
}
