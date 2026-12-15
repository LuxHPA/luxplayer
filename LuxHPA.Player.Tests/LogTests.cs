using LuxHPA.Player.Diagnostics;
using System.Collections.Concurrent;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The lines an embedding application adds to the log of the player
/// </summary>
public class LogTests
{
    #region Public methods

    /// <summary>
    /// A line of the application passes whatever the level of the player, with the moment it was written, and is
    /// refused while no log is installed
    /// </summary>
    [Fact]
    public void AnInjectedLineSkipsTheLevelAndKeepsItsTime()
    {
        LogFilters filters = new LogFilters();
        foreach (LogComponent component in Enum.GetValues<LogComponent>())
            filters[component] = LogLevel.Error;
        BlockingCollection<LogRecord> queue = new BlockingCollection<LogRecord>();
        LogRecord written = new LogRecord(
            DateTime.Now.AddSeconds(-5), System.Diagnostics.Stopwatch.GetTimestamp() - 5 * System.Diagnostics.Stopwatch.Frequency,
            "droid", LogLevel.Debug, string.Empty, 0, "before the connection");

        Log.Install(filters, queue);
        try
        {
            Assert.True(Log.Inject(written));
            Assert.Same(written, Assert.Single(queue));
        }
        finally
        {
            Log.Uninstall();
        }
        Assert.False(Log.Inject(written));
    }

    #endregion
}
