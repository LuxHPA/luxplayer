// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace LuxHPA.Player.Domain;

/// <summary>
/// Buffered content of the front segment, in its native unit: PCM frames, or DSD bits per channel
/// </summary>
internal readonly record struct FrontContent
{
    #region Constructor

    /// <summary>
    /// Holds a count with its unit
    /// </summary>
    /// <param name="isDsd">The content is DSD</param>
    /// <param name="count">The count in the native unit</param>
    private FrontContent(bool isDsd, ulong count)
    {
        this.IsDsd = isDsd;
        this.Count = count;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// PCM content, in frames
    /// </summary>
    /// <param name="frames">The PCM frames</param>
    /// <returns>The content</returns>
    public static FrontContent Pcm(PcmFrames frames) => new FrontContent(false, frames.Value);

    /// <summary>
    /// DSD content, in bits per channel
    /// </summary>
    /// <param name="bits">The DSD bits per channel</param>
    /// <returns>The content</returns>
    public static FrontContent Dsd(DsdBits bits) => new FrontContent(true, bits.Value);

    #endregion

    #region Properties

    /// <summary>
    /// The content is DSD
    /// </summary>
    public bool IsDsd { get; }

    /// <summary>
    /// The count, in frames for PCM and bits per channel for DSD
    /// </summary>
    public ulong Count { get; }

    #endregion
}

/// <summary>
/// The segment at the front of the renderer's queue: its descriptor, the incarnation of its pool cell, and how its
/// production ended, once it has
/// </summary>
/// <param name="Descriptor">Descriptor of the segment</param>
/// <param name="Incarnation">Incarnation of the segment's pool cell</param>
/// <param name="End">How production ended; null while it goes on</param>
internal readonly record struct FrontSegment(StreamSegmentDescriptor Descriptor, ulong Incarnation, ProductionOutcome? End);

/// <summary>
/// How far the projection of queued content has walked the segments that follow the front one
/// </summary>
internal enum FrontCoverage
{
    /// <summary>
    /// Acquired rows remain to be visited; the projection can still grow
    /// </summary>
    Partial,
    /// <summary>
    /// Every acquired row was visited; more rows can still arrive
    /// </summary>
    ThroughAcquiredTail,
    /// <summary>
    /// The walk stopped at a segment of another kind or rate than the front one; content from there on is not
    /// counted
    /// </summary>
    StoppedAtIncompatible,
}

/// <summary>
/// Why the renderer cannot project its queued content. <see cref="MembershipExhausted"/> and
/// <see cref="Arithmetic"/> stay for good; audio keeps playing.
/// </summary>
internal enum FrontUnknown
{
    /// <summary>
    /// The projection restarts after a reset, a rebind, an epoch change or a released row
    /// </summary>
    Rebuilding,
    /// <summary>
    /// A pool cancellation is in progress or happened during the read, or the front row is cancelled, being
    /// discarded or of another playback epoch
    /// </summary>
    Cancellation,
    /// <summary>
    /// The pool is poisoned
    /// </summary>
    Poisoned,
    /// <summary>
    /// The projection generation counter ran out
    /// </summary>
    MembershipExhausted,
    /// <summary>
    /// A projected sum overflowed <see cref="ulong"/>
    /// </summary>
    Arithmetic,
}

/// <summary>
/// Queued output frames from the front segment onwards, in the binding's unit
/// </summary>
/// <param name="ContentUnits">Sum over segments of <c>floor(remaining bits / W)</c>, W being the binding quantum;
/// PCM frames map one to one</param>
/// <param name="PaddedUnits">Terminal padding units, counted apart from <paramref name="ContentUnits"/></param>
internal readonly record struct FrontProjection(OutputFrames ContentUnits, OutputFrames PaddedUnits);

/// <summary>
/// Projection of the queued content, valid while the pool's cancellation stamp equals
/// <paramref name="Cancellation"/>
/// </summary>
/// <param name="Cancellation">The stamp the projection holds for</param>
/// <param name="Front">The front segment, or null while no segment is queued</param>
/// <param name="Coverage">How far the projection walked past the front segment</param>
/// <param name="Content">Raw content of the visited segments, in their native unit; null while no segment is
/// queued</param>
/// <param name="Projected">Queued output frames; null while the output is unbound or incompatible with the front
/// segment</param>
internal readonly record struct ValidFrontAvailability(
    CancellationStamp Cancellation, FrontSegment? Front, FrontCoverage Coverage, FrontContent? Content,
    FrontProjection? Projected);

/// <summary>
/// Queued content ahead of the renderer, or why it is unknown
/// </summary>
internal readonly record struct FrontAvailability
{
    #region Fields

    /// <summary>
    /// The projection, when it is available
    /// </summary>
    private readonly ValidFrontAvailability _valid;

    #endregion

    #region Constructor

    /// <summary>
    /// Holds the projection or the reason it is unknown
    /// </summary>
    /// <param name="reason">Why the projection is unavailable, default when valid</param>
    /// <param name="valid">The projection, default when unknown</param>
    /// <param name="isValid">The projection is available</param>
    private FrontAvailability(FrontUnknown reason, ValidFrontAvailability valid, bool isValid)
    {
        this.Reason = reason;
        this._valid = valid;
        this.IsValid = isValid;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// The projection is unavailable, for this reason
    /// </summary>
    /// <param name="reason">Why it is unavailable</param>
    /// <returns>The availability</returns>
    public static FrontAvailability Unknown(FrontUnknown reason) => new FrontAvailability(reason, default, false);

    /// <summary>
    /// The projection, with the cancellation stamp it holds for
    /// </summary>
    /// <param name="availability">The projection</param>
    /// <returns>The availability</returns>
    public static FrontAvailability Valid(ValidFrontAvailability availability) => new FrontAvailability(default, availability, true);

    #endregion

    #region Properties

    /// <summary>
    /// The projection is available
    /// </summary>
    public bool IsValid { get; }

    /// <summary>
    /// Why the projection is unavailable, when it is
    /// </summary>
    public FrontUnknown Reason { get; }

    /// <summary>
    /// The projection, or null when it is unknown
    /// </summary>
    public ValidFrontAvailability? AsValid => this.IsValid ? this._valid : null;

    #endregion
}

/// <summary>
/// Consistent snapshot of the output state, taken at one point in time
/// </summary>
/// <param name="Capture">Capture number of this observation</param>
/// <param name="Context">Playback epoch, endpoint epoch and output binding of the renderer</param>
/// <param name="Execution">Execution state of the renderer and its pending and applied sequences</param>
/// <param name="Availability">Projection of the queued content from the front segment onwards</param>
/// <param name="LastTimedHold">Last accepted timed hold; rejected or discarded attempts leave it unchanged. When
/// present, it is accepted and its application time is set.</param>
/// <param name="Underruns">Gaps in the content the output played, since the renderer storage was created</param>
internal readonly record struct OutputObservation(
    ObservationSeq Capture, ControlContext Context, ExecutionSnapshot Execution, FrontAvailability Availability,
    TimedHoldResult? LastTimedHold, ulong Underruns);

/// <summary>
/// Whether a segment is current, and in which unit its position counts
/// </summary>
internal enum ContentUnit
{
    /// <summary>
    /// No segment is current
    /// </summary>
    Unannounced,
    /// <summary>
    /// Frames into a PCM segment
    /// </summary>
    Pcm,
    /// <summary>
    /// Bits per channel into a DSD segment
    /// </summary>
    Dsd,
}

/// <summary>
/// Position within the current segment, in its native unit; unannounced while no segment is current
/// </summary>
internal readonly record struct ContentPosition
{
    #region Constructor

    /// <summary>
    /// Holds a count with its unit
    /// </summary>
    /// <param name="unit">The unit of the position</param>
    /// <param name="count">The count in that unit</param>
    private ContentPosition(ContentUnit unit, ulong count)
    {
        this.Unit = unit;
        this.Count = count;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Frames into a PCM segment
    /// </summary>
    /// <param name="frames">The PCM frames</param>
    /// <returns>The position</returns>
    public static ContentPosition Pcm(PcmFrames frames) => new ContentPosition(ContentUnit.Pcm, frames.Value);

    /// <summary>
    /// Bits per channel into a DSD segment
    /// </summary>
    /// <param name="bits">The DSD bits per channel</param>
    /// <returns>The position</returns>
    public static ContentPosition Dsd(DsdBits bits) => new ContentPosition(ContentUnit.Dsd, bits.Value);

    #endregion

    #region Properties

    /// <summary>
    /// No segment is current
    /// </summary>
    public static ContentPosition Unannounced => default;

    /// <summary>
    /// The unit of the position
    /// </summary>
    public ContentUnit Unit { get; }

    /// <summary>
    /// The count in the segment's native unit; zero while unannounced
    /// </summary>
    public ulong Count { get; }

    #endregion
}
