// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Canonique.Tazel.Dsl.Common;

/// <summary>Which targets may depend on a target.</summary>
public enum Visibility
{
    /// <summary>Only the targets of the same project file.</summary>
    Private,

    /// <summary>Every package of the module.</summary>
    Module,

    /// <summary>Every package of the module and the modules that depend on it.</summary>
    Public,
}

/// <summary>How much a test may take; it sets the default timeout.</summary>
public enum TestSize
{
    /// <summary>One minute.</summary>
    Small,

    /// <summary>Five minutes.</summary>
    Medium,

    /// <summary>Fifteen minutes.</summary>
    Large,

    /// <summary>Sixty minutes.</summary>
    Enormous,
}

/// <summary>A target a project file declared. <c>Depends</c> takes its label, not this value.</summary>
public sealed class Target
{
    internal Target(string label) => Label = label;

    /// <summary>The label of the target, such as <c>//core:math</c>.</summary>
    public string Label { get; }

    /// <inheritdoc/>
    public override string ToString() => Label;
}

/// <summary>How a dependency transitions to another configuration.</summary>
public enum DependencyTransitionKind
{
    /// <summary>Stay in the dependent target's configuration.</summary>
    None,

    /// <summary>Build for the host execution platform (like Bazel's <c>cfg = "exec"</c>).</summary>
    Exec,

    /// <summary>Build for an explicit target platform (built-in name, MODULE.csx short name, or platform label).</summary>
    OnPlatform,
}

/// <summary>A bounded configuration transition on a dependency edge (platform and/or build mode).</summary>
public sealed record DependencyTransition(
    DependencyTransitionKind Kind,
    string? Platform = null,
    BuildMode? Mode = null)
{
    /// <summary>No transition: inherit the dependent target's configuration.</summary>
    public static DependencyTransition None { get; } = new(DependencyTransitionKind.None);

    /// <summary>Transition to the host execution platform.</summary>
    public static DependencyTransition Exec() => new(DependencyTransitionKind.Exec);

    /// <summary>Transition to the host execution platform in <paramref name="mode"/>.</summary>
    public static DependencyTransition Exec(BuildMode mode) => new(DependencyTransitionKind.Exec, null, mode);

    /// <summary>Transition to the named target platform (built-in name, MODULE.csx short name, or platform label).</summary>
    public static DependencyTransition OnPlatform(string platform) => OnPlatformInternal(platform, null);

    /// <summary>Transition to the named target platform in <paramref name="mode"/>.</summary>
    public static DependencyTransition OnPlatform(string platform, BuildMode mode) => OnPlatformInternal(platform, mode);

    private static DependencyTransition OnPlatformInternal(string platform, BuildMode? mode)
    {
        ArgumentNullException.ThrowIfNull(platform);
        if (string.IsNullOrWhiteSpace(platform))
        {
            throw new DslException("OnPlatform requires a non-empty platform name or label");
        }

        return new DependencyTransition(DependencyTransitionKind.OnPlatform, platform.Trim(), mode);
    }

    /// <inheritdoc/>
    public override string ToString() => Kind switch
    {
        DependencyTransitionKind.Exec => Mode is { } m ? $"exec:{m.ToString().ToLowerInvariant()}" : "exec",
        DependencyTransitionKind.OnPlatform => Mode is { } m
            ? $"platform:{Platform}:{m.ToString().ToLowerInvariant()}"
            : $"platform:{Platform}",
        _ => "none",
    };
}

/// <summary>A target that another depends on, by its label and optional configuration transition.</summary>
public sealed class TargetReference
{
    private TargetReference(string label, DependencyTransition transition)
    {
        Label = label;
        Transition = transition;
    }

    /// <summary>The label as written, such as <c>//:math</c>, <c>:math</c> or <c>@dep//:x</c>.</summary>
    public string Label { get; }

    /// <summary>The configuration transition applied to this dependency edge.</summary>
    public DependencyTransition Transition { get; }

    /// <summary>A label.</summary>
    public static implicit operator TargetReference(string label) => FromLabel(label);

    /// <summary>A label.</summary>
    public static TargetReference FromLabel(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        return new TargetReference(label, DependencyTransition.None);
    }

    /// <summary>A dependency built for the host execution platform (<c>Exec("//tools:gen")</c>).</summary>
    public static TargetReference Exec(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        return new TargetReference(label, DependencyTransition.Exec());
    }

    /// <summary>A dependency built for the host execution platform in <paramref name="mode"/>.</summary>
    public static TargetReference Exec(string label, BuildMode mode)
    {
        ArgumentNullException.ThrowIfNull(label);
        return new TargetReference(label, DependencyTransition.Exec(mode));
    }

    /// <summary>A dependency built for another platform (<c>OnPlatform("//firmware:image", "board")</c>).</summary>
    public static TargetReference OnPlatform(string label, string platform)
    {
        ArgumentNullException.ThrowIfNull(label);
        return new TargetReference(label, DependencyTransition.OnPlatform(platform));
    }

    /// <summary>A dependency built for another platform in <paramref name="mode"/>.</summary>
    public static TargetReference OnPlatform(string label, string platform, BuildMode mode)
    {
        ArgumentNullException.ThrowIfNull(label);
        return new TargetReference(label, DependencyTransition.OnPlatform(platform, mode));
    }

    /// <summary>A dependency built for another platform value.</summary>
    public static TargetReference OnPlatform(string label, Platform platform)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(platform);
        return new TargetReference(label, DependencyTransition.OnPlatform(platform.Name()));
    }

    /// <summary>A dependency built for another platform value in <paramref name="mode"/>.</summary>
    public static TargetReference OnPlatform(string label, Platform platform, BuildMode mode)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(platform);
        return new TargetReference(label, DependencyTransition.OnPlatform(platform.Name(), mode));
    }

    /// <inheritdoc/>
    public override string ToString() => Transition.Kind == DependencyTransitionKind.None
        ? Label
        : $"{Label} ({Transition})";
}

/// <summary>The targets a target depends on, by their labels: <c>["//:math", ":util", "@dep//:x"]</c>.</summary>
[CollectionBuilder(typeof(TargetReferences), nameof(Create))]
public sealed class TargetReferences : IEnumerable<TargetReference>
{
    private readonly TargetReference[] _items;

    private TargetReferences(TargetReference[] items) => _items = items;

    /// <summary>No targets.</summary>
    public static TargetReferences None { get; } = new([]);

    /// <summary>The references, in their order.</summary>
    public IReadOnlyList<TargetReference> Items => _items;

    /// <summary>Builds the references of a collection expression.</summary>
    public static TargetReferences Create(ReadOnlySpan<TargetReference> items) => new(items.ToArray());

    /// <inheritdoc/>
    public IEnumerator<TargetReference> GetEnumerator() =>
        ((IEnumerable<TargetReference>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
