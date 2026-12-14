// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Progmasoft.Tazel.Dsl.Common;

namespace Progmasoft.Tazel.Dsl.Build.Prelude;

/// <summary>
/// What a test takes from the local pool of <c>--local-resources</c> while it runs:
/// <c>Resources = new() { Cpus = 2, Memory = 512L.Mebibytes(), Custom = new() { ["GPU"] = 1 } }</c>. It starts only
/// when all of it fits in what the other running tests leave.
/// </summary>
public sealed record ResourceNeeds
{
    /// <summary>Processors, from the pool's <c>CPU</c>; default 1.</summary>
    public int Cpus { get; init; } = 1;

    /// <summary>Memory, from the pool's <c>Memory</c>; default none.</summary>
    public ByteSize Memory { get; init; }

    /// <summary>
    /// Other resources by name, case-sensitive, as <c>--local-resources</c> names them (<c>GPU</c>,
    /// <c>License.IntelCompiler</c>); one the command line and <c>tazel_options.txt</c> do not limit is unlimited.
    /// </summary>
    public Dictionary<string, int> Custom { get; init; } = new(System.StringComparer.Ordinal);
}
