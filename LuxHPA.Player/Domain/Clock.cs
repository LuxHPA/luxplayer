// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace LuxHPA.Player.Domain;

/// <summary>
/// Output position where a segment boundary was committed in software. The identities are those current at the
/// boundary.
/// </summary>
/// <param name="Playback">Playback epoch current at the boundary</param>
/// <param name="Endpoint">Endpoint epoch current at the boundary</param>
/// <param name="Segment">Segment that begins at the boundary</param>
/// <param name="Transport">Output frames accepted on the endpoint when the segment began</param>
/// <param name="ObservedAt">Time read in the same step as the boundary, if any</param>
internal readonly record struct BoundaryStamp(
    PlaybackEpoch Playback, EndpointEpoch Endpoint, SegmentId Segment, OutputPosition Transport, MonotonicTime? ObservedAt);

/// <summary>
/// Committed position of the renderer: the output frames accepted so far on the current endpoint, and the segment
/// and content position reached at that point. A new playback epoch resets the content; a new endpoint epoch
/// restarts the transport count at zero.
/// </summary>
/// <param name="Playback">Playback epoch the content position belongs to</param>
/// <param name="Endpoint">Endpoint epoch the transport count belongs to</param>
/// <param name="Segment">Segment being rendered; null before the first boundary of the playback epoch</param>
/// <param name="Content">Position reached in the segment, unannounced before the first boundary</param>
/// <param name="Binding">Binding of the output; null until the current endpoint is bound</param>
/// <param name="AcceptedTransport">Output frames accepted on the current endpoint, in the binding's transport
/// units</param>
/// <param name="Boundary">Last segment boundary of the playback epoch; null before the first</param>
internal readonly record struct PositionSnapshot(
    PlaybackEpoch Playback, EndpointEpoch Endpoint, StreamSegmentDescriptor? Segment, ContentPosition Content,
    OutputBinding? Binding, OutputFrames AcceptedTransport, BoundaryStamp? Boundary);

/// <summary>
/// How the output reports its presented count
/// </summary>
internal enum PresentationKind
{
    /// <summary>
    /// The output reports no presented count
    /// </summary>
    Unavailable,
    /// <summary>
    /// Count measured by the device
    /// </summary>
    Measured,
    /// <summary>
    /// Count estimated by the adapter
    /// </summary>
    Estimated,
}

/// <summary>
/// Frames presented by the output, in the endpoint's transport units, as reported by the adapter: measured by the
/// device, estimated, or unavailable
/// </summary>
internal readonly record struct Presentation
{
    #region Constructor

    /// <summary>
    /// Holds a count with how it was obtained
    /// </summary>
    /// <param name="kind">How the count was obtained</param>
    /// <param name="frames">The presented count</param>
    private Presentation(PresentationKind kind, OutputFrames frames)
    {
        this.Kind = kind;
        this.Frames = frames;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Count measured by the device
    /// </summary>
    /// <param name="frames">The presented count</param>
    /// <returns>The presentation</returns>
    public static Presentation Measured(OutputFrames frames) => new Presentation(PresentationKind.Measured, frames);

    /// <summary>
    /// Count estimated by the adapter
    /// </summary>
    /// <param name="frames">The presented count</param>
    /// <returns>The presentation</returns>
    public static Presentation Estimated(OutputFrames frames) => new Presentation(PresentationKind.Estimated, frames);

    #endregion

    #region Properties

    /// <summary>
    /// The output reports no presented count
    /// </summary>
    public static Presentation Unavailable => default;

    /// <summary>
    /// How the count was obtained
    /// </summary>
    public PresentationKind Kind { get; }

    /// <summary>
    /// The presented count, unless <see cref="PresentationKind.Unavailable"/>
    /// </summary>
    public OutputFrames Frames { get; }

    #endregion
}

/// <summary>
/// One reading of the output clock, reported by the output adapter
/// </summary>
/// <param name="Binding">Binding whose transport units the count uses; it must be the current one</param>
/// <param name="ObservedAt">Time of the reading</param>
/// <param name="Presentation">Frames presented so far on the endpoint</param>
/// <param name="Discontinuity">The output restarted its count: presentation tracking restarts, so the presented
/// count may go backwards and earlier position history is dropped</param>
internal readonly record struct ClockObservation(
    OutputBinding Binding, MonotonicTime ObservedAt, Presentation Presentation, bool Discontinuity);

/// <summary>
/// Last accepted clock observation, with the committed position captured in the same step
/// </summary>
/// <param name="Observation">The accepted observation</param>
/// <param name="Committed">Committed position captured with it</param>
internal readonly record struct ClockSnapshot(ClockObservation Observation, PositionSnapshot Committed);

/// <summary>
/// Why the renderer refused a clock observation
/// </summary>
internal enum ClockObservationError
{
    /// <summary>
    /// The presented count is in another unit than the observation's binding
    /// </summary>
    Unit,
    /// <summary>
    /// The observation's binding is not the current one
    /// </summary>
    Binding,
    /// <summary>
    /// The presented count exceeds the frames accepted on the endpoint
    /// </summary>
    BeyondAccepted,
    /// <summary>
    /// The observation is earlier than the last accepted one
    /// </summary>
    BackwardsTime,
    /// <summary>
    /// Same time as the last accepted observation, with different contents
    /// </summary>
    ConflictingObservation,
    /// <summary>
    /// The presented count went backwards without a discontinuity
    /// </summary>
    BackwardsPresentation,
}

/// <summary>
/// Whether an output interval carried content or silence
/// </summary>
internal enum PositionMode
{
    /// <summary>
    /// Segment content
    /// </summary>
    Content,
    /// <summary>
    /// Silence, which leaves the content position where it was
    /// </summary>
    Silence,
}

/// <summary>
/// Content position that one output frame maps to, with the identities current when that frame was committed
/// </summary>
/// <param name="Playback">Playback epoch current at the frame</param>
/// <param name="Endpoint">Endpoint epoch current at the frame</param>
/// <param name="Segment">Segment current at the frame; null before the first boundary</param>
/// <param name="Binding">Binding the frame was output on</param>
/// <param name="Mode">Whether the frame carried content or silence</param>
/// <param name="Content">Content position the frame maps to</param>
internal readonly record struct MappedPosition(
    PlaybackEpoch Playback, EndpointEpoch Endpoint, SegmentId? Segment, OutputBinding Binding, PositionMode Mode,
    ContentPosition Content);

/// <summary>
/// Why an output position cannot be mapped to content
/// </summary>
internal enum PositionUnknown
{
    /// <summary>
    /// No clock observation with a presented count
    /// </summary>
    ClockUnavailable,
    /// <summary>
    /// The presented count is in a binding other than the current one
    /// </summary>
    EndpointEpoch,
    /// <summary>
    /// The frame lies outside the retained history
    /// </summary>
    OutsideCoverage,
}

/// <summary>
/// Content position mapped arithmetically from an output position, or why the frame cannot be mapped
/// </summary>
internal readonly record struct PositionLookup
{
    #region Fields

    /// <summary>
    /// The mapped position, when the frame maps to one
    /// </summary>
    private readonly MappedPosition _known;

    #endregion

    #region Constructor

    /// <summary>
    /// Holds the mapped position or the reason it is unknown
    /// </summary>
    /// <param name="known">The mapped position, default when unknown</param>
    /// <param name="reason">Why the frame cannot be mapped, default when known</param>
    /// <param name="isKnown">The frame maps to a content position</param>
    private PositionLookup(MappedPosition known, PositionUnknown reason, bool isKnown)
    {
        this._known = known;
        this.Reason = reason;
        this.IsKnown = isKnown;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// The content position the frame maps to
    /// </summary>
    /// <param name="position">The mapped position</param>
    /// <returns>The lookup</returns>
    public static PositionLookup Known(MappedPosition position) => new PositionLookup(position, default, true);

    /// <summary>
    /// Why the frame cannot be mapped
    /// </summary>
    /// <param name="reason">The reason</param>
    /// <returns>The lookup</returns>
    public static PositionLookup Unknown(PositionUnknown reason) => new PositionLookup(default, reason, false);

    #endregion

    #region Properties

    /// <summary>
    /// The frame maps to a content position
    /// </summary>
    public bool IsKnown { get; }

    /// <summary>
    /// Why the frame cannot be mapped, when it cannot
    /// </summary>
    public PositionUnknown Reason { get; }

    /// <summary>
    /// The mapped position, or null when unknown
    /// </summary>
    public MappedPosition? AsKnown => this.IsKnown ? this._known : null;

    #endregion
}

/// <summary>
/// Output frames the retained history covers: (<paramref name="Lower"/>, <paramref name="Upper"/>], in the current
/// endpoint's transport numbering
/// </summary>
/// <param name="Endpoint">Endpoint epoch of the history</param>
/// <param name="Binding">Binding whose units the bounds use</param>
/// <param name="Lower">Exclusive lower bound</param>
/// <param name="Upper">Inclusive upper bound</param>
internal readonly record struct HistoryCoverage(EndpointEpoch Endpoint, OutputBinding Binding, OutputFrames Lower, OutputFrames Upper);

/// <summary>
/// Position report of the renderer
/// </summary>
/// <param name="Committed">Position committed by the renderer</param>
/// <param name="Clock">Last accepted clock observation; null since the last epoch change until one is
/// accepted</param>
/// <param name="Coverage">Output frames the retained history covers; null when it is empty</param>
/// <param name="Presented">Content position of the last frame the clock reported presented</param>
internal readonly record struct AudioPositionSnapshot(
    PositionSnapshot Committed, ClockSnapshot? Clock, HistoryCoverage? Coverage, PositionLookup Presented);

/// <summary>
/// A frame count on the output, tied to the binding whose unit it uses
/// </summary>
/// <param name="Binding">Binding whose unit the count uses</param>
/// <param name="Frames">The frame count</param>
internal readonly record struct OutputPosition(OutputBinding Binding, OutputFrames Frames);

/// <summary>
/// Time since a clock's origin, in nanoseconds. Compare only within the same origin.
/// </summary>
/// <param name="Nanoseconds">Nanoseconds since the origin</param>
internal readonly record struct MonotonicTime(ulong Nanoseconds) : IComparable<MonotonicTime>
{
    #region Public methods

    /// <summary>
    /// This time plus <paramref name="nanoseconds"/>
    /// </summary>
    /// <param name="nanoseconds">Nanoseconds to add</param>
    /// <returns>The later time, or null when the sum overflows</returns>
    public MonotonicTime? CheckedAdd(ulong nanoseconds) =>
        nanoseconds <= ulong.MaxValue - this.Nanoseconds ? new MonotonicTime(this.Nanoseconds + nanoseconds) : null;

    /// <summary>
    /// Nanoseconds from <paramref name="earlier"/> to this time
    /// </summary>
    /// <param name="earlier">The start of the duration</param>
    /// <returns>The duration, or null when <paramref name="earlier"/> is later</returns>
    public ulong? CheckedDurationSince(MonotonicTime earlier) =>
        this.Nanoseconds >= earlier.Nanoseconds ? this.Nanoseconds - earlier.Nanoseconds : null;

    /// <summary>
    /// Floor to milliseconds, then deliberately wrap modulo 2^32 for the wire
    /// </summary>
    /// <returns>The wire time</returns>
    public WireJiffies WireJiffies() => new WireJiffies(unchecked((uint)(this.Nanoseconds / 1_000_000)));

    /// <inheritdoc/>
    public int CompareTo(MonotonicTime other) => this.Nanoseconds.CompareTo(other.Nanoseconds);

    /// <summary>
    /// True when <paramref name="left"/> is earlier
    /// </summary>
    /// <param name="left">The first time</param>
    /// <param name="right">The second time</param>
    /// <returns>The comparison</returns>
    public static bool operator <(MonotonicTime left, MonotonicTime right) => left.Nanoseconds < right.Nanoseconds;

    /// <summary>
    /// True when <paramref name="left"/> is later
    /// </summary>
    /// <param name="left">The first time</param>
    /// <param name="right">The second time</param>
    /// <returns>The comparison</returns>
    public static bool operator >(MonotonicTime left, MonotonicTime right) => left.Nanoseconds > right.Nanoseconds;

    /// <summary>
    /// True when <paramref name="left"/> is not later
    /// </summary>
    /// <param name="left">The first time</param>
    /// <param name="right">The second time</param>
    /// <returns>The comparison</returns>
    public static bool operator <=(MonotonicTime left, MonotonicTime right) => left.Nanoseconds <= right.Nanoseconds;

    /// <summary>
    /// True when <paramref name="left"/> is not earlier
    /// </summary>
    /// <param name="left">The first time</param>
    /// <param name="right">The second time</param>
    /// <returns>The comparison</returns>
    public static bool operator >=(MonotonicTime left, MonotonicTime right) => left.Nanoseconds >= right.Nanoseconds;

    #endregion
}

/// <summary>
/// Source of monotonic time: nondecreasing, with one fixed origin
/// </summary>
internal interface IClockPort
{
    /// <summary>
    /// Current time; never earlier than a previous call on the same clock
    /// </summary>
    /// <returns>The current time</returns>
    MonotonicTime Now();
}

/// <summary>
/// Clock on the system's monotonic timestamp, immune to wall-clock adjustments. The clocks of a process share one
/// origin, fixed by the first one created, so that the jiffies of the wire go on across the runs of an embedded
/// player, as the clock of a hardware player across its connections: LMS takes the time of an IR code against the
/// jiffies it saw before, and drops one that seems late.
/// </summary>
internal sealed class MonotonicClock : IClockPort
{
    #region Static fields

    /// <summary>
    /// Timestamp of the shared origin
    /// </summary>
    private static readonly long s_origin;

    /// <summary>
    /// Nanoseconds in a timestamp tick when the frequency divides a second, as on Linux, Android and Windows;
    /// zero otherwise
    /// </summary>
    private static readonly ulong s_tickNanoseconds = 1_000_000_000 % (ulong)Stopwatch.Frequency == 0
        ? 1_000_000_000 / (ulong)Stopwatch.Frequency
        : 0;

    #endregion

    #region Constructor

    /// <summary>
    /// Fixes the shared origin when the type is first used
    /// </summary>
    static MonotonicClock()
    {
        s_origin = Stopwatch.GetTimestamp();
    }

    #endregion

    #region Public methods

    /// <inheritdoc/>
    public MonotonicTime Now()
    {
        ulong ticks = (ulong)(Stopwatch.GetTimestamp() - s_origin);

        return new MonotonicTime(s_tickNanoseconds != 0
            ? ticks * s_tickNanoseconds
            : (ulong)((UInt128)ticks * 1_000_000_000 / (ulong)Stopwatch.Frequency));
    }

    #endregion
}

/// <summary>
/// Where a wire deadline stands from now: <see cref="Due"/> once it is now or past, <see cref="Ambiguous"/> at
/// exactly half the wire range
/// </summary>
internal enum DeadlineState
{
    /// <summary>
    /// The deadline is still ahead
    /// </summary>
    Pending,
    /// <summary>
    /// The deadline is now or past
    /// </summary>
    Due,
    /// <summary>
    /// The deadline lies exactly half the wire range away
    /// </summary>
    Ambiguous,
}

/// <summary>
/// Why a wire deadline cannot become monotonic time
/// </summary>
internal enum DeadlineError
{
    /// <summary>
    /// The deadline lies exactly half the wire range away
    /// </summary>
    Ambiguous,
    /// <summary>
    /// The resolved time overflows <see cref="MonotonicTime"/>
    /// </summary>
    Overflow,
}

/// <summary>
/// Millisecond time on the wire, wrapping modulo 2^32. Wrapping values have no total order, so comparisons go
/// through <see cref="DeadlineState"/>. Zero is an ordinary value; any special meaning belongs to the protocol
/// layer.
/// </summary>
/// <param name="Value">Milliseconds modulo 2^32</param>
internal readonly record struct WireJiffies(uint Value)
{
    /// <summary>
    /// Converts this wire deadline to monotonic time, given the current time and a separation below half the wire
    /// range. A pending deadline lands on the millisecond grid: <c>floor(now) + delta</c>, since <c>now + delta</c>
    /// would count now's fractional millisecond twice.
    /// </summary>
    /// <param name="now">The current time</param>
    /// <param name="deadline">The deadline in monotonic time; <paramref name="now"/> when it is due or on
    /// error</param>
    /// <returns>Null on success, otherwise the error</returns>
    public DeadlineError? ResolveDeadline(MonotonicTime now, out MonotonicTime deadline)
    {
        WireJiffies current;
        DeadlineState state;
        MonotonicTime floor;
        MonotonicTime? resolved;
        uint delta;

        deadline = now;
        current = now.WireJiffies();
        state = current.DeadlineState(this);
        if (state == Domain.DeadlineState.Due)
            return null;
        if (state == Domain.DeadlineState.Ambiguous)
            return DeadlineError.Ambiguous;

        floor = new MonotonicTime(now.Nanoseconds - now.Nanoseconds % 1_000_000);
        delta = unchecked(this.Value - current.Value);
        resolved = floor.CheckedAdd((ulong)delta * 1_000_000);
        if (!resolved.HasValue)
            return DeadlineError.Overflow;
        deadline = resolved.Value;
        return null;
    }

    /// <summary>
    /// Compares this time (now) with <paramref name="deadline"/> in half-range serial arithmetic, valid while the
    /// real separation is below 2^31 ms. At exactly half range the direction is unknown.
    /// </summary>
    /// <param name="deadline">The deadline to compare with</param>
    /// <returns>Where the deadline stands</returns>
    public DeadlineState DeadlineState(WireJiffies deadline)
    {
        uint elapsed = unchecked(this.Value - deadline.Value);
        if (elapsed < 0x8000_0000)
            return Domain.DeadlineState.Due;
        if (elapsed == 0x8000_0000)
            return Domain.DeadlineState.Ambiguous;
        return Domain.DeadlineState.Pending;
    }
}
