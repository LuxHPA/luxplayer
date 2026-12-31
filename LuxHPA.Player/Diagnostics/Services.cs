// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Middleware;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace LuxHPA.Player.Diagnostics;

/// <summary>
/// The services thread: writes the log lines to stderr, or hands them to the sink of an embedding
/// application, and keeps them for the LuxDSP server, so the control loops do no I/O. <see cref="Run"/> is its
/// body.
/// </summary>
internal sealed class Services
{
    #region Constants

    /// <summary>
    /// Lines the queue holds before a writer waits
    /// </summary>
    private const int QUEUE_CAPACITY = 256;

    /// <summary>
    /// The longest wait for a line, after which the limited lines are summed up
    /// </summary>
    private const int SUMMARY_WAIT_MS = 1000;

    #endregion

    #region Fields

    /// <summary>
    /// The lines waiting to be written
    /// </summary>
    private readonly BlockingCollection<LogRecord> _queue = new BlockingCollection<LogRecord>(QUEUE_CAPACITY);

    /// <summary>
    /// Receives the lines of an embedding application; null writes them to stderr
    /// </summary>
    private readonly Action<LogRecord>? _sink;

    /// <summary>
    /// Asks the thread to end
    /// </summary>
    private readonly CancellationTokenSource _stop = new CancellationTokenSource();

    #endregion

    #region Constructor

    /// <summary>
    /// Installs <paramref name="filters"/> as the process log levels and builds the thread's state. The log
    /// goes to <paramref name="sink"/>, or else to stderr, which <c>-f</c> has already redirected to its file.
    /// </summary>
    /// <param name="filters">The levels per component</param>
    /// <param name="sink">Receives the lines; null writes them to stderr</param>
    public Services(LogFilters filters, Action<LogRecord>? sink)
    {
        this._sink = sink;
        Log.Install(filters, this._queue);
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Asks the services thread to end: <see cref="Run"/> uninstalls the log, writes the lines still queued
    /// and returns
    /// </summary>
    public void Stop() => this._stop.Cancel();

    /// <summary>
    /// Writes queued log lines until <see cref="Stop"/>, then drains the remaining ones. Once it returns or
    /// throws, the queue takes no more lines and a writer waiting on it goes on.
    /// </summary>
    /// <returns>The first failure to write on stderr, or null</returns>
    public IOException? Run()
    {
        IOException? failure = null;
        try
        {
            while (true)
            {
                bool idle = true;
                while (this._queue.TryTake(out LogRecord? record))
                {
                    idle = false;
                    this.Write(record, ref failure);
                }
                if (!idle)
                    continue;
                if (this._stop.IsCancellationRequested)
                {
                    Log.Uninstall();
                    while (this._queue.TryTake(out LogRecord? record))
                        this.Write(record, ref failure);
                    foreach (LogRecord summary in Log.Summaries(long.MaxValue))
                        this.Write(summary, ref failure);
                    // A writer that took the queue before the uninstall and still waits on it gives up
                    this._queue.CompleteAdding();
                    break;
                }
                // Waits on the queue until a line comes, Stop is asked or a second passes, so a writer held by a
                // full queue resumes at once and the limited lines are summed up once their period ends
                try
                {
                    if (this._queue.TryTake(out LogRecord? next, SUMMARY_WAIT_MS, this._stop.Token))
                        this.Write(next, ref failure);
                }
                catch (OperationCanceledException)
                {
                    // Stop was asked: the next round drains the queue
                }
                foreach (LogRecord summary in Log.Summaries(Stopwatch.GetTimestamp()))
                    this.Write(summary, ref failure);
            }
            if (this._sink is null)
            {
                try
                {
                    Console.Error.Flush();
                }
                catch (IOException e)
                {
                    failure ??= e;
                }
            }
            return failure;
        }
        finally
        {
            this._queue.CompleteAdding();
        }
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Writes <paramref name="record"/> to the sink or to stderr, and keeps it for the LuxDSP server
    /// </summary>
    /// <param name="record">The line to write</param>
    /// <param name="failure">Takes the first failure to write on stderr</param>
    private void Write(LogRecord record, ref IOException? failure)
    {
        if (this._sink is not null)
        {
            this._sink(record);
        }
        else
        {
            try
            {
                Console.Error.Write(record.ToString());
            }
            catch (IOException e)
            {
                failure ??= e;
            }
        }
        Journal.Keep(record);
    }

    #endregion
}
