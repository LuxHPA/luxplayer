// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Player.Session;

namespace LuxHPA.Player.Outputs;

/// <summary>
/// A failure of <see cref="OutputCoordinator"/>: from the output or from the session
/// </summary>
internal readonly record struct CoordinatorError
{
    /// <summary>
    /// The failure of the output <paramref name="endpoint"/>, or of the session <paramref name="session"/> when
    /// it is null
    /// </summary>
    /// <param name="endpoint">The failure of the output</param>
    /// <param name="session">The failure of the session</param>
    private CoordinatorError(EndpointError? endpoint, SessionError session)
    {
        this.Endpoint = endpoint;
        this.Session = session;
    }

    /// <summary>
    /// The output failed
    /// </summary>
    /// <param name="error">The failure of the output</param>
    /// <returns>The error</returns>
    public static CoordinatorError FromEndpoint(EndpointError error) => new CoordinatorError(error, default);

    /// <summary>
    /// The session refused a step
    /// </summary>
    /// <param name="error">The refusal of the session</param>
    /// <returns>The error</returns>
    public static CoordinatorError FromSession(SessionError error) => new CoordinatorError(null, error);

    /// <summary>
    /// The output's failure; null for a session failure
    /// </summary>
    public EndpointError? Endpoint { get; }

    /// <summary>
    /// The session's failure, when <see cref="Endpoint"/> is null
    /// </summary>
    public SessionError Session { get; }
}

/// <summary>
/// Drives the output thread for the engine: opens and closes the output on power
/// requests, reopens it for format changes, recovers a vanished device and passes the render
/// executor back and forth. Call <see cref="Service"/> once per control-loop turn. The engine
/// hands it its power requests, one at a time, as its <see cref="IEndpointPowerPort"/>.
/// </summary>
internal sealed class OutputCoordinator : IEndpointPowerPort
{
    #region Constants

    /// <summary>
    /// The interval between two attempts to open or reopen the output, in
    /// nanoseconds
    /// </summary>
    public const ulong ReopenInterval = 5_000_000_000;

    #endregion

    #region Fields

    /// <summary>
    /// The control-loop end of the output thread
    /// </summary>
    private readonly EndpointPorts _ports;

    /// <summary>
    /// The binding an open takes with no stream format and no earlier open
    /// </summary>
    private readonly PcmBinding _defaultBinding;

    /// <summary>
    /// The render executor while it is here; null while the owner thread holds it
    /// </summary>
    private Parked? _parked;

    /// <summary>
    /// When the owner thread returned the executor: it may have used a time later than this
    /// turn's, so it is served from the first turn after
    /// </summary>
    private MonotonicTime? _parkedReceivedAt;

    /// <summary>
    /// The executor started for the owner thread and not yet sent
    /// </summary>
    private Running? _starting;

    /// <summary>
    /// The binding of the last output that opened, which an open with no front yet takes, so
    /// that the output reopens at the rate of the last track; null at the start and after an
    /// output that did not open, which take the default binding
    /// </summary>
    private OutputBinding? _lastBinding;

    /// <summary>
    /// The power request of the engine being served
    /// </summary>
    private EndpointPowerRequest? _power;

    /// <summary>
    /// The open sent to the owner thread and not yet answered
    /// </summary>
    private Opening? _opening;

    /// <summary>
    /// The format the next stream needs, returned with the executor after a format change
    /// </summary>
    private FormatNeed? _format;

    /// <summary>
    /// The endpoint change the engine accepted for <see cref="_format"/>
    /// </summary>
    private EndpointChange? _change;

    /// <summary>
    /// Whether the owner thread holds the output open
    /// </summary>
    private bool _nativeOpen;

    /// <summary>
    /// Whether a Stop was sent and its close is not yet reported
    /// </summary>
    private bool _stopSent;

    /// <summary>
    /// Whether the last close completed
    /// </summary>
    private bool _closeDone = true;

    /// <summary>
    /// Whether the endpoint is orphaned: it serves no playback and waits to be closed and retired
    /// </summary>
    private bool _orphaned;

    /// <summary>
    /// A position the owner published with a capture time later than the turn that read it
    /// </summary>
    private PositionSample? _futurePosition;

    /// <summary>
    /// The sequence of the next capture; null once the sequence is exhausted
    /// </summary>
    private ObservationSeq? _nextPosition = new ObservationSeq(0);

    /// <summary>
    /// Whether the Shutdown command was sent
    /// </summary>
    private bool _shutdownSent;

    /// <summary>
    /// The latest output failure not yet taken
    /// </summary>
    private EndpointError? _nativeFailure;

    /// <summary>
    /// The binding of an output that failed or did not open, retried until it opens
    /// </summary>
    private OutputBinding? _lost;

    /// <summary>
    /// The earliest instant of the next reopen
    /// </summary>
    private MonotonicTime? _reopenAt;

    /// <summary>
    /// Whether the executor starts only once the volume is written on the output about to open
    /// </summary>
    private bool _awaitsVolume;

    /// <summary>
    /// Whether the open output has its volume
    /// </summary>
    private bool _hasVolume;

    #endregion

    #region Constructor

    /// <summary>
    /// A coordinator over the output thread's <paramref name="ports"/>, holding the parked
    /// render executor, with the output closed. <paramref name="defaultBinding"/> is what an open
    /// takes when there is no stream format yet and no earlier open succeeded
    /// </summary>
    /// <param name="ports">The control-loop end of the output thread</param>
    /// <param name="parked">The parked render executor</param>
    /// <param name="selection">The formats the output accepts</param>
    /// <param name="defaultBinding">The binding of an open with no stream format and no earlier open</param>
    public OutputCoordinator(EndpointPorts ports, Parked parked, Selection selection, PcmBinding defaultBinding)
    {
        this._ports = ports;
        this._parked = parked;
        this.Selection = selection;
        this._defaultBinding = defaultBinding;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Takes a power request of the engine; false while an earlier one is pending
    /// </summary>
    /// <param name="request">The power request</param>
    /// <returns>Whether the request was taken</returns>
    public bool TrySend(EndpointPowerRequest request)
    {
        if (this._power is not null)
            return false;
        this._power = request;
        return true;
    }

    /// <summary>
    /// The latest output failure not yet taken; each failure replaces the previous
    /// one
    /// </summary>
    /// <returns>The failure, null when none is pending</returns>
    public EndpointError? TakeNativeFailure()
    {
        EndpointError? failure = this._nativeFailure;
        this._nativeFailure = null;
        return failure;
    }

    /// <summary>
    /// Makes the output thread shut down at its next turn, without a clean stop
    /// </summary>
    public void Abort() => this._ports.Abort();

    /// <summary>
    /// Closes the current output and reopens it with the same binding, as after a stream
    /// error
    /// </summary>
    /// <param name="owner">The owner of the engine's controls</param>
    public void Reopen(ControlOwner owner)
    {
        if (this.Opened?.Binding is not { } binding || this._lost is not null || owner.Context.Binding != binding)
            return;
        if (this._starting is { } running)
        {
            this._starting = null;
            this._parked = running.Park();
        }
        this.StopNative();
        if (this._stopSent)
        {
            this._lost = binding;
            this.OutputWasLost = true;
        }
    }

    /// <summary>
    /// One step of the clean shutdown: parks an unsent start, sends Shutdown and reads
    /// one event. Repeat until <see cref="Stopped"/>.
    /// </summary>
    /// <returns>The error of an inconsistent state, null otherwise</returns>
    public EndpointError? ShutdownStep()
    {
        if (this._starting is { } running)
        {
            if (this._parked is not null)
                return EndpointError.Of(EndpointErrorKind.InvalidInput);
            this._starting = null;
            this._parked = running.Park();
        }
        if (!this._shutdownSent && this._parked is not null && this._ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Shutdown)))
            this._shutdownSent = true;
        switch (this._ports.Poll())
        {
            case { Kind: EndpointEventKind.Parked } returned when this._parked is null:
                this._parked = returned.Executor;
                break;
            case { Kind: EndpointEventKind.Stopped }:
                this.Stopped = true;
                break;
            case { Kind: EndpointEventKind.Failed } failed:
                this._nativeFailure = failed.Failure;
                break;
        }
        // After the event: the position the owner writes before Stopped is already here
        if (this._ports.WrittenPosition() is { } position)
            this.WrittenPosition = position;
        return null;
    }

    /// <summary>
    /// One step of the teardown after a failure, or before the session exists: aborts
    /// the ports and reads one event. The executor comes back with the owner's Parked
    /// event.
    /// </summary>
    /// <returns>The error of an inconsistent state, null otherwise</returns>
    public EndpointError? TeardownStep()
    {
        if (this.Stopped)
            return null;
        this._ports.Abort();
        // The event first: the owner ends only once its events are taken, whatever state the executor is in
        switch (this._ports.Poll())
        {
            case { Kind: EndpointEventKind.Parked } returned:
                this._parked = returned.Executor;
                break;
            case { Kind: EndpointEventKind.Stopped }:
                this.Stopped = true;
                break;
        }
        // A refused Start left the executor here, never sent, so it is parked locally
        if (this._starting is { } running)
        {
            if (this._parked is not null)
                return EndpointError.Of(EndpointErrorKind.InvalidInput);
            this._starting = null;
            this._parked = running.Park();
        }
        return null;
    }

    /// <summary>
    /// Gives back the render executor once the owner has stopped and returned it; null
    /// otherwise, the coordinator unchanged
    /// </summary>
    /// <returns>The executor, null until the owner stopped and returned it</returns>
    public Parked? IntoParked() => this.Stopped ? this._parked : null;

    /// <summary>
    /// Whether the turn at <paramref name="now"/> reopens the lost output
    /// </summary>
    /// <param name="model">The engine</param>
    /// <param name="now">The time of the turn</param>
    /// <returns>True when the output is lost, closed and due</returns>
    public bool ReopenDue(RawPlayback model, MonotonicTime now)
    {
        return this._lost is not null && (this._reopenAt is not { } at || at <= now) && this._power is null
               && this._change is null && this._opening is null && !this._nativeOpen && this._closeDone
               && this._parked is not null && (this._parkedReceivedAt is not { } receivedAt || receivedAt < now)
               && !model.OutputAdmissionClosed;
    }

    /// <summary>
    /// Puts the reopen of the lost output off by the reopen interval, with <paramref name="cause"/> as its failure
    /// </summary>
    /// <param name="cause">Why the output does not reopen now</param>
    /// <param name="now">The time of the turn</param>
    public void PutOffReopen(EndpointError cause, MonotonicTime now)
    {
        this._nativeFailure = cause;
        this._reopenAt = now.CheckedAdd(ReopenInterval);
    }

    /// <summary>
    /// Holds the start of the parked executor on the output about to open until <see cref="VolumeWritten"/>, and takes
    /// back the batch the last output left unplayed, which carries the gain of its volume
    /// </summary>
    public void AwaitVolume()
    {
        this._parked?.TakeBackBatch();
        this._awaitsVolume = true;
    }

    /// <summary>
    /// Lets the executor start: the open output has its volume
    /// </summary>
    public void VolumeWritten()
    {
        this._awaitsVolume = false;
        this._hasVolume = this._nativeOpen;
    }

    /// <summary>
    /// One turn of the output: reads one event from the owner, serves the parked
    /// executor and moves pending power requests, format changes and reopenings forward
    /// </summary>
    /// <param name="model">The engine</param>
    /// <param name="owner">The owner of the engine's controls</param>
    /// <param name="now">The time of the turn</param>
    /// <returns>The error, null when the turn succeeded</returns>
    public CoordinatorError? Service(RawPlayback model, ControlOwner owner, MonotonicTime now)
    {
        EndpointEvent? polled;

        if (this.Stopped)
            return null;
        // A start not yet sent stays here when the output closes
        if ((model.OutputAdmissionClosed || this._power is { Action: EndpointPowerAction.Close }) && this._starting is { } unsent)
        {
            this._starting = null;
            this._parked = unsent.Park();
        }
        if (this.ReadPositions(now) is { } positionError)
            return positionError;
        polled = this._ports.Poll();
        if (polled is { } endpointEvent && this.TakeEvent(endpointEvent, model, owner, now) is { } eventError)
            return eventError;
        if (this.ServeParked(model, now) is { } serveError)
            return serveError;
        if (this.FollowFormatNeed(model, owner) is { } formatError)
            return formatError;
        if (this.RetireOrphaned(model, owner) is { } retireError)
            return retireError;
        if (this._power is { } request)
        {
            if (request.Action == EndpointPowerAction.Close)
            {
                if (this.ClosePower(request, model, owner) is { } closeError)
                    return closeError;
            }
            else
            {
                if (this.OpenPower(request, model, owner, out bool rejected) is { } openError)
                    return openError;
                // A rejected open ends the turn
                if (rejected)
                    return null;
            }
        }
        else if (this._change is { } moving && this._opening is null && owner.InFlight is null && owner.Pending is null
                 && owner.Requested == moving.Target)
        {
            if (this.Selection.BindingFor(moving.Need.Required, moving.Target.Endpoint) is { } binding)
            {
                if (this._ports.TrySend(EndpointCommand.Open(binding)))
                    this._opening = Opening.ForChange(moving, binding);
            }
            else
            {
                model.OutputFailed();
                this._orphaned = true;
            }
        }
        // A lost output is reopened once the parked executor is due, at most every reopen interval
        if (this.ReopenDue(model, now) && this._ports.TrySend(EndpointCommand.Open(this._lost!.Value)))
        {
            this._opening = Opening.Reopen;
            this._reopenAt = now.CheckedAdd(ReopenInterval);
        }
        if (this._power is null && this._change is null && !this._orphaned && this._lost is null && this._opening is null && this._nativeOpen
            && !model.OutputAdmissionClosed && !this._awaitsVolume
            && this._starting is null && this._parked is { } ready)
        {
            if (ready.Start(owner, out Running running) is { } refused)
                return CoordinatorError.FromEndpoint(EndpointError.FromControl(refused));
            this._parked = null;
            this._starting = running;
        }
        if (this._starting is { } executor && this._ports.TrySend(EndpointCommand.Start(executor)))
            this._starting = null;
        return null;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Reads the positions the owner published: the drained and written positions of stdout, and the latest
    /// position, captured once the turn reaches its capture time
    /// </summary>
    /// <param name="now">The time of the turn</param>
    /// <returns>The error of the capture, null otherwise</returns>
    private CoordinatorError? ReadPositions(MonotonicTime now)
    {
        this._futurePosition ??= this._ports.Position();
        if (this._ports.DrainedPosition() is { } drained)
            this.DrainedPosition = drained;
        if (this._ports.WrittenPosition() is { } written)
            this.WrittenPosition = written;
        if (this._futurePosition is { } sample && sample.CapturedAt <= now)
        {
            this._futurePosition = null;
            // A capture older than the last one is dropped
            if (this.Position is not { } last || sample.CapturedAt >= last.CapturedAt)
                return this.Capture(sample.CapturedAt, sample.Context, sample.Position);
        }
        return null;
    }

    /// <summary>
    /// Takes <paramref name="polled"/>, the event the owner sent this turn
    /// </summary>
    /// <param name="polled">The event</param>
    /// <param name="model">The engine</param>
    /// <param name="owner">The owner of the engine's controls</param>
    /// <param name="now">The time of the turn</param>
    /// <returns>The error, null when the event was taken</returns>
    private CoordinatorError? TakeEvent(EndpointEvent polled, RawPlayback model, ControlOwner owner, MonotonicTime now)
    {
        switch (polled.Kind)
        {
            case EndpointEventKind.Parked:
                if (this._parked is not null)
                    return CoordinatorError.FromEndpoint(EndpointError.Of(EndpointErrorKind.InvalidInput));
                this._parked = polled.Executor;
                this._nativeOpen = false;
                this._hasVolume = false;
                this._parkedReceivedAt = now;
                this._closeDone = true;
                this._format = polled.Format;
                if (polled.Failure is { } failure)
                {
                    this._nativeFailure = failure;
                    this._format = null;
                    this.TakeFailure(failure, model, owner);
                }
                return null;
            case EndpointEventKind.Opened:
                return this.TakeOpened(polled, model, owner, now);
            // The open the device delay is read from, as it stands now
            case EndpointEventKind.Changed:
                if (this._nativeOpen)
                    this.Opened = polled.Opened;
                return null;
            case EndpointEventKind.Closed:
                this.Opened = null;
                this._nativeOpen = false;
                this._hasVolume = false;
                this._stopSent = false;
                this._closeDone = true;
                return null;
            case EndpointEventKind.Failed:
                EndpointError lost = polled.Failure!.Value;
                this._nativeFailure = lost;
                this._nativeOpen = false;
                this._hasVolume = false;
                this._closeDone = true;
                this.TakeFailure(lost, model, owner);
                return null;
            case EndpointEventKind.Stopped:
                this.Stopped = true;
                return null;
            default:
                // QualifiedSink answers the qualification, which precedes the coordinator
                return CoordinatorError.FromEndpoint(EndpointError.Of(EndpointErrorKind.InvalidInput));
        }
    }

    /// <summary>
    /// Takes a <paramref name="failure"/> of the output: the output is closed and reopened with its binding,
    /// buffer and position kept, when the failure allows it and the engine is still bound to that binding;
    /// otherwise the endpoint is orphaned and the playback fails
    /// </summary>
    /// <param name="failure">The failure</param>
    /// <param name="model">The engine</param>
    /// <param name="owner">The owner of the engine's controls</param>
    private void TakeFailure(EndpointError failure, RawPlayback model, ControlOwner owner)
    {
        if (this.Opened?.Binding is { } binding && failure.Reopens && owner.Context.Binding == binding)
        {
            this._lost = binding;
            this.OutputWasLost = true;
        }
        else
        {
            this._orphaned = true;
            model.OutputFailed();
        }
    }

    /// <summary>
    /// Takes the answer <paramref name="polled"/> of the owner to the pending open, by what the open was for
    /// </summary>
    /// <param name="polled">The Opened event</param>
    /// <param name="model">The engine</param>
    /// <param name="owner">The owner of the engine's controls</param>
    /// <param name="now">The time of the turn</param>
    /// <returns>The error, null when the answer was taken</returns>
    private CoordinatorError? TakeOpened(EndpointEvent polled, RawPlayback model, ControlOwner owner, MonotonicTime now)
    {
        this.DrainedPosition = null;
        if (this._opening is not { } pending)
            return CoordinatorError.FromEndpoint(EndpointError.Of(EndpointErrorKind.InvalidInput));
        this._opening = null;
        if (this._parked is not { } current)
            return CoordinatorError.FromEndpoint(EndpointError.Of(EndpointErrorKind.InvalidInput));
        switch (pending.Kind)
        {
            case OpeningKind.Power:
                return this.TakePowerOpened(pending, current, polled, model, owner, now);
            case OpeningKind.Change:
                return this.TakeChangeOpened(pending, current, polled, model, owner, now);
            default:
                if (polled.Opened is { } opened)
                {
                    this._nativeOpen = true;
                    this._closeDone = false;
                    this._lastBinding = opened.Binding;
                    this.Opened = opened;
                    this._lost = null;
                }
                else
                {
                    this._nativeFailure = polled.Failure;
                    this._lastBinding = null;
                }
                return null;
        }
    }

    /// <summary>
    /// Takes the answer <paramref name="polled"/> to the open of the power request of <paramref name="pending"/>
    /// and acknowledges the request to the engine with <paramref name="parked"/>. An output that does not open is
    /// retried every reopen interval with the same parameters; meanwhile the engine stays bound to it.
    /// </summary>
    /// <param name="pending">The pending open</param>
    /// <param name="parked">The parked executor</param>
    /// <param name="polled">The Opened event</param>
    /// <param name="model">The engine</param>
    /// <param name="owner">The owner of the engine's controls</param>
    /// <param name="now">The time of the turn</param>
    /// <returns>The error, null when the answer was taken</returns>
    private CoordinatorError? TakePowerOpened(
        Opening pending, Parked parked, EndpointEvent polled, RawPlayback model, ControlOwner owner, MonotonicTime now)
    {
        EndpointPowerAck receipt;

        if (polled.Opened is { } opened)
        {
            this._nativeOpen = true;
            this._closeDone = false;
            this._lastBinding = opened.Binding;
            this.Opened = opened;
            if (parked.BindSelected(owner, pending.Power, opened.Binding, out receipt) is { } bindError)
                return CoordinatorError.FromSession(SessionError.FromOutput(OutputError.FromControl(bindError)));
            if (model.AcceptPowerAck(receipt, owner) is { } ackError)
                return CoordinatorError.FromSession(ackError);
            this._power = null;
            return null;
        }
        this._nativeFailure = polled.Failure;
        this._lastBinding = null;
        if (parked.BindSelected(owner, pending.Power, pending.Binding, out receipt) is { } refusedBindError)
            return CoordinatorError.FromSession(SessionError.FromOutput(OutputError.FromControl(refusedBindError)));
        if (model.AcceptPowerAck(receipt, owner) is { } refusedAckError)
            return CoordinatorError.FromSession(refusedAckError);
        this._power = null;
        this._lost = pending.Binding;
        this.OutputWasLost = true;
        this._reopenAt = now.CheckedAdd(ReopenInterval);
        return null;
    }

    /// <summary>
    /// Takes the answer <paramref name="polled"/> to the open of the endpoint change of <paramref name="pending"/>
    /// and acknowledges the change to the engine with <paramref name="parked"/> while it is current; a change no
    /// longer current orphans the endpoint. An output that does not open is retried every reopen interval.
    /// </summary>
    /// <param name="pending">The pending open</param>
    /// <param name="parked">The parked executor</param>
    /// <param name="polled">The Opened event</param>
    /// <param name="model">The engine</param>
    /// <param name="owner">The owner of the engine's controls</param>
    /// <param name="now">The time of the turn</param>
    /// <returns>The error, null when the answer was taken</returns>
    private CoordinatorError? TakeChangeOpened(
        Opening pending, Parked parked, EndpointEvent polled, RawPlayback model, ControlOwner owner, MonotonicTime now)
    {
        EndpointChangeAck receipt;

        if (polled.Opened is { } opened)
        {
            if (!model.EndpointChangeCurrent(pending.Change))
            {
                this._nativeOpen = true;
                this._lastBinding = opened.Binding;
                this._orphaned = true;
                this._change = null;
                this._format = null;
                return null;
            }
            this._nativeOpen = true;
            this._closeDone = false;
            this._lastBinding = opened.Binding;
            this.Opened = opened;
            if (parked.BindReconfigured(owner, pending.Change, opened.Binding, out receipt) is { } bindError)
                return CoordinatorError.FromSession(SessionError.FromOutput(OutputError.FromControl(bindError)));
            if (model.AcceptEndpointChange(receipt, owner) is { } ackError)
                return CoordinatorError.FromSession(ackError);
            this._change = null;
            this._format = null;
            return null;
        }
        this._nativeFailure = polled.Failure;
        this._lastBinding = null;
        if (!model.EndpointChangeCurrent(pending.Change))
        {
            this._change = null;
            this._format = null;
            this._orphaned = true;
            return null;
        }
        if (parked.BindReconfigured(owner, pending.Change, pending.Binding, out receipt) is { } refusedBindError)
            return CoordinatorError.FromSession(SessionError.FromOutput(OutputError.FromControl(refusedBindError)));
        if (model.AcceptEndpointChange(receipt, owner) is { } refusedAckError)
            return CoordinatorError.FromSession(refusedAckError);
        this._change = null;
        this._format = null;
        this._lost = pending.Binding;
        this.OutputWasLost = true;
        this._reopenAt = now.CheckedAdd(ReopenInterval);
        return null;
    }

    /// <summary>
    /// Serves the parked executor from a turn after the last instant its executor used: pumps its controls with
    /// the hardware volume of the native output, services the renderer and captures its position
    /// </summary>
    /// <param name="model">The engine</param>
    /// <param name="now">The time of the turn</param>
    /// <returns>The error, null when the executor was served or is not due</returns>
    private CoordinatorError? ServeParked(RawPlayback model, MonotonicTime now)
    {
        ControlError? pumped;
        AudioPositionSnapshot position;
        ControlContext context;

        if (this._parked is not { } served || (this._parkedReceivedAt is { } receivedAt && receivedAt >= now))
            return null;
        if (this._ports.Volume is { } volume)
            pumped = served.PumpWithVolume(now, volume);
        else
            pumped = served.PumpAt(now, out _);
        if (pumped is not null)
            model.OutputFailed();
        if (served.Service(out _) is { } serviceError)
            return CoordinatorError.FromSession(SessionError.FromOutput(OutputError.FromControl(ControlError.FromRender(serviceError))));
        position = served.PositionSnapshot();
        // The executor's own context, which can lag the owner's context while an
        // acknowledgement is pending; reporting filters out such older captures
        context = new ControlContext(position.Committed.Playback, position.Committed.Endpoint, position.Committed.Binding);
        return this.Capture(now, context, position);
    }

    /// <summary>
    /// Moves the format the next stream needs to an endpoint change of the engine, while the playback it was
    /// returned for goes on and its front still needs it; a stale change or need orphans the endpoint
    /// </summary>
    /// <param name="model">The engine</param>
    /// <param name="owner">The owner of the engine's controls</param>
    /// <returns>The error, null otherwise</returns>
    private CoordinatorError? FollowFormatNeed(RawPlayback model, ControlOwner owner)
    {
        if (this._change is { } stale && !model.EndpointChangeCurrent(stale))
        {
            this._change = null;
            this._format = null;
            this._orphaned = true;
        }
        if (this._format is not { } need || this._change is not null || this._opening is not null)
            return null;
        if (need.Context.Playback != owner.Context.Playback || model.OutputAdmissionClosed)
        {
            this._format = null;
            this._orphaned = true;
            return null;
        }
        if (this._parked is not { } waiting || waiting.ControlsPending)
            return null;
        if (waiting.FrontAvailability().AsValid is not { Front: { } front } valid
            || front != need.Front || valid.Cancellation != need.Cancellation)
        {
            this._format = null;
            this._orphaned = true;
            return null;
        }
        if (model.RequestEndpointChange(need, owner, out EndpointChange requested) is { } error)
        {
            // A busy output is asked again on a later turn
            if (error.Kind != SessionErrorKind.Output || error.Output.Kind != OutputErrorKind.Busy)
                return CoordinatorError.FromSession(error);
            return null;
        }
        this._change = requested;
        return null;
    }

    /// <summary>
    /// Closes the orphaned endpoint, then retires it in the engine once it is closed and the executor is here
    /// </summary>
    /// <param name="model">The engine</param>
    /// <param name="owner">The owner of the engine's controls</param>
    /// <returns>The error, null otherwise</returns>
    private CoordinatorError? RetireOrphaned(RawPlayback model, ControlOwner owner)
    {
        if (!this._orphaned || this._opening is not null)
            return null;
        if (this._nativeOpen)
        {
            this.StopNative();
            return null;
        }
        if (this._parked is null || !this._closeDone)
            return null;
        if (model.RetireClosedEndpoint(owner) is { } error)
        {
            // A busy engine is asked again on a later turn
            if (error.Kind != SessionErrorKind.Power || error.Power.Kind != PowerErrorKind.Busy)
                return CoordinatorError.FromSession(error);
            return null;
        }
        this._orphaned = false;
        return null;
    }

    /// <summary>
    /// Serves the close <paramref name="request"/>: stops the output, then acknowledges the close to the engine
    /// once the output is closed, the executor is here and the engine waits for nothing else
    /// </summary>
    /// <param name="request">The close request</param>
    /// <param name="model">The engine</param>
    /// <param name="owner">The owner of the engine's controls</param>
    /// <returns>The error, null otherwise</returns>
    private CoordinatorError? ClosePower(EndpointPowerRequest request, RawPlayback model, ControlOwner owner)
    {
        if (this._nativeOpen || this._parked is null || this._opening is not null)
            this.StopNative();
        if (!this._closeDone || this._nativeOpen || this._opening is not null || owner.InFlight is not null || owner.Pending is not null
            || owner.Requested != request.Target || this._parked is not { } closing)
            return null;
        if (closing.AcknowledgeClose(owner, request, out EndpointPowerAck receipt) is { } closeError)
            return CoordinatorError.FromSession(SessionError.FromOutput(OutputError.FromControl(closeError)));
        if (model.AcceptPowerAck(receipt, owner) is { } ackError)
            return CoordinatorError.FromSession(ackError);
        this._power = null;
        this._orphaned = false;
        this._lost = null;
        return null;
    }

    /// <summary>
    /// Serves the open <paramref name="request"/> once the output is closed, the executor is here and the engine
    /// waits for nothing else: sends the open at the binding of the front, else of the last output that opened,
    /// else the default one. A front the output does not take rejects the open, and
    /// <paramref name="rejected"/> tells it.
    /// </summary>
    /// <param name="request">The open request</param>
    /// <param name="model">The engine</param>
    /// <param name="owner">The owner of the engine's controls</param>
    /// <param name="rejected">Whether the open was rejected, which ends the turn</param>
    /// <returns>The error, null otherwise</returns>
    private CoordinatorError? OpenPower(EndpointPowerRequest request, RawPlayback model, ControlOwner owner, out bool rejected)
    {
        OutputBinding binding;

        rejected = false;
        if (this._opening is not null || this._nativeOpen || this._parked is not { } idle || owner.InFlight is not null
            || owner.Pending is not null || owner.Requested != request.Target)
            return null;
        if (idle.FrontAvailability().AsValid?.Front is { } front)
        {
            if (this.Selection.BindingFor(front.Descriptor.Format, request.Target.Endpoint) is not { } selected)
            {
                if (idle.RejectSelected(owner, request, out EndpointOpenFailed receipt) is { } rejectError)
                    return CoordinatorError.FromEndpoint(EndpointError.FromControl(rejectError));
                if (model.AcceptOpenFailed(receipt, owner) is { } failedError)
                    return CoordinatorError.FromSession(failedError);
                this._power = null;
                rejected = true;
                return null;
            }
            binding = selected;
        }
        else if (this._lastBinding is { } last)
        {
            if (last.AsBitstream is { } bitstream)
            {
                if (!BitstreamBinding.TryCreate(
                        request.Target.Endpoint, bitstream.Mode, bitstream.Bitrate, bitstream.ClientRate, out BitstreamBinding rebound))
                    throw new InvalidOperationException("the binding of an output that opened");
                binding = OutputBinding.Bitstream(rebound);
            }
            else
            {
                binding = OutputBinding.Pcm(last.AsPcm!.Value with { Endpoint = request.Target.Endpoint });
            }
        }
        else
        {
            binding = OutputBinding.Pcm(this._defaultBinding with { Endpoint = request.Target.Endpoint });
        }
        if (this._ports.TrySend(EndpointCommand.Open(binding)))
            this._opening = Opening.ForPower(request, binding);
        return null;
    }

    /// <summary>
    /// Records the capture of <paramref name="position"/> at <paramref name="now"/> under
    /// <paramref name="context"/> with the next sequence; fails once the sequence is exhausted
    /// </summary>
    /// <param name="now">The time of the capture</param>
    /// <param name="context">The context the position was committed under</param>
    /// <param name="position">The position</param>
    /// <returns>The error once the sequence is exhausted, null otherwise</returns>
    private CoordinatorError? Capture(MonotonicTime now, ControlContext context, AudioPositionSnapshot position)
    {
        if (this._nextPosition is not { } sequence)
            return CoordinatorError.FromEndpoint(EndpointError.Of(EndpointErrorKind.InvalidInput));
        this._nextPosition = sequence.TryNext(out ObservationSeq next) ? next : null;
        PositionCapture capture = new PositionCapture(sequence, now, context, position);
        if (position.Presented.IsKnown)
            this.LastPresentedPosition = capture;
        this.Position = capture;
        return null;
    }

    /// <summary>
    /// Sends Stop once, until the close is reported
    /// </summary>
    private void StopNative()
    {
        if (!this._stopSent && this._ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Stop)))
        {
            this._stopSent = true;
            this._closeDone = false;
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// The latest output position captured, from the output thread or the parked
    /// executor
    /// </summary>
    public PositionCapture? Position { get; private set; }

    /// <summary>
    /// The latest capture whose presented position was known
    /// </summary>
    public PositionCapture? LastPresentedPosition { get; private set; }

    /// <summary>
    /// Whether the output thread reported that it stopped; the coordinator does nothing more
    /// then
    /// </summary>
    public bool Stopped { get; private set; }

    /// <summary>
    /// With stdout, the position at which the engine ran out of content, all of it
    /// written; cleared at every open
    /// </summary>
    public PositionSample? DrainedPosition { get; private set; }

    /// <summary>
    /// With stdout, the position after the latest batch written in full
    /// </summary>
    public PositionSample? WrittenPosition { get; private set; }

    /// <summary>
    /// The formats the output accepts, which map a stream format to the binding to open
    /// </summary>
    public Selection Selection { get; set; }

    /// <summary>
    /// What the output opened, while it stays open
    /// </summary>
    public OpenedEndpoint? Opened { get; private set; }

    /// <summary>
    /// Whether the output failed or did not open and waits to be reopened
    /// </summary>
    public bool OutputLost => this._lost is not null;

    /// <summary>
    /// Whether the output vanished at any point, even if it was reopened since
    /// </summary>
    public bool OutputWasLost { get; private set; }

    /// <summary>
    /// Whether the open output waits for its volume to start
    /// </summary>
    public bool VolumeDue => this._awaitsVolume && this._nativeOpen;

    /// <summary>
    /// Whether the open output has taken no volume since it opened: its device is at a level of its own
    /// </summary>
    public bool VolumeOwed => this._nativeOpen && !this._hasVolume;

    #endregion

    #region Nested types

    /// <summary>
    /// What an open sent to the owner thread is for
    /// </summary>
    private enum OpeningKind
    {
        /// <summary>
        /// A power request of the engine
        /// </summary>
        Power,
        /// <summary>
        /// An endpoint change of the engine
        /// </summary>
        Change,
        /// <summary>
        /// The reopen of a lost output
        /// </summary>
        Reopen,
    }

    /// <summary>
    /// An open sent to the owner thread
    /// </summary>
    /// <param name="Kind">What the open is for</param>
    /// <param name="Power">The power request of <see cref="OpeningKind.Power"/></param>
    /// <param name="Change">The endpoint change of <see cref="OpeningKind.Change"/></param>
    /// <param name="Binding">The binding opened for a power request or an endpoint change</param>
    private readonly record struct Opening(
        OpeningKind Kind, EndpointPowerRequest Power, EndpointChange Change, OutputBinding Binding)
    {
        /// <summary>
        /// The open of <paramref name="binding"/> for the power <paramref name="request"/>
        /// </summary>
        /// <param name="request">The power request</param>
        /// <param name="binding">The binding opened</param>
        /// <returns>The open</returns>
        public static Opening ForPower(EndpointPowerRequest request, OutputBinding binding) =>
            new Opening(OpeningKind.Power, request, default, binding);

        /// <summary>
        /// The open of <paramref name="binding"/> for the endpoint <paramref name="change"/>
        /// </summary>
        /// <param name="change">The endpoint change</param>
        /// <param name="binding">The binding opened</param>
        /// <returns>The open</returns>
        public static Opening ForChange(EndpointChange change, OutputBinding binding) =>
            new Opening(OpeningKind.Change, default, change, binding);

        /// <summary>
        /// The reopen of a lost output
        /// </summary>
        public static Opening Reopen => new Opening(OpeningKind.Reopen, default, default, default);
    }

    #endregion
}
