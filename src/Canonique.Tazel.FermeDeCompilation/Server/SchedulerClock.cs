// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.FermeDeCompilation.Scheduling;
using Microsoft.Extensions.Hosting;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>Has the scheduler look once a second at what became due.</summary>
internal sealed class SchedulerClock(Scheduler scheduler, TimeProvider clock) : BackgroundService
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                scheduler.Tick();
            }
        }
        catch (OperationCanceledException)
        {
            // The server stops.
        }
    }
}
