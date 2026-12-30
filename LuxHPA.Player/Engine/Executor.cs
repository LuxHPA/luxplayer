// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// Audio-side end of the control queues, wrapped around the renderer. A wrapped renderer
/// moves between <see cref="Parked"/> (on the control side) and <see cref="Running"/> (lent to the
/// output's feed thread). These are software states: stopping the native device is the output
/// backend's job.
/// </summary>
internal sealed class Executor
{
    #region Fields

    /// <summary>
    /// The control queues the executor consumes and answers on
    /// </summary>
    private readonly ControlParts _parts;

    /// <summary>
    /// Ordinary command taken from the queue and not yet applied or discarded
    /// </summary>
    private OrderedControl? _ordinary;

    /// <summary>
    /// Invalidation taken from the queue and not yet acknowledged
    /// </summary>
    private Invalidating? _invalidation;

    #endregion

    #region Constructor

    /// <summary>
    /// The executor of <paramref name="parts"/> around <paramref name="renderer"/>
    /// </summary>
    internal Executor(ControlParts parts, Renderer renderer)
    {
        this._parts = parts;
        this.Renderer = renderer;
    }

    #endregion

    #region Internal methods

    /// <summary>
    /// Captures an observation and tries once to publish it, whatever the state of audio
    /// or the command queue. When the one-slot queue is full the capture stays unpublished:
    /// observations are best-effort snapshots. Null once capture numbers are exhausted.
    /// </summary>
    internal OutputObservation? Observe()
    {
        if (this.Renderer.CaptureObservation() is not { } observation)
            return null;
        this._parts.Observations.TryPush(observation);
        return observation;
    }

    /// <summary>
    /// Captures and publishes an observation when the one-slot queue has room: a capture that could not be
    /// published is not taken
    /// </summary>
    internal void Publish()
    {
        if (!this._parts.Observations.IsFull)
            this.Observe();
    }

    /// <summary>
    /// Runs up to the work-per-pump budget: invalidations are applied and acknowledged
    /// first, then ordinary commands are applied in order, or discarded when the cutoff covers
    /// them. A hardware volume command waits for <paramref name="volume"/> to answer, and stops
    /// the pump without a port. Records <paramref name="now"/> as the control time first, when
    /// given. Publishes an observation at the end.
    /// </summary>
    internal ControlError? PumpEffects(MonotonicTime? now, IHardwareVolumePort? volume, out PumpProgress progress)
    {
        progress = default;
        if (now is { } time && this.Renderer.RecordControlTime(time) is { } timeError)
            return timeError;
        ulong work = 0UL;
        while (work < this._parts.Work)
        {
            // An invalidation request goes ahead of the ordinary commands taken from now on;
            // commits and earlier turns stay as they are
            if (this._invalidation is null && this._parts.Requests.TryPop(out InvalidationRequest taken))
            {
                this._invalidation = new Invalidating(taken, false);
                work++;
                continue;
            }
            if (this._invalidation is { } acquired && !acquired.Applied)
            {
                volume?.Revoke(acquired.Request.Id);
                if (this.Renderer.ApplyInvalidation(acquired.Request) is { } error)
                    return error;
                this._invalidation = acquired with { Applied = true };
                work++;
            }
            else if (this._invalidation is { } applied && applied.Applied)
            {
                if (!this._parts.Acks.TryPush(new InvalidationAck(applied.Request)))
                    return ControlError.Of(ControlErrorKind.Protocol);
                this._invalidation = null;
                work++;
            }
            else if (this._ordinary is { } command)
            {
                if (!this.Renderer.ControlCovered(command.Sequence))
                {
                    if (!this.Renderer.ControlBoundary)
                        break;
                    if (command.Action.Kind == OrderedActionKind.HardwareVolume)
                    {
                        // The native owner writes the volume; its answer is recorded once it
                        // comes. A failed write is a volume problem only: the native owner logged
                        // it, and playback goes on with no level read back.
                        if (volume is null)
                            break;
                        HardwareVolumeRequest request = new HardwareVolumeRequest(
                            command.Sequence, this.Renderer.ControlContext(), command.Action.Pcm.UserLeft,
                            command.Action.Pcm.UserRight);
                        if (volume.Exchange(request) is not { } answer)
                            break;
                        if (answer.Request != request)
                            return ControlError.Of(ControlErrorKind.Protocol);
                        this.Renderer.RecordHardwareLevel(answer.Error is null ? answer.Level : null);
                    }
                    if (this.Renderer.ApplyOrderedAt(command, now) is { } error)
                        return error;
                }
                // Applying or discarding costs one credit
                this._ordinary = null;
                work++;
            }
            else if (this._parts.Normal.TryPop(out OrderedControl next))
            {
                this._ordinary = next;
                work++;
            }
            else
            {
                break;
            }
        }
        progress = new PumpProgress(new RecordCount(work), this.HasWork);
        this.Publish();
        return null;
    }

    /// <summary>
    /// Fails unless <paramref name="owner"/> is this executor's owner, no invalidation is
    /// in progress on either side, and both agree on the context
    /// </summary>
    internal ControlError? CheckOwner(ControlOwner owner)
    {
        if (!ReferenceEquals(this._parts, owner.Identity))
            return ControlError.Of(ControlErrorKind.WrongOwner);
        if (owner.InFlight is not null || owner.Pending is not null || this._invalidation is not null
            || this._parts.Requests.Count > 0)
            return ControlError.Of(ControlErrorKind.Barrier);
        if (this.Renderer.ControlContext() != owner.Context)
            return ControlError.Of(ControlErrorKind.Protocol);
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The wrapped renderer
    /// </summary>
    internal Renderer Renderer { get; }

    /// <summary>
    /// The executor and pool that issue this executor's receipts
    /// </summary>
    internal ReceiptOrigin Origin => new ReceiptOrigin(this._parts, this.Renderer.PoolIdentity);

    /// <summary>
    /// An invalidation or ordinary command is queued or partly applied
    /// </summary>
    internal bool HasWork =>
        this._invalidation is not null || this._parts.Requests.Count > 0 || this._ordinary is not null || this._parts.Normal.Count > 0;

    /// <summary>
    /// Whether a pump must run before the next prepare. A hardware volume at the head is
    /// written by the native owner while audio plays on, so it and the commands behind it wait
    /// for the next pump without holding audio back.
    /// </summary>
    internal bool NeedsPump =>
        this._invalidation is not null
        || this._parts.Requests.Count > 0
        || (this.Renderer.ControlBoundary
            && (this._ordinary is not { } ordinary || ordinary.Action.Kind != OrderedActionKind.HardwareVolume)
            && (this._ordinary is not null || this._parts.Normal.Count > 0));

    #endregion

    #region Nested types

    /// <summary>
    /// An invalidation taken from the queue, then applied, then acknowledged
    /// </summary>
    /// <param name="Request">The invalidation request</param>
    /// <param name="Applied">The renderer applied it and the acknowledgement is due</param>
    private readonly record struct Invalidating(InvalidationRequest Request, bool Applied);

    #endregion
}

/// <summary>
/// Renderer held on the control side, between feed turns. Holding it is exclusive
/// software ownership; making sure native accesses have stopped is the backend's job. A
/// <see cref="Parked"/> that was started is spent: only the returned <see cref="Running"/> is
/// used afterwards. Disposing it disposes the renderer.
/// </summary>
internal readonly struct Parked(Executor executor) : IDisposable
{
    #region Public methods

    /// <summary>
    /// Binds the reconfigured endpoint of an endpoint change and returns the receipt for
    /// <see cref="EngineController.AcceptEndpointChange"/>. The change's invalidation must be
    /// acknowledged and the endpoint still unbound.
    /// </summary>
    public ControlError? BindReconfigured(
        ControlOwner owner, EndpointChange change, OutputBinding binding, out EndpointChangeAck ack)
    {
        ack = default;
        if (executor.CheckOwner(owner) is { } error)
            return error;
        if (owner.Requested != change.Target
            || owner.Context.Playback != change.Target.Playback
            || owner.Context.Endpoint != change.Target.Endpoint
            || owner.Context.Binding is not null)
            return ControlError.Of(ControlErrorKind.Protocol);
        if (this.Bind(owner, binding) is { } bind)
            return bind;
        ack = new EndpointChangeAck(executor.Origin, owner.Context, change);
        return null;
    }

    /// <summary>
    /// Runs up to the work-per-pump budget at <paramref name="now"/>: invalidations are
    /// applied and acknowledged first, then ordinary commands are applied in order, or discarded
    /// when the cutoff covers them. A hardware volume command waits for
    /// <paramref name="volume"/> to answer, and the commands behind it wait with it. Publishes an
    /// observation at the end.
    /// </summary>
    public ControlError? PumpWithVolume(MonotonicTime now, IHardwareVolumePort volume) =>
        executor.PumpEffects(now, volume, out _);

    /// <summary>
    /// Puts the renderer in the held state at the configuration's stop time and returns
    /// the receipt for <see cref="EngineController.ConfigurePower"/>. Fails once an ordinary
    /// command was admitted, and for an initial <see cref="InitialPower.Off"/> state while the
    /// endpoint is bound.
    /// </summary>
    public ControlError? InitializePower(ControlOwner owner, PowerConfig config, out PowerInitialized token)
    {
        token = default;
        if (executor.CheckOwner(owner) is { } error)
            return error;
        if (owner.AdmittedSequence is not null)
            return ControlError.Of(ControlErrorKind.PendingExecution);
        // STOPPED is the logical power state; no native open has to have happened. With a rate
        // declared at startup the renderer may stay held and unbound until the server first
        // asks to play.
        if (config.Initial == InitialPower.Off && owner.Context.Binding is not null)
            return ControlError.Of(ControlErrorKind.Binding);
        if (executor.Renderer.InitializePowerHeld(config.StopTime) is { } held)
            return held;
        // The observation queue holds one entry: drop a capture taken before initialization
        // (Running) and publish the Held state now in force
        owner.PollObservation();
        executor.Observe();
        token = new PowerInitialized(executor.Origin, owner.Context, config);
        return null;
    }

    /// <summary>
    /// Holds the renderer after the endpoint closed and returns the receipt for
    /// <see cref="EngineController.AcceptPowerAck"/>. The close's invalidation must be
    /// acknowledged, which leaves the endpoint unbound.
    /// </summary>
    public ControlError? AcknowledgeClose(ControlOwner owner, EndpointPowerRequest request, out EndpointPowerAck ack)
    {
        ack = default;
        if (this.CheckPowerRequest(owner, request) is { } error)
            return error;
        if (request.Action != EndpointPowerAction.Close || owner.Context.Binding is not null)
            return ControlError.Of(ControlErrorKind.Binding);
        executor.Renderer.PowerCloseHeld();
        // Close changed the execution state but not the acknowledged context. The observation
        // below copies the persistent command results into the new capture.
        owner.PollObservation();
        executor.Observe();
        ack = new EndpointPowerAck(executor.Origin, owner.Context, request);
        return null;
    }

    /// <summary>
    /// Binds the endpoint opened for an <see cref="EndpointPowerAction.OpenSelected"/>
    /// request and returns the receipt for <see cref="EngineController.AcceptPowerAck"/>. The
    /// request's invalidation must be acknowledged.
    /// </summary>
    public ControlError? BindSelected(
        ControlOwner owner, EndpointPowerRequest request, OutputBinding binding, out EndpointPowerAck ack)
    {
        ack = default;
        if (this.CheckPowerRequest(owner, request) is { } error)
            return error;
        if (request.Action != EndpointPowerAction.OpenSelected)
            return ControlError.Of(ControlErrorKind.Protocol);
        if (this.Bind(owner, binding) is { } bind)
            return bind;
        ack = new EndpointPowerAck(executor.Origin, owner.Context, request);
        return null;
    }

    /// <summary>
    /// Records that opening the selected endpoint failed. Call it after the native cleanup
    /// of the failed open; binding another endpoint instead would fake a success.
    /// </summary>
    public ControlError? RejectSelected(ControlOwner owner, EndpointPowerRequest request, out EndpointOpenFailed receipt)
    {
        receipt = default;
        if (this.CheckPowerRequest(owner, request) is { } error)
            return error;
        if (request.Action != EndpointPowerAction.OpenSelected
            || owner.Context.Binding is not null
            || owner.InFlight is not null
            || owner.Pending is not null)
            return ControlError.Of(ControlErrorKind.Protocol);
        receipt = new EndpointOpenFailed(executor.Origin, owner.Context, request);
        return null;
    }

    /// <summary>
    /// Lends the renderer to the feed thread. Needs a bound endpoint and no invalidation
    /// in progress; on rejection this <see cref="Parked"/> stays valid.
    /// </summary>
    public ControlError? Start(ControlOwner owner, out Running running)
    {
        running = default;
        if (executor.CheckOwner(owner) is { } error)
            return error;
        if (owner.Context.Binding is null)
            return ControlError.Of(ControlErrorKind.Binding);
        running = new Running(executor);
        return null;
    }

    /// <summary>
    /// Binds the renderer to <paramref name="binding"/> and copies the resulting context
    /// to the owner. Binding the same output again is a no-op; a different binding fails with
    /// <see cref="RenderError.BindingConflict"/>, a binding of another endpoint epoch with
    /// <see cref="RenderError.BindingEpoch"/>. Refused while an invalidation is in
    /// progress.
    /// </summary>
    public ControlError? Bind(ControlOwner owner, OutputBinding binding)
    {
        if (executor.CheckOwner(owner) is { } error)
            return error;
        if (executor.Renderer.BindEndpoint(binding) is { } render)
            return ControlError.FromRender(render);
        owner.Context = executor.Renderer.ControlContext();
        executor.Observe();
        return null;
    }

    /// <summary>
    /// Runs the control queues as <see cref="PumpWithVolume"/>, without recording a time
    /// and without a volume port: a hardware volume command stops the pump
    /// </summary>
    public ControlError? Pump(out PumpProgress progress) => executor.PumpEffects(null, null, out progress);

    /// <summary>
    /// Runs the control queues as <see cref="Pump"/>, after recording
    /// <paramref name="now"/> as the control time; fails if it is earlier than the last
    /// one
    /// </summary>
    public ControlError? PumpAt(MonotonicTime now, out PumpProgress progress) =>
        executor.PumpEffects(now, null, out progress);

    /// <summary>
    /// Position, buffered content and binding of the renderer
    /// </summary>
    public RenderSnapshot Snapshot() => executor.Renderer.Snapshot();

    /// <summary>
    /// Same position view as <see cref="Running.PositionSnapshot"/>, also while off or
    /// unbound
    /// </summary>
    public AudioPositionSnapshot PositionSnapshot() => executor.Renderer.PositionSnapshot();

    /// <summary>
    /// Housekeeping as <see cref="Renderer.Service"/>, then publishes an
    /// observation
    /// </summary>
    public RenderError? Service(out WorkProgress progress)
    {
        if (executor.Renderer.Service(out progress) is { } error)
            return error;
        executor.Publish();
        return null;
    }

    /// <summary>
    /// Captures an observation and tries once to publish it to the owner. Returns the
    /// capture, also when the one-entry queue was full and it was not published; null once
    /// capture numbers are exhausted.
    /// </summary>
    public OutputObservation? Observe() => executor.Observe();

    /// <summary>
    /// Whether the front segment is known and current; possibly stale as soon as it is
    /// returned
    /// </summary>
    public FrontAvailability FrontAvailability() => executor.Renderer.FrontAvailability();

    /// <summary>
    /// Execution state and last applied commands of the renderer
    /// </summary>
    public ExecutionSnapshot ExecutionSnapshot() => executor.Renderer.ExecutionSnapshot();

    /// <summary>
    /// As <see cref="Renderer.TakeBackBatch"/>
    /// </summary>
    public void TakeBackBatch() => executor.Renderer.TakeBackBatch();

    /// <summary>
    /// Disposes the renderer, as the end of its scope
    /// </summary>
    public void Dispose() => executor.Renderer.Dispose();

    #endregion

    #region Private methods

    /// <summary>
    /// Fails unless <paramref name="owner"/> passes <see cref="Executor.CheckOwner"/> and
    /// <paramref name="request"/> targets the invalidation the owner requested last, in its
    /// context and with its cutoff
    /// </summary>
    private ControlError? CheckPowerRequest(ControlOwner owner, EndpointPowerRequest request)
    {
        if (executor.CheckOwner(owner) is { } error)
            return error;
        if (owner.Requested != request.Target
            || owner.Context.Playback != request.Target.Playback
            || owner.Context.Endpoint != request.Target.Endpoint
            || owner.Cutoff != request.Target.Cutoff)
            return ControlError.Of(ControlErrorKind.Protocol);
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// True while an invalidation or ordinary command is queued or partly
    /// applied
    /// </summary>
    public bool ControlsPending => executor.HasWork;

    #endregion
}

/// <summary>
/// Renderer lent to the output's feed thread; <see cref="Park"/> gives it back as
/// <see cref="Parked"/>, after which this <see cref="Running"/> is spent. A prepared batch is used
/// before the next call on the same renderer. Disposing it disposes the renderer.
/// </summary>
internal readonly struct Running(Executor executor) : IDisposable
{
    #region Public methods

    /// <summary>
    /// Gives the renderer back to the control side. Call it once native accesses have
    /// ended; an unplug notice, an ACK or a timeout does not stand in for that.
    /// </summary>
    public Parked Park() => new Parked(executor);

    /// <summary>
    /// Runs the control queues as <see cref="Parked.Pump"/>
    /// </summary>
    public ControlError? Pump(out PumpProgress progress) => executor.PumpEffects(null, null, out progress);

    /// <summary>
    /// Runs the control queues as <see cref="Parked.PumpAt"/>
    /// </summary>
    public ControlError? PumpAt(MonotonicTime now, out PumpProgress progress) =>
        executor.PumpEffects(now, null, out progress);

    /// <summary>
    /// Called by the owners with a hardware volume on their own thread, between native
    /// accesses. Uses the same reducer as <see cref="Parked.PumpWithVolume"/>.
    /// </summary>
    public ControlError? PumpWithVolume(MonotonicTime now, IHardwareVolumePort volume) =>
        executor.PumpEffects(now, volume, out _);

    /// <summary>
    /// Prepares a batch. Fails with <see cref="RenderError.NeedsPump"/> while controls are
    /// due that a pump must apply first, and before that for an invalid request, a binding of
    /// another endpoint or a time earlier than the last one.
    /// </summary>
    public RenderError? PrepareAt(PrepareRequest request, MonotonicTime now, out PrepareResult result)
    {
        result = default;
        if (executor.Renderer.PreflightPrepare(request, now) is { } error)
            return error;
        if (executor.NeedsPump)
            return RenderError.NeedsPump;
        return executor.Renderer.PrepareControlled(request, now, out result);
    }

    /// <summary>
    /// Commits frames already delivered under the state in force, without reading the
    /// control queues. After an invalidation applied by a pump, the stale batch is
    /// refused.
    /// </summary>
    public CommitError? Commit(BatchId batch, OutputBinding binding, OutputFrames frames, out CommitResult result)
    {
        if (executor.Renderer.Commit(batch, binding, frames, out result) is { } error)
            return error;
        executor.Publish();
        return null;
    }

    /// <summary>
    /// Housekeeping as <see cref="Renderer.Service"/>, then publishes an
    /// observation
    /// </summary>
    public RenderError? Service(out WorkProgress progress)
    {
        if (executor.Renderer.Service(out progress) is { } error)
            return error;
        executor.Publish();
        return null;
    }

    /// <summary>
    /// As <see cref="Parked.Observe"/>
    /// </summary>
    public OutputObservation? Observe() => executor.Observe();

    /// <summary>
    /// As <see cref="Parked.FrontAvailability"/>
    /// </summary>
    public FrontAvailability FrontAvailability() => executor.Renderer.FrontAvailability();

    /// <summary>
    /// As <see cref="Parked.Snapshot"/>
    /// </summary>
    public RenderSnapshot Snapshot() => executor.Renderer.Snapshot();

    /// <summary>
    /// As <see cref="Parked.ExecutionSnapshot"/>
    /// </summary>
    public ExecutionSnapshot ExecutionSnapshot() => executor.Renderer.ExecutionSnapshot();

    /// <summary>
    /// Committed position, last clock observation, history coverage and the position the
    /// device presents now, looked up through that observation
    /// </summary>
    public AudioPositionSnapshot PositionSnapshot() => executor.Renderer.PositionSnapshot();

    /// <summary>
    /// Records a device clock observation for the bound output. An identical repeat is
    /// ignored; an observation for another binding, earlier than the last one or conflicting with
    /// it at the same time is rejected.
    /// </summary>
    public ClockObservationError? ObserveClock(ClockObservation observation) =>
        executor.Renderer.ObserveClock(observation);

    /// <summary>
    /// Turns a <see cref="PrepareOutcome.FormatRequired"/> result into a
    /// <see cref="FormatNeed"/> for the control side; <paramref name="need"/> is null while the
    /// front is rebuilding or a cancellation is in progress
    /// </summary>
    public ControlError? CheckedFormatNeed(CanonicalAudioFormat required, out FormatNeed? need)
    {
        need = null;
        // A cancellation between FormatRequired and this read defers the request: it is not
        // an endpoint fault
        FrontAvailability availability = this.FrontAvailability();
        if (availability.AsValid is not { } front)
            return availability.Reason == FrontUnknown.Rebuilding || availability.Reason == FrontUnknown.Cancellation
                ? null
                : ControlError.Of(ControlErrorKind.Protocol);
        if (front.Front is not { } segment || segment.Descriptor.Format != required)
            return ControlError.Of(ControlErrorKind.Protocol);
        need = new FormatNeed(executor.Renderer.ControlContext(), segment, front.Cancellation, required);
        return null;
    }

    /// <summary>
    /// Disposes the renderer, as the end of its scope
    /// </summary>
    public void Dispose() => executor.Renderer.Dispose();

    #endregion

    #region Properties

    /// <summary>
    /// As <see cref="Renderer.SkipAdvanced"/>
    /// </summary>
    public bool SkipAdvanced => executor.Renderer.SkipAdvanced;

    #endregion
}
