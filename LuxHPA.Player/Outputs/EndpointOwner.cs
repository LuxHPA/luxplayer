// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Outputs;

/// <summary>
/// What the owner of every output does around its playback turn, as the body of the output thread: the turns, the
/// <see cref="EndpointCommand"/>s of the control loop, the <see cref="EndpointEvent"/>s that answer them, the running
/// render executor taken and handed back, and the positions with their sequence. The output itself is of the derived
/// owner.
/// </summary>
internal abstract class EndpointOwner
{
    #region Fields

    /// <summary>
    /// The output as the log names it
    /// </summary>
    private readonly string _name;

    /// <summary>
    /// Wait after a turn that did no work
    /// </summary>
    private readonly TimeSpan _ownerPoll;

    /// <summary>
    /// Wakes the owner after a command or the abort
    /// </summary>
    private readonly AutoResetEvent _signal = new AutoResetEvent(false);

    /// <summary>
    /// The events waiting for the event lane
    /// </summary>
    private readonly Outbox _delivery = new Outbox(3);

    /// <summary>
    /// The sequence of the next position; null once it is exhausted
    /// </summary>
    private ObservationSeq? _sequence = new ObservationSeq(0);

    /// <summary>
    /// Whether the owner loop has ended
    /// </summary>
    private bool _stopped;

    #endregion

    #region Constructor

    /// <summary>
    /// An owner that waits <paramref name="ownerPoll"/> after a turn that did no work
    /// </summary>
    /// <param name="name">The output as the log names it</param>
    /// <param name="ownerPoll">Wait after a turn that did no work</param>
    /// <param name="reactor">Wakes the control loop after an event or a position</param>
    protected EndpointOwner(string name, TimeSpan ownerPoll, Action reactor)
    {
        this._name = name;
        this._ownerPoll = ownerPoll;
        this.Reactor = reactor;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Runs turns until <see cref="EndpointCommandKind.Shutdown"/> or the abort, and
    /// returns once the final events are delivered
    /// </summary>
    /// <param name="clock">The clock of the turns</param>
    /// <returns>The error that ended the loop, null after a clean end</returns>
    public EndpointError? Run(IClockPort clock)
    {
        Log.Write(LogComponent.Output, LogLevel.Info, $"init {this._name}");
        try
        {
            while (!this._stopped || !this._delivery.IsEmpty)
            {
                if (this.Step(clock.Now(), out bool worked) is { } error)
                    return error;
                if (!worked)
                    this._signal.WaitOne(this._ownerPoll);
            }
            return null;
        }
        finally
        {
            // An owner that ends on an error closes the output and releases the executor it holds
            this.CloseOutput();
            this.Running?.Dispose();
            this.Running = null;
        }
    }

    /// <summary>
    /// One bounded turn at <paramref name="now"/>; <paramref name="worked"/> tells
    /// whether it did any work
    /// </summary>
    /// <param name="now">The time of the turn</param>
    /// <param name="worked">Whether the turn did any work</param>
    /// <returns>The error that ends the owner, null otherwise</returns>
    public abstract EndpointError? Step(MonotonicTime now, out bool worked);

    /// <summary>
    /// Packs the frames of <paramref name="batch"/> not yet committed, at most <paramref name="most"/>, into
    /// <paramref name="destination"/>. Fails when the batch and the representation are not both PCM or both DSD, and
    /// when no frame is left.
    /// </summary>
    /// <param name="batch">The batch the renderer prepared</param>
    /// <param name="binding">The binding of the output</param>
    /// <param name="representation">The representation the output takes</param>
    /// <param name="stride">The bytes of a frame of the output</param>
    /// <param name="most">Most frames packed</param>
    /// <param name="destination">The packed bytes</param>
    /// <param name="id">The identity of the batch, which its commit names</param>
    /// <param name="frames">The frames packed</param>
    /// <returns>The error, null when the frames are packed</returns>
    public static EndpointError? Pack(
        PreparedAudioBatch batch, OutputBinding binding, OutputRepresentation representation, ulong stride, ulong most,
        Span<byte> destination, out BatchId id, out OutputFrames frames)
    {
        PcmOutputLayout layout = PcmOutputLayout.Interleaved(destination, new PackedBytes(stride));
        PcmPackingError? packing;

        id = default;
        frames = default;
        if (batch.IsDsd == (representation.Kind == RepresentationKind.Pcm))
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        if (batch.IsDsd)
        {
            PreparedDsdBatch dsd = batch.Dsd;
            if (dsd.Plan.Frames.Count < dsd.Accepted.Count)
                return EndpointError.Of(EndpointErrorKind.InvalidInput);
            id = dsd.Plan.Id;
            frames = binding.Frames(Math.Min(dsd.Plan.Frames.Count - dsd.Accepted.Count, most));
            packing = DsdPacker.Pack(
                dsd, new DsdDestination(dsd.Plan.Binding, representation.DsdFormat, layout), binding.Frames(0), frames);
        }
        else
        {
            PreparedBatch pcm = batch.Pcm;
            if (pcm.Plan.Frames.Value < pcm.Accepted.Value)
                return EndpointError.Of(EndpointErrorKind.InvalidInput);
            id = pcm.Plan.Id;
            frames = binding.Frames(Math.Min(pcm.Plan.Frames.Value - pcm.Accepted.Value, most));
            packing = PcmPacker.Pack(
                pcm, new PcmDestination(pcm.Plan.Binding, representation.PcmFormat, layout), new PcmFrames(0),
                new PcmFrames(frames.Count));
        }
        if (packing is { } packingError)
            return EndpointError.FromPacking(packingError);
        return frames.Count == 0 ? EndpointError.Of(EndpointErrorKind.InvalidInput) : null;
    }

    #endregion

    #region Protected methods

    /// <summary>
    /// Opens the output at <paramref name="binding"/>
    /// </summary>
    /// <param name="binding">The binding to open</param>
    /// <param name="endpoint">What the output opened, null on an error</param>
    /// <returns>The error, null when the output is open</returns>
    protected abstract EndpointError? Open(OutputBinding binding, out OpenedEndpoint endpoint);

    /// <summary>
    /// Prepares the open output for the playback of <paramref name="executor"/>
    /// </summary>
    /// <param name="executor">The running executor</param>
    protected abstract void Start(Running executor);

    /// <summary>
    /// Closes the output, if it is open
    /// </summary>
    protected abstract void CloseOutput();

    /// <summary>
    /// Wakes the owner
    /// </summary>
    protected void Wake() => this._signal.Set();

    /// <summary>
    /// The first part of a turn: sends the oldest event that waits. Returns whether the turn ends with it, as every
    /// turn does once the loop has ended.
    /// </summary>
    /// <param name="worked">Whether the turn did any work</param>
    /// <returns>Whether the turn ends here</returns>
    protected bool Deliver(out bool worked)
    {
        if (this._delivery.IsEmpty)
        {
            worked = !this._stopped;
            return this._stopped;
        }
        worked = this._delivery.Send(this.Ports.Events);
        if (worked)
            this.Reactor();
        return true;
    }

    /// <summary>
    /// Serves the abort or the command that waits; returns whether the turn ends with it, with its
    /// <paramref name="error"/>. A refused Start returns the executor and the turn goes on.
    /// </summary>
    /// <param name="error">The error that ends the owner, null otherwise</param>
    /// <returns>Whether the turn ends with the command</returns>
    protected bool TakeCommand(out EndpointError? error)
    {
        error = null;
        if (this.Ports.Aborted)
        {
            error = this.Finish();
            return true;
        }
        if (!this.Ports.Commands.TryPop(out EndpointCommand command))
            return false;
        switch (command.Kind)
        {
            case EndpointCommandKind.Shutdown:
                error = this.Finish();
                return true;
            case EndpointCommandKind.Stop:
                error = this.Park(null, null) ?? this.Emit(EndpointEvent.Of(EndpointEventKind.Closed));
                return true;
            case EndpointCommandKind.QualifySink:
                // The ports send it to stdout alone
                error = this.Emit(EndpointEvent.Of(EndpointEventKind.QualifiedSink));
                return true;
            case EndpointCommandKind.Open:
                error = this.Emit(this.Open(command.Binding, out OpenedEndpoint endpoint) is { } refused
                    ? EndpointEvent.OpenFailed(refused)
                    : EndpointEvent.OpenedOk(endpoint));
                return true;
            case EndpointCommandKind.Start:
                Running executor = command.Executor;
                if (this.Running is not null || this.Bound is not { } bound
                    || executor.PositionSnapshot().Committed.Binding != bound)
                {
                    error = this.Emit(EndpointEvent.ParkedExecutor(
                        executor.Park(), null, EndpointError.Of(EndpointErrorKind.InvalidInput)));
                    return error is not null;
                }
                this.Start(executor);
                this.Running = executor;
                // The control loop may have served the executor after now: pump from the next
                // turn
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// The position of <paramref name="running"/> at <paramref name="now"/>, with the next number of the sequence
    /// </summary>
    /// <param name="running">The running executor</param>
    /// <param name="now">The time of the turn</param>
    /// <param name="sample">The position</param>
    /// <returns>The error once the sequence is exhausted, null otherwise</returns>
    protected EndpointError? Sample(Running running, MonotonicTime now, out PositionSample sample)
    {
        sample = default;
        if (this._sequence is not { } next)
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        sample = PositionSample.Of(next, now, running.PositionSnapshot());
        this._sequence = next.TryNext(out ObservationSeq following) ? following : null;
        return null;
    }

    /// <summary>
    /// Publishes the position of <paramref name="running"/> on <paramref name="lane"/>; a position is taken only when
    /// the lane has room for it
    /// </summary>
    /// <param name="lane">The lane of the ports</param>
    /// <param name="running">The running executor</param>
    /// <param name="now">The time of the turn</param>
    /// <param name="published">Whether the lane had room</param>
    /// <returns>The error once the sequence is exhausted, null otherwise</returns>
    protected EndpointError? Publish(
        SpscQueue<PositionSample> lane, Running running, MonotonicTime now, out bool published)
    {
        published = !lane.IsFull;
        if (!published)
            return null;
        if (this.Sample(running, now, out PositionSample sample) is { } error)
            return error;
        lane.TryPush(sample);
        this.Reactor();
        return null;
    }

    /// <summary>
    /// Queues <paramref name="endpointEvent"/> for the control loop and wakes it; fails when the outbox is full. Events
    /// are queued during the abort too: the control loop polls until the output thread ends.
    /// </summary>
    /// <param name="endpointEvent">The event</param>
    /// <returns>The error when the outbox is full, null otherwise</returns>
    protected EndpointError? Emit(EndpointEvent endpointEvent)
    {
        if (!this._delivery.Push(endpointEvent))
            return EndpointError.Of(EndpointErrorKind.Busy);
        this.Reactor();
        return null;
    }

    /// <summary>
    /// Closes the output and returns the executor with <paramref name="format"/> and <paramref name="failure"/>;
    /// without an executor, reports the failure if any
    /// </summary>
    /// <param name="format">The format the engine needs next, if any</param>
    /// <param name="failure">The failure that stops playback, if any</param>
    /// <returns>The error when the outbox is full, null otherwise</returns>
    protected EndpointError? Park(FormatNeed? format, EndpointError? failure)
    {
        // The output closes before the executor leaves this owner
        this.CloseOutput();
        if (this.Running is { } current)
        {
            this.Running = null;
            return this.Emit(EndpointEvent.ParkedExecutor(current.Park(), format, failure));
        }
        return failure is { } error ? this.Emit(EndpointEvent.FailedWith(error)) : null;
    }

    /// <summary>
    /// Ends the owner loop: closes the output, returns the executor and reports Closed and Stopped
    /// </summary>
    /// <returns>The error when the outbox is full, null otherwise</returns>
    protected virtual EndpointError? Finish()
    {
        Log.Write(LogComponent.Output, LogLevel.Info, $"close output");
        if (this.Park(null, null) is { } error)
            return error;
        // A Start still queued holds the executor: return it
        if (this.Ports.Commands.TryPop(out EndpointCommand command) && command.Kind == EndpointCommandKind.Start
            && this.Emit(EndpointEvent.ParkedExecutor(command.Executor.Park(), null, null)) is { } parkedError)
            return parkedError;
        this._stopped = true;
        return this.Emit(EndpointEvent.Of(EndpointEventKind.Closed))
               ?? this.Emit(EndpointEvent.Of(EndpointEventKind.Stopped));
    }

    #endregion

    #region Properties

    /// <summary>
    /// The lanes to the control loop
    /// </summary>
    protected abstract EndpointPorts Ports { get; }

    /// <summary>
    /// The binding of the open output; null while it is closed
    /// </summary>
    protected abstract OutputBinding? Bound { get; }

    /// <summary>
    /// Wakes the control loop
    /// </summary>
    protected Action Reactor { get; }

    /// <summary>
    /// The running render executor, during playback
    /// </summary>
    protected Running? Running { get; private set; }

    #endregion
}
