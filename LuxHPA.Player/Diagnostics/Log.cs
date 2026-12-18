// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace LuxHPA.Player.Diagnostics;

/// <summary>
/// One log line: capture time, component, level, origin and the message, cut to 2048 bytes of UTF-8 at a
/// character boundary
/// </summary>
/// <param name="Time">When the line was written, on the wall clock</param>
/// <param name="Timestamp">The same moment as a <see cref="System.Diagnostics.Stopwatch"/> timestamp, from which
/// the player clock is derived</param>
/// <param name="Component">The name of the component that wrote the line, as <c>-d</c> takes it, or
/// <see cref="OutputLibrary"/> for a line of the output library</param>
/// <param name="Level">The level the line was written at</param>
/// <param name="Function">The function that wrote the line. A line of the player names the source file without
/// its extension and the calling member, as <c>Link.NextPrepare</c>; a line of the output library carries the
/// function the library names, empty when the library names none. An empty function leaves
/// <c>function:line</c> out of <see cref="ToString"/>.</param>
/// <param name="Line">The source line of <paramref name="Function"/></param>
/// <param name="Message">The text of the line</param>
public sealed record LogRecord(
    DateTime Time, long Timestamp, string Component, LogLevel Level, string Function, int Line, string Message)
{
    /// <summary>
    /// The component of the lines of the output library, <c>luxoutput</c>: an embedding application tells
    /// them from the lines of the player by this name. The <c>output</c> level of <c>-d</c> sets which of them
    /// are written.
    /// </summary>
    public const string OutputLibrary = "luxoutput";

    /// <summary>
    /// The line as <c>[HH:MM:SS.uuuuuu] function:line message</c>, in local time
    /// </summary>
    /// <returns>The text of the line, newline included</returns>
    public override string ToString() => this.Function.Length == 0
        ? $"[{this.Time:HH:mm:ss.ffffff}] {this.Message}\n"
        : $"[{this.Time:HH:mm:ss.ffffff}] {this.Function}:{this.Line} {this.Message}\n";
}

/// <summary>
/// Diagnostics: one level per component; an enabled line goes to the queue of the services thread, which
/// writes it and keeps it for the LuxDSP server. A full queue makes the caller wait: no line is lost. The lines
/// written with a reason are limited: the first of a reason goes, the next ones within <see cref="LimitPeriod"/> are
/// counted and summed up in one line once the period ends.
/// </summary>
internal static class Log
{
    #region Constants

    /// <summary>
    /// Bytes of UTF-8 a message keeps
    /// </summary>
    private const int MESSAGE_BYTES = 2048;

    #endregion

    #region Static properties

    /// <summary>
    /// How long the lines of a reason are counted after the first
    /// </summary>
    public static TimeSpan LimitPeriod { get; } = TimeSpan.FromSeconds(10);

    #endregion

    #region Static fields

    /// <summary>
    /// The level of each component, as the integer of its <see cref="LogLevel"/>
    /// </summary>
    private static readonly int[] s_levels = new int[Enum.GetValues<LogComponent>().Length];

    /// <summary>
    /// Guards <see cref="s_queue"/>
    /// </summary>
    private static readonly Lock s_gate = new Lock();

    /// <summary>
    /// The queue of the services thread; null while the log is not installed
    /// </summary>
    private static BlockingCollection<LogRecord>? s_queue;

    /// <summary>
    /// The reasons of the limited lines and their count, under <see cref="s_limits"/>
    /// </summary>
    private static readonly Dictionary<string, Burst> s_bursts = new Dictionary<string, Burst>();

    /// <summary>
    /// Guards <see cref="s_bursts"/>
    /// </summary>
    private static readonly Lock s_limits = new Lock();

    #endregion

    #region Public methods

    /// <summary>
    /// Makes <paramref name="filters"/> the process levels and <paramref name="sink"/> the destination of
    /// every line
    /// </summary>
    /// <param name="filters">The levels per component</param>
    /// <param name="sink">The queue of the services thread</param>
    public static void Install(LogFilters filters, BlockingCollection<LogRecord> sink)
    {
        foreach (LogComponent component in Enum.GetValues<LogComponent>())
            Volatile.Write(ref s_levels[(int)component], (int)filters[component]);
        lock (s_gate)
            s_queue = sink;
    }

    /// <summary>
    /// Discards the lines written from here on
    /// </summary>
    public static void Uninstall()
    {
        lock (s_gate)
            s_queue = null;
    }

    /// <summary>
    /// Whether lines of <paramref name="level"/> from <paramref name="component"/> pass the installed levels
    /// </summary>
    /// <param name="component">The component that writes the line</param>
    /// <param name="level">The level of the line</param>
    /// <returns>True when the line is written</returns>
    public static bool Enabled(LogComponent component, LogLevel level) =>
        (int)level <= Volatile.Read(ref s_levels[(int)component]);

    /// <summary>
    /// Sets every component to <paramref name="level"/> at runtime, as <c>all=LEVEL</c> does
    /// </summary>
    /// <param name="level">The level of every component</param>
    public static void SetAll(LogLevel level)
    {
        for (int i = 0; i < s_levels.Length; i++)
            Volatile.Write(ref s_levels[i], (int)level);
    }

    /// <summary>
    /// Writes <paramref name="message"/> of <paramref name="component"/> at <paramref name="level"/>; the text
    /// is built only when the level is enabled
    /// </summary>
    /// <param name="component">The component that writes the line</param>
    /// <param name="level">The level of the line</param>
    /// <param name="message">The text of the line</param>
    /// <param name="file">The source file of the caller</param>
    /// <param name="member">The calling member</param>
    /// <param name="line">The source line of the caller</param>
    public static void Write(
        LogComponent component, LogLevel level,
        [InterpolatedStringHandlerArgument(nameof(component), nameof(level))] ref LogMessage message,
        [CallerFilePath] string file = "", [CallerMemberName] string member = "", [CallerLineNumber] int line = 0)
    {
        if (!message.Enabled)
            return;
        Inject(new LogRecord(
            DateTime.Now, System.Diagnostics.Stopwatch.GetTimestamp(), component.ToString().ToLowerInvariant(), level,
            $"{Path.GetFileNameWithoutExtension(file)}.{member}", line, Cut(message.ToStringAndClear(), MESSAGE_BYTES)));
    }

    /// <summary>
    /// Writes <paramref name="message"/> as <see cref="Write"/> does, the first time for <paramref name="reason"/>
    /// within <see cref="LimitPeriod"/>; the next ones are counted for <see cref="Summaries"/>
    /// </summary>
    /// <param name="reason">What the line is about, the same for every line it stands for</param>
    /// <param name="component">The component that writes the line</param>
    /// <param name="level">The level of the line</param>
    /// <param name="message">The text of the line</param>
    /// <param name="file">The source file of the caller</param>
    /// <param name="member">The calling member</param>
    /// <param name="line">The source line of the caller</param>
    public static void Limited(
        string reason, LogComponent component, LogLevel level,
        [InterpolatedStringHandlerArgument(nameof(component), nameof(level))] ref LogMessage message,
        [CallerFilePath] string file = "", [CallerMemberName] string member = "", [CallerLineNumber] int line = 0)
    {
        long now;
        LogRecord? summary = null;

        if (!message.Enabled)
            return;
        now = Stopwatch.GetTimestamp();
        lock (s_limits)
        {
            if (s_bursts.TryGetValue(reason, out Burst? burst) && Stopwatch.GetElapsedTime(burst.Since, now) < LimitPeriod)
            {
                burst.Count++;
                _ = message.ToStringAndClear();
                return;
            }
            // The count of the period that ended goes first, when no summary took it yet
            if (burst is { Count: > 0 })
                summary = burst.Summary(reason);
            s_bursts[reason] = new Burst(component, level, now);
        }
        if (summary is not null)
            Inject(summary);
        Inject(new LogRecord(
            DateTime.Now, now, component.ToString().ToLowerInvariant(), level,
            $"{Path.GetFileNameWithoutExtension(file)}.{member}", line, Cut(message.ToStringAndClear(), MESSAGE_BYTES)));
    }

    /// <summary>
    /// The summaries of the reasons whose period ended at <paramref name="now"/> with lines counted; the reasons
    /// with nothing left to sum up are forgotten
    /// </summary>
    /// <param name="now">The <see cref="Stopwatch"/> timestamp the periods are measured to; <see cref="long.MaxValue"/>
    /// sums up every reason</param>
    /// <returns>The summaries, one line each</returns>
    public static IReadOnlyList<LogRecord> Summaries(long now)
    {
        List<LogRecord>? summaries = null;

        lock (s_limits)
        {
            foreach ((string reason, Burst burst) in s_bursts)
            {
                if (now != long.MaxValue && Stopwatch.GetElapsedTime(burst.Since, now) < LimitPeriod)
                    continue;
                if (burst.Count > 0)
                    (summaries ??= new List<LogRecord>()).Add(burst.Summary(reason));
                s_bursts.Remove(reason);
            }
        }
        return summaries ?? (IReadOnlyList<LogRecord>)Array.Empty<LogRecord>();
    }

    /// <summary>
    /// Queues a line for the services thread at any level, waiting while the queue is full; once the log is
    /// uninstalled, the line is discarded. The application that embeds the player writes its own lines through it.
    /// </summary>
    /// <param name="record">The line, with the time it was written</param>
    /// <returns>Whether the log took the line; false while no log is installed</returns>
    public static bool Inject(LogRecord record)
    {
        BlockingCollection<LogRecord>? sink;
        lock (s_gate)
            sink = s_queue;
        if (sink is null)
            return false;
        try
        {
            sink.Add(record);
            return true;
        }
        catch (InvalidOperationException)
        {
            // The services thread has gone and the queue takes no more lines
            return false;
        }
    }

    /// <summary>
    /// Queues a line of the output library, which filters its lines at the level it was installed with
    /// </summary>
    /// <param name="line">The line of the output library</param>
    public static void Native(LogLine line) =>
        Inject(new LogRecord(
            line.Time.LocalDateTime, System.Diagnostics.Stopwatch.GetTimestamp(), LogRecord.OutputLibrary, line.Level, line.Function,
            (int)line.Line, Cut(line.Message, MESSAGE_BYTES)));

    /// <summary>
    /// Cuts <paramref name="text"/> to <paramref name="bytes"/> bytes of UTF-8 at a character boundary
    /// </summary>
    /// <param name="text">The text to cut</param>
    /// <param name="bytes">The most bytes of UTF-8 the result takes</param>
    /// <returns>The text, or its longest prefix that fits</returns>
    public static string Cut(string text, int bytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= bytes)
            return text;
        int length = 0;
        int end = 0;
        while (end < text.Length)
        {
            int width = char.IsHighSurrogate(text[end]) && end + 1 < text.Length ? 2 : 1;
            int size = Encoding.UTF8.GetByteCount(text.AsSpan(end, width));
            if (length + size > bytes)
                break;
            length += size;
            end += width;
        }
        return text.Substring(0, end);
    }

    #endregion

    #region Nested classes

    /// <summary>
    /// The lines of a reason within its period
    /// </summary>
    /// <param name="component">The component of the first line</param>
    /// <param name="level">The level of the first line</param>
    /// <param name="since">When the first line was written, as a <see cref="Stopwatch"/> timestamp</param>
    private sealed class Burst(LogComponent component, LogLevel level, long since)
    {
        /// <summary>
        /// When the first line was written, as a <see cref="Stopwatch"/> timestamp
        /// </summary>
        public long Since { get; } = since;

        /// <summary>
        /// The lines counted after the first
        /// </summary>
        public long Count { get; set; }

        /// <summary>
        /// The line that sums up the lines counted
        /// </summary>
        /// <param name="reason">The reason of the lines</param>
        /// <returns>The line, at the level of the first</returns>
        public LogRecord Summary(string reason) => new LogRecord(
            DateTime.Now, Stopwatch.GetTimestamp(), component.ToString().ToLowerInvariant(), level, string.Empty, 0,
            $"{this.Count} more: {reason}");
    }

    #endregion
}

/// <summary>
/// The text of a log line, built only when its level is enabled
/// </summary>
[InterpolatedStringHandler]
internal ref struct LogMessage
{
    #region Fields

    /// <summary>
    /// Builds the text; default when the level is not enabled
    /// </summary>
    private DefaultInterpolatedStringHandler _builder;

    #endregion

    #region Constructor

    /// <summary>
    /// Starts the text of a line of <paramref name="component"/> at <paramref name="level"/>
    /// </summary>
    /// <param name="literalLength">The length of the literal parts</param>
    /// <param name="formattedCount">The number of values</param>
    /// <param name="component">The component that writes the line</param>
    /// <param name="level">The level of the line</param>
    /// <param name="enabled">Whether the level is enabled, so the text is built</param>
    public LogMessage(int literalLength, int formattedCount, LogComponent component, LogLevel level, out bool enabled)
    {
        this.Enabled = enabled = Log.Enabled(component, level);
        this._builder = enabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Appends literal text
    /// </summary>
    /// <param name="value">The literal text</param>
    public void AppendLiteral(string value) => this._builder.AppendLiteral(value);

    /// <summary>
    /// Appends a value
    /// </summary>
    /// <typeparam name="T">The type of the value</typeparam>
    /// <param name="value">The value</param>
    public void AppendFormatted<T>(T value) => this._builder.AppendFormatted(value);

    /// <summary>
    /// Appends a value with a format
    /// </summary>
    /// <typeparam name="T">The type of the value</typeparam>
    /// <param name="value">The value</param>
    /// <param name="format">The format string of the value</param>
    public void AppendFormatted<T>(T value, string? format) => this._builder.AppendFormatted(value, format);

    /// <summary>
    /// The text, releasing the buffer
    /// </summary>
    /// <returns>The text of the line</returns>
    public string ToStringAndClear() => this._builder.ToStringAndClear();

    #endregion

    #region Properties

    /// <summary>
    /// Whether the level of the line is enabled
    /// </summary>
    public bool Enabled { get; }

    #endregion
}
