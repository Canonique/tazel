// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Canonique.Tazel.Lock;

/// <summary>
/// Finds <c>libz3</c>, beside tazel or in the system, and exposes the minimal architecture-independent Z3 C API bindings
/// required by <see cref="Z3ModuleResolver"/> (works on x64 and arm64 across Linux, macOS, Windows, and BSDs).
/// </summary>
internal static class Z3Native
{
    internal const int LFalse = -1;
    internal const int LUndef = 0;
    internal const int LTrue = 1;

    private static readonly string[] Names = ["libz3", "/opt/homebrew/lib/libz3.dylib", "/usr/local/lib/libz3.dylib", "libz3.so.4"];

    private static readonly string[] Directories =
        ["/usr/lib/x86_64-linux-gnu", "/usr/lib/aarch64-linux-gnu", "/usr/lib64", "/usr/lib", "/usr/local/lib"];

    private static readonly Lazy<IntPtr> Library = new(() =>
    {
        var library = Load(Candidates(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("LD_LIBRARY_PATH")));
        NativeLibrary.SetDllImportResolver(typeof(Z3Native).Assembly, (name, _, _) => name == "libz3" ? library : IntPtr.Zero);
        return library;
    });

    /// <summary>Loads libz3, once.</summary>
    /// <exception cref="ResolutionException">There is none for this system.</exception>
    internal static void EnsureInitialized() => Require(Library.Value);

    /// <summary>Refuses a library that was not found, saying where to get one.</summary>
    internal static void Require(IntPtr library)
    {
        if (library == IntPtr.Zero)
        {
            throw new ResolutionException("Z3, which chooses the versions of dependencies, is not on this system; install " +
                "libz3-4 (Debian, Ubuntu), z3-libs (Fedora) or z3 (Arch Linux, Alpine, FreeBSD, Homebrew), or on Windows put the " +
                "libz3.dll of a Z3 release for this processor (https://github.com/Z3Prover/z3/releases) beside tazel.exe");
        }
    }

    /// <summary>
    /// The names to try, in order. The plain one is what the archive carries, beside tazel; Windows has no other place.
    /// Elsewhere the system's follow. Most distributions put the whole version in the name (libz3.so.4.16, libz3.so.5.5)
    /// and the plain name in a development package, so the directories are searched as well, those of
    /// <paramref name="loaderPath"/> (LD_LIBRARY_PATH) first, as the loader does.
    /// </summary>
    internal static IEnumerable<string> Candidates(bool windows, string? loaderPath) => windows
        ? ["libz3"]
        : Names.Concat(Installed([.. (loaderPath ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries), .. Directories]));

    /// <summary>The first of <paramref name="candidates"/> that loads; zero when none does.</summary>
    internal static IntPtr Load(IEnumerable<string> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, typeof(Z3Native).Assembly, null, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>The files libz3.so.VERSION in <paramref name="directories"/>, in their order, the newest of each first.</summary>
    internal static IEnumerable<string> Installed(IEnumerable<string> directories) => directories
        .Where(Directory.Exists)
        .SelectMany(directory => Directory.EnumerateFiles(directory, "libz3.so.*", new EnumerationOptions { IgnoreInaccessible = true })
            .Select(path => (Path: path, Version: ParseVersion(Path.GetFileName(path)["libz3.so.".Length..])))
            .Where(file => file.Version is not null)
            .OrderByDescending(file => file.Version)
            .Select(file => file.Path));

    // Version wants two parts at least.
    private static Version? ParseVersion(string text) =>
        Version.TryParse(text.Contains('.', StringComparison.Ordinal) ? text : text + ".0", out var version) ? version : null;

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
