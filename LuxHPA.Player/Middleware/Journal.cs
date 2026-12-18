// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Outputs;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;
using System.Diagnostics;
using System.Text;
using LogLevel = LuxHPA.Output.LogLevel;
using LogLine = LuxHPA.Protocol.Messages.LogLine;
using WireLevel = LuxHPA.Protocol.Messages.LogLevel;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// The log lines on their way to the LuxDSP server. The services thread hands over every line it writes to the local
/// log, of every component and output, already filtered by the levels in force; the control loop sends them in
/// <c>LogLines</c> batches, about every 250 ms or as soon as a batch is full. The lines wait for the server across
/// connections and runs: once <see cref="PendingLines"/> wait, the oldest is dropped and counted, and the count
/// travels with the next batch.
/// </summary>
internal sealed class Journal
{
    #region Constants

    /// <summary>The lines that wait for the server before the oldest is dropped</summary>
    public const int PendingLines = 2048;

    #endregion

    #region Static fields

    /// <summary>How long the lines wait for a batch that is not full</summary>
    private static readonly TimeSpan s_batchPeriod = TimeSpan.FromMilliseconds(250);

    /// <summary>Guards the waiting lines and their counts</summary>
    private static readonly Lock s_gate = new Lock();

    /// <summary>The lines waiting for the server, the oldest first</summary>
    private static readonly Queue<Pending> s_pending = new Queue<Pending>(PendingLines);

    /// <summary>The batch bytes of the waiting lines</summary>
    private static int s_pendingBytes;

    /// <summary>The lines dropped since the last batch</summary>
    private static ulong s_dropped;

    #endregion

    #region Fields

    /// <summary>The services thread that writes the log</summary>
    private readonly Services _services;

    /// <summary>The clock the lines are timed on</summary>
    private readonly IClockPort _clock;

    /// <summary>Receives every level the server sets</summary>
    private readonly Action<LogLevel>? _levelChanged;

    /// <summary>The <see cref="Stopwatch"/> timestamp of the last batch</summary>
    private long _lastBatch = Stopwatch.GetTimestamp();

    #endregion

    #region Constructor

    /// <summary>
    /// Creates the journal of a run
    /// </summary>
    /// <param name="services">The services thread that writes the log</param>
    /// <param name="clock">The clock the lines are timed on</param>
    /// <param name="levelChanged">Receives every level the server sets</param>
    public Journal(Services services, IClockPort clock, Action<LogLevel>? levelChanged)
    {
        this._services = services;
        this._clock = clock;
        this._levelChanged = levelChanged;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Makes <paramref name="record"/> wait for the server, without control characters and cut to the protocol
    /// limit; a line with no text or a component out of the protocol bounds is not sent. Called by the services
    /// thread only: it never waits, and never logs.
    /// </summary>
    /// <param name="record">The line written to the local log</param>
    public static void Keep(LogRecord record)
    {
        string message = Log.Cut(
            string.Create(record.Message.Length, record.Message, (span, text) =>
            {
                for (int i = 0; i < span.Length; i++)
                    span[i] = char.IsControl(text[i]) ? ' ' : text[i];
            }),
            ProtocolLimits.MaxLogMessage);
        int componentBytes = Encoding.UTF8.GetByteCount(record.Component);
        Pending pending;

        if (string.IsNullOrWhiteSpace(message) || componentBytes == 0 || componentBytes > ProtocolLimits.MaxLogComponent
            || record.Component.Any(char.IsControl))
            return;
        pending = new Pending(record.Timestamp, record.Level switch
        {
            LogLevel.Error => WireLevel.Error,
            LogLevel.Warn => WireLevel.Warn,
            LogLevel.Info => WireLevel.Info,
            _ => WireLevel.Debug,
        }, record.Component, message, LogLine.BatchBytes(record.Component, message));
        lock (s_gate)
        {
            if (s_pending.Count == PendingLines)
            {
                s_pendingBytes -= s_pending.Dequeue().Bytes;
                s_dropped++;
            }
            s_pending.Enqueue(pending);
            s_pendingBytes += pending.Bytes;
        }
    }

    /// <summary>
    /// The next batch of the waiting lines, when one is full or <paramref name="due"/>: the oldest lines that fit
    /// <see cref="ProtocolLimits.MaxLogBatch"/>, with the count of the lines dropped, which leave the wait
    /// </summary>
    /// <param name="session">The session of the batch</param>
    /// <param name="now">The jiffies of the player clock now</param>
    /// <param name="due">Whether a batch that is not full goes too</param>
    /// <returns>The batch, null when no line waits, nothing was dropped, or the batch is not full nor due</returns>
    public static ControlMessage.LogLines? Batch(SessionId session, uint now, bool due)
    {
        List<Pending> taken;
        ulong dropped;
        long stamp;
        LogLine[] lines;

        lock (s_gate)
        {
            int bytes = 0;

            if (s_pending.Count == 0 && s_dropped == 0)
                return null;
            if (s_pendingBytes < ProtocolLimits.MaxLogBatch && !due)
                return null;
            taken = new List<Pending>(Math.Min(s_pending.Count, ProtocolLimits.MaxLogBatch / ProtocolLimits.LogLineOverhead));
            while (s_pending.TryPeek(out Pending? next) && bytes + next.Bytes <= ProtocolLimits.MaxLogBatch)
            {
                taken.Add(s_pending.Dequeue());
                bytes += next.Bytes;
            }
            s_pendingBytes -= bytes;
            dropped = s_dropped;
            s_dropped = 0;
        }
        stamp = Stopwatch.GetTimestamp();
        lines = new LogLine[taken.Count];
        for (int i = 0; i < lines.Length; i++)
        {
            Pending pending = taken[i];

            lines[i] = new LogLine
            {
                // A line written before the clock started wraps below zero, as the server reads the jiffies
                PlayerJiffies = unchecked(now - (uint)(long)Stopwatch.GetElapsedTime(pending.Timestamp, stamp).TotalMilliseconds),
                Level = pending.Level,
                Component = pending.Component,
                Message = pending.Message,
            };
        }
        return new ControlMessage.LogLines { Session = session, Dropped = dropped, Lines = ValueList.Create(lines) };
    }

    /// <summary>
    /// Sends the next <see cref="Batch"/> on <paramref name="link"/>, due 250 ms after the last one. Called by the
    /// control loop, after the control messages of its turn. While the link is down the lines keep waiting; the lines of
    /// a batch the link does not take, or that comes while the network is slow to take the control messages, are
    /// counted as dropped.
    /// </summary>
    /// <param name="link">The connection to the server</param>
    public void Send(Link link)
    {
        if (!link.Up
            || Batch(link.Session, this._clock.Now().WireJiffies().Value, Stopwatch.GetElapsedTime(this._lastBatch) >= s_batchPeriod)
                is not { } batch)
            return;
        this._lastBatch = Stopwatch.GetTimestamp();
        if (!link.Congested && link.Send(batch))
            return;
        lock (s_gate)
            s_dropped += batch.Dropped.Value + (ulong)batch.Lines.Count;
    }

    /// <summary>
    /// Answers <c>SetLogLevel</c>: the level applies at once to every component and to the output library; anything
    /// else is left to the caller
    /// </summary>
    /// <param name="message">The control message of the server</param>
    /// <param name="session">The session of the run</param>
    /// <returns>The reply, null for a message the journal does not answer</returns>
    public ControlMessage? Reply(ControlMessage message, SessionId session)
    {
        if (message is not ControlMessage.SetLogLevel set || set.Session != session)
            return null;
        LogLevel applied = set.Level switch
        {
            WireLevel.Error => LogLevel.Error,
            WireLevel.Warn => LogLevel.Warn,
            WireLevel.Info => LogLevel.Info,
            _ => LogLevel.Debug,
        };

        Log.SetAll(applied);
        // The output library filters its own lines at the level it was given
        NativeEvents.Install(applied, Log.Native);
        this._levelChanged?.Invoke(applied);
        Log.Write(LogComponent.Middleware, LogLevel.Info, $"log level set to {set.Level}");
        return new ControlMessage.LogLevelApplied { Session = session, RequestId = set.RequestId, Level = set.Level };
    }

    /// <summary>
    /// Stops the services thread
    /// </summary>
    public void Stop()
    {
        this._services.Stop();
    }

    #endregion

    #region Nested types

    /// <summary>
    /// A line waiting for the server
    /// </summary>
    /// <param name="Timestamp">The <see cref="Stopwatch"/> timestamp it was written at</param>
    /// <param name="Level">Its level, as the protocol names it</param>
    /// <param name="Component">The component that wrote it</param>
    /// <param name="Message">The text, without control characters and cut to the protocol limit</param>
    /// <param name="Bytes">What it counts in a batch</param>
    private sealed record Pending(long Timestamp, WireLevel Level, string Component, string Message, int Bytes);

    #endregion
}
