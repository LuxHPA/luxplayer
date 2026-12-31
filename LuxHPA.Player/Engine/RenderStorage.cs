// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// Staging size, position history length and DSD batch size (a multiple of 32
/// bits)
/// </summary>
/// <param name="StagingFrames">PCM frames the staging buffer holds, which bounds one PCM batch; nonzero</param>
/// <param name="HistoryIntervals">Intervals kept in the position history ring; when full, the oldest is dropped</param>
/// <param name="BitstreamBatchBits">Most DSD bits per channel in one bitstream batch; a nonzero multiple of 32</param>
internal readonly record struct RenderLimits(PcmFrames StagingFrames, RecordCount HistoryIntervals, DsdBits BitstreamBatchBits);

/// <summary>
/// Pauses, in milliseconds, played around a format change: half before and half after
/// it. Both default to zero.
/// </summary>
/// <param name="RateMs">Pause around a sample-rate change</param>
/// <param name="DsdMs">Pause around a switch between PCM and DSD</param>
internal readonly record struct DelayPolicy(uint RateMs, uint DsdMs);

/// <summary>
/// The gaps in the content the output played: each run of silence that filled a starvation
/// counts once the content resumes after it, so the end of the stream does not, nor content
/// that came late while the output still played what it held. Kept across reattachments.
/// </summary>
internal sealed class Underruns
{
    #region Fields

    /// <summary>
    /// Content was rendered since the last starvation or the end of the stream
    /// </summary>
    private bool _fed;

    /// <summary>
    /// The output asked for content after some had been rendered, and none had
    /// arrived
    /// </summary>
    private bool _starved;

    /// <summary>
    /// Silence was rendered while starved
    /// </summary>
    private bool _silenced;

    #endregion

    #region Public methods

    /// <summary>
    /// Accounts the outcome of one successful prepare
    /// </summary>
    public void Record(PrepareRequest request, PrepareResult result)
    {
        bool content;
        switch (result.Outcome)
        {
            case PrepareOutcome.Batch:
                content = result.Batch.IsDsd ? result.Batch.Dsd.Plan.Content is not null : result.Batch.Pcm.Plan.Content is not null;
                break;
            case PrepareOutcome.AwaitingInput when request.Mode == PrepareMode.Content:
                if (this._fed)
                    this._starved = true;
                this._fed = false;
                return;
            case PrepareOutcome.Drained:
                this.EndStream();
                return;
            default:
                return;
        }
        if (content)
        {
            this._fed = true;
            if (this._silenced)
                this.Count++;
            this._starved = false;
            this._silenced = false;
        }
        else if (this._starved && request.Mode == PrepareMode.Silence)
        {
            this._silenced = true;
        }
    }

    /// <summary>
    /// The stream ended, played out or invalidated: silence up to the content of the next one is no gap
    /// </summary>
    public void EndStream()
    {
        this._fed = false;
        this._starved = false;
        this._silenced = false;
    }

    #endregion

    #region Properties

    /// <summary>
    /// Gaps counted so far
    /// </summary>
    public ulong Count { get; private set; }

    #endregion
}

/// <summary>
/// Progress of one operation shared by the steps it takes
/// </summary>
internal struct WorkProgress
{
    #region Fields

    /// <summary>
    /// Set when a step was blocked because the pool could not take the work yet
    /// </summary>
    public bool Deferred;

    #endregion
}

/// <summary>
/// Point-in-time view of the renderer: position, content buffered in the timeline and in
/// staging, and the bound output
/// </summary>
/// <param name="Position">Committed position: output frames accepted so far and the content reached there</param>
/// <param name="TimelineFrames">Received PCM frames not yet played, with staged frames counted once</param>
/// <param name="StagedRemaining">Frames of the active batch the output has not accepted yet, in the binding's unit;
/// null when no batch is active</param>
/// <param name="TimelineDsdBits">Received DSD bits per channel not yet played, for the current playback epoch</param>
/// <param name="Bound">Output binding the renderer is bound to, if any</param>
internal readonly record struct RenderSnapshot(
    PositionSnapshot Position, PcmFrames TimelineFrames, OutputFrames? StagedRemaining, DsdBits TimelineDsdBits,
    OutputBinding? Bound);

/// <summary>
/// Renderer state that outlives one attachment: timeline, staging, position history, DSD
/// edge and DoP phase. Allocated outside the execution scope. The batch origin and capture
/// counter persist across reattachments.
/// </summary>
internal sealed class RenderStorage
{
    #region Fields

    /// <summary>
    /// Marker of the next DoP frame
    /// </summary>
    internal DopPhase DopPhase;

    /// <summary>
    /// A renderer was detached and its cleanup is pending
    /// </summary>
    internal bool Dirty;

    /// <summary>
    /// Pool of the last attached renderer, until its cleanup
    /// </summary>
    internal PoolIdentity? PoolIdentity;

    /// <summary>
    /// Next capture number; null once they ran out
    /// </summary>
    internal ObservationSeq? NextCapture = new ObservationSeq(0);

    #endregion

    #region Constructor

    /// <summary>
    /// Storage for a pool of <paramref name="layout"/> and a staging of <paramref name="frames"/> frames
    /// </summary>
    /// <param name="layout">The validated pool layout</param>
    /// <param name="limits">The render limits</param>
    /// <param name="history">The committed history</param>
    /// <param name="frames">Frames of the staging</param>
    private RenderStorage(ValidatedPoolLayout layout, RenderLimits limits, History history, int frames)
    {
        this.PoolLayout = layout;
        this.Limits = limits;
        this.History = history;
        this.Timeline = new Timeline(layout.Slots, layout.Segments);
        this.Staging = new Staging(frames);
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Allocates the staging buffer, timeline and position history for a pool of layout
    /// <paramref name="pool"/> (non-RT). Fails with <see cref="RenderError.ZeroRequest"/> for
    /// zero staging frames or a DSD batch size that is zero or not a multiple of 32 bits, and
    /// with <see cref="RenderError.Arithmetic"/> when a size overflows.
    /// </summary>
    public static RenderError? Create(ValidatedPoolLayout pool, RenderLimits limits, out RenderStorage storage)
    {
        storage = null!;
        if (limits.StagingFrames.Value > int.MaxValue)
            return RenderError.Arithmetic;
        int frames = (int)limits.StagingFrames.Value;
        if (frames == 0 || limits.BitstreamBatchBits.Value == 0 || limits.BitstreamBatchBits.Value % 32 != 0)
            return RenderError.ZeroRequest;
        if (frames > Array.MaxLength)
            return RenderError.Arithmetic;
        if (Engine.History.Create(limits.HistoryIntervals, out History? history) is { } error)
            return error;
        storage = new RenderStorage(pool, limits, history, frames);
        return null;
    }

    /// <summary>
    /// Sets the delay policy at startup; each attached renderer takes a copy
    /// </summary>
    public RenderStorage WithDelays(DelayPolicy delays)
    {
        this.Delays = delays;
        return this;
    }

    /// <summary>
    /// Non-RT cleanup after a renderer was disposed, including the DSD edge content held
    /// outside pool slots. On receipt backpressure, call it again. The DoP phase is kept.
    /// </summary>
    public HandleError? RecoverTimelineNonRt(PoolReceiver receiver)
    {
        if (!this.Dirty)
            return null;
        if (!ReferenceEquals(this.PoolIdentity, receiver.Pool))
            return HandleError.Stale;
        if (receiver.TimelineAttached)
            return HandleError.TimelineBusy;
        if (this.Edge.Segment is { } segment)
        {
            if (receiver.DiscardSegment(segment) is { } discard)
                return discard;
            if (receiver.DiscardEdge(segment, this.Edge.Generation) is { } edge)
                return edge;
            this.Edge.Clear();
        }
        if (receiver.RecoverTimelineNonRt() is { } error)
            return error;
        this.Timeline.Reset();
        this.Dirty = false;
        this.PoolIdentity = null;
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// Geometry of the pool the timeline is sized for
    /// </summary>
    internal ValidatedPoolLayout PoolLayout { get; }

    /// <summary>
    /// Received segments and their blocks
    /// </summary>
    internal Timeline Timeline { get; }

    /// <summary>
    /// Position history ring
    /// </summary>
    internal History History { get; }

    /// <summary>
    /// PCM frames of the batch being played
    /// </summary>
    internal Staging Staging { get; }

    /// <summary>
    /// Origin of the batch identities
    /// </summary>
    internal BatchOrigin Origin { get; } = new BatchOrigin();

    /// <summary>
    /// Staging, history and DSD batch sizes
    /// </summary>
    internal RenderLimits Limits { get; }

    /// <summary>
    /// DSD tail held outside pool slots
    /// </summary>
    internal DsdEdge Edge { get; } = new DsdEdge();

    /// <summary>
    /// Format-change pauses; each attached renderer takes a copy
    /// </summary>
    internal DelayPolicy Delays { get; private set; }

    /// <summary>
    /// Gaps in the content the output played
    /// </summary>
    internal Underruns Underruns { get; } = new Underruns();

    #endregion
}
