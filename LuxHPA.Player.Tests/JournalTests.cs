// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Middleware;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Framing;
using LuxHPA.Protocol.Messages;
using System.Buffers;
using System.Diagnostics;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The log lines on their way to the server: they wait in order up to a bound, the oldest dropped and counted, and
/// leave in batches that a control frame always takes
/// </summary>
public class JournalTests
{
    #region Static fields

    /// <summary>The session of the batches</summary>
    private static readonly SessionId s_session = new SessionId(Convert.FromHexString("0123456789abcdef0123456789abcdef"));

    #endregion

    #region Public methods

    /// <summary>
    /// Past the bound the oldest lines go and the first batch counts them; every batch encodes within a control frame,
    /// the lines in the order they were written
    /// </summary>
    [Fact]
    public void FullWaitDropsTheOldestAndBatchesFitAFrame()
    {
        List<LogLine> sent = new List<LogLine>();
        ulong dropped = 0;
        int batches = 0;

        Drain();
        for (int i = 0; i < Journal.PendingLines + 5; i++)
            Journal.Keep(Record(LogLevel.Debug, $"line {i} " + new string('<', i % 3000)));
        while (Journal.Batch(s_session, 0, false) is { } batch)
        {
            ArrayBufferWriter<byte> frame = new ArrayBufferWriter<byte>();

            new FrameWriter().WriteControl(batch, frame);
            Assert.True(frame.WrittenCount <= ProtocolLimits.HeaderLength + ProtocolLimits.MaxControlBody);
            Assert.True(batch.Lines.AsSpan().ToArray().Sum(line => LogLine.BatchBytes(line.Component, line.Message)) <= ProtocolLimits.MaxLogBatch);
            Assert.True(batches == 0 || batch.Dropped.Value == 0);
            dropped += batch.Dropped.Value;
            sent.AddRange(batch.Lines.AsSpan().ToArray());
            batches++;
        }
        // The rest is not full: it waits until it is due
        if (Journal.Batch(s_session, 0, true) is { } rest)
            sent.AddRange(rest.Lines.AsSpan().ToArray());
        Assert.Equal(5UL, dropped);
        Assert.Equal(Journal.PendingLines, sent.Count);
        Assert.StartsWith("line 5 ", sent[0].Message);
        Assert.Equal(sent.Count, sent.Select(line => line.Message).Distinct().Count());
        Assert.All(sent, line => Assert.Equal(LuxHPA.Protocol.Messages.LogLevel.Debug, line.Level));
    }

    /// <summary>
    /// A line leaves without control characters and timed back from now, below zero for a line older than the clock;
    /// a line without text or with a component out of bounds does not leave
    /// </summary>
    [Fact]
    public void LinesLeaveCleanAndTimedOrNotAtAll()
    {
        ControlMessage.LogLines batch;

        Drain();
        Journal.Keep(Record(LogLevel.Error, "two\nlines") with { Timestamp = Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency });
        Journal.Keep(Record(LogLevel.Warn, " \t "));
        Journal.Keep(Record(LogLevel.Warn, "long component") with { Component = new string('c', ProtocolLimits.MaxLogComponent + 1) });
        Assert.Null(Journal.Batch(s_session, 1000, false));
        batch = Journal.Batch(s_session, 1000, true)!;

        LogLine line = Assert.Single(batch.Lines.AsSpan().ToArray());
        Assert.Equal("two lines", line.Message);
        Assert.Equal(LuxHPA.Protocol.Messages.LogLevel.Error, line.Level);
        Assert.InRange(unchecked(1000u - line.PlayerJiffies), 5000u, 5500u);
        Assert.Null(Journal.Batch(s_session, 1000, true));
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Sends away what an earlier test left waiting
    /// </summary>
    private static void Drain()
    {
        while (Journal.Batch(s_session, 0, true) is not null)
        {
        }
    }

    /// <summary>
    /// A line of the middleware written now
    /// </summary>
    /// <param name="level">The level of the line</param>
    /// <param name="message">The text of the line</param>
    /// <returns>The line</returns>
    private static LogRecord Record(LogLevel level, string message) =>
        new LogRecord(DateTime.Now, Stopwatch.GetTimestamp(), "middleware", level, "JournalTests.Record", 1, message);

    #endregion
}
