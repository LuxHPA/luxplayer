// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Player.Outputs;
using System.Buffers.Binary;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Shared fixtures of the engine tests: render storage, a renderer that only ingests, and the segment descriptors
/// </summary>
internal static class TestSupport
{
    #region Static fields

    /// <summary>
    /// The control clock's origin, for tests that never move it
    /// </summary>
    public static readonly MonotonicTime Start = default;

    #endregion

    #region Public methods

    /// <summary>
    /// Writes <paramref name="frames"/> starting at frame <paramref name="offset"/> of the leased slot; false, writing
    /// nothing, when they would go past the slot's capacity
    /// </summary>
    public static bool TryWriteFrames(this PcmProducerLease lease, PcmFrames offset, ReadOnlySpan<CanonicalPcmFrame> frames)
    {
        Span<byte> target = lease.Samples;
        ulong length = (ulong)target.Length;

        if (offset.Value > length / 8 || (ulong)frames.Length * 8 > length - offset.Value * 8)
            return false;
        target = target.Slice((int)(offset.Value * 8));
        for (int index = 0; index < frames.Length; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(target.Slice(index * 8), frames[index].Left);
            BinaryPrimitives.WriteInt32LittleEndian(target.Slice(index * 8 + 4), frames[index].Right);
        }
        return true;
    }

    /// <summary>
    /// Receives the queued records as a renderer does, then gives the receiver back free
    /// </summary>
    public static void Ingest(ValidatedPoolLayout layout, PoolReceiver receiver)
    {
        RenderStorage storage = RenderStorage(layout);

        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Software, out Renderer? renderer));
        for (int index = 0; index < 8; index++)
            Assert.Null(renderer.Service(out _));
        renderer.Dispose();
        Assert.Null(storage.RecoverTimelineNonRt(receiver));
    }

    /// <summary>
    /// A PCM segment of playback epoch 1 at 48 kHz with 20 valid bits and no transition
    /// </summary>
    public static SegmentDescriptor PcmDescriptor(ulong id)
    {
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        Assert.Null(ValidBits.Create(20, out ValidBits bits));
        return new SegmentDescriptor(new SegmentId(id), new PlaybackEpoch(1), new CanonicalPcmFormat(rate, bits));
    }

    /// <summary>
    /// The PCM binding of <paramref name="endpoint"/> at <paramref name="rate"/>
    /// </summary>
    public static OutputBinding PcmBinding(ulong endpoint = 1, uint rate = 48_000)
    {
        Assert.Null(SampleRate.Create(rate, out SampleRate sampleRate));
        return OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(endpoint), sampleRate));
    }

    /// <summary>
    /// Binds <paramref name="renderer"/> to <paramref name="endpoint"/> at <paramref name="rate"/>
    /// </summary>
    public static void Bind(this Rig renderer, ulong endpoint, uint rate = 48_000) =>
        Assert.Null(renderer.BindEndpoint(PcmBinding(endpoint, rate)));

    /// <summary>
    /// The PCM lease of an ordinary slot for the active PCM segment
    /// </summary>
    public static PcmProducerLease PcmLease(PoolProducer producer)
    {
        Assert.Null(producer.Acquire(out AudioWriteLease lease));
        Assert.False(lease.IsDsd);
        return lease.Pcm;
    }

    /// <summary>
    /// The DSD lease of an ordinary slot for the active DSD segment
    /// </summary>
    public static DsdProducerLease DsdLease(PoolProducer producer)
    {
        Assert.Null(producer.Acquire(out AudioWriteLease lease));
        Assert.True(lease.IsDsd);
        return lease.Dsd;
    }

    /// <summary>
    /// Control queues large enough that a test never waits on their capacity
    /// </summary>
    public static ControlStorage ControlStorage()
    {
        Assert.Null(LuxHPA.Player.Engine.ControlStorage.Create(
            new ControlLimits(new RecordCount(64), new RecordCount(64)), out ControlStorage? storage));
        return storage;
    }

    /// <summary>
    /// Plays the queued PCM records on a running renderer bound to <paramref name="binding"/>, committing every batch
    /// in full, then gives the receiver back free
    /// </summary>
    public static void PlayPcm(ValidatedPoolLayout layout, PoolReceiver receiver, OutputBinding binding)
    {
        RenderStorage storage = RenderStorage(layout);

        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), binding.Endpoint, VolumeMode.Fixed, out Renderer? attached));
        using (Rig renderer = Rig.Create(attached))
        {
            Assert.Null(renderer.BindEndpoint(binding));
            for (int index = 0; index < 16; index++)
            {
                Assert.Null(renderer.Prepare(new PrepareRequest(binding, PrepareMode.Content, binding.Frames(1)), out PrepareResult result));
                if (result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd)
                {
                    PreparedBatch batch = result.Batch.Pcm;
                    Assert.Null(renderer.Commit(batch.Plan.Id, binding, OutputFrames.Pcm(new PcmFrames((ulong)batch.Samples.Length)), out _));
                }
            }
        }
        Assert.Null(storage.RecoverTimelineNonRt(receiver));
    }

    /// <summary>
    /// Releases the software hold a renderer attaches with: a Resume at sequence 0, pumped while parked until it is
    /// applied
    /// </summary>
    public static void Release(ControlOwner owner, Parked parked)
    {
        OrderedControl resume = new OrderedControl(owner.Context.Playback, new CommandSeq(0), OrderedAction.FromExecution(ExecutionAction.Resume));

        Assert.Null(owner.TrySend(resume));
        for (int index = 0; index < 8; index++)
        {
            Assert.Null(parked.Pump(out _));
            while (true)
            {
                Assert.Null(owner.PollAck(out InvalidationAck? ack));
                if (ack is null)
                    break;
            }
            if (parked.ExecutionSnapshot().LastOrderedApplied == new CommandSeq(0))
                return;
        }
        Assert.Fail("the Resume that releases the renderer was not applied");
    }

    /// <summary>
    /// Starts <paramref name="parked"/> for <paramref name="control"/>
    /// </summary>
    /// <param name="control">The owner of the controls</param>
    /// <param name="parked">The parked executor</param>
    /// <returns>The running executor</returns>
    public static Running StartParked(ControlOwner control, Parked parked)
    {
        Assert.Null(parked.Start(control, out Running running));
        return running;
    }

    /// <summary>
    /// One turn of <paramref name="owner"/> at <paramref name="now"/>, which must succeed
    /// </summary>
    /// <param name="owner">The owner</param>
    /// <param name="now">The time of the turn</param>
    /// <returns>Whether the turn did any work</returns>
    public static bool Step(EndpointOwner owner, MonotonicTime now = default)
    {
        Assert.Null(owner.Step(now, out bool worked));
        return worked;
    }

    /// <summary>
    /// Asks <paramref name="owner"/> to open its output at <paramref name="binding"/>
    /// </summary>
    /// <param name="owner">The owner</param>
    /// <param name="ports">The ports of the owner</param>
    /// <param name="binding">The binding to open</param>
    /// <returns>The answer of the owner</returns>
    public static EndpointEvent OpenOutput(EndpointOwner owner, EndpointPorts ports, OutputBinding binding)
    {
        Assert.True(ports.TrySend(EndpointCommand.Open(binding)));
        Step(owner);
        Step(owner);
        EndpointEvent? opened = ports.Poll();
        Assert.Equal(EndpointEventKind.Opened, opened?.Kind);
        return opened!.Value;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Render storage for one renderer over <paramref name="layout"/>, with limits no test reaches
    /// </summary>
    private static RenderStorage RenderStorage(ValidatedPoolLayout layout)
    {
        Assert.Null(LuxHPA.Player.Engine.RenderStorage.Create(
            layout, new RenderLimits(new PcmFrames(1), new RecordCount(8), new DsdBits(128)), out RenderStorage? storage));
        return storage;
    }

    #endregion
}

/// <summary>
/// Drives a renderer the way the outputs do: wrapped by the control queues, bound while parked, prepared and committed
/// while running, with every execution command, gain and invalidation sent through the control owner and applied by a
/// pump. It starts running as soon as it is bound: the first binding releases the software hold with a Resume at
/// sequence 0. Disposing it disposes the renderer.
/// </summary>
internal sealed class Rig : IDisposable
{
    #region Fields

    /// <summary>
    /// Controls set before the first binding, sent after the releasing Resume
    /// </summary>
    private readonly List<OrderedAction> _beforeBinding = new List<OrderedAction>();

    /// <summary>
    /// The executor while parked
    /// </summary>
    private Parked _parked;

    /// <summary>
    /// The executor while running
    /// </summary>
    private Running _running;

    /// <summary>
    /// The executor is running
    /// </summary>
    private bool _isRunning;

    /// <summary>
    /// Sequence of the next ordered command
    /// </summary>
    private ulong _nextSequence;

    /// <summary>
    /// Id of the next invalidation
    /// </summary>
    private ulong _nextInvalidation = 1;

    /// <summary>
    /// The releasing Resume was sent
    /// </summary>
    private bool _resumed;

    #endregion

    #region Constructor

    /// <summary>
    /// A rig over the renderer <paramref name="parked"/> holds, controlled through <paramref name="owner"/>
    /// </summary>
    private Rig(ControlOwner owner, Parked parked)
    {
        this.Owner = owner;
        this._parked = parked;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Wraps <paramref name="renderer"/> with control queues of its own
    /// </summary>
    public static Rig Create(Renderer renderer)
    {
        ControlParts parts = TestSupport.ControlStorage().Split();
        Rig rig;

        Assert.Null(parts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        rig = new Rig(owner, parked);
        if (owner.Context.Binding is not null)
            rig.ReleaseHold();
        return rig;
    }

    /// <summary>
    /// Sends an execution command and pumps it
    /// </summary>
    public ControlError? SubmitExecution(ExecutionCommand command) =>
        this.SendOrdered(new OrderedControl(command.Playback, command.Sequence, OrderedAction.FromExecution(command.Action)));

    /// <summary>
    /// Queues an execution command without pumping it
    /// </summary>
    public ControlError? QueueExecution(ExecutionCommand command)
    {
        this._nextSequence = Math.Max(this._nextSequence, command.Sequence.Value + 1);
        return this.Owner.TrySend(new OrderedControl(command.Playback, command.Sequence, OrderedAction.FromExecution(command.Action)));
    }

    /// <summary>
    /// Sets the gain, sent after the Resume when the rig is not bound yet
    /// </summary>
    public void SetPcmControls(PcmControls controls)
    {
        OrderedAction action = OrderedAction.FromPcm(controls);

        if (this._resumed)
            Assert.Null(this.Send(action));
        else
            this._beforeBinding.Add(action);
    }

    /// <summary>
    /// Binds the renderer while parked, then runs it
    /// </summary>
    public ControlError? BindEndpoint(OutputBinding binding)
    {
        if (this.Pump() is { } error)
            return error;
        if (this._isRunning)
        {
            this._parked = this._running.Park();
            this._isRunning = false;
        }
        if (this._parked.Bind(this.Owner, binding) is { } bind)
            return bind;
        this.ReleaseHold();
        return null;
    }

    /// <summary>
    /// Publishes an invalidation through the owner and pumps it to its acknowledgement
    /// </summary>
    public ControlError? Invalidate(PlaybackEpoch playback, EndpointEpoch endpoint, CommandSeq? cutoff)
    {
        InvalidationRequest request = new InvalidationRequest(new InvalidationSeq(this._nextInvalidation), playback, endpoint, cutoff);

        this._nextInvalidation++;
        if (this.Owner.Invalidate(request, out _) is { } error)
            return error;
        return this.Pump();
    }

    /// <summary>
    /// Moves to a later endpoint epoch, cutting off every command admitted so far
    /// </summary>
    public ControlError? InvalidateEndpoint(EndpointEpoch epoch) =>
        this.Invalidate(this.Owner.Context.Playback, epoch, this.Owner.AdmittedSequence.MaxOptional(this.Owner.Cutoff));

    /// <summary>
    /// Moves to a later playback epoch, cutting off every command admitted so far. The renderer holds again until a
    /// Resume of the new epoch.
    /// </summary>
    public ControlError? InvalidatePlayback(PlaybackEpoch epoch) =>
        this.Invalidate(epoch, this.Owner.Context.Endpoint, this.Owner.AdmittedSequence.MaxOptional(this.Owner.Cutoff));

    /// <summary>
    /// Prepares at the rig's time
    /// </summary>
    public RenderError? Prepare(PrepareRequest request, out PrepareResult result) => this.PrepareAt(request, this.Now, out result);

    /// <summary>
    /// Pumps, then prepares at <paramref name="now"/>. A time earlier than the last one reaches the renderer, which
    /// refuses it.
    /// </summary>
    public RenderError? PrepareAt(PrepareRequest request, MonotonicTime now, out PrepareResult result)
    {
        if (now > this.Now)
            this.Now = now;
        Assert.Null(this.Pump());
        return this.Running().PrepareAt(request, now, out result);
    }

    /// <summary>
    /// Commits on the running renderer
    /// </summary>
    public CommitError? Commit(BatchId batch, OutputBinding binding, OutputFrames frames, out CommitResult result) =>
        this.Running().Commit(batch, binding, frames, out result);

    /// <summary>
    /// Housekeeping on the renderer in its current stage
    /// </summary>
    public RenderError? Service(out WorkProgress progress) =>
        this._isRunning ? this._running.Service(out progress) : this._parked.Service(out progress);

    /// <summary>
    /// Position, buffered content and binding
    /// </summary>
    public RenderSnapshot Snapshot() => this._isRunning ? this._running.Snapshot() : this._parked.Snapshot();

    /// <summary>
    /// Execution state and last applied commands
    /// </summary>
    public ExecutionSnapshot ExecutionSnapshot() => this._isRunning ? this._running.ExecutionSnapshot() : this._parked.ExecutionSnapshot();

    /// <summary>
    /// The position view
    /// </summary>
    public AudioPositionSnapshot PositionSnapshot() => this._isRunning ? this._running.PositionSnapshot() : this._parked.PositionSnapshot();

    /// <summary>
    /// The front availability
    /// </summary>
    public FrontAvailability FrontAvailability() => this._isRunning ? this._running.FrontAvailability() : this._parked.FrontAvailability();

    /// <summary>
    /// Records a clock observation on the running renderer
    /// </summary>
    public ClockObservationError? ObserveClock(ClockObservation observation) => this.Running().ObserveClock(observation);

    /// <summary>
    /// Disposes the renderer
    /// </summary>
    public void Dispose()
    {
        if (this._isRunning)
            this._running.Dispose();
        else
            this._parked.Dispose();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Runs the renderer and sends the Resume that releases its software hold, then the controls set before
    /// </summary>
    private void ReleaseHold()
    {
        this.StartRunning();
        if (this._resumed)
            return;
        this._resumed = true;
        Assert.Null(this.Send(OrderedAction.FromExecution(ExecutionAction.Resume)));
        foreach (OrderedAction action in this._beforeBinding)
            Assert.Null(this.Send(action));
        this._beforeBinding.Clear();
    }

    /// <summary>
    /// Starts the renderer if it is parked
    /// </summary>
    private void StartRunning()
    {
        if (this._isRunning)
            return;
        Assert.Null(this._parked.Start(this.Owner, out this._running));
        this._isRunning = true;
    }

    /// <summary>
    /// The running renderer, started if it was parked
    /// </summary>
    private Running Running()
    {
        this.StartRunning();
        return this._running;
    }

    /// <summary>
    /// Pumps until the control queues hold nothing that can be applied now
    /// </summary>
    private ControlError? Pump()
    {
        while (true)
        {
            ControlError? error = this._isRunning
                ? this._running.PumpAt(this.Now, out PumpProgress progress)
                : this._parked.PumpAt(this.Now, out progress);

            if (error is not null)
                return error;
            while (true)
            {
                if (this.Owner.PollAck(out InvalidationAck? ack) is { } ackError)
                    return ackError;
                if (ack is null)
                    break;
            }
            if (!progress.Pending || progress.Work.Value == 0)
                return null;
        }
    }

    /// <summary>
    /// Sends an ordered control with the next sequence and pumps it
    /// </summary>
    private ControlError? Send(OrderedAction action) =>
        this.SendOrdered(new OrderedControl(this.Owner.Context.Playback, new CommandSeq(this._nextSequence), action));

    /// <summary>
    /// Sends <paramref name="command"/> and pumps it
    /// </summary>
    private ControlError? SendOrdered(OrderedControl command)
    {
        this._nextSequence = Math.Max(this._nextSequence, command.Sequence.Value + 1);
        if (this.Owner.TrySend(command) is { } error)
            return error;
        return this.Pump();
    }

    #endregion

    #region Properties

    /// <summary>
    /// The control owner of the wrapped renderer
    /// </summary>
    public ControlOwner Owner { get; }

    /// <summary>
    /// The control time pumps and prepares use
    /// </summary>
    private MonotonicTime Now { get; set; }

    #endregion
}

/// <summary>
/// Execution action for the renderer, tagged with its playback epoch and command sequence
/// </summary>
/// <param name="Playback">Playback epoch the command belongs to</param>
/// <param name="Sequence">Command sequence; it must be above every one admitted before</param>
/// <param name="Action">What to do</param>
internal readonly record struct ExecutionCommand(PlaybackEpoch Playback, CommandSeq Sequence, ExecutionAction Action);
