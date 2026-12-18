// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Platform;
using System.Diagnostics;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The wakes of the control loop: a wake ends the wait at once, wakes before the wait count as one, and a wait with
/// none runs to its deadline
/// </summary>
public class WakeupTests
{
    /// <summary>
    /// Two wakes before a wait end it at once and leave nothing for the next wait; a wake after it ends the wait
    /// that follows
    /// </summary>
    [Fact]
    public void WakeEndsTheWaitAndCoalesces()
    {
        Stopwatch watch;

        Wakeup.Open();
        Wakeup.Set();
        Wakeup.Set();
        watch = Stopwatch.StartNew();
        Wakeup.Wait(Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));

        // The second wake was taken with the first: this wait runs to its deadline
        watch.Restart();
        Wakeup.Wait(Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(45));

        // A wake after the wait took the last one wakes the next wait
        Wakeup.Set();
        watch.Restart();
        Wakeup.Wait(TimeSpan.FromSeconds(5));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
    }
}
