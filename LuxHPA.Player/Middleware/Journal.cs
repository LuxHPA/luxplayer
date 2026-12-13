using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Outputs;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;
using System.Diagnostics;
using LogLevel = LuxHPA.Output.LogLevel;
using LogLine = LuxHPA.Protocol.Messages.LogLine;
using WireLevel = LuxHPA.Protocol.Messages.LogLevel;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// Log lines kept for the LuxDSP server, which reads them with <c>LogRequest</c>. The services thread hands over
/// every line it writes to the local log, of every component and output, already filtered by the <c>-d</c> levels.
/// The store lives for the whole process, so sequences keep growing across the runs of an embedded player.
/// </summary>
/// <remarks>
/// Warnings and informational lines are kept apart from debug and trace lines, each in its own ring of
/// <see cref="RetainedLines"/>: at debug level the output writes many lines per second, and the separate ring keeps
/// the connection and failure lines from being pushed out within seconds. A reply merges both rings by sequence; what a ring dropped
/// shows as a gap in the sequences.
/// </remarks>
internal sealed class Journal
{
    #region Constants

    /// <summary>The lines each ring keeps</summary>
    private const int RetainedLines = 512;

    #endregion

    #region Static fields

    /// <summary>Guards the rings and the sequence</summary>
    private static readonly Lock s_gate = new Lock();

    /// <summary>Whether lines are kept: only while a middleware run is open</summary>
    private static bool s_open;

    /// <summary>The sequence of the last line kept</summary>
    private static ulong s_latest;

    /// <summary>Warnings and informational lines</summary>
    private static readonly Queue<Kept> s_summary = new Queue<Kept>(RetainedLines);

    /// <summary>Debug and trace lines</summary>
    private static readonly Queue<Kept> s_detail = new Queue<Kept>(RetainedLines);

    #endregion

    #region Fields

    /// <summary>The services thread that writes the log</summary>
    private readonly Services _services;

    /// <summary>The clock the ages of the lines are measured on</summary>
    private readonly IClockPort _clock;

    #endregion

    #region Constructor

    /// <summary>
    /// Creates the journal of a run
    /// </summary>
    /// <param name="services">The services thread that writes the log</param>
    /// <param name="clock">The clock the ages of the lines are measured on</param>
    public Journal(Services services, IClockPort clock)
    {
        this._services = services;
        this._clock = clock;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Starts keeping lines for a new run; the lines of an earlier run are dropped, the sequence goes on
    /// </summary>
    public static void Open()
    {
        lock (s_gate)
        {
            s_summary.Clear();
            s_detail.Clear();
            s_open = true;
        }
    }

    /// <summary>
    /// Stops keeping lines
    /// </summary>
    public static void Close()
    {
        lock (s_gate)
            s_open = false;
    }

    /// <summary>
    /// Keeps <paramref name="record"/> for the server, if a run is open. Called by the services thread only.
    /// </summary>
    /// <param name="record">The line written to the local log</param>
    public static void Keep(LogRecord record)
    {
        lock (s_gate)
        {
            string message;
            int componentBytes;
            Kept kept;
            Queue<Kept> ring;

            if (!s_open)
                return;
            message = Log.Cut(
                string.Create(record.Message.Length, record.Message, (span, text) =>
                {
                    for (int i = 0; i < span.Length; i++)
                        span[i] = char.IsControl(text[i]) ? ' ' : text[i];
                }),
                ProtocolLimits.MaxLogMessage);
            componentBytes = System.Text.Encoding.UTF8.GetByteCount(record.Component);
            if (string.IsNullOrWhiteSpace(message) || componentBytes == 0 || componentBytes > ProtocolLimits.MaxLogComponent)
                return;
            s_latest++;
            kept = new Kept(s_latest, record.Timestamp, record.Level switch
            {
                LogLevel.Warn => WireLevel.Warn,
                LogLevel.Info => WireLevel.Info,
                LogLevel.Debug => WireLevel.Debug,
                _ => WireLevel.Trace,
            }, record.Component, message);
            ring = record.Level == LogLevel.Warn || record.Level == LogLevel.Info ? s_summary : s_detail;
            if (ring.Count == RetainedLines)
                ring.Dequeue();
            ring.Enqueue(kept);
        }
    }

    /// <summary>
    /// Answers session-scoped log messages; anything else is left to the caller
    /// </summary>
    /// <param name="message">The control message of the server</param>
    /// <param name="session">The session of the run</param>
    /// <returns>The reply, null for a message the journal does not answer</returns>
    public ControlMessage? Reply(ControlMessage message, SessionId session)
    {
        switch (message)
        {
            case ControlMessage.LogRequest request when request.Session == session:
                return this.Lines(request);
            case ControlMessage.SetLogLevel set when set.Session == session:
            {
                LogLevel applied = set.Level switch
                {
                    WireLevel.Warn => LogLevel.Warn,
                    WireLevel.Info => LogLevel.Info,
                    WireLevel.Debug => LogLevel.Debug,
                    _ => LogLevel.Sdebug,
                };

                Log.SetAll(applied);
                // The output library filters its own lines at the level it was given
                NativeEvents.Install(applied, Log.Native);
                Log.Write(LogComponent.Middleware, LogLevel.Info, $"log level set to {set.Level}");
                return new ControlMessage.LogLevelApplied { Session = session, RequestId = set.RequestId, Level = set.Level };
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// Stops the services thread
    /// </summary>
    public void Stop()
    {
        this._services.Stop();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The lines kept after the sequence <paramref name="request"/> names, both rings merged by sequence, up to the
    /// lines it asks for and the protocol limit; their ages are taken on the clock of the player
    /// </summary>
    /// <param name="request">The request of the server</param>
    /// <returns>The reply</returns>
    private ControlMessage.LogLines Lines(ControlMessage.LogRequest request)
    {
        int limit = (int)Math.Min(request.MaxLines, ProtocolLimits.MaxLogLines);
        List<LogLine> lines = new List<LogLine>(limit);
        ulong last;

        lock (s_gate)
        {
            ulong now = this._clock.Now().Nanoseconds;
            long stamp = Stopwatch.GetTimestamp();
            using IEnumerator<Kept> summary = s_summary.Where(line => line.Sequence > request.AfterSequence.Value).GetEnumerator();
            using IEnumerator<Kept> detail = s_detail.Where(line => line.Sequence > request.AfterSequence.Value).GetEnumerator();
            bool hasSummary = summary.MoveNext();
            bool hasDetail = detail.MoveNext();

            while (lines.Count < limit && (hasSummary || hasDetail))
            {
                bool fromSummary = hasSummary && (!hasDetail || summary.Current.Sequence < detail.Current.Sequence);
                Kept kept = fromSummary ? summary.Current : detail.Current;
                ulong age;

                if (fromSummary)
                {
                    hasSummary = summary.MoveNext();
                }
                else
                {
                    hasDetail = detail.MoveNext();
                }
                age = (ulong)Stopwatch.GetElapsedTime(kept.Timestamp, stamp).Ticks * 100;
                lines.Add(new LogLine
                {
                    Sequence = kept.Sequence,
                    PlayerJiffies = new MonotonicTime(now - Math.Min(now, age)).WireJiffies().Value,
                    Level = kept.Level,
                    Component = kept.Component,
                    Message = kept.Message,
                });
            }
            last = s_latest;
        }
        return new ControlMessage.LogLines
        {
            Session = request.Session,
            RequestId = request.RequestId,
            Lines = ValueList.Create(lines.ToArray()),
            LatestSequence = last,
        };
    }

    #endregion

    #region Nested types

    /// <summary>
    /// A line kept for the server
    /// </summary>
    /// <param name="Sequence">The sequence of the line</param>
    /// <param name="Timestamp">The <see cref="Stopwatch"/> timestamp it was written at</param>
    /// <param name="Level">Its level, as the protocol names it</param>
    /// <param name="Component">The component that wrote it</param>
    /// <param name="Message">The text, without control characters and cut to the protocol limit</param>
    private readonly record struct Kept(ulong Sequence, long Timestamp, WireLevel Level, string Component, string Message);

    #endregion
}
