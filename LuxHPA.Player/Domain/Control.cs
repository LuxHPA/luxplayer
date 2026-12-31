// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace LuxHPA.Player.Domain;

/// <summary>
/// User gain, read by the renderer when it builds the next batch
/// </summary>
/// <param name="UserLeft">User volume of the left channel</param>
/// <param name="UserRight">User volume of the right channel</param>
internal readonly record struct PcmControls(FixedGain UserLeft, FixedGain UserRight)
{
    /// <summary>
    /// The volume at the minimum, where every output starts
    /// </summary>
    public static PcmControls Muted => new PcmControls(FixedGain.Zero, FixedGain.Zero);

    /// <summary>
    /// Unity gain on both channels
    /// </summary>
    public static PcmControls Unity => new PcmControls(FixedGain.Unity, FixedGain.Unity);
}

/// <summary>
/// Frame count of a pause or skip: the remaining count carries over to a new output binding unscaled.
/// <see cref="Origin"/> records the binding the count was computed for.
/// </summary>
internal readonly record struct FrameControl
{
    #region Constructor

    /// <summary>
    /// Holds a count with the binding it was computed for
    /// </summary>
    /// <param name="origin">Binding the count was computed for</param>
    /// <param name="count">Frames to pause or skip</param>
    private FrameControl(OutputBinding origin, ControlFrames count)
    {
        this.Origin = origin;
        this.Count = count;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Creates the control when <paramref name="frames"/> is in the unit of <paramref name="origin"/>
    /// </summary>
    /// <param name="origin">Binding the count was computed for</param>
    /// <param name="frames">Frames to pause or skip</param>
    /// <param name="control">The control, meaningful only on success</param>
    /// <returns>True when the units agree</returns>
    public static bool TryCreate(OutputBinding origin, OutputFrames frames, out FrameControl control)
    {
        control = new FrameControl(origin, new ControlFrames(frames.Count));
        return origin.Validate(frames);
    }

    #endregion

    #region Properties

    /// <summary>
    /// Binding the count was computed for
    /// </summary>
    public OutputBinding Origin { get; }

    /// <summary>
    /// Frames to pause or skip, in the unit of <see cref="Origin"/>
    /// </summary>
    public ControlFrames Count { get; }

    #endregion
}

/// <summary>
/// What an execution action does
/// </summary>
internal enum ExecutionActionKind
{
    /// <summary>
    /// Hold playback until a later action
    /// </summary>
    Hold,
    /// <summary>
    /// Pause for the frame count, then resume
    /// </summary>
    PauseFor,
    /// <summary>
    /// Skip ahead by the frame count
    /// </summary>
    Skip,
    /// <summary>
    /// Resume at once
    /// </summary>
    Resume,
    /// <summary>
    /// Start playing at a time
    /// </summary>
    StartAt,
}

/// <summary>
/// Playback execution action applied by the renderer. Pause and skip carry a frame count tied to the output binding
/// it was computed for.
/// </summary>
internal readonly record struct ExecutionAction
{
    #region Constructor

    /// <summary>
    /// Holds the kind with its frame count or start time
    /// </summary>
    /// <param name="kind">What the action does</param>
    /// <param name="frames">The frame count of a pause or skip, default otherwise</param>
    /// <param name="at">The start time of a scheduled start, default otherwise</param>
    private ExecutionAction(ExecutionActionKind kind, FrameControl frames, MonotonicTime at)
    {
        this.Kind = kind;
        this.Frames = frames;
        this.At = at;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Pause for the frame count, then resume
    /// </summary>
    /// <param name="frames">Frames to pause for</param>
    /// <returns>The action</returns>
    public static ExecutionAction PauseFor(FrameControl frames) => new ExecutionAction(ExecutionActionKind.PauseFor, frames, default);

    /// <summary>
    /// Skip ahead by the frame count
    /// </summary>
    /// <param name="frames">Frames to skip</param>
    /// <returns>The action</returns>
    public static ExecutionAction Skip(FrameControl frames) => new ExecutionAction(ExecutionActionKind.Skip, frames, default);

    /// <summary>
    /// Start playing at <paramref name="at"/>
    /// </summary>
    /// <param name="at">The start time</param>
    /// <returns>The action</returns>
    public static ExecutionAction StartAt(MonotonicTime at) => new ExecutionAction(ExecutionActionKind.StartAt, default, at);

    #endregion

    #region Properties

    /// <summary>
    /// Hold playback until a later action
    /// </summary>
    public static ExecutionAction Hold => new ExecutionAction(ExecutionActionKind.Hold, default, default);

    /// <summary>
    /// Resume at once
    /// </summary>
    public static ExecutionAction Resume => new ExecutionAction(ExecutionActionKind.Resume, default, default);

    /// <summary>
    /// What the action does
    /// </summary>
    public ExecutionActionKind Kind { get; }

    /// <summary>
    /// The frame count of a pause or skip
    /// </summary>
    public FrameControl Frames { get; }

    /// <summary>
    /// The start time of <see cref="ExecutionActionKind.StartAt"/>
    /// </summary>
    public MonotonicTime At { get; }

    #endregion
}

/// <summary>
/// What the renderer is doing
/// </summary>
internal enum ExecutionStateKind
{
    /// <summary>
    /// Playing
    /// </summary>
    Running,
    /// <summary>
    /// Held until a later action
    /// </summary>
    Held,
    /// <summary>
    /// Pausing; playback resumes once the remaining frames have passed
    /// </summary>
    Paused,
    /// <summary>
    /// Waiting to start at a set time
    /// </summary>
    Scheduled,
    /// <summary>
    /// Skipping ahead
    /// </summary>
    Skipping,
}

/// <summary>
/// What the renderer is doing: running, held, pausing for a remaining frame count, waiting for a start time, or
/// skipping
/// </summary>
internal readonly record struct ExecutionState
{
    #region Constructor

    /// <summary>
    /// Holds the kind with the values it uses
    /// </summary>
    /// <param name="kind">What the renderer is doing</param>
    /// <param name="remaining">Frames left to pause</param>
    /// <param name="requested">Frames to skip</param>
    /// <param name="advanced">Frames skipped so far</param>
    /// <param name="origin">Binding the count of a pause or skip was computed for</param>
    /// <param name="deadline">Time a scheduled start begins playback</param>
    private ExecutionState(
        ExecutionStateKind kind, ControlFrames remaining, ControlFrames requested, ControlFrames advanced,
        OutputBinding origin, MonotonicTime deadline)
    {
        this.Kind = kind;
        this.Remaining = remaining;
        this.Requested = requested;
        this.Advanced = advanced;
        this.Origin = origin;
        this.Deadline = deadline;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Pausing for <paramref name="remaining"/> frames in the unit of <paramref name="origin"/>
    /// </summary>
    /// <param name="remaining">Frames left to pause</param>
    /// <param name="origin">Binding the count was computed for</param>
    /// <returns>The state</returns>
    public static ExecutionState Paused(ControlFrames remaining, OutputBinding origin) =>
        new ExecutionState(ExecutionStateKind.Paused, remaining, default, default, origin, default);

    /// <summary>
    /// Waiting to start at <paramref name="deadline"/>
    /// </summary>
    /// <param name="deadline">Time the start begins playback</param>
    /// <returns>The state</returns>
    public static ExecutionState Scheduled(MonotonicTime deadline) =>
        new ExecutionState(ExecutionStateKind.Scheduled, default, default, default, default, deadline);

    /// <summary>
    /// Skipping <paramref name="requested"/> frames in the unit of <paramref name="origin"/>, <paramref name="advanced"/>
    /// of them so far
    /// </summary>
    /// <param name="requested">Frames to skip</param>
    /// <param name="advanced">Frames skipped so far</param>
    /// <param name="origin">Binding the count was computed for</param>
    /// <returns>The state</returns>
    public static ExecutionState Skipping(ControlFrames requested, ControlFrames advanced, OutputBinding origin) =>
        new ExecutionState(ExecutionStateKind.Skipping, default, requested, advanced, origin, default);

    #endregion

    #region Properties

    /// <summary>
    /// Playing
    /// </summary>
    public static ExecutionState Running => default;

    /// <summary>
    /// Held until a later action
    /// </summary>
    public static ExecutionState Held => new ExecutionState(ExecutionStateKind.Held, default, default, default, default, default);

    /// <summary>
    /// What the renderer is doing
    /// </summary>
    public ExecutionStateKind Kind { get; }

    /// <summary>
    /// Frames left to pause, in the unit of <see cref="Origin"/>
    /// </summary>
    public ControlFrames Remaining { get; }

    /// <summary>
    /// Frames to skip, in the unit of <see cref="Origin"/>
    /// </summary>
    public ControlFrames Requested { get; }

    /// <summary>
    /// Frames skipped so far, in the unit of <see cref="Origin"/>
    /// </summary>
    public ControlFrames Advanced { get; }

    /// <summary>
    /// Binding the count of a pause or skip was computed for
    /// </summary>
    public OutputBinding Origin { get; }

    /// <summary>
    /// Time a scheduled start begins playback
    /// </summary>
    public MonotonicTime Deadline { get; }

    #endregion
}

/// <summary>
/// Outcome of the last skip that completed or was replaced; it has no effect on later playback
/// </summary>
/// <param name="Sequence">Sequence of the skip command</param>
/// <param name="Requested">Frames the skip asked for, in the unit of <paramref name="Origin"/></param>
/// <param name="Advanced">Frames actually skipped, in the unit of <paramref name="Origin"/></param>
/// <param name="Origin">Binding the count was computed for</param>
internal readonly record struct SkipResult(CommandSeq Sequence, ControlFrames Requested, ControlFrames Advanced, OutputBinding Origin);

/// <summary>
/// Execution state of the renderer, with the sequences it has applied
/// </summary>
/// <param name="State">What the renderer is doing</param>
/// <param name="LastOrderedApplied">Last ordered control applied by the renderer, setters included;
/// <paramref name="LastApplied"/> tracks execution actions only</param>
/// <param name="LastApplied">Last execution action applied, timed holds included</param>
/// <param name="LastSkip">Outcome of the last skip that completed or was replaced</param>
/// <param name="HardwareLevel">What the hardware control held after the last hardware volume applied</param>
/// <param name="HardwareVolumeFailed">The last hardware volume did not reach the control, which holds a level of its
/// own</param>
/// <param name="PlayerSilence">The player outputs silence for volume 0: software volume, or hardware volume whose
/// control does not hold a mute</param>
internal readonly record struct ExecutionSnapshot(
    ExecutionState State, CommandSeq? LastOrderedApplied, CommandSeq? LastApplied,
    SkipResult? LastSkip, LuxHPA.Output.HardwareLevel? HardwareLevel, bool HardwareVolumeFailed, bool PlayerSilence);

/// <summary>
/// What an ordered control applies
/// </summary>
internal enum OrderedActionKind
{
    /// <summary>
    /// An execution action
    /// </summary>
    Execution,
    /// <summary>
    /// Sets the software gain
    /// </summary>
    Pcm,
    /// <summary>
    /// Hardware volume, applied after the hardware write completes
    /// </summary>
    HardwareVolume,
    /// <summary>
    /// Hold under power control; the renderer records when it applied it
    /// </summary>
    TimedHold,
}

/// <summary>
/// Control applied in command-sequence order with the execution actions: gain setters, hardware volume
/// and the timed hold
/// </summary>
internal readonly record struct OrderedAction
{
    #region Constructor

    /// <summary>
    /// Holds the kind with the value it applies
    /// </summary>
    /// <param name="kind">What the control applies</param>
    /// <param name="execution">The execution action, default unless <see cref="OrderedActionKind.Execution"/></param>
    /// <param name="pcm">The PCM controls, default unless <see cref="OrderedActionKind.Pcm"/> or
    /// <see cref="OrderedActionKind.HardwareVolume"/></param>
    private OrderedAction(OrderedActionKind kind, ExecutionAction execution, PcmControls pcm)
    {
        this.Kind = kind;
        this.Execution = execution;
        this.Pcm = pcm;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// An execution action
    /// </summary>
    /// <param name="action">The execution action</param>
    /// <returns>The ordered action</returns>
    public static OrderedAction FromExecution(ExecutionAction action) =>
        new OrderedAction(OrderedActionKind.Execution, action, default);

    /// <summary>
    /// Sets the software gain
    /// </summary>
    /// <param name="controls">The gain</param>
    /// <returns>The ordered action</returns>
    public static OrderedAction FromPcm(PcmControls controls) =>
        new OrderedAction(OrderedActionKind.Pcm, default, controls);

    /// <summary>
    /// Hardware volume, applied after the hardware write completes
    /// </summary>
    /// <param name="controls">The volume</param>
    /// <returns>The ordered action</returns>
    public static OrderedAction FromHardwareVolume(PcmControls controls) =>
        new OrderedAction(OrderedActionKind.HardwareVolume, default, controls);

    #endregion

    #region Properties

    /// <summary>
    /// Hold under power control
    /// </summary>
    public static OrderedAction TimedHold => new OrderedAction(OrderedActionKind.TimedHold, default, default);

    /// <summary>
    /// What the control applies
    /// </summary>
    public OrderedActionKind Kind { get; }

    /// <summary>
    /// The action of <see cref="OrderedActionKind.Execution"/>
    /// </summary>
    public ExecutionAction Execution { get; }

    /// <summary>
    /// The controls of <see cref="OrderedActionKind.Pcm"/> and <see cref="OrderedActionKind.HardwareVolume"/>
    /// </summary>
    public PcmControls Pcm { get; }

    #endregion
}

/// <summary>
/// Outcome of a timed hold
/// </summary>
/// <param name="Sequence">Sequence of the hold</param>
/// <param name="Accepted">The renderer applied the hold</param>
/// <param name="AppliedAt">Time the hold was applied; null when it was not</param>
internal readonly record struct TimedHoldResult(CommandSeq Sequence, bool Accepted, MonotonicTime? AppliedAt);

/// <summary>
/// Ordered control for the renderer, tagged with its playback epoch and command sequence
/// </summary>
/// <param name="Playback">Playback epoch the control belongs to</param>
/// <param name="Sequence">Command sequence; it must be above the last admitted one and the cutoff</param>
/// <param name="Action">What to apply</param>
internal readonly record struct OrderedControl(PlaybackEpoch Playback, CommandSeq Sequence, OrderedAction Action);

/// <summary>
/// Playback epoch, endpoint epoch and output binding the renderer works with
/// </summary>
/// <param name="Playback">Current playback epoch</param>
/// <param name="Endpoint">Current endpoint epoch</param>
/// <param name="Binding">Bound output; null while no output is bound</param>
internal readonly record struct ControlContext(PlaybackEpoch Playback, EndpointEpoch Endpoint, OutputBinding? Binding);

/// <summary>
/// Request moving the renderer to the given playback and endpoint epochs; controls with a sequence up to the cutoff
/// become obsolete
/// </summary>
/// <param name="Id">Identity of the request, from the sequence shared by barriers and endpoint changes</param>
/// <param name="Playback">Playback epoch to move to</param>
/// <param name="Endpoint">Endpoint epoch to move to; a new one drops the binding</param>
/// <param name="Cutoff">Highest obsolete command sequence; null lies below every sequence, zero included</param>
internal readonly record struct InvalidationRequest(
    InvalidationSeq Id, PlaybackEpoch Playback, EndpointEpoch Endpoint, CommandSeq? Cutoff);

/// <summary>
/// Acknowledges a published invalidation request, exactly once. It covers the renderer's control state; workers and
/// hardware buffers drain independently.
/// </summary>
/// <param name="Request">The acknowledged request</param>
internal readonly record struct InvalidationAck(InvalidationRequest Request);

/// <summary>
/// How an invalidation request was taken
/// </summary>
internal enum InvalidationAdmission
{
    /// <summary>
    /// Sent to the renderer
    /// </summary>
    Published,
    /// <summary>
    /// Queued behind the request in flight, replacing any queued earlier
    /// </summary>
    Pending,
    /// <summary>
    /// Identical to the last request; nothing changed
    /// </summary>
    Duplicate,
}

/// <summary>
/// Why a control or an invalidation was refused
/// </summary>
internal enum ControlErrorKind
{
    /// <summary>
    /// A timed hold was applied without the current time
    /// </summary>
    ClockRequired,
    /// <summary>
    /// Admission is closed: no output is bound, or an invalidation is in flight or pending
    /// </summary>
    Closed,
    /// <summary>
    /// The control queue is full
    /// </summary>
    Full,
    /// <summary>
    /// The control belongs to another playback epoch
    /// </summary>
    PlaybackEpoch,
    /// <summary>
    /// The output binding does not fit: a pause or skip computed for another binding, or a bound output where none
    /// is allowed
    /// </summary>
    Binding,
    /// <summary>
    /// The sequence is not above the last admitted one or the cutoff
    /// </summary>
    StaleSequence,
    /// <summary>
    /// The invalidation request goes back in identity, epochs or cutoff
    /// </summary>
    Regression,
    /// <summary>
    /// The invalidation request reuses the last identity with different contents
    /// </summary>
    ConflictingRequest,
    /// <summary>
    /// The control owner belongs to another renderer
    /// </summary>
    WrongOwner,
    /// <summary>
    /// An invalidation is in flight or pending, or the renderer is not at a control boundary
    /// </summary>
    Barrier,
    /// <summary>
    /// An execution command was already admitted, or a batch is active
    /// </summary>
    PendingExecution,
    /// <summary>
    /// The renderer parts were already wrapped
    /// </summary>
    AlreadyWrapped,
    /// <summary>
    /// The call breaks the port's contract: out-of-range frames, mismatched storage or context, or an
    /// acknowledgement out of order
    /// </summary>
    Protocol,
    /// <summary>
    /// The renderer refused the operation
    /// </summary>
    Render,
}

/// <summary>
/// Why a control or an invalidation was refused, with the renderer's own reason for
/// <see cref="ControlErrorKind.Render"/>
/// </summary>
internal readonly record struct ControlError
{
    #region Constructor

    /// <summary>
    /// Holds the kind with the renderer's reason
    /// </summary>
    /// <param name="kind">Why the call was refused</param>
    /// <param name="render">The renderer's reason, default unless <see cref="ControlErrorKind.Render"/></param>
    private ControlError(ControlErrorKind kind, RenderError render)
    {
        this.Kind = kind;
        this.Render = render;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// An error without a reason of the renderer
    /// </summary>
    /// <param name="kind">Why the call was refused</param>
    /// <returns>The error</returns>
    public static ControlError Of(ControlErrorKind kind) => new ControlError(kind, default);

    /// <summary>
    /// The renderer refused the operation
    /// </summary>
    /// <param name="error">The renderer's reason</param>
    /// <returns>The error</returns>
    public static ControlError FromRender(RenderError error) => new ControlError(ControlErrorKind.Render, error);

    #endregion

    #region Properties

    /// <summary>
    /// Why the call was refused
    /// </summary>
    public ControlErrorKind Kind { get; }

    /// <summary>
    /// The renderer's reason, for <see cref="ControlErrorKind.Render"/>
    /// </summary>
    public RenderError Render { get; }

    #endregion
}

/// <summary>
/// Work done by one pump of the control queues
/// </summary>
/// <param name="Work">Records handled by this pump</param>
/// <param name="Pending">More records are waiting</param>
internal readonly record struct PumpProgress(RecordCount Work, bool Pending);

/// <summary>
/// Output format the front segment needs, with the context and cancellation stamp it was computed under
/// </summary>
/// <param name="Context">Renderer context the need was computed in</param>
/// <param name="Front">Segment at the front of the renderer's queue</param>
/// <param name="Cancellation">Cancellation stamp the need was computed under</param>
/// <param name="Required">Output format the front segment needs</param>
internal readonly record struct FormatNeed(
    ControlContext Context, FrontSegment Front, CancellationStamp Cancellation, CanonicalAudioFormat Required);

/// <summary>
/// Endpoint reconfiguration for a format need, with the invalidation that moves the renderer to the new endpoint
/// epoch
/// </summary>
/// <param name="Target">Invalidation moving the renderer to the new endpoint epoch</param>
/// <param name="Need">The format need the reconfiguration serves</param>
internal readonly record struct EndpointChange(InvalidationRequest Target, FormatNeed Need);

/// <summary>
/// Hardware volume to write for an ordered control, with the context it was computed in
/// </summary>
/// <param name="Sequence">Sequence of the <see cref="OrderedActionKind.HardwareVolume"/> control</param>
/// <param name="Context">Renderer context the request was computed in</param>
/// <param name="Left">Gain to write on the left channel</param>
/// <param name="Right">Gain to write on the right channel</param>
internal readonly record struct HardwareVolumeRequest(CommandSeq Sequence, ControlContext Context, FixedGain Left, FixedGain Right);

/// <summary>
/// Answer to a hardware volume request: the level the control holds, or why the write failed
/// </summary>
/// <param name="Request">The request answered</param>
/// <param name="Level">The level the control holds; null when no control was written or the write failed</param>
/// <param name="Error">The status of <see cref="LuxHPA.Output.Output.SetVolume"/> when the write failed; null on
/// success</param>
internal readonly record struct HardwareVolumeResult(
    HardwareVolumeRequest Request, LuxHPA.Output.HardwareLevel? Level, LuxHPA.Output.OutputStatus? Error)
{
    /// <summary>
    /// The volume did not reach the control: the write failed, or the device rejected it
    /// </summary>
    public bool Failed => this.Error is not null || this.Level is { Refused: true };
}

/// <summary>
/// Writes hardware volume on the native owner's thread, through <see cref="LuxHPA.Output.Output.SetVolume"/>
/// </summary>
internal interface IHardwareVolumePort
{
    /// <summary>
    /// Revokes requests the native owner has not started. A write already in progress completes, and its late
    /// result applies only to its own request.
    /// </summary>
    /// <param name="invalidation">The latest invalidation; requests sent under an earlier one are revoked</param>
    void Revoke(InvalidationSeq invalidation);

    /// <summary>
    /// Bounded and nonblocking. Repeating an identical request returns its result without writing again.
    /// </summary>
    /// <param name="request">The request to write</param>
    /// <returns>The result, or null while the answer is pending</returns>
    HardwareVolumeResult? Exchange(HardwareVolumeRequest request);
}

/// <summary>
/// A barrier that completed inside the player
/// </summary>
/// <param name="Target">Invalidation the barrier published</param>
internal readonly record struct BarrierCompleted(InvalidationRequest Target);
