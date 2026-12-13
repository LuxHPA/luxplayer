using LuxHPA.Player.Platform;
using System.Diagnostics;
using System.Net.Sockets;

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
        List<Socket> sockets = new List<Socket>();

        Wakeup.Open();
        Wakeup.Set();
        Wakeup.Set();
        watch = Stopwatch.StartNew();
        Wakeup.Wait(sockets, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Empty(sockets);

        // The second wake was taken with the first: this wait runs to its deadline
        watch.Restart();
        Wakeup.Wait(sockets, Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(45));

        // A wake after the wait took the last one wakes the next wait
        Wakeup.Set();
        watch.Restart();
        Wakeup.Wait(TimeSpan.FromSeconds(5));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
    }
}
