// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Outputs;

/// <summary>
/// What an <see cref="EndpointError"/> reports
/// </summary>
internal enum EndpointErrorKind
{
    /// <summary>
    /// A call of the output library failed
    /// </summary>
    Native,
    /// <summary>
    /// A command out of sequence, a value the output cannot use, or an inconsistent
    /// state
    /// </summary>
    InvalidInput,
    /// <summary>
    /// A command that needs the output idle while it is open, or a full event
    /// queue
    /// </summary>
    Busy,
    /// <summary>
    /// The engine refused a control
    /// </summary>
    Control,
    /// <summary>
    /// The engine failed to render
    /// </summary>
    Render,
    /// <summary>
    /// Packing a batch into the opened representation failed
    /// </summary>
    Packing,
    /// <summary>
    /// The engine refused to commit the frames the output took
    /// </summary>
    Commit,
    /// <summary>
    /// The engine rejected a clock observation
    /// </summary>
    Clock,
    /// <summary>
    /// When the frames drained before a format change play is unknown, or the ring did not
    /// play out within the drain timeout
    /// </summary>
    CompletionUnavailable,
    /// <summary>
    /// The ring reported more frames written than it was given
    /// </summary>
    PartialFrame,
    /// <summary>
    /// Hardware volume was asked for and the output has no hardware control
    /// </summary>
    Volume,
    /// <summary>
    /// The device takes no PCM rate the open accepts
    /// </summary>
    NoRate,
}

/// <summary>
/// An output failure, from the output library or from the owner and the output coordinator
/// </summary>
internal readonly record struct EndpointError
{
    /// <summary>
    /// An error of <paramref name="kind"/> with the reason of its kind
    /// </summary>
    /// <param name="kind">What failed</param>
    /// <param name="native">The reason of <see cref="EndpointErrorKind.Native"/></param>
    /// <param name="control">The reason of <see cref="EndpointErrorKind.Control"/></param>
    /// <param name="render">The reason of <see cref="EndpointErrorKind.Render"/></param>
    /// <param name="packing">The reason of <see cref="EndpointErrorKind.Packing"/></param>
    /// <param name="commit">The reason of <see cref="EndpointErrorKind.Commit"/></param>
    private EndpointError(
        EndpointErrorKind kind, OutputFailure native, ControlError control, RenderError render, PcmPackingError packing,
        CommitError commit)
    {
        this.Kind = kind;
        this.Native = native;
        this.Control = control;
        this.Render = render;
        this.Packing = packing;
        this.Commit = commit;
    }

    /// <summary>
    /// An error without a nested reason
    /// </summary>
    /// <param name="kind">What failed</param>
    /// <returns>The error</returns>
    public static EndpointError Of(EndpointErrorKind kind) => new EndpointError(kind, default, default, default, default, default);

    /// <summary>
    /// The drain before a format change has no known end; <paramref name="reopens"/> on
    /// the backends that reopen after it
    /// </summary>
    /// <param name="reopens">Whether the backend reopens after it</param>
    /// <returns>The error</returns>
    public static EndpointError CompletionUnavailable(bool reopens) =>
        new EndpointError(EndpointErrorKind.CompletionUnavailable, default, default, default, default, default)
        {
            CompletionReopens = reopens,
        };

    /// <summary>
    /// A call of the output library failed
    /// </summary>
    /// <param name="failure">The failure of the library</param>
    /// <returns>The error</returns>
    public static EndpointError FromNative(OutputFailure failure) =>
        new EndpointError(EndpointErrorKind.Native, failure, default, default, default, default);

    /// <summary>
    /// The engine refused a control
    /// </summary>
    /// <param name="error">The refusal of the engine</param>
    /// <returns>The error</returns>
    public static EndpointError FromControl(ControlError error) =>
        new EndpointError(EndpointErrorKind.Control, default, error, default, default, default);

    /// <summary>
    /// The engine failed to render
    /// </summary>
    /// <param name="error">The failure of the renderer</param>
    /// <returns>The error</returns>
    public static EndpointError FromRender(RenderError error) =>
        new EndpointError(EndpointErrorKind.Render, default, default, error, default, default);

    /// <summary>
    /// Packing a batch failed
    /// </summary>
    /// <param name="error">The failure of the packer</param>
    /// <returns>The error</returns>
    public static EndpointError FromPacking(PcmPackingError error) =>
        new EndpointError(EndpointErrorKind.Packing, default, default, default, error, default);

    /// <summary>
    /// The engine refused a commit
    /// </summary>
    /// <param name="error">The refusal of the engine</param>
    /// <returns>The error</returns>
    public static EndpointError FromCommit(CommitError error) =>
        new EndpointError(EndpointErrorKind.Commit, default, default, default, default, error);

    /// <summary>
    /// What failed
    /// </summary>
    public EndpointErrorKind Kind { get; }

    /// <summary>
    /// The library's failure, for <see cref="EndpointErrorKind.Native"/>
    /// </summary>
    private OutputFailure Native { get; }

    /// <summary>
    /// The reason of <see cref="EndpointErrorKind.Control"/>
    /// </summary>
    private ControlError Control { get; }

    /// <summary>
    /// The reason of <see cref="EndpointErrorKind.Render"/>
    /// </summary>
    private RenderError Render { get; }

    /// <summary>
    /// The reason of <see cref="EndpointErrorKind.Packing"/>
    /// </summary>
    private PcmPackingError Packing { get; }

    /// <summary>
    /// The reason of <see cref="EndpointErrorKind.Commit"/>
    /// </summary>
    private CommitError Commit { get; }

    /// <summary>
    /// Whether the backend reopens after <see cref="EndpointErrorKind.CompletionUnavailable"/>
    /// </summary>
    private bool CompletionReopens { get; init; }

    /// <summary>
    /// Whether the output is closed and reopened after this failure, keeping buffer and
    /// position: the library reports the output lost, which Core Audio, WASAPI and ASIO do on any
    /// failure of their stream, ALSA and OSS when the device is gone; or the drain before a
    /// format change has no known end on a backend other than OSS
    /// </summary>
    public bool Reopens => this.Kind switch
    {
        EndpointErrorKind.Native => this.Native.Status == OutputStatus.Lost,
        EndpointErrorKind.CompletionUnavailable => this.CompletionReopens,
        _ => false,
    };

    /// <summary>
    /// The cause in readable form, for logs and the reports of the control loop
    /// </summary>
    /// <returns>The cause</returns>
    public override string ToString() => this.Kind switch
    {
        EndpointErrorKind.Native => this.Native.Message,
        EndpointErrorKind.NoRate => "the device supports no PCM sample rate",
        EndpointErrorKind.Control => $"output: {this.Control}",
        EndpointErrorKind.Render => $"output: {this.Render}",
        EndpointErrorKind.Packing => $"output: {this.Packing}",
        EndpointErrorKind.Commit => $"output: {this.Commit}",
        _ => $"output: {this.Kind}",
    };
}

/// <summary>
/// What the output actually opened
/// </summary>
/// <param name="Binding">The binding the output was opened at, which the engine must hold for
/// playback on it.</param>
/// <param name="StartFrames">The content the engine buffers before starting or resuming on this
/// output.</param>
/// <param name="Native">What the output library applied, its latency as it stands now; null for
/// stdout.</param>
internal sealed record OpenedEndpoint(OutputBinding Binding, OutputFrames StartFrames, OpenedOutput? Native);

/// <summary>
/// Playback position captured by an output owner together with the control context it
/// was taken in, published to the control loop through a ring
/// </summary>
/// <param name="Sequence">Order of the capture among those of the owner</param>
/// <param name="CapturedAt">When the owner took the sample, on the session's monotonic
/// clock.</param>
/// <param name="Context">The playback, endpoint and binding the position was committed
/// under.</param>
/// <param name="Position">The playback position at <paramref name="CapturedAt"/></param>
internal readonly record struct PositionSample(
    ObservationSeq Sequence, MonotonicTime CapturedAt, ControlContext Context, AudioPositionSnapshot Position)
{
    /// <summary>
    /// The sample of <paramref name="position"/> at <paramref name="now"/>, in the
    /// context the position was committed under
    /// </summary>
    /// <param name="sequence">The order of the capture</param>
    /// <param name="now">When the sample is taken</param>
    /// <param name="position">The playback position</param>
    /// <returns>The sample</returns>
    public static PositionSample Of(ObservationSeq sequence, MonotonicTime now, AudioPositionSnapshot position) =>
        new PositionSample(sequence, now,
            new ControlContext(position.Committed.Playback, position.Committed.Endpoint, position.Committed.Binding),
            position);
}

/// <summary>
/// What an <see cref="EndpointCommand"/> asks
/// </summary>
internal enum EndpointCommandKind
{
    /// <summary>
    /// Asks the stdout owner to confirm it is ready; answered by
    /// <see cref="EndpointEventKind.QualifiedSink"/>
    /// </summary>
    QualifySink,
    /// <summary>
    /// Opens the output at the binding; answered by
    /// <see cref="EndpointEventKind.Opened"/>
    /// </summary>
    Open,
    /// <summary>
    /// Hands over the running render executor and starts playback on the opened
    /// output
    /// </summary>
    Start,
    /// <summary>
    /// Closes the output, returning any executor; answered by
    /// <see cref="EndpointEventKind.Closed"/>
    /// </summary>
    Stop,
    /// <summary>
    /// Stops, then ends the owner loop with <see cref="EndpointEventKind.Stopped"/>
    /// </summary>
    Shutdown,
}

/// <summary>
/// Request from the control loop to the output thread
/// </summary>
internal readonly record struct EndpointCommand
{
    /// <summary>
    /// A command of <paramref name="kind"/> with its data
    /// </summary>
    /// <param name="kind">What the command asks</param>
    /// <param name="binding">The binding of an open</param>
    /// <param name="executor">The executor of a start</param>
    private EndpointCommand(EndpointCommandKind kind, OutputBinding binding, Running executor)
    {
        this.Kind = kind;
        this.Binding = binding;
        this.Executor = executor;
    }

    /// <summary>
    /// A command without data
    /// </summary>
    /// <param name="kind">What the command asks</param>
    /// <returns>The command</returns>
    public static EndpointCommand Of(EndpointCommandKind kind) => new EndpointCommand(kind, default, default);

    /// <summary>
    /// Opens the output at <paramref name="binding"/>
    /// </summary>
    /// <param name="binding">The binding to open</param>
    /// <returns>The command</returns>
    public static EndpointCommand Open(OutputBinding binding) => new EndpointCommand(EndpointCommandKind.Open, binding, default);

    /// <summary>
    /// Hands over <paramref name="executor"/>
    /// </summary>
    /// <param name="executor">The running executor</param>
    /// <returns>The command</returns>
    public static EndpointCommand Start(Running executor) => new EndpointCommand(EndpointCommandKind.Start, default, executor);

    /// <summary>
    /// What the command asks
    /// </summary>
    public EndpointCommandKind Kind { get; }

    /// <summary>
    /// The binding of <see cref="EndpointCommandKind.Open"/>
    /// </summary>
    public OutputBinding Binding { get; }

    /// <summary>
    /// The executor of <see cref="EndpointCommandKind.Start"/>
    /// </summary>
    public Running Executor { get; }
}

/// <summary>
/// What an <see cref="EndpointEvent"/> reports
/// </summary>
internal enum EndpointEventKind
{
    /// <summary>
    /// Answers <see cref="EndpointCommandKind.QualifySink"/>
    /// </summary>
    QualifiedSink,
    /// <summary>
    /// Answers <see cref="EndpointCommandKind.Open"/> with the opened output or the
    /// failure
    /// </summary>
    Opened,
    /// <summary>
    /// The open output as it stands after its latency changed
    /// </summary>
    Changed,
    /// <summary>
    /// Returns the executor taken by <see cref="EndpointCommandKind.Start"/>, with the
    /// format the next stream needs when playback stopped for a format change, and the failure
    /// when it stopped on an error
    /// </summary>
    Parked,
    /// <summary>
    /// A failure while no executor was held
    /// </summary>
    Failed,
    /// <summary>
    /// Answers <see cref="EndpointCommandKind.Stop"/>, once playback has stopped and any
    /// executor was returned
    /// </summary>
    Closed,
    /// <summary>
    /// The owner loop has ended
    /// </summary>
    Stopped,
}

/// <summary>
/// Report from the output thread
/// </summary>
internal readonly record struct EndpointEvent
{
    /// <summary>
    /// An event of <paramref name="kind"/> with its data
    /// </summary>
    /// <param name="kind">What the event reports</param>
    /// <param name="opened">The opened output</param>
    /// <param name="executor">The returned executor</param>
    /// <param name="format">The format the engine needs next</param>
    /// <param name="failure">The failure</param>
    private EndpointEvent(
        EndpointEventKind kind, OpenedEndpoint? opened, Parked executor, FormatNeed? format, EndpointError? failure)
    {
        this.Kind = kind;
        this.Opened = opened;
        this.Executor = executor;
        this.Format = format;
        this.Failure = failure;
    }

    /// <summary>
    /// An event without data
    /// </summary>
    /// <param name="kind">What the event reports</param>
    /// <returns>The event</returns>
    public static EndpointEvent Of(EndpointEventKind kind) => new EndpointEvent(kind, null, default, null, null);

    /// <summary>
    /// The output opened as <paramref name="opened"/>
    /// </summary>
    /// <param name="opened">The opened output</param>
    /// <returns>The event</returns>
    public static EndpointEvent OpenedOk(OpenedEndpoint opened) =>
        new EndpointEvent(EndpointEventKind.Opened, opened, default, null, null);

    /// <summary>
    /// The open output changed its latency: it stands as <paramref name="opened"/>
    /// </summary>
    /// <param name="opened">The open output as it stands now</param>
    /// <returns>The event</returns>
    public static EndpointEvent ChangedTo(OpenedEndpoint opened) =>
        new EndpointEvent(EndpointEventKind.Changed, opened, default, null, null);

    /// <summary>
    /// The open failed with <paramref name="failure"/>
    /// </summary>
    /// <param name="failure">The failure of the open</param>
    /// <returns>The event</returns>
    public static EndpointEvent OpenFailed(EndpointError failure) =>
        new EndpointEvent(EndpointEventKind.Opened, null, default, null, failure);

    /// <summary>
    /// The executor comes back
    /// </summary>
    /// <param name="executor">The returned executor</param>
    /// <param name="format">The format the engine needs next, when playback stopped for a format change</param>
    /// <param name="failure">The failure that stopped playback, if any</param>
    /// <returns>The event</returns>
    public static EndpointEvent ParkedExecutor(Parked executor, FormatNeed? format, EndpointError? failure) =>
        new EndpointEvent(EndpointEventKind.Parked, null, executor, format, failure);

    /// <summary>
    /// A failure while no executor was held
    /// </summary>
    /// <param name="failure">The failure</param>
    /// <returns>The event</returns>
    public static EndpointEvent FailedWith(EndpointError failure) =>
        new EndpointEvent(EndpointEventKind.Failed, null, default, null, failure);

    /// <summary>
    /// What the event reports
    /// </summary>
    public EndpointEventKind Kind { get; }

    /// <summary>
    /// The opened output of a successful <see cref="EndpointEventKind.Opened"/> and of
    /// <see cref="EndpointEventKind.Changed"/>
    /// </summary>
    public OpenedEndpoint? Opened { get; }

    /// <summary>
    /// The executor of <see cref="EndpointEventKind.Parked"/>
    /// </summary>
    public Parked Executor { get; }

    /// <summary>
    /// The format the engine needs next, for <see cref="EndpointEventKind.Parked"/>
    /// </summary>
    public FormatNeed? Format { get; }

    /// <summary>
    /// The failure of <see cref="EndpointEventKind.Parked"/>,
    /// <see cref="EndpointEventKind.Failed"/> and a failed <see cref="EndpointEventKind.Opened"/>
    /// </summary>
    public EndpointError? Failure { get; }
}

/// <summary>
/// Events waiting for the event lane, oldest first, at most the capacity: room for
/// Parked, Closed and Stopped, so a full lane holds them without blocking a turn
/// </summary>
internal sealed class Outbox
{
    #region Fields

    /// <summary>
    /// The queued events, oldest first
    /// </summary>
    private readonly EndpointEvent[] _events;

    /// <summary>
    /// The events queued
    /// </summary>
    private int _count;

    #endregion

    #region Constructor

    /// <summary>
    /// An empty outbox of <paramref name="capacity"/> events
    /// </summary>
    /// <param name="capacity">The most events queued</param>
    public Outbox(int capacity)
    {
        this._events = new EndpointEvent[capacity];
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Queues <paramref name="endpointEvent"/> after the others; false when every slot is
    /// taken
    /// </summary>
    /// <param name="endpointEvent">The event</param>
    /// <returns>Whether the event was queued</returns>
    public bool Push(EndpointEvent endpointEvent)
    {
        if (this._count == this._events.Length)
            return false;
        this._events[this._count++] = endpointEvent;
        return true;
    }

    /// <summary>
    /// Sends the oldest event; false when nothing waits or the lane is full
    /// </summary>
    /// <param name="lane">The event lane</param>
    /// <returns>Whether an event was sent</returns>
    public bool Send(SpscQueue<EndpointEvent> lane)
    {
        if (this._count == 0 || !lane.TryPush(this._events[0]))
            return false;
        Array.Copy(this._events, 1, this._events, 0, this._count - 1);
        this._events[--this._count] = default;
        return true;
    }

    #endregion

    #region Properties

    /// <summary>
    /// Whether no event waits
    /// </summary>
    public bool IsEmpty => this._count == 0;

    #endregion
}

/// <summary>
/// The control-loop end of the output thread, the same for the native output and
/// stdout: command and event lanes of one slot, the positions the owner publishes, the abort
/// flag and, for the native output, the hardware-volume client. The client is used by the side
/// that holds the render executor: the owner while it plays, the output coordinator while it is
/// parked.
/// </summary>
internal sealed class EndpointPorts
{
    #region Fields

    /// <summary>
    /// The commands of the control loop
    /// </summary>
    private readonly SpscQueue<EndpointCommand> _commands = new SpscQueue<EndpointCommand>(1);

    /// <summary>
    /// The events of the owner
    /// </summary>
    private readonly SpscQueue<EndpointEvent> _events = new SpscQueue<EndpointEvent>(1);

    /// <summary>
    /// The positions the owner publishes
    /// </summary>
    private readonly SpscQueue<PositionSample> _positions = new SpscQueue<PositionSample>(1);

    /// <summary>
    /// With stdout, the positions after each batch written in full; null for the native output
    /// </summary>
    private readonly SpscQueue<PositionSample>? _written;

    /// <summary>
    /// With stdout, the position at which the engine ran out of content; null for the native output
    /// </summary>
    private readonly SpscQueue<PositionSample>? _drains;

    /// <summary>
    /// Wakes the owner
    /// </summary>
    private readonly Action _wake;

    /// <summary>
    /// Whether the owner must shut down without a clean stop
    /// </summary>
    private bool _abort;

    #endregion

    #region Constructor

    /// <summary>
    /// Ports with the stdout lanes <paramref name="written"/> and <paramref name="drains"/>, or the native
    /// hardware-volume client <paramref name="volume"/>
    /// </summary>
    /// <param name="written">The written lane of stdout, null for the native output</param>
    /// <param name="drains">The drained lane of stdout, null for the native output</param>
    /// <param name="volume">The hardware-volume client of the native output, null for stdout</param>
    /// <param name="wake">Wakes the owner</param>
    private EndpointPorts(
        SpscQueue<PositionSample>? written, SpscQueue<PositionSample>? drains, VolumeClient? volume, Action wake)
    {
        this._written = written;
        this._drains = drains;
        this.Volume = volume;
        this._wake = wake;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Ports of a native output owner, with its hardware-volume client;
    /// <paramref name="wake"/> wakes the owner after a command or the abort
    /// </summary>
    /// <param name="volume">The hardware-volume client</param>
    /// <param name="wake">Wakes the owner</param>
    /// <returns>The ports</returns>
    public static EndpointPorts Native(VolumeClient volume, Action wake) => new EndpointPorts(null, null, volume, wake);

    /// <summary>
    /// Ports of the stdout owner, with its written and drained lanes;
    /// <paramref name="wake"/> wakes the owner after a command or the abort
    /// </summary>
    /// <param name="wake">Wakes the owner</param>
    /// <returns>The ports</returns>
    public static EndpointPorts Stdout(Action wake) =>
        // The written lane holds the batches completed between two reads by the control loop
        new EndpointPorts(new SpscQueue<PositionSample>(64), new SpscQueue<PositionSample>(1), null, wake);

    /// <summary>
    /// Sends <paramref name="command"/> without blocking; false when the lane is full,
    /// after <see cref="Abort"/> and for <see cref="EndpointCommandKind.QualifySink"/> to the
    /// native output
    /// </summary>
    /// <param name="command">The command</param>
    /// <returns>Whether the command was sent</returns>
    public bool TrySend(EndpointCommand command)
    {
        if (this.Aborted
            || (command.Kind == EndpointCommandKind.QualifySink && !this.IsStdout)
            || !this._commands.TryPush(command))
            return false;
        this._wake();
        return true;
    }

    /// <summary>
    /// Takes the next event of the output thread without waiting; null when none is
    /// there
    /// </summary>
    /// <returns>The event, null when none is there</returns>
    public EndpointEvent? Poll() => this._events.TryPop(out EndpointEvent endpointEvent) ? endpointEvent : null;

    /// <summary>
    /// The latest position the output thread published, if a new one is there
    /// </summary>
    /// <returns>The position, null when no new one is there</returns>
    public PositionSample? Position() => this._positions.TryPop(out PositionSample sample) ? sample : null;

    /// <summary>
    /// With stdout, the position after the latest batch written in full; null for the
    /// native output. At shutdown, a discarded batch counts the whole frames already
    /// written.
    /// </summary>
    /// <returns>The position, null when none is there</returns>
    public PositionSample? WrittenPosition()
    {
        PositionSample? latest = null;
        while (this._written is not null && this._written.TryPop(out PositionSample sample))
            latest = sample;
        return latest;
    }

    /// <summary>
    /// With stdout, the position at which the engine ran out of content once every
    /// committed byte was written; null for the native output
    /// </summary>
    /// <returns>The position, null when none is there</returns>
    public PositionSample? DrainedPosition() =>
        this._drains is not null && this._drains.TryPop(out PositionSample sample) ? sample : null;

    /// <summary>
    /// Makes the output thread shut down at its next turn, without a clean stop;
    /// commands sent afterwards are refused
    /// </summary>
    public void Abort()
    {
        Volatile.Write(ref this._abort, true);
        this._wake();
    }

    #endregion

    #region Properties

    /// <summary>
    /// The hardware-volume client of the native output; null for stdout
    /// </summary>
    public VolumeClient? Volume { get; }

    /// <summary>
    /// Whether these are the ports of the stdout owner
    /// </summary>
    private bool IsStdout => this._written is not null;

    /// <summary>
    /// The owner's end of the command lane
    /// </summary>
    internal SpscQueue<EndpointCommand> Commands => this._commands;

    /// <summary>
    /// The owner's end of the event lane
    /// </summary>
    internal SpscQueue<EndpointEvent> Events => this._events;

    /// <summary>
    /// The owner's end of the position lane
    /// </summary>
    internal SpscQueue<PositionSample> Positions => this._positions;

    /// <summary>
    /// The owner's end of the written lane of stdout
    /// </summary>
    internal SpscQueue<PositionSample>? Written => this._written;

    /// <summary>
    /// The owner's end of the drained lane of stdout
    /// </summary>
    internal SpscQueue<PositionSample>? Drains => this._drains;

    /// <summary>
    /// Whether <see cref="Abort"/> was called
    /// </summary>
    internal bool Aborted => Volatile.Read(ref this._abort);

    #endregion
}
