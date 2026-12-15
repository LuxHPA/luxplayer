using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Middleware;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;
using System.Collections.Concurrent;
using System.Diagnostics;
using LogLevel = LuxHPA.Output.LogLevel;
using WireLevel = LuxHPA.Protocol.Messages.LogLevel;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The tests that install the log of the process run apart from the others, which would write to it
/// </summary>
[CollectionDefinition(nameof(LogCollection), DisableParallelization = true)]
public sealed class LogCollection;

/// <summary>
/// The lines an embedding application adds to the log of the player, and the level the server sets
/// </summary>
[Collection(nameof(LogCollection))]
public sealed class LogTests
{
    #region Static fields

    /// <summary>The session of the run</summary>
    private static readonly SessionId s_session = new SessionId(Convert.FromHexString("0123456789abcdef0123456789abcdef"));

    #endregion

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
            DateTime.Now.AddSeconds(-5), Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency,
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

    /// <summary>
    /// The level the server sets applies at once to every component and reaches the embedding application
    /// </summary>
    [Fact]
    public void TheLevelOfTheServerAppliesAtOnceAndReachesTheApplication()
    {
        LogFilters filters = new LogFilters();
        foreach (LogComponent component in Enum.GetValues<LogComponent>())
            filters[component] = LogLevel.Debug;
        LogLevel? received = null;
        Services services = new Services(filters, null);
        Journal journal = new Journal(services, new MonotonicClock(), level => received = level);

        try
        {
            ControlMessage? reply = journal.Reply(
                new ControlMessage.SetLogLevel { Session = s_session, RequestId = 7, Level = WireLevel.Warn }, s_session);

            Assert.Equal(LogLevel.Warn, received);
            Assert.Equal(7UL, Assert.IsType<ControlMessage.LogLevelApplied>(reply).RequestId.Value);
            foreach (LogComponent component in Enum.GetValues<LogComponent>())
            {
                Assert.True(Log.Enabled(component, LogLevel.Warn));
                Assert.False(Log.Enabled(component, LogLevel.Info));
            }
        }
        finally
        {
            Log.Uninstall();
        }
    }

    #endregion
}
