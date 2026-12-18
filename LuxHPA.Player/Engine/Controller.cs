// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// What refused an output command or an output configuration change
/// </summary>
internal enum OutputErrorKind
{
    /// <summary>
    /// The control owner, or the receipt's origin, belongs to another pool or
    /// owner
    /// </summary>
    WrongPool,
    /// <summary>
    /// A barrier, power request, endpoint change or pending command blocks the request
    /// for now
    /// </summary>
    Busy,
    /// <summary>
    /// The command sequence or the endpoint epoch would overflow
    /// </summary>
    SequenceExhausted,
    /// <summary>
    /// The action is reserved to the controller (timed hold)
    /// </summary>
    GuardedAction,
    /// <summary>
    /// Building the controller failed
    /// </summary>
    Ingress,
    /// <summary>
    /// The control owner refused the request, or its playback epoch, sequence or
    /// binding does not match
    /// </summary>
    Control,
}

/// <summary>
/// Reason the controller refused an output command or an output configuration change,
/// with the nested reason of <see cref="OutputErrorKind.Ingress"/> and
/// <see cref="OutputErrorKind.Control"/>
/// </summary>
internal readonly record struct OutputError
{
    /// <summary>
    /// An error of <paramref name="kind"/> with its nested reasons
    /// </summary>
    private OutputError(OutputErrorKind kind, IngressError ingress, ControlError control)
    {
        this.Kind = kind;
        this.Ingress = ingress;
        this.Control = control;
    }

    /// <summary>
    /// An error without a nested reason
    /// </summary>
    public static OutputError Of(OutputErrorKind kind) => new OutputError(kind, default, default);

    /// <summary>
    /// Building the controller failed
    /// </summary>
    public static OutputError FromIngress(IngressError error) => new OutputError(OutputErrorKind.Ingress, error, default);

    /// <summary>
    /// The control owner refused the request
    /// </summary>
    public static OutputError FromControl(ControlError error) => new OutputError(OutputErrorKind.Control, default, error);

    /// <summary>
    /// The control owner refused the request for <paramref name="kind"/>
    /// </summary>
    public static OutputError FromControl(ControlErrorKind kind) => FromControl(ControlError.Of(kind));

    /// <summary>
    /// Why the request was refused
    /// </summary>
    public OutputErrorKind Kind { get; }

    /// <summary>
    /// The reason of <see cref="OutputErrorKind.Ingress"/>
    /// </summary>
    public IngressError Ingress { get; }

    /// <summary>
    /// The reason of <see cref="OutputErrorKind.Control"/>
    /// </summary>
    public ControlError Control { get; }
}

/// <summary>
/// What refused a barrier request or its progress
/// </summary>
internal enum BarrierErrorKind
{
    /// <summary>
    /// The control owner belongs to another pool
    /// </summary>
    WrongPool,
    /// <summary>
    /// A barrier, completion, power request or owner command is still in
    /// progress
    /// </summary>
    Busy,
    /// <summary>
    /// The next playback or endpoint epoch would overflow
    /// </summary>
    EpochExhausted,
    /// <summary>
    /// The control owner refused the operation, or its playback epoch does not
    /// match
    /// </summary>
    Control,
}

/// <summary>
/// Reason a barrier could not be requested, progressed or taken, with the control
/// owner's reason for <see cref="BarrierErrorKind.Control"/>
/// </summary>
/// <param name="Kind">What refused the barrier operation</param>
/// <param name="Control">The control owner's reason, for <see cref="BarrierErrorKind.Control"/></param>
internal readonly record struct BarrierError(BarrierErrorKind Kind, ControlError Control)
{
    /// <summary>
    /// An error without a reason of the control owner
    /// </summary>
    public static BarrierError Of(BarrierErrorKind kind) => new BarrierError(kind, default);

    /// <summary>
    /// The control owner refused the operation
    /// </summary>
    public static BarrierError FromControl(ControlError error) => new BarrierError(BarrierErrorKind.Control, error);

    /// <summary>
    /// The control owner refused the operation for <paramref name="kind"/>
    /// </summary>
    public static BarrierError FromControl(ControlErrorKind kind) => FromControl(ControlError.Of(kind));
}

/// <summary>
/// Result of <see cref="EngineController.ProgressBarrier"/>
/// </summary>
internal enum BarrierProgress
{
    /// <summary>
    /// No barrier is in progress, or its completion is already recorded
    /// </summary>
    Idle,
    /// <summary>
    /// The barrier is still waiting on acknowledgements or power
    /// </summary>
    Pending,
    /// <summary>
    /// The barrier completed in this call and is ready for
    /// <see cref="EngineController.TakeBarrierCompletion"/>
    /// </summary>
    Completed,
}

/// <summary>
/// The engine controller, sole owner of the admission ledger on the control thread. It
/// admits the raw segment of the middleware path, drives output power, barriers and endpoint
/// changes, and numbers the ordinary output commands it sends through the bounded control
/// channel to the renderer. Built on a fresh ledger, which it uses exclusively.
/// </summary>
internal sealed class EngineController
{
    #region Fields

    /// <summary>
    /// The ledger the controller owns
    /// </summary>
    private readonly AdmissionLedger _ledger;

    /// <summary>
    /// Numbering, pending command and last observation of the output commands
    /// </summary>
    private readonly OutputState _output;

    /// <summary>
    /// Playback epoch of new segments
    /// </summary>
    private PlaybackEpoch _playback;

    /// <summary>
    /// The raw segment admitted and not yet released
    /// </summary>
    private SegmentHandle? _rawFront;

    /// <summary>
    /// The barrier in progress
    /// </summary>
    private Barrier? _barrier;

    /// <summary>
    /// The completed barrier not yet taken
    /// </summary>
    private BarrierCompleted? _completion;

    /// <summary>
    /// The endpoint change in progress
    /// </summary>
    private EndpointChange? _endpointChange;

    /// <summary>
    /// Output power, once configured
    /// </summary>
    private PowerState? _power;

    /// <summary>
    /// Highest underrun count observed
    /// </summary>
    private ulong _underruns;

    /// <summary>
    /// The output is released: it closes as soon as it is held
    /// </summary>
    private bool _outputReleased;

    #endregion

    #region Constructor

    /// <summary>
    /// A controller over <paramref name="ledger"/> in <paramref name="playback"/>, numbering
    /// output commands from <paramref name="firstSequence"/>
    /// </summary>
    private EngineController(AdmissionLedger ledger, PlaybackEpoch playback, CommandSeq firstSequence)
    {
        this._ledger = ledger;
        this._playback = playback;
        this._output = new OutputState(firstSequence);
    }

    #endregion

    #region Public methods

    /// <summary>
    /// A controller with output control: ordinary commands are numbered from
    /// <paramref name="firstSequence"/>. Fails with <see cref="IngressError.LedgerUsed"/>, leaving
    /// the ledger untouched, if it ever admitted a ticket. The owner is only checked here, so
    /// binding and invalidation acknowledgements stay with the caller.
    /// </summary>
    public static OutputError? WithOutput(
        AdmissionLedger ledger, PlaybackEpoch playback, CommandSeq firstSequence, ControlOwner owner,
        out EngineController controller)
    {
        controller = null!;
        if (!owner.BelongsTo(ledger.Pool))
            return OutputError.Of(OutputErrorKind.WrongPool);
        if (owner.Context.Playback != playback)
            return OutputError.FromControl(ControlErrorKind.PlaybackEpoch);
        if (owner.AdmittedSequence.MaxOptional(owner.Cutoff) is { } floor && firstSequence.Value <= floor.Value)
            return OutputError.FromControl(ControlErrorKind.StaleSequence);
        if (!ledger.IsFresh)
            return OutputError.FromIngress(IngressError.LedgerUsed);
        controller = new EngineController(ledger, playback, firstSequence);
        return null;
    }

    /// <summary>
    /// Admits one raw segment of the middleware path. The caller is its only producer
    /// and keeps calling <see cref="PollRaw"/> until the segment is released before admitting
    /// another.
    /// </summary>
    public RawError? TryAdmitRaw(StreamSegmentDescriptor descriptor, WireLayout layout, out AdmissionTicket ticket)
    {
        ticket = null!;
        if (this._rawFront is not null || this.AdmissionClosed)
            return RawError.Of(RawErrorKind.Busy);
        AdmissionError? admission = descriptor.AsDsd is { } dsd
            ? this._ledger.TryAdmitDsd(dsd, out AdmissionTicket? admitted)
            : this._ledger.TryAdmit(descriptor.AsPcm!.Value, out admitted);
        if (admission is { } refused)
            return RawError.FromAdmission(refused);
        if (admitted.QualifyWire(layout) is { } unqualified)
        {
            admitted.Dispose();
            return RawError.FromQualification(unqualified);
        }
        this._rawFront = admitted.Handle;
        ticket = admitted;
        return null;
    }

    /// <summary>
    /// Cancels the raw segment admitted by <see cref="TryAdmitRaw"/>, if it is not released
    /// yet
    /// </summary>
    public void CancelRaw()
    {
        if (this._rawFront is { } handle)
            this._ledger.Cancel(handle);
    }

    /// <summary>
    /// One ledger poll for the raw path
    /// </summary>
    public void PollRaw()
    {
        LedgerPoll poll = this._ledger.PollOne();
        if (poll.Released == this._rawFront)
            this._rawFront = null;
    }

    /// <summary>
    /// True once the last output observation reports an execution action at or past
    /// <paramref name="sequence"/> as applied; setters do not count. False while no observation
    /// is held, as after a power change, a barrier or an endpoint change.
    /// </summary>
    public bool OutputApplied(CommandSeq sequence) =>
        this._output.Observation?.Execution.LastApplied is { } applied && applied.Value >= sequence.Value;

    /// <summary>
    /// Like <see cref="OutputApplied"/>, counting every ordered control, setters
    /// included
    /// </summary>
    public bool OutputOrderedApplied(CommandSeq sequence) =>
        this._output.Observation?.Execution.LastOrderedApplied is { } applied && applied.Value >= sequence.Value;

    /// <summary>
    /// Enables output power control with the state carried by the lifecycle token. Must
    /// run once, before any output command; fails with <see cref="PowerErrorKind.Phase"/>
    /// otherwise, with <see cref="PowerErrorKind.Clock"/> if <paramref name="now"/> precedes the
    /// token's stop time, and with <see cref="PowerErrorKind.WrongPool"/> or a
    /// <see cref="ControlErrorKind.Protocol"/> if the token or the owner belong to another pool
    /// or context.
    /// </summary>
    public PowerError? ConfigurePower(PowerInitialized token, MonotonicTime now, ControlOwner owner)
    {
        if (!owner.BelongsTo(this._ledger.Pool) || !token.Origin.Matches(owner))
            return PowerError.Of(PowerErrorKind.WrongPool);
        if (this._power is not null || this._barrier is not null || this._output.Pending is not null
            || this._output.LastExplicit is not null || owner.AdmittedSequence is not null)
            return PowerError.Of(PowerErrorKind.Phase);
        if (owner.Context != token.Context || owner.Context.Playback != this._playback || owner.InFlight is not null
            || owner.Pending is not null)
            return PowerError.FromControl(ControlError.Of(ControlErrorKind.Protocol));
        if (now < token.Config.StopTime)
            return PowerError.Of(PowerErrorKind.Clock);
        this._output.Observation = null;
        this._power = new PowerState(token.Config, token.Context.Binding is not null, now);
        return null;
    }

    /// <summary>
    /// Turns the output off: closes a stopped endpoint and withdraws the execution intent queued while off.
    /// <paramref name="requestId"/> is used only when a close starts. Refused while a barrier or another power change
    /// is in progress.
    /// </summary>
    public PowerError? DisableOutput(MonotonicTime now, InvalidationSeq requestId, ControlOwner owner)
    {
        if (this.CheckPower(now, owner) is { } error)
            return error;
        if (this.AdmissionClosed || this.PowerBusy)
            return PowerError.Of(PowerErrorKind.Busy);
        PowerState state = this._power!;
        if (state.State == InitialPower.Stopped && this.BeginPower(EndpointPowerAction.Close, requestId, owner) is { } begin)
            return begin;
        state.LastNow = now;
        state.WithdrawOff();
        return null;
    }

    /// <summary>
    /// Releases the output, or takes it back with false: while released, the output
    /// closes as soon as it is held, as after the idle time, and opens again as after an idle
    /// close, at the next control that plays
    /// </summary>
    public void ReleaseOutput(bool released) => this._outputReleased = released;

    /// <summary>
    /// Advances output power: services a pending request, or starts an open (output is
    /// wanted but no endpoint is acquired) or an idle close (held beyond the idle timeout, or at
    /// once while the output is released). <paramref name="dispatch"/> is
    /// <see cref="IngressDispatch.Accepted"/> when an open or close started
    /// </summary>
    public PowerError? ProgressPower(
        MonotonicTime now, InvalidationSeq requestId, ControlOwner owner, out IngressDispatch dispatch)
    {
        dispatch = IngressDispatch.Idle;
        if (this.CheckPower(now, owner) is { } error)
            return error;
        if (this.PowerBusy)
        {
            // An accepted request moves forward, also during a barrier; no open
            // or idle close of its own starts and no request id is used
            if (owner.PollAck(out _) is { } ack)
                return PowerError.FromControl(ack);
            if (owner.Progress() is { } progress)
                return PowerError.FromControl(progress);
            if (this.CheckPower(now, owner) is { } afterAck)
                return afterAck;
            if (owner.PollObservation() is { } polledObservation)
                this.AcquireHoldResults(polledObservation);
            if (this.CheckPower(now, owner) is { } afterObservation)
                return afterObservation;
            this._power!.LastNow = now;
            return null;
        }
        PowerState state = this._power!;
        if (this.AdmissionClosed)
        {
            state.LastNow = now;
            return null;
        }
        if (this.PollOutput(owner, out _) is { } polled)
            return polled.Kind == OutputErrorKind.Control
                ? PowerError.FromControl(polled.Control)
                : PowerError.Of(PowerErrorKind.Phase);
        if (this.CheckPower(now, owner) is { } afterPoll)
            return afterPoll;
        bool open = !state.Acquired && state.OffHold;
        bool held = this._output.Observation is { } observation
            ? observation.Execution.State.Kind == ExecutionStateKind.Held
                && observation.Execution.LastApplied.CompareOptional(this._output.LastExplicit) >= 0
            : this._output.LastExplicit is null;
        bool close = state.State == InitialPower.Stopped
            && held
            && !state.OffHold
            && this._output.Pending is null
            && (this._outputReleased
                || (state.Config.IdleTimeout != 0
                    && now.CheckedDurationSince(state.StopTime) is { } elapsed
                    && elapsed > state.Config.IdleTimeout));
        if (close && !open)
            Log.Write(LogComponent.Output, LogLevel.Info, $"disabling output");
        if ((open || close)
            && this.BeginPower(open ? EndpointPowerAction.OpenSelected : EndpointPowerAction.Close, requestId, owner) is { } begin)
            return begin;
        state.LastNow = now;
        dispatch = open || close ? IngressDispatch.Accepted : IngressDispatch.Idle;
        return null;
    }

    /// <summary>
    /// Sends the pending power request to the port, once; <see cref="IngressDispatch.Full"/>
    /// leaves it for the retry
    /// </summary>
    public IngressDispatch DispatchPower(IEndpointPowerPort port)
    {
        if (this._power?.Pending is not { } pending || pending.Dispatched)
            return IngressDispatch.Idle;
        if (!port.TrySend(pending.Request))
            return IngressDispatch.Full;
        this._power.Pending = pending with { Dispatched = true };
        return IngressDispatch.Accepted;
    }

    /// <summary>
    /// Completes the dispatched power request: an open leaves the output stopped with an
    /// endpoint acquired, a close leaves it off. A repeat of the last acknowledgement is
    /// <see cref="IngressDisposition.Duplicate"/>; one that does not match the dispatched request
    /// fails with <see cref="PowerErrorKind.Phase"/>.
    /// </summary>
    public PowerError? AcceptPowerAck(EndpointPowerAck ack, ControlOwner owner, out IngressDisposition disposition)
    {
        disposition = default;
        if (!owner.BelongsTo(this._ledger.Pool) || !ack.Origin.Matches(owner))
            return PowerError.Of(PowerErrorKind.WrongPool);
        if (this._power is not { } state)
            return PowerError.Of(PowerErrorKind.Disabled);
        if (owner.Context != ack.Context || owner.InFlight is not null || owner.Pending is not null
            || owner.Requested != ack.Request.Target)
            return PowerError.FromControl(ControlError.Of(ControlErrorKind.Protocol));
        if (state.LastAck == ack.Request)
        {
            disposition = IngressDisposition.Duplicate;
            return null;
        }
        if (state.Pending is not { } pending || !pending.Dispatched || pending.Request != ack.Request)
            return PowerError.Of(PowerErrorKind.Phase);
        bool opened = ack.Request.Action == EndpointPowerAction.OpenSelected;
        state.State = opened ? InitialPower.Stopped : InitialPower.Off;
        state.Acquired = opened;
        state.LastAck = ack.Request;
        state.Pending = null;
        disposition = IngressDisposition.Accepted;
        return null;
    }

    /// <summary>
    /// Resolves the dispatched open that this receipt reports as failed: power goes Off,
    /// with no binding, acknowledgement or retry
    /// </summary>
    public PowerError? AcceptOpenFailed(EndpointOpenFailed receipt, ControlOwner owner)
    {
        if (!owner.BelongsTo(this._ledger.Pool) || !receipt.Origin.Matches(owner))
            return PowerError.Of(PowerErrorKind.WrongPool);
        if (this._power is not { } state)
            return PowerError.Of(PowerErrorKind.Disabled);
        if (receipt.Request.Action != EndpointPowerAction.OpenSelected
            || owner.Context != receipt.Context
            || owner.Context.Binding is not null
            || owner.InFlight is not null
            || owner.Pending is not null
            || owner.Requested != receipt.Request.Target
            || state.Pending is not { } pending
            || !pending.Dispatched
            || pending.Request != receipt.Request)
            return PowerError.Of(PowerErrorKind.Phase);
        state.Pending = null;
        state.State = InitialPower.Off;
        state.Acquired = false;
        state.WithdrawOff();
        this._output.Withdraw();
        return null;
    }

    /// <summary>
    /// Queues a hold while the output is off, which opens it;
    /// <see cref="TakeOffHoldAdmission"/> later reports whether it was admitted or withdrawn.
    /// Null when the hold was accepted.
    /// </summary>
    public IngressError? QueueOffHoldTracked()
    {
        if (this.AdmissionClosed || this._output.Pending is not null)
            return IngressError.Busy;
        if (this._power is not { } state)
            return IngressError.Phase;
        if (state.OffHold || state.OffReceipt is not null)
            return IngressError.Busy;
        if (state.Acquired && state.State != InitialPower.Off && state.Pending is null)
            return IngressError.Phase;
        state.OffHold = true;
        return null;
    }

    /// <summary>
    /// Takes the outcome of the hold queued by <see cref="QueueOffHoldTracked"/>: admitted
    /// as a numbered command once the output opened, or withdrawn. Null until one of the two
    /// happens.
    /// </summary>
    public OffHoldAdmission? TakeOffHoldAdmission()
    {
        if (this._power?.OffReceipt is not { } receipt)
            return null;
        this._power.OffReceipt = null;
        return receipt;
    }

    /// <summary>
    /// Starts a barrier: publishes an invalidation to the next playback epoch. Everything is checked before the
    /// owner is invalidated, so a rejection leaves the controller as it was. Request ids share one sequence with
    /// endpoint invalidations.
    /// </summary>
    public BarrierError? RequestBarrier(InvalidationSeq request, ControlOwner owner, out InvalidationRequest target)
    {
        target = default;
        if (this._barrier is not null || this._completion is not null || this.PowerBusy)
            return BarrierError.Of(BarrierErrorKind.Busy);
        if (!owner.BelongsTo(this._ledger.Pool))
            return BarrierError.Of(BarrierErrorKind.WrongPool);
        if (owner.Context.Playback != this._playback || (owner.Requested is { } current && current.Playback != this._playback))
            return BarrierError.FromControl(ControlErrorKind.PlaybackEpoch);
        if (owner.Requested is { } last && request.Value <= last.Id.Value)
            return BarrierError.FromControl(ControlErrorKind.Regression);
        if (!this._playback.TryNext(out PlaybackEpoch next))
            return BarrierError.Of(BarrierErrorKind.EpochExhausted);
        EndpointEpoch endpoint = owner.Requested is { } requested ? requested.Endpoint : owner.Context.Endpoint;
        InvalidationRequest invalidation = new InvalidationRequest(request, next, endpoint, this._output.Cutoff(owner));
        if (owner.Invalidate(invalidation, out _) is { } error)
            return BarrierError.FromControl(error);
        this._endpointChange = null;
        this._output.Withdraw();
        this._power?.WithdrawOff();
        this._barrier = new Barrier(invalidation, false);
        target = invalidation;
        return null;
    }

    /// <summary>
    /// Checks whether the barrier is complete: invalidation acknowledged. Called by the reactor; ledger polling and
    /// executor pumping keep running on their own.
    /// </summary>
    public BarrierError? ProgressBarrier(ControlOwner owner, out BarrierProgress progress)
    {
        progress = BarrierProgress.Idle;
        if (!owner.BelongsTo(this._ledger.Pool))
            return BarrierError.Of(BarrierErrorKind.WrongPool);
        if (this._barrier is not { } active)
            return null;
        if (this.CheckBarrierPlayback(owner, active.Target) is { } playbackError)
            return playbackError;
        if (this._power is not null && owner.PollObservation() is { } observation)
            this.AcquireHoldResults(observation);
        if (active.Completed)
            return null;
        if (owner.PollAck(out _) is { } ackError)
            return BarrierError.FromControl(ackError);
        if (owner.Progress() is { } progressError)
            return BarrierError.FromControl(progressError);
        if (this.CheckBarrierPlayback(owner, active.Target) is { } afterAck)
            return afterAck;
        InvalidationRequest target = active.Target;
        bool acked = owner.Context.Playback == target.Playback
            && owner.InFlight is null
            && owner.Pending is null
            && owner.LastAck is { } ack
            && ack.Request.Id.Value >= target.Id.Value
            && ack.Request.Playback == target.Playback
            && ack.Request.Endpoint.Value >= target.Endpoint.Value
            && ack.Request.Cutoff.CompareOptional(target.Cutoff) >= 0;
        if (!acked)
        {
            progress = BarrierProgress.Pending;
            return null;
        }
        this._completion = new BarrierCompleted(target);
        this._barrier = active with { Completed = true };
        progress = BarrierProgress.Completed;
        return null;
    }

    /// <summary>
    /// Takes a completed barrier: admission reopens in the next playback epoch
    /// </summary>
    public BarrierError? TakeBarrierCompletion(ControlOwner owner, out BarrierCompleted? taken)
    {
        taken = null;
        if (!owner.BelongsTo(this._ledger.Pool))
            return BarrierError.Of(BarrierErrorKind.WrongPool);
        if (this._completion is not { } completed)
            return null;
        if (this.CheckBarrierPlayback(owner, completed.Target) is { } error)
            return error;
        if (owner.Context.Playback != completed.Target.Playback)
            return BarrierError.FromControl(ControlErrorKind.PlaybackEpoch);
        if (owner.InFlight is not null || owner.Pending is not null)
            return BarrierError.Of(BarrierErrorKind.Busy);
        // Every check ran above, before the completion is consumed and admission reopens
        this._completion = null;
        this._playback = completed.Target.Playback;
        this._barrier = null;
        taken = completed;
        return null;
    }

    /// <summary>
    /// Publishes an invalidation that moves the endpoint to the format of the front
    /// segment. The caller invokes it once the old format has completed or gone quiescent and the
    /// accepted ordinary controls have drained; nothing is cancelled.
    /// </summary>
    public OutputError? RequestEndpointChange(
        FormatNeed need, InvalidationSeq request, ControlOwner owner, out EndpointChange change)
    {
        change = default;
        if (this.CheckOutputOwner(owner) is { } error)
            return error;
        if (this.PowerBusy
            || this._endpointChange is not null
            || this._output.Pending is not null
            || need.Context != owner.Context
            || !owner.AdmissionOpen
            || this._rawFront is not { } front
            || front.Descriptor != need.Front.Descriptor)
            return OutputError.Of(OutputErrorKind.Busy);
        // The checks above do not prove the front is current. The output coordinator rechecks the parked
        // front just before this call, and the cancellation stamp is checked here.
        if (this._ledger.Pool.CancellationStamp() != need.Cancellation)
            return OutputError.Of(OutputErrorKind.Busy);
        if (!owner.Context.Endpoint.TryNext(out EndpointEpoch endpoint))
            return OutputError.Of(OutputErrorKind.SequenceExhausted);
        InvalidationRequest target = new InvalidationRequest(request, this._playback, endpoint, owner.Cutoff.MaxOptional(owner.AdmittedSequence));
        if (owner.Invalidate(target, out _) is { } refused)
            return OutputError.FromControl(refused);
        change = new EndpointChange(target, need);
        this._endpointChange = change;
        return null;
    }

    /// <summary>
    /// True while <paramref name="change"/> is the endpoint change in progress and no
    /// barrier has closed admission
    /// </summary>
    public bool EndpointChangeCurrent(EndpointChange change) => this._endpointChange == change && !this.AdmissionClosed;

    /// <summary>
    /// Completes an endpoint change once the endpoint acknowledged it with the new
    /// binding; the old observation is dropped
    /// </summary>
    public OutputError? AcceptEndpointChange(EndpointChangeAck receipt, ControlOwner owner)
    {
        if (this.CheckOutputOwner(owner) is { } error)
            return error;
        EndpointChange change = receipt.Change;
        if (!receipt.Origin.Matches(owner) || receipt.Context != owner.Context)
            return OutputError.Of(OutputErrorKind.WrongPool);
        if (!this.EndpointChangeCurrent(change)
            || owner.Requested != change.Target
            || owner.InFlight is not null
            || owner.Pending is not null
            || owner.Context.Binding is not { } binding
            || binding.Endpoint != change.Target.Endpoint)
            return OutputError.Of(OutputErrorKind.Busy);
        this._endpointChange = null;
        this._output.Observation = null;
        return null;
    }

    /// <summary>
    /// Starts closing the endpoint under invalidation <paramref name="id"/>; refused
    /// during a barrier or another power change
    /// </summary>
    public PowerError? RetireClosedEndpoint(InvalidationSeq id, ControlOwner owner)
    {
        if (this.AdmissionClosed || this.PowerBusy)
            return PowerError.Of(PowerErrorKind.Busy);
        return this.BeginPower(EndpointPowerAction.Close, id, owner);
    }

    /// <summary>
    /// Queues one ordinary output command in the single local slot and returns its
    /// sequence. If the channel is full the command keeps its sequence for the retry. A barrier,
    /// a power request or a failed open withdraws the command not yet sent, setters included: the
    /// caller queues its gains again before the next start. Under power control a Hold is sent
    /// as a timed hold.
    /// </summary>
    public OutputError? QueueOutput(ControlOwner owner, OrderedAction action, out CommandSeq sequence)
    {
        sequence = default;
        if (this.CheckOutputOwner(owner) is { } error)
            return error;
        if (this.PowerBusy || (this._power is { } offPower && (offPower.State == InitialPower.Off || offPower.OffHold)))
            return OutputError.Of(OutputErrorKind.Busy);
        if (action.Kind == OrderedActionKind.TimedHold)
            return OutputError.Of(OutputErrorKind.GuardedAction);
        if (this._output.Pending is not null)
            return OutputError.Of(OutputErrorKind.Busy);
        if (this._output.Sequence(owner.AdmittedSequence.MaxOptional(owner.Cutoff), out sequence) is { } exhausted)
            return exhausted;
        if (action.Kind == OrderedActionKind.Execution)
            this._output.LastExplicit = sequence;
        this._output.Pending = new OrderedControl(
            this._playback, sequence,
            this._power is not null && action == OrderedAction.FromExecution(ExecutionAction.Hold) ? OrderedAction.TimedHold : action);
        return null;
    }

    /// <summary>
    /// Polls at most one observation from the output channel. One taken in an older
    /// context, or older than the last one kept, is dropped.
    /// </summary>
    public OutputError? PollOutput(ControlOwner owner, out OutputObservation? kept)
    {
        kept = null;
        if (this.CheckOutputOwner(owner) is { } error)
            return error;
        if (owner.PollObservation() is not { } observation)
            return null;
        this.AcquireHoldResults(observation);
        if (observation.Context != owner.Context
            || (this._output.Observation is { } old && observation.Capture.Value <= old.Capture.Value))
            return null;
        this._output.Observation = observation;
        kept = observation;
        return null;
    }

    /// <summary>
    /// One poll of the output and at most one command sent. Between calls the owner stays
    /// free for <see cref="Parked"/> binding and invalidation servicing.
    /// </summary>
    public OutputError? ProgressOutput(ControlOwner owner, out IngressDispatch dispatch)
    {
        dispatch = IngressDispatch.Idle;
        if (this.CheckOutputOwner(owner) is { } error)
            return error;
        if (this._endpointChange is not null)
        {
            // Wait for the endpoint change's own invalidation ACK; the endpoint opens the new
            // binding only after the owner has received it
            if (owner.PollAck(out _) is { } ack)
                return OutputError.FromControl(ack);
            return owner.Progress() is { } progress ? OutputError.FromControl(progress) : null;
        }
        if (this.PowerBusy || (this._power is { } heldPower && (heldPower.State == InitialPower.Off || !heldPower.Acquired)))
            return null;
        if (this._output.Pending is null && this._power is { } offPower && offPower.OffHold)
        {
            if (owner.Context.Binding is null)
                return OutputError.FromControl(ControlErrorKind.Binding);
            // The hold gets its sequence here, once, after the open is acknowledged; a full
            // channel below keeps the numbered command for the retry
            if (this._output.Sequence(owner.AdmittedSequence.MaxOptional(owner.Cutoff), out CommandSeq numbered) is { } exhausted)
                return exhausted;
            this._output.LastExplicit = numbered;
            this._output.Pending = new OrderedControl(this._playback, numbered, OrderedAction.TimedHold);
            this._power.OffHold = false;
            this._power.OffReceipt = new OffHoldAdmission(numbered);
        }
        if (this.PollOutput(owner, out _) is { } polled)
            return polled;
        CommandSeq? floor = owner.AdmittedSequence.MaxOptional(owner.Cutoff);
        if (this._output.Pending is { } stale && floor is { } low && stale.Sequence.Value <= low.Value)
        {
            // A command at or below the owner's floor is withdrawn and reported, and numbering
            // resumes above the floor
            this._output.Pending = null;
            if (this._output.NextSequence is { } next && next.Value <= low.Value)
                this._output.NextSequence = low.TryNext(out CommandSeq after) ? after : null;
            dispatch = IngressDispatch.Withdrawn;
            return null;
        }
        if (this._output.Pending is not { } command)
            return null;
        if (owner.TrySend(command) is not { } refused)
        {
            this._output.Pending = null;
            dispatch = IngressDispatch.Accepted;
            return null;
        }
        if (refused.Kind == ControlErrorKind.Full || refused.Kind == ControlErrorKind.Closed)
        {
            dispatch = IngressDispatch.Full;
            return null;
        }
        this._output.Pending = null;
        return OutputError.FromControl(refused);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Fails unless <paramref name="owner"/> reads this pool, power is configured,
    /// <paramref name="now"/> does not go back and the owner's playback epochs fit the
    /// controller's or its barrier's target
    /// </summary>
    private PowerError? CheckPower(MonotonicTime now, ControlOwner owner)
    {
        if (!owner.BelongsTo(this._ledger.Pool))
            return PowerError.Of(PowerErrorKind.WrongPool);
        if (this._power is null)
            return PowerError.Of(PowerErrorKind.Disabled);
        // A hold applied by the output moves the stop time to the output thread's clock, which
        // can be later than a `now` the caller read before polling that observation: only the
        // caller's own times must not go back
        if (now < this._power.LastNow)
            return PowerError.Of(PowerErrorKind.Clock);
        PlaybackEpoch expected = this._barrier is { } active ? active.Target.Playback : this._playback;
        if ((owner.Requested is { } requested && requested.Playback != expected)
            || (owner.Context.Playback != expected && owner.Context.Playback != this._playback))
            return PowerError.FromControl(ControlError.Of(ControlErrorKind.PlaybackEpoch));
        return null;
    }

    /// <summary>
    /// Requests the invalidation to the next endpoint epoch under <paramref name="requestId"/>
    /// and installs the open or close that waits for it as the pending power request, withdrawing the output
    /// command not yet sent and, for a close, the hold queued while off
    /// </summary>
    private PowerError? BeginPower(EndpointPowerAction action, InvalidationSeq requestId, ControlOwner owner)
    {
        if (this.PowerBusy)
            return PowerError.Of(PowerErrorKind.Busy);
        if (owner.Requested is { } requested && requestId.Value <= requested.Id.Value)
            return PowerError.FromControl(ControlError.Of(ControlErrorKind.Regression));
        EndpointEpoch current = owner.Requested is { } last ? last.Endpoint : owner.Context.Endpoint;
        if (!current.TryNext(out EndpointEpoch endpoint))
            return PowerError.Of(PowerErrorKind.EpochExhausted);
        InvalidationRequest target = new InvalidationRequest(requestId, this._playback, endpoint, this._output.Cutoff(owner));
        if (owner.Invalidate(target, out _) is { } error)
            return PowerError.FromControl(error);
        this._endpointChange = null;
        PowerState state = this._power ?? throw new InvalidOperationException("configured power");
        state.Pending = new PowerPending(new EndpointPowerRequest(target, action), false);
        this._output.Withdraw();
        if (action == EndpointPowerAction.Close)
            state.WithdrawOff();
        return null;
    }

    /// <summary>
    /// Fails unless the owner's requested and confirmed playback epochs fit the barrier
    /// targeting <paramref name="target"/>
    /// </summary>
    private BarrierError? CheckBarrierPlayback(ControlOwner owner, InvalidationRequest target)
    {
        // The old confirmed epoch is accepted only until the target's ACK arrives. The requested
        // playback epoch must equal the target's; later endpoint-only requests may exceed the
        // target in the other fields.
        PlaybackEpoch confirmed = owner.Context.Playback;
        bool awaitingTarget = confirmed == this._playback && (owner.LastAck is not { } ack || ack.Request.Id.Value < target.Id.Value);
        if (owner.Requested is not { } requested || requested.Playback != target.Playback
            || (confirmed != target.Playback && !awaitingTarget))
            return BarrierError.FromControl(ControlErrorKind.PlaybackEpoch);
        return null;
    }

    /// <summary>
    /// Fails unless <paramref name="owner"/> reads this pool, admission is open and the
    /// owner is in the controller's playback epoch
    /// </summary>
    private OutputError? CheckOutputOwner(ControlOwner owner)
    {
        if (!owner.BelongsTo(this._ledger.Pool))
            return OutputError.Of(OutputErrorKind.WrongPool);
        if (this.AdmissionClosed)
            return OutputError.Of(OutputErrorKind.Busy);
        if (owner.Context.Playback != this._playback)
            return OutputError.FromControl(ControlErrorKind.PlaybackEpoch);
        return null;
    }

    /// <summary>
    /// Collects the underruns and the last accepted timed hold of
    /// <paramref name="observation"/>. They stay valid across endpoint changes and
    /// barriers, so they are collected even when the context is stale; they only record
    /// what happened and authorize nothing.
    /// </summary>
    private void AcquireHoldResults(OutputObservation observation)
    {
        this._underruns = Math.Max(this._underruns, observation.Underruns);
        if (this._power is { } state
            && observation.LastTimedHold is { } result
            && result.Accepted
            && result.AppliedAt is { } at
            && (state.LastHold is not { } last || result.Sequence.Value > last.Value))
        {
            state.LastHold = result.Sequence;
            if (at > state.StopTime)
                state.StopTime = at;
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// Playback epoch that new segments must carry; it advances when a barrier
    /// completion is taken
    /// </summary>
    public PlaybackEpoch PlaybackEpoch => this._playback;

    /// <summary>
    /// The raw segment admitted last has been released, or none was admitted
    /// </summary>
    public bool RawReleased => this._rawFront is null;

    /// <summary>
    /// Execution state of the last output observation; null while no observation is
    /// held
    /// </summary>
    public ExecutionSnapshot? OutputExecution => this._output.Observation?.Execution;

    /// <summary>
    /// Gaps in the content the output played, as last observed
    /// </summary>
    public ulong OutputUnderruns => this._underruns;

    /// <summary>
    /// An open or close of the output is in flight
    /// </summary>
    public bool PowerBusy => this._power?.Pending is not null;

    /// <summary>
    /// A barrier closes admission
    /// </summary>
    private bool AdmissionClosed => this._barrier is not null;

    /// <summary>
    /// True while no endpoint is open, including logical STOPPED at a declared-rate
    /// startup before any open. It gates deferred setters and execution commands; it says nothing
    /// about the device clock.
    /// </summary>
    public bool OutputRequiresOpen => this._power is { } state && (!state.Acquired || state.State == InitialPower.Off);

    #endregion

    #region Nested types

    /// <summary>
    /// A barrier in progress and the invalidation it published
    /// </summary>
    /// <param name="Target">The invalidation the barrier published</param>
    /// <param name="Completed">The completion was recorded</param>
    private readonly record struct Barrier(InvalidationRequest Target, bool Completed);

    /// <summary>
    /// A power request and whether it was handed to the power port yet
    /// </summary>
    /// <param name="Request">The open or close request</param>
    /// <param name="Dispatched">The power port took it</param>
    private readonly record struct PowerPending(EndpointPowerRequest Request, bool Dispatched);

    /// <summary>
    /// Output power: logical state, whether an endpoint is acquired, the pending
    /// request, and the execution intent kept while the output is off
    /// </summary>
    private sealed class PowerState
    {
        #region Fields

        /// <summary>
        /// The configuration power was enabled with
        /// </summary>
        public readonly PowerConfig Config;

        /// <summary>
        /// Logical power state
        /// </summary>
        public InitialPower State;

        /// <summary>
        /// An endpoint is open
        /// </summary>
        public bool Acquired;

        /// <summary>
        /// When the output last stopped playing, the start of the idle time
        /// </summary>
        public MonotonicTime StopTime;

        /// <summary>
        /// Latest time a power call was given
        /// </summary>
        public MonotonicTime LastNow;

        /// <summary>
        /// The open or close in progress
        /// </summary>
        public PowerPending? Pending;
        /// <summary>
        /// The power request acknowledged last
        /// </summary>
        public EndpointPowerRequest? LastAck;

        /// <summary>
        /// A hold was queued while off and waits for the open
        /// </summary>
        public bool OffHold;

        /// <summary>
        /// Outcome of the hold queued while off, not yet taken
        /// </summary>
        public OffHoldAdmission? OffReceipt;

        /// <summary>
        /// Sequence of the last accepted timed hold collected
        /// </summary>
        public CommandSeq? LastHold;

        #endregion

        #region Constructor

        /// <summary>
        /// The power of <paramref name="config"/> at <paramref name="now"/>, with an endpoint
        /// <paramref name="acquired"/> or not
        /// </summary>
        public PowerState(PowerConfig config, bool acquired, MonotonicTime now)
        {
            this.Config = config;
            this.State = config.Initial;
            this.Acquired = acquired;
            this.StopTime = config.StopTime;
            this.LastNow = now;
        }

        #endregion

        #region Public methods

        /// <summary>
        /// Withdraws the hold queued while off, recording its outcome as withdrawn
        /// </summary>
        public void WithdrawOff()
        {
            if (this.OffHold)
            {
                this.OffHold = false;
                this.OffReceipt = new OffHoldAdmission(null);
            }
        }

        #endregion
    }

    /// <summary>
    /// Output control state: command numbering, the one pending command and the last
    /// observation
    /// </summary>
    private sealed class OutputState
    {
        #region Fields

        /// <summary>
        /// Sequence the next command gets; null once exhausted
        /// </summary>
        public CommandSeq? NextSequence;

        /// <summary>
        /// The one command numbered and not yet sent
        /// </summary>
        public OrderedControl? Pending;

        /// <summary>
        /// Sequence of the last execution command queued
        /// </summary>
        public CommandSeq? LastExplicit;

        /// <summary>
        /// The last observation kept
        /// </summary>
        public OutputObservation? Observation;

        #endregion

        #region Constructor

        /// <summary>
        /// The state of an output whose commands start at <paramref name="firstSequence"/>
        /// </summary>
        public OutputState(CommandSeq firstSequence)
        {
            this.NextSequence = firstSequence;
        }

        #endregion

        #region Public methods

        /// <summary>
        /// The cutoff of a new invalidation: past every command the owner admitted or
        /// cut, and past the one still pending here
        /// </summary>
        public CommandSeq? Cutoff(ControlOwner owner) =>
            owner.Cutoff.MaxOptional(owner.AdmittedSequence).MaxOptional(this.Pending?.Sequence);

        /// <summary>
        /// Drops the queued command and what was observed of the commands
        /// </summary>
        public void Withdraw()
        {
            this.Pending = null;
            this.Observation = null;
            this.LastExplicit = null;
        }

        /// <summary>
        /// Numbers the next command above <paramref name="floor"/>; fails when sequences are
        /// exhausted
        /// </summary>
        public OutputError? Sequence(CommandSeq? floor, out CommandSeq sequence)
        {
            sequence = default;
            if (this.NextSequence is not { } next)
                return OutputError.Of(OutputErrorKind.SequenceExhausted);
            sequence = next;
            if (floor is { } low && sequence.Value <= low.Value && !low.TryNext(out sequence))
                return OutputError.Of(OutputErrorKind.SequenceExhausted);
            // Advance the allocator only after every fallible check, so a rejected request
            // leaves it and the pending command unchanged
            this.NextSequence = sequence.TryNext(out CommandSeq after) ? after : null;
            return null;
        }

        #endregion
    }

    #endregion
}
