// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Dsl.Build.Prelude;

namespace Progmasoft.Tazel.Driver;

/// <summary>
/// The local pool of <c>--local-resources</c>: what running tests hold, out of the limits. A test starts only when all
/// it needs fits in what is left; a resource without a limit is unlimited.
/// </summary>
internal sealed class ResourcePool(IReadOnlyList<ResourceLimit> limits)
{
    private readonly Dictionary<string, long> _free = limits.ToDictionary(limit => limit.Name, limit => limit.Amount, StringComparer.Ordinal);
    private readonly Dictionary<string, long> _limits = limits.ToDictionary(limit => limit.Name, limit => limit.Amount, StringComparer.Ordinal);
    private readonly System.Threading.Lock _gate = new();
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What <paramref name="needs"/> takes, by resource name.</summary>
    public static IReadOnlyList<(string Name, long Amount)> Amounts(ResourceNeeds needs)
    {
        ArgumentNullException.ThrowIfNull(needs);
        List<(string Name, long Amount)> amounts = [("CPU", needs.Cpus)];
        if (needs.Memory.Bytes > 0)
        {
            amounts.Add(("Memory", needs.Memory.Bytes));
        }

        amounts.AddRange(needs.Custom.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => (entry.Key, (long)entry.Value)));
        return amounts;
    }

    /// <summary>
    /// What of <paramref name="needs"/> is more than the whole limit, which no wait would ever free; null when all of it
    /// fits in an empty pool.
    /// </summary>
    public string? TooMuch(ResourceNeeds needs) =>
        Amounts(needs).Where(need => _limits.TryGetValue(need.Name, out var limit) && need.Amount > limit)
            .Select(need => $"{need.Name}={need.Amount}, more than the whole limit {_limits[need.Name]}")
            .FirstOrDefault();

    /// <summary>Waits until <paramref name="needs"/> fits, then takes it.</summary>
    public async Task AcquireAsync(ResourceNeeds needs, CancellationToken cancel)
    {
        var amounts = Amounts(needs);
        while (true)
        {
            Task released;
            lock (_gate)
            {
                if (amounts.All(need => !_free.TryGetValue(need.Name, out var free) || need.Amount <= free))
                {
                    foreach (var (name, amount) in amounts.Where(need => _free.ContainsKey(need.Name)))
                    {
                        _free[name] -= amount;
                    }

                    return;
                }

                released = _released.Task;
            }

            await released.WaitAsync(cancel).ConfigureAwait(false);
        }
    }

    /// <summary>Gives back what <paramref name="needs"/> took, and wakes the tests that wait.</summary>
    public void Release(ResourceNeeds needs)
    {
        TaskCompletionSource released;
        lock (_gate)
        {
            foreach (var (name, amount) in Amounts(needs).Where(need => _free.ContainsKey(need.Name)))
            {
                _free[name] += amount;
            }

            released = _released;
            _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        released.SetResult();
    }
}
