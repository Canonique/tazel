// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Environment;

namespace Canonique.Tazel.Dsl.Settings;

/// <summary>
/// Evaluates <c>[SetEnvironment]</c> and <c>[SetShellOutputs*]</c> from <c>tazel_settings.txt</c> for
/// <see cref="GetEnvironment.From"/>. Evaluated fresh per command (never cached across daemon commands),
/// enforces a 10-second default timeout and non-zero exit failure for shell outputs, trims only trailing
/// <c>\r\n</c>/<c>\n</c>, and records every accessed value so it enters the Cadre Celeste evaluation key.
/// </summary>
internal sealed class SettingsEnvironment : IEnvironmentValues
{
    /// <summary>Default timeout for executing a <c>[SetShellOutputs*]</c> command.</summary>
    public static readonly TimeSpan DefaultShellTimeout = TimeSpan.FromSeconds(10);

    private readonly string _root;
    private readonly IReadOnlyDictionary<string, EnvironmentSetting> _entries;
    private readonly IReadOnlyList<ShellOutputDefinition> _shellOutputs;
    private readonly TimeSpan _timeout;
    private readonly Func<string, string, TimeSpan, (int ExitCode, string Output, string Errors)> _runner;
    private readonly ConcurrentDictionary<string, Lazy<string?>> _resolved = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string?> _accessed = new(StringComparer.Ordinal);
    private readonly bool _isLinux;
    private readonly bool _isMacOS;
    private readonly bool _isWindows;
    private IReadOnlyDictionary<string, Layer> _layers = new Dictionary<string, Layer>(StringComparer.Ordinal);

    internal SettingsEnvironment(
        string root,
        IReadOnlyDictionary<string, EnvironmentSetting> entries,
        IReadOnlyList<ShellOutputDefinition> shellOutputs,
        TimeSpan? timeout = null,
        Func<string, string, TimeSpan, (int ExitCode, string Output, string Errors)>? runner = null,
        (bool IsLinux, bool IsMacOS, bool IsWindows)? osOverride = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(shellOutputs);
        _root = root;
        _entries = entries;
        _shellOutputs = shellOutputs;
        _timeout = timeout ?? DefaultShellTimeout;
        _runner = runner ?? RunShellCommand;
        if (osOverride is { } os)
        {
            (_isLinux, _isMacOS, _isWindows) = os;
        }
        else
        {
            _isLinux = OperatingSystem.IsLinux();
            _isMacOS = OperatingSystem.IsMacOS();
            _isWindows = OperatingSystem.IsWindows();
        }
    }

    /// <summary>Every <c>GetEnvironment.From(name)</c> read during this command, for the Cadre Celeste key.</summary>
    public IReadOnlyDictionary<string, string?> AccessedValues => _accessed;

    /// <summary>
    /// Loads <c>[SetEnvironment]</c> and user <c>[SetShellOutputs*]</c> for a module rooted at <paramref name="root"/>.
    /// Main modules inherit layered <c>tazel_settings.txt</c>; dependency modules read only their own <c>tazel_settings.txt</c>
    /// (and can never define <c>[SetShellOutputs*]</c>).
    /// </summary>
    public static SettingsEnvironment? Load(string root, bool inherit)
    {
        ArgumentNullException.ThrowIfNull(root);
        TazelSettings settings;
        IReadOnlyDictionary<string, Layer> origins;
        if (inherit)
        {
            var layered = TazelSettingsFile.Layered(root);
            if (layered.Layers.Count == 0 || layered.Settings.Environment.Count == 0)
            {
                return null;
            }

            settings = layered.Settings;
            origins = layered.Origins;
        }
        else
        {
            var own = Path.Combine(root, TazelSettings.FileName);
            if (!File.Exists(own))
            {
                return null;
            }

            var userSettings = TazelSettingsFile.ReadUserOnly();
            var userShellKeys = new HashSet<string>(userSettings.ShellOutputs.Select(s => s.Name), StringComparer.Ordinal);
            var parsed = TazelSettingsFile.Parse(File.ReadAllText(own), own, isUserLayer: false, knownShellOutputNames: userShellKeys);
            if (parsed.Settings.Environment.Count == 0)
            {
                return null;
            }

            settings = parsed.Settings with { ShellOutputs = userSettings.ShellOutputs };
            var layer = new Layer(LayerKind.Local, own);
            origins = settings.Environment.Keys.ToDictionary(name => $"SetEnvironment.{name}", _ => layer, StringComparer.Ordinal);
        }

        return new SettingsEnvironment(root, settings.Environment, settings.ShellOutputs) { _layers = origins };
    }

    /// <summary>The layer whose file has the value of <paramref name="name"/>, or null when none has it.</summary>
    internal Layer? LayerOf(string name) => _layers.GetValueOrDefault($"SetEnvironment.{name}");

    /// <inheritdoc />
    public string? Get(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var value = _resolved.GetOrAdd(name, key => new Lazy<string?>(() => Evaluate(key), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        _accessed[name] = value;
        return value;
    }

    private string? Evaluate(string name)
    {
        if (!_entries.TryGetValue(name, out var entry))
        {
            return null;
        }

        if (entry.Literal is not null)
        {
            return entry.Literal;
        }

        var shellKey = entry.ShellOutputKey!;
        var definition = TazelSettingsFile.ResolveShellOutputForOs(_shellOutputs, shellKey, _isLinux, _isMacOS, _isWindows);
        if (definition is null)
        {
            // Defined only for another operating system -> absent (null), not an error.
            return null;
        }

        var result = _runner(definition.Command, _root, _timeout);
        if (result.ExitCode != 0)
        {
            throw new DslException(
                $"{entry.Source}: [SetEnvironment] '{entry.Name}' failed running [SetShellOutputs] '{shellKey}' ({definition.Source}) with exit code {result.ExitCode}: {result.Errors.Trim()}");
        }

        return result.Output.TrimEnd('\r', '\n');
    }

    private static (int ExitCode, string Output, string Errors) RunShellCommand(string commandLine, string workingDirectory, TimeSpan timeout)
    {
        var argv = new CustomStep.Shell(commandLine).Started(OperatingSystem.IsWindows());
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var result = Processes.CaptureAsync(argv, workingDirectory, Processes.Inherited(), cts.Token).GetAwaiter().GetResult();
            return (result.ExitCode, result.Output, result.Errors);
        }
        catch (OperationCanceledException error)
        {
            throw new DslException(
                $"[SetShellOutputs] command '{commandLine}' timed out after {timeout.TotalSeconds:0.#}s", error);
        }
    }
}
