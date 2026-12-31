// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using System.Diagnostics;

namespace LuxHPA.Player.Engine;

/// <summary>
/// The transactional renderer driven by the output backend: it moves received records
/// into the timeline, prepares a batch of PCM or DSD in staging, and commits only what the device
/// accepted. Every call does bounded work; device access and server policy live elsewhere. It is
/// attached to the pool receiver for one execution scope over its <see cref="RenderStorage"/>, and
/// used only by the output's execution owner.
/// </summary>
internal sealed partial class Renderer : IDisposable
{
    #region Constants

    /// <summary>
    /// Lanes of the housekeeping round-robin
    /// </summary>
    private const byte LaneCount = 5;

    #endregion

    #region Fields

    /// <summary>
    /// State kept across attachments
    /// </summary>
    private readonly RenderStorage _storage;

    /// <summary>
    /// The pool end the renderer reads
    /// </summary>
    private readonly PoolReceiver _receiver;

    /// <summary>
    /// Received segments and their blocks, from the storage
    /// </summary>
    private readonly Timeline _timeline;

    /// <summary>
    /// PCM frames of the active batch, from the storage
    /// </summary>
    private readonly Staging _staging;

    /// <summary>
    /// DSD tail held outside pool slots, from the storage
    /// </summary>
    private readonly DsdEdge _edge;

    /// <summary>
    /// Staging, history and DSD batch sizes
    /// </summary>
    private readonly RenderLimits _limits;

    /// <summary>
    /// Committed position, epochs and history
    /// </summary>
    private readonly Position _position;

    /// <summary>
    /// How the user volume reaches the output
    /// </summary>
    private readonly VolumeMode _volumeMode;

    /// <summary>
    /// Pauses played around a format change
    /// </summary>
    private readonly DelayPolicy _delays;

    /// <summary>
    /// The bound output; null until bound for the current endpoint epoch
    /// </summary>
    private OutputBinding? _binding;

    /// <summary>
    /// The PCM batch waiting for commits
    /// </summary>
    private ActiveBatch? _active;

    /// <summary>
    /// The DSD batch waiting for commits
    /// </summary>
    private ActiveDsdBatch? _activeDsd;

    /// <summary>
    /// User gain applied to the next prepared batch
    /// </summary>
    private PcmControls _pcmControls = PcmControls.Muted;

    /// <summary>
    /// The segment whose boundary the receiver deferred
    /// </summary>
    private SegmentHandle? _pendingBoundary;

    /// <summary>
    /// Software hold, pause, scheduled start, skip or running
    /// </summary>
    private ExecutionState _execution = ExecutionState.Held;

    /// <summary>
    /// Highest sequence admitted
    /// </summary>
    private CommandSeq? _admittedSequence;

    /// <summary>
    /// Sequence of the last ordered control applied
    /// </summary>
    private CommandSeq? _lastOrderedApplied;

    /// <summary>
    /// What the hardware volume control holds after the last write
    /// </summary>
    private HardwareLevel? _hardwareLevel;

    /// <summary>
    /// The last hardware volume did not reach the control
    /// </summary>
    private bool _hardwareVolumeFailed;

    /// <summary>
    /// Sequences up to this one are obsolete
    /// </summary>
    private CommandSeq? _cutoff;

    /// <summary>
    /// Sequence of the last execution command or timed hold applied
    /// </summary>
    private CommandSeq? _lastApplied;

    /// <summary>
    /// The last timed hold applied
    /// </summary>
    private TimedHoldResult? _lastTimedHold;

    /// <summary>
    /// Result of the last finished skip
    /// </summary>
    private SkipResult? _lastSkip;

    /// <summary>
    /// Records the running skip may still ingest
    /// </summary>
    private SkipWindow? _skipWindow;

    /// <summary>
    /// The last prepare advanced a skip
    /// </summary>
    private bool _skipAdvanced;

    /// <summary>
    /// The last control time given
    /// </summary>
    private MonotonicTime? _lastNow;

    /// <summary>
    /// The format delay in progress
    /// </summary>
    private FormatDelay? _formatDelay;

    /// <summary>
    /// The renderer was detached
    /// </summary>
    private bool _disposed;

    #endregion

    #region Constructor

    /// <summary>
    /// A renderer over <paramref name="storage"/>, reading from <paramref name="receiver"/>
    /// </summary>
    /// <param name="storage">Preallocated timeline, staging, edge, limits, history and delays</param>
    /// <param name="receiver">The pool receiver the renderer reads from</param>
    /// <param name="playback">The playback epoch of the position</param>
    /// <param name="endpoint">The endpoint epoch of the position</param>
    /// <param name="volumeMode">How the volume is applied</param>
    private Renderer(
        RenderStorage storage, PoolReceiver receiver, PlaybackEpoch playback, EndpointEpoch endpoint, VolumeMode volumeMode)
    {
        this._storage = storage;
        this._receiver = receiver;
        this._timeline = storage.Timeline;
        this._staging = storage.Staging;
        this._edge = storage.Edge;
        this._limits = storage.Limits;
        this._position = new Position(playback, endpoint, storage.History);
        this._volumeMode = volumeMode;
        this._delays = storage.Delays;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Attaches a renderer to the receiver (non-RT), in the software hold: no content is
    /// prepared until an execution command releases it. Fails before changing anything if the
    /// storage or the receiver still hold state of a previous renderer. Its
    /// <see cref="Dispose"/> is O(1) and leaves cleanup to
    /// <see cref="RenderStorage.RecoverTimelineNonRt"/>, so the renderer's lifecycle stays
    /// outside the real-time path.
    /// </summary>
    public static RenderError? AttachHeld(
        RenderStorage storage, PoolReceiver receiver, PlaybackEpoch playback, EndpointEpoch endpoint,
        VolumeMode volumeMode, out Renderer renderer)
    {
        renderer = null!;
        if (storage.Dirty || receiver.AttachTimeline(storage.PoolLayout) is not null)
            return RenderError.ReceiverBusy;
        storage.Timeline.Reset();
        storage.Edge.Clear();
        storage.PoolIdentity = receiver.Pool;
        renderer = new Renderer(storage, receiver, playback, endpoint, volumeMode);
        return null;
    }

    /// <summary>
    /// O(1). The result is a snapshot, possibly stale as soon as it is returned.
    /// </summary>
    public FrontAvailability FrontAvailability() => this._timeline.FrontAvailability(this._receiver.Pool);

    /// <summary>
    /// Takes a numbered observation of the renderer state. Capture numbers live in
    /// <see cref="RenderStorage"/> and continue across reattachments; once they run out this
    /// returns null, and audio keeps playing.
    /// </summary>
    public OutputObservation? CaptureObservation()
    {
        if (this._storage.NextCapture is not { } capture)
            return null;
        this._storage.NextCapture = capture.TryNext(out ObservationSeq next) ? next : null;
        if (this._storage.NextCapture is null)
            return null;
        FrontAvailability availability = this.FrontAvailability();
        return new OutputObservation(
            capture, this.ControlContext(), this.ExecutionSnapshot(), availability, this._lastTimedHold, this._storage.Underruns.Count);
    }

    /// <summary>
    /// Starts the power-held state at <paramref name="stopTime"/>; fails while a batch is
    /// active or an execution command was admitted
    /// </summary>
    public ControlError? InitializePowerHeld(MonotonicTime stopTime)
    {
        if (this.CheckControlTime(stopTime) is { } error)
            return error;
        if (this.AnyActive || this._admittedSequence is not null)
            return ControlError.Of(ControlErrorKind.PendingExecution);
        this._execution = ExecutionState.Held;
        this._lastNow = stopTime;
        return null;
    }

    /// <summary>
    /// Holds the renderer when power closes the output, ending a running skip
    /// </summary>
    public void PowerCloseHeld()
    {
        Debug.Assert(!this.AnyActive && this._binding is null);
        this.FinishSkip();
        this._execution = ExecutionState.Held;
    }

    /// <summary>
    /// Checks <paramref name="now"/> and records it as the last time
    /// </summary>
    public ControlError? RecordControlTime(MonotonicTime now)
    {
        if (this.CheckControlTime(now) is { } error)
            return error;
        this._lastNow = now;
        return null;
    }

    /// <summary>
    /// The control context with the admitted sequence and the cutoff
    /// </summary>
    public void WrapContext(out ControlContext context, out CommandSeq? admitted, out CommandSeq? covered)
    {
        context = this.ControlContext();
        admitted = this._admittedSequence;
        covered = this._cutoff;
    }

    /// <summary>
    /// Playback epoch, endpoint epoch and binding of the renderer
    /// </summary>
    public ControlContext ControlContext() => new ControlContext(this._position.Snapshot.Playback, this._position.Snapshot.Endpoint, this._binding);

    /// <summary>
    /// The cutoff makes <paramref name="sequence"/> obsolete
    /// </summary>
    public bool ControlCovered(CommandSeq sequence) => this._cutoff is { } limit && sequence.Value <= limit.Value;

    /// <summary>
    /// Records what a hardware volume write left on the hardware control
    /// </summary>
    /// <param name="result">The answer of the native owner</param>
    public void RecordHardwareVolume(HardwareVolumeResult result)
    {
        this._hardwareLevel = result.Level;
        this._hardwareVolumeFailed = result.Failed;
    }

    /// <summary>
    /// Applies one ordered control command for one pump credit. Execution commands use
    /// the same reducer as prepare, without preparing audio or running a skip step; control
    /// setters leave a running skip in place.
    /// </summary>
    public ControlError? ApplyOrderedAt(OrderedControl command, MonotonicTime? now)
    {
        if (!this.ControlBoundary)
            return ControlError.Of(ControlErrorKind.Barrier);
        OrderedActionKind kind = command.Action.Kind;
        if (kind == OrderedActionKind.TimedHold)
        {
            if (now is not { } time)
                return ControlError.Of(ControlErrorKind.ClockRequired);
            if (this.CheckControlTime(time) is { } error)
                return error;
            bool accepted = command.Playback == this._position.Snapshot.Playback && !this.ControlCovered(command.Sequence)
                && (this._admittedSequence is not { } admitted || command.Sequence.Value > admitted.Value);
            if (accepted)
            {
                this.FinishSkip();
                this._execution = ExecutionState.Held;
                this._lastApplied = command.Sequence;
                this._lastOrderedApplied = command.Sequence;
                // The last applied hold stays until a capture reports it: a later rejection or
                // discard leaves its timestamp in place
                this._lastTimedHold = new TimedHoldResult(command.Sequence, true, time);
            }
            if (this._admittedSequence is not { } highest || command.Sequence.Value > highest.Value)
                this._admittedSequence = command.Sequence;
            this._lastNow = time;
            return null;
        }
        if (command.Playback != this._position.Snapshot.Playback)
            return ControlError.Of(ControlErrorKind.PlaybackEpoch);
        if ((this._admittedSequence is { } last && command.Sequence.Value <= last.Value) || this.ControlCovered(command.Sequence))
            return ControlError.Of(ControlErrorKind.StaleSequence);
        switch (kind)
        {
            case OrderedActionKind.Execution:
            {
                ExecutionAction action = command.Action.Execution;
                // A pause or skip counts frames in the binding it was computed for
                if ((action.Kind == ExecutionActionKind.PauseFor || action.Kind == ExecutionActionKind.Skip)
                    && this._binding != action.Frames.Origin)
                    return ControlError.Of(ControlErrorKind.Binding);
                this._admittedSequence = command.Sequence;
                this.FinishSkip();
                this._lastApplied = command.Sequence;
                this.StartExecution(action);
                break;
            }
            case OrderedActionKind.Pcm:
            case OrderedActionKind.HardwareVolume:
                this._pcmControls = command.Action.Pcm;
                this._admittedSequence = command.Sequence;
                break;
            default:
                throw new InvalidOperationException("handled before ordinary validation");
        }
        this._lastOrderedApplied = command.Sequence;
        return null;
    }

    /// <summary>
    /// Takes back what is left of the active batch: the next prepare reads its content again, under the controls in
    /// force then
    /// </summary>
    public void TakeBackBatch()
    {
        this._active = null;
        this._activeDsd = null;
    }

    /// <summary>
    /// Checks the whole request, then applies the playback and the endpoint
    /// invalidation
    /// </summary>
    public ControlError? ApplyInvalidation(InvalidationRequest request)
    {
        PositionSnapshot snapshot = this._position.Snapshot;
        // Null orders below every sequence
        if (request.Playback.Value < snapshot.Playback.Value || request.Endpoint.Value < snapshot.Endpoint.Value
            || (this._cutoff is { } current && (request.Cutoff is not { } asked || asked.Value < current.Value))
            || (this._admittedSequence is { } admitted && (request.Cutoff is not { } requested || requested.Value < admitted.Value)))
            return ControlError.Of(ControlErrorKind.Regression);
        bool newPlayback = request.Playback != snapshot.Playback;
        // The edge holds the only copy of its content: settle its debt with the receiver before
        // clearing it
        if (newPlayback && this._edge.Segment is { } handle && this._receiver.DiscardEdge(handle, this._edge.Generation) is not null)
            return ControlError.FromRender(RenderError.PoolState);
        if (request.Cutoff is { } raised && (this._cutoff is not { } held || raised.Value > held.Value))
            this._cutoff = raised;
        if (newPlayback)
        {
            this.FinishSkip();
            this._execution = ExecutionState.Held;
            this._active = null;
            this._activeDsd = null;
            this._edge.Clear();
            this._timeline.Ready = 0;
            this._timeline.ReadyDsd = 0;
            this._timeline.ObservedEnd = false;
            this._timeline.InvalidatePrefix();
            this._pendingBoundary = null;
            this._formatDelay = null;
            this._storage.Underruns.EndStream();
            this._position.InvalidatePlayback(request.Playback);
        }
        if (request.Endpoint != snapshot.Endpoint)
        {
            this._active = null;
            this._activeDsd = null;
            this._binding = null;
            // The level read on the previous endpoint does not hold for the next one
            this._hardwareLevel = null;
            this._hardwareVolumeFailed = false;
            this._timeline.InvalidatePrefix();
            this._pendingBoundary = null;
            this._position.InvalidateEndpoint(request.Endpoint);
        }
        return null;
    }

    /// <summary>
    /// Binds the renderer to <paramref name="target"/> for the current endpoint epoch and
    /// marks the timeline front for rebuilding. Binding the same output again is a no-op. Fails
    /// with <see cref="RenderError.BindingEpoch"/> for another endpoint epoch, and with
    /// <see cref="RenderError.BindingConflict"/> for a different binding or one whose output
    /// format does not fit a pending format change.
    /// </summary>
    public RenderError? BindEndpoint(OutputBinding target)
    {
        if (target.Endpoint != this._position.Snapshot.Endpoint)
            return RenderError.BindingEpoch;
        if (this._binding is { } current)
            return current != target ? RenderError.BindingConflict : null;
        FormatDelay? delay = this._formatDelay is { } pending && !this.InvalidHandle(pending.Segment)
            && this._timeline.Tracks[pending.Segment.Index].Live && this._timeline.Tracks[pending.Segment.Index].Handle == pending.Segment
            ? this._formatDelay
            : null;
        if (delay is { } kept)
        {
            bool valid = kept.Phase switch
            {
                DelayPhase.Pre => SameOutputFormat(target, kept.Old),
                DelayPhase.FormatRequired => true,
                _ => kept.Post is { } post && SameOutputFormat(target, post),
            };
            if (!valid)
                return RenderError.BindingConflict;
        }
        this._formatDelay = delay;
        this._binding = target;
        this._timeline.InvalidatePrefix();
        this._position.Bind(target);
        return null;
    }

    /// <summary>
    /// Position, buffered content and binding, captured now
    /// </summary>
    public RenderSnapshot Snapshot()
    {
        OutputFrames? staged = null;
        if (this._active is { } batch)
            staged = OutputFrames.Pcm(new PcmFrames(batch.Plan.Frames.Value - batch.Accepted));
        else if (this._activeDsd is { } dsd)
            staged = (this._binding ?? throw new InvalidOperationException("active binding")).Frames(dsd.Plan.Frames.Count - dsd.Accepted);
        return new RenderSnapshot(
            this._position.Snapshot, new PcmFrames(this._timeline.Ready), staged, new DsdBits(this._timeline.ReadyDsd), this._binding);
    }

    /// <summary>
    /// Housekeeping: ingests records, discards cancelled segments, retires markers and
    /// returns slots. It copies no frames and reaches no boundary.
    /// </summary>
    public RenderError? Service(out WorkProgress work)
    {
        work = default;
        return this.Drive(ref work, false);
    }

    /// <summary>
    /// Records a clock reading of the bound output
    /// </summary>
    public ClockObservationError? ObserveClock(ClockObservation observation) => this._position.ObserveClock(this._binding, observation);

    /// <summary>
    /// Position report of the renderer
    /// </summary>
    public AudioPositionSnapshot PositionSnapshot() => this._position.View();

    /// <summary>
    /// Current execution state of the renderer
    /// </summary>
    public ExecutionSnapshot ExecutionSnapshot() => new ExecutionSnapshot(
        this._execution, this._lastOrderedApplied, this._lastApplied, this._lastSkip, this._hardwareLevel,
        this._hardwareVolumeFailed, this.PlayerSilence);

    /// <summary>
    /// Detaches the renderer, in O(1): it only marks the storage dirty. The receiver
    /// stays unusable until <see cref="RenderStorage.RecoverTimelineNonRt"/> or the final
    /// <see cref="PoolParts.Recover"/>.
    /// </summary>
    public void Dispose()
    {
        if (this._disposed)
            return;
        this._disposed = true;
        this._receiver.DetachTimeline();
        this._storage.Dirty = true;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The binding fits <paramref name="format"/>: the same PCM rate, or the same DSD bitrate
    /// </summary>
    private static bool Compatible(OutputBinding binding, CanonicalAudioFormat format) =>
        binding.AsPcm is { } pcm
            ? format.AsPcm is { } pcmFormat && pcm.Rate == pcmFormat.Rate
            : format.AsDsd is { } dsd && binding.AsBitstream!.Value.Bitrate == dsd.Rate;

    /// <summary>
    /// The two bindings output the same format: the same PCM rate, or the same bitstream mode and bitrate
    /// </summary>
    private static bool SameOutputFormat(OutputBinding a, OutputBinding b) =>
        a.AsPcm is { } pcm
            ? b.AsPcm is { } other && pcm.Rate == other.Rate
            : b.AsBitstream is { } bitstream && a.AsBitstream!.Value.Mode == bitstream.Mode
                && a.AsBitstream!.Value.Bitrate == bitstream.Bitrate;

    /// <summary>
    /// Fails when <paramref name="now"/> is earlier than the last time the renderer was given
    /// </summary>
    private ControlError? CheckControlTime(MonotonicTime now) =>
        this._lastNow is { } last && now < last ? ControlError.FromRender(RenderError.BackwardsTime) : null;

    /// <summary>
    /// Moves the execution state to the one <paramref name="action"/> asks for; a skip of zero frames ends at once
    /// </summary>
    private void StartExecution(ExecutionAction action)
    {
        switch (action.Kind)
        {
            case ExecutionActionKind.Hold:
                this._execution = ExecutionState.Held;
                break;
            case ExecutionActionKind.Resume:
                this._execution = ExecutionState.Running;
                break;
            case ExecutionActionKind.PauseFor:
                this._execution = action.Frames.Count.Value == 0
                    ? ExecutionState.Running
                    : ExecutionState.Paused(action.Frames.Count, action.Frames.Origin);
                break;
            case ExecutionActionKind.StartAt:
                this._execution = ExecutionState.Scheduled(action.At);
                break;
            default:
                // Count the queued records and the promised units not yet received once, as the skip is applied. This
                // renderer is the only consumer, and every later ingest step decrements the window.
                ulong promised = this._receiver.UnreceivedPromise;
                this._skipWindow = new SkipWindow(this._receiver.QueuedRecords.Value, promised, false);
                this._execution = ExecutionState.Skipping(action.Frames.Count, new ControlFrames(0), action.Frames.Origin);
                break;
        }
        if (this._execution.Kind == ExecutionStateKind.Skipping && this._execution.Requested.Value == 0)
            this.FinishSkip();
    }

    /// <summary>
    /// Ends a running skip and records its result
    /// </summary>
    private void FinishSkip()
    {
        if (this._execution.Kind != ExecutionStateKind.Skipping)
            return;
        this._lastSkip = new SkipResult(
            this._lastApplied ?? throw new InvalidOperationException("applied skip sequence"), this._execution.Requested,
            this._execution.Advanced, this._execution.Origin);
        this._execution = ExecutionState.Running;
        this._skipWindow = null;
        this._skipAdvanced = true;
    }

    /// <summary>
    /// The segment was cancelled or belongs to another playback epoch
    /// </summary>
    private bool InvalidHandle(SegmentHandle handle) =>
        handle.Cancelled || handle.Descriptor.PlaybackEpoch != this._position.Snapshot.Playback;

    /// <summary>
    /// The active batch reads an invalid segment, or is delay silence whose format delay is gone or tied to an invalid
    /// segment
    /// </summary>
    private bool ActiveInvalid() =>
        (this.TransitionSilence && (this._formatDelay is not { } delay || this.InvalidHandle(delay.Segment)))
        || (this._activeDsd is { Segment: { } segment } && this.InvalidHandle(segment))
        || (this._active is { Source: { } source } && this.InvalidHandle(source.Segment));

    /// <summary>
    /// Runs bounded housekeeping steps in round-robin over the lanes until none makes progress or one is blocked.
    /// With <paramref name="stopForSkip"/> it returns as soon as the skip window is closed and the head holds a usable
    /// span.
    /// </summary>
    private RenderError? Drive(scoped ref WorkProgress work, bool stopForSkip)
    {
        bool pendingInvalid = this._pendingBoundary is { } pending
            && (!this._timeline.Tracks[pending.Index].Live || this._timeline.Tracks[pending.Index].Handle != pending
                || this.InvalidHandle(pending));
        if (this.ActiveInvalid())
            this.TakeBackBatch();
        if (pendingInvalid)
            this._pendingBoundary = null;
        while (true)
        {
            // While skipping, first ingest the records queued when the skip was applied, as ordinary preparation
            // does. Once that window is closed, return while the head has a usable span, for the skip itself.
            if (stopForSkip && this.SkipWindowClosed && this._timeline.Head is { } head
                && !this.InvalidHandle(this._timeline.TrackAt(head).Handle) && this.PcmSpan(head, out _) is not null)
                return null;
            byte first = this._timeline.WorkTurn;
            bool progress = false;
            for (int offset = 0; offset < LaneCount; offset++)
            {
                byte turn = (byte)((first + offset) % LaneCount);
                Step step = Step.Idle;
                switch ((Lane)turn)
                {
                    case Lane.Ingest:
                        if (this.IngestOne(out step) is { } ingestError)
                            return ingestError;
                        break;
                    case Lane.History:
                        if (this._position.RetireReady)
                        {
                            this._position.RetireOne();
                            step = Step.Progress;
                        }
                        break;
                    case Lane.Prefix:
                        if (this._timeline.PrefixWork(this._receiver.Pool))
                        {
                            this._timeline.PrefixStep(this._receiver.Pool, this._position.Snapshot.Playback, this._binding);
                            step = Step.Progress;
                        }
                        break;
                    case Lane.HeadReclaim:
                        if (this._timeline.Head is { } headIndex && this.ReclaimOne(headIndex, null, out step) is { } headError)
                            return headError;
                        break;
                    case Lane.NextReclaim:
                        if (this._timeline.Head is { } predecessor && this._timeline.TrackAt(predecessor).Next is { } nextIndex
                            && this.ReclaimOne(nextIndex, predecessor, out step) is { } nextError)
                            return nextError;
                        break;
                }
                if (step != Step.Idle)
                {
                    this._timeline.WorkTurn = (byte)((turn + 1) % LaneCount);
                    if (step == Step.Blocked)
                    {
                        work.Deferred = true;
                        return null;
                    }
                    progress = true;
                    break;
                }
            }
            if (!progress)
                return null;
        }
    }

    /// <summary>
    /// Moves one received record into the timeline, while the skip window is open. A record of a future playback
    /// epoch waits in the queue while received content or a pending batch (silence included) is left to play; after
    /// that, the error stands until the owner advances the playback epoch.
    /// </summary>
    private RenderError? IngestOne(out Step step)
    {
        step = Step.Idle;
        if (this.SkipWindowClosed)
            return null;
        if (this._receiver.PeekReceived(out ReceivedRecord peek) is { } peekError)
            return peekError == ReceiveError.Empty ? null : RenderError.PoolState;
        if (this._timeline.Check(peek, this._position.Snapshot.Playback) is { } checkError)
        {
            if (checkError != RenderError.FuturePlaybackEpoch)
                return checkError;
            if (this._skipWindow is { } barrier)
                this._skipWindow = barrier with { FutureBarrier = true };
            if (this._timeline.Ready != 0 || this._timeline.ReadyDsd != 0 || this.AnyActive)
                return null;
            return RenderError.FuturePlaybackEpoch;
        }
        // The promise of an audio record or End is read before the receipt, which moves or closes it
        ulong owed = this._skipWindow is null || peek.Kind == RecordKind.Begin ? 0 : this._receiver.Unreceived(peek.Segment);
        ReceiveError? received = this._receiver.ReceivePinned(out ReceivedRecord record);
        if (received == ReceiveError.ReceiptBackpressure)
        {
            step = Step.Blocked;
            return null;
        }
        if (received is not null)
            return RenderError.PoolState;
        if (this._skipWindow is { } window)
        {
            ulong taken = record.Kind switch
            {
                RecordKind.Audio => Math.Min(owed, record.Length.Value),
                RecordKind.End => owed,
                _ => 0,
            };
            ulong units = window.Units - Math.Min(window.Units, taken);
            if (record.Kind == RecordKind.Begin)
                units += this._receiver.Unreceived(record.Segment);
            this._skipWindow = window with { Records = window.Records - Math.Min(window.Records, 1), Units = units };
        }
        this._timeline.Insert(record, this._position.Snapshot.Playback, this._receiver.Pool);
        step = Step.Progress;
        return null;
    }

    /// <summary>
    /// One reclaim step of the track at <paramref name="index"/>: settles the edge of an invalid track, discards an
    /// invalid track, returns its first consumed block, or releases it once ended and empty
    /// </summary>
    /// <param name="index">The track reclaimed</param>
    /// <param name="predecessor">The track before it, null for the head</param>
    /// <param name="step">Whether the step made progress, did nothing, or was blocked by the pool</param>
    private RenderError? ReclaimOne(int index, int? predecessor, out Step step)
    {
        step = Step.Progress;
        ref Track track = ref this._timeline.TrackAt(index);
        SegmentHandle handle = track.Handle;
        bool discard = this.InvalidHandle(handle);
        if (discard && this._edge.Segment == handle && this._activeDsd?.Segment != handle)
        {
            if (this._receiver.DiscardEdge(handle, this._edge.Generation) is not null)
                return RenderError.PoolState;
            ulong rest = this._edge.Valid - this._edge.Consumed;
            if (handle.Descriptor.PlaybackEpoch == this._position.Snapshot.Playback)
                this._timeline.ReadyDsd -= rest;
            track.Consumed += rest;
            this._timeline.RefreshPrefixTrack(index, this._receiver.Pool);
            this._edge.Clear();
            return null;
        }
        if (discard && !track.Discarding)
        {
            if (PoolProgress(this._receiver.DiscardSegment(handle), out bool discarded) is { } fatal)
                return fatal;
            if (!discarded)
            {
                step = Step.Blocked;
                return null;
            }
            track.Discarding = true;
            if (this._pendingBoundary == handle)
                this._pendingBoundary = null;
            return null;
        }
        if (track.First is { } nodeIndex)
        {
            ref AudioNode node = ref this._timeline.NodeAt(nodeIndex);
            RetainedBlockId block = node.Block;
            bool pinned = (this._activeDsd is { } dsd
                && ((dsd.First is { Source.IsEdge: false } firstSpan && firstSpan.Source.Block == block)
                    || (dsd.Second is { Source.IsEdge: false } secondSpan && secondSpan.Source.Block == block)))
                || (this._active is { Source: { } source } && source.Block == block);
            if ((discard || node.Offset == node.Used) && !pinned)
            {
                if (PoolProgress(this._receiver.ReturnBlock(block), out bool returned) is { } fatal)
                    return fatal;
                if (!returned)
                {
                    step = Step.Blocked;
                    return null;
                }
                this._timeline.PopNode(index, nodeIndex, this._position.Snapshot.Playback, this._receiver.Pool);
                return null;
            }
        }
        else if (track.End is not null && this._edge.Segment != handle)
        {
            if (PoolProgress(this._receiver.ReleaseSequence(handle), out bool released) is { } fatal)
                return fatal;
            if (!released)
            {
                step = Step.Blocked;
                return null;
            }
            this._timeline.PopTrack(index, predecessor, this._receiver.Pool);
            return null;
        }
        step = Step.Idle;
        return null;
    }

    /// <summary>
    /// Reports the segment's boundary to the receiver and the position, once, before its
    /// first content is staged. False means retry later; the boundary stays pending.
    /// </summary>
    private RenderError? Boundary(SegmentHandle handle, scoped ref WorkProgress work, MonotonicTime now, out bool reached)
    {
        reached = true;
        if (this._timeline.TrackAt(handle.Index).Boundary)
        {
            this._pendingBoundary = null;
            return null;
        }
        if (Volatile.Read(ref this._storage.Origin.Generation) == ulong.MaxValue)
            return RenderError.BatchExhausted;
        this._pendingBoundary = handle;
        switch (this._receiver.ReachBoundary(handle))
        {
            case null:
                break;
            case HandleError.ReceiptBackpressure:
                work.Deferred = true;
                reached = false;
                return null;
            case HandleError.BoundaryUnavailable when handle.Cancelled:
                reached = false;
                return null;
            default:
                return RenderError.PoolState;
        }
        this._position.Boundary(handle.Descriptor, now);
        this._timeline.TrackAt(handle.Index).Boundary = true;
        this._pendingBoundary = null;
        return null;
    }

    /// <summary>
    /// The track's first unconsumed PCM span and the frames it holds; null for a DSD
    /// track or when no frame is ready
    /// </summary>
    private SourceSpan? PcmSpan(int index, out ulong available)
    {
        available = 0;
        ref Track track = ref this._timeline.Tracks[index];
        if (!track.Live || track.Handle.Descriptor.IsDsd || track.First is not { } first)
            return null;
        ref AudioNode node = ref this._timeline.Nodes[first];
        if (!node.Live || node.Offset == node.Used)
            return null;
        available = node.Used - node.Offset;
        return new SourceSpan(track.Handle, node.Block, node.Offset, track.Consumed);
    }

    /// <summary>
    /// Takes the next batch identity from the storage's origin, shared by every renderer attached to it
    /// </summary>
    private RenderError? IssueBatch(out BatchId id)
    {
        id = default;
        BatchOrigin origin = this._storage.Origin;
        ulong current = Volatile.Read(ref origin.Generation);
        while (true)
        {
            if (current == ulong.MaxValue)
                return RenderError.BatchExhausted;
            ulong previous = Interlocked.CompareExchange(ref origin.Generation, current + 1, current);
            if (previous == current)
                break;
            current = previous;
        }
        id = new BatchId(origin, current + 1);
        return null;
    }

    /// <summary>
    /// Maps a pool call to done, or to retry later on backpressure; other errors are
    /// fatal
    /// </summary>
    private static RenderError? PoolProgress(HandleError? result, out bool done)
    {
        done = result is null;
        return result == null || result == HandleError.ReceiptBackpressure || result == HandleError.ReturnBackpressure
            ? null
            : RenderError.PoolState;
    }

    /// <summary>
    /// The whole frames of silence, at most <paramref name="frames"/>, that bring a
    /// scheduled start from <paramref name="now"/> to <paramref name="deadline"/> at
    /// <paramref name="rate"/>, rounded down
    /// </summary>
    private static RenderError? ScheduledSilence(MonotonicTime deadline, MonotonicTime now, uint rate, ulong frames, out ulong count)
    {
        count = 0;
        if (deadline.CheckedDurationSince(now) is not { } span)
            return RenderError.BackwardsTime;
        count = (ulong)UInt128.Min((UInt128)span * rate / 1_000_000_000, frames);
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The pool the renderer reads
    /// </summary>
    public PoolIdentity PoolIdentity => this._receiver.Pool;

    /// <summary>
    /// No batch is active, so controls can apply
    /// </summary>
    public bool ControlBoundary => !this.AnyActive;

    /// <summary>
    /// A PCM or DSD batch is active
    /// </summary>
    private bool AnyActive => this._active is not null || this._activeDsd is not null;

    /// <summary>
    /// The active batch is the silence of a format delay
    /// </summary>
    private bool TransitionSilence =>
        this._active is { TransitionSilence: true } || this._activeDsd is { TransitionSilence: true };

    /// <summary>
    /// Every record queued when the skip was applied has been ingested, or a record of a
    /// future epoch stopped the ingestion
    /// </summary>
    private bool SkipWindowClosed => this._skipWindow is { } window && ((window.Records == 0 && window.Units == 0) || window.FutureBarrier);

    /// <summary>
    /// The last prepare advanced a skip: when it returned <see cref="PrepareOutcome.Deferred"/>, the caller prepares
    /// again right away
    /// </summary>
    public bool SkipAdvanced => this._skipAdvanced;

    /// <summary>
    /// Volume 0 is silence with software volume. Hardware volume leaves the
    /// samples alone, the control then at its minimum, and fixed volume ignores the gain.
    /// </summary>
    private bool PlayerSilence =>
        this._volumeMode == VolumeMode.Software && this._pcmControls.UserLeft.Raw == 0 && this._pcmControls.UserRight.Raw == 0;

    #endregion

    #region Nested types

    /// <summary>
    /// The bounded steps of the round-robin, in turn order
    /// </summary>
    private enum Lane : byte
    {
        /// <summary>
        /// Reclaim the head track
        /// </summary>
        HeadReclaim,
        /// <summary>
        /// Reclaim the track after the head
        /// </summary>
        NextReclaim,
        /// <summary>
        /// Ingest a record
        /// </summary>
        Ingest,
        /// <summary>
        /// Retire a history interval
        /// </summary>
        History,
        /// <summary>
        /// Add a prefix row
        /// </summary>
        Prefix,
    }

    /// <summary>
    /// Outcome of one bounded step
    /// </summary>
    private enum Step
    {
        /// <summary>
        /// Nothing to do
        /// </summary>
        Idle,
        /// <summary>
        /// Work was done
        /// </summary>
        Progress,
        /// <summary>
        /// The pool could not take the work yet
        /// </summary>
        Blocked,
    }

    /// <summary>
    /// What a skip may consume: the records queued when the skip was applied, and the units the producers promised
    /// then and had not published, each decreased as records are received. A record of a future epoch stops the skip
    /// on its own.
    /// </summary>
    /// <param name="Records">The records queued at the skip still to receive</param>
    /// <param name="Units">The promised units still to receive</param>
    /// <param name="FutureBarrier">A record of a future epoch was met</param>
    private readonly record struct SkipWindow(ulong Records, ulong Units, bool FutureBarrier);

    #endregion
}
