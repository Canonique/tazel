// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Canonique.Tazel.CadreCeleste.FocusCeleste;

/// <summary>
/// Immutable summary of a Focus Celeste pruning pass over a <see cref="GraphEngine"/>.
/// </summary>
public sealed record FocusPlan(
    WorkingSet WorkingSet,
    int ActiveCount,
    int FrontierCount,
    int PrunedCount,
    int VerificationSetCount,
    IReadOnlyList<string> ActiveDirectories,
    IReadOnlyDictionary<NodeKey, IReadOnlyList<NodeKey>> FrontierDependencies,
    TimeSpan Elapsed,
    bool CompactedInterner);
