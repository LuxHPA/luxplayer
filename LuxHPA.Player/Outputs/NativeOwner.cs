// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.App;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Outputs;

/// <summary>
/// Outcome of one turn of the stream
/// </summary>
internal enum Progress
{
    /// <summary>
    /// Nothing to do until the next turn
    /// </summary>
    Idle,
    /// <summary>
    /// Frames went into the ring
    /// </summary>
    Written,
    /// <summary>
    /// A skip advanced without audio: the content must be requested at once
    /// </summary>
    Skipped,
    /// <summary>
    /// The ring played out before a format change: the output must be reopened
    /// </summary>
    Format,
    /// <summary>
    /// The engine moved to another binding
    /// </summary>
    Unbound,
}

/// <summary>
/// What the native owner asks the output library for, besides the rate
/// </summary>
/// <param name="Pcm">The PCM format to open in; 0 tries the backend's order. Android, whose drivers take one exact
/// representation, asks for each of <see cref="AndroidSettings.PcmOrder"/> until one opens.</param>
/// <param name="Dsd">The DSD storage a bitstream opens in</param>
/// <param name="Access">The access the configuration asks for</param>
/// <param name="Volume">Who applies the volume</param>
/// <param name="Backend">The backend of the output: ASIO holds two driver buffers of content
/// before starting or resuming, the others two device buffers, and each drains before a format
/// change in its own way.</param>
internal readonly record struct NativeRequests(uint Pcm, DsdFormat Dsd, Access Access, VolumeMode Volume, OutputTarget Backend);

/// <summary>
/// Bounds of the native owner loop
/// </summary>
/// <param name="MaximumFrames">Most frames packed and written in one batch</param>
/// <param name="OwnerPoll">Wait after a turn that did no work</param>
/// <param name="DrainTimeout">Longest drain before a format change, on every backend but Core Audio</param>
internal readonly record struct NativeLimits(uint MaximumFrames, TimeSpan OwnerPoll, TimeSpan DrainTimeout)
{
    /// <summary>
    /// A block per turn, a turn every 10 ms when idle, and 2 s to drain
    /// </summary>
    public static NativeLimits Default => new NativeLimits(AppConfig.Block, TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(2));
}

/// <summary>
/// The output open for playback: prepares batches, packs them in the opened
/// representation, writes them into the ring and commits what the ring took. Its position is
/// the frames the device presented since the start, the library's silence left out.
/// </summary>
internal sealed class NativeStream
{
    #region Fields

    /// <summary>
    /// The bounds of a batch and of the drain
    /// </summary>
    private readonly NativeLimits _limits;

    /// <summary>
    /// The backend, which decides how the ring drains before a format change
    /// </summary>
    private readonly OutputTarget _backend;

    /// <summary>
    /// The packed bytes of a batch
    /// </summary>
    private readonly byte[] _bytes;

    /// <summary>
    /// The bytes of a frame in the ring
    /// </summary>
    private readonly ulong _stride;

    /// <summary>
    /// The representation the ring holds
    /// </summary>
    private readonly OutputRepresentation _representation;

    /// <summary>
    /// Whether the next batch is silence
    /// </summary>
    private bool _silence;

    /// <summary>
    /// The engine's accepted transport at the start
    /// </summary>
    private ulong _transportBase;

    /// <summary>
    /// The frames written since the start
    /// </summary>
    private ulong _submitted;

    /// <summary>
    /// Whether the next observation breaks with the last one
    /// </summary>
    private bool _discontinuity = true;

    /// <summary>
    /// The presented position last reported, which never steps back
    /// </summary>
    private ulong? _presented;

    /// <summary>
    /// When the last observation was taken
    /// </summary>
    private MonotonicTime? _lastClock;

    /// <summary>
    /// The format the ring drains for; null while it does not drain
    /// </summary>
    private FormatNeed? _draining;

    /// <summary>
    /// When the drain began
    /// </summary>
    private MonotonicTime _drainingSince;

    #endregion

    #region Constructor

    /// <summary>
    /// A stream over <paramref name="output"/>, opened as <paramref name="opened"/>
    /// </summary>
    /// <param name="output">The open output</param>
    /// <param name="opened">What the output opened</param>
    /// <param name="representation">The representation the ring holds</param>
    /// <param name="limits">The bounds of a batch and of the drain</param>
    /// <param name="backend">The backend of the output</param>
    public NativeStream(
        IAudioOutput output, OpenedEndpoint opened, OutputRepresentation representation, NativeLimits limits, OutputTarget backend)
    {
        this.Output = output;
        this.Opened = opened;
        this._representation = representation;
        this._limits = limits;
        this._backend = backend;
        this._stride = output.Opened.FrameBytes;
        this._bytes = new byte[checked((int)(limits.MaximumFrames * this._stride))];
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Counts the position from the accepted transport of <paramref name="running"/>:
    /// playback starts, or restarts after the ring was dropped
    /// </summary>
    /// <param name="running">The running executor</param>
    public void Start(Running running)
    {
        this._transportBase = running.PositionSnapshot().Committed.AcceptedTransport.Count;
        this._submitted = 0;
        this._discontinuity = true;
    }

    /// <summary>
    /// Reports the presented position at the time the library took it, unless one was
    /// reported at that time or later, from the <paramref name="state"/> the library gave this turn
    /// or its <paramref name="failure"/>
    /// </summary>
    /// <param name="running">The running executor</param>
    /// <param name="now">The time of the turn</param>
    /// <param name="failure">The failure of the status read this turn</param>
    /// <param name="state">The status read this turn</param>
    /// <returns>The error, null when the observation was reported or dropped</returns>
    public EndpointError? Observe(Running running, MonotonicTime now, OutputFailure? failure, in OutputState state)
    {
        if (this._lastClock is { } last && last >= now)
            return null;
        if (this._discontinuity)
            this._presented = null;
        OutputBinding binding = this.Opened.Binding;
        Presentation presentation = Presentation.Unavailable;
        MonotonicTime observedAt = now;
        if (!this._discontinuity)
        {
            if (failure is { } statusFailure)
                return EndpointError.FromNative(statusFailure);
            if (this.Opened.Native is { } native
                && (native.LatencySeconds != state.LatencySeconds || native.LatencyFrames != state.LatencyFrames))
                this.Changed = this.Opened with
                {
                    Native = native with { LatencySeconds = state.LatencySeconds, LatencyFrames = state.LatencyFrames },
                };
            // The library took a position at TimeNs: the observation is that old on the clock of
            // the player, and one no newer than the last is dropped
            if (state.Presented is not null)
            {
                ulong nowNs = this.Output.NowNs;
                ulong age = nowNs - Math.Min(nowNs, state.TimeNs);
                observedAt = new MonotonicTime(now.Nanoseconds - Math.Min(now.Nanoseconds, age));
                if (this._lastClock is { } previous && previous >= observedAt)
                    return null;
            }
            // The library counts the silence it wrote on an empty ring among the frames
            // presented: the engine's frames are the others
            ulong? played = state.Presented is { } count ? count - Math.Min(count, state.SilencePresented) : null;
            if (played is { } n && n <= this._submitted && this._transportBase <= ulong.MaxValue - n)
            {
                // USB audio reports the delay at packet granularity, so the estimate can step
                // back by a microframe: keep the last one
                ulong frames = this._presented is { } kept ? Math.Max(kept, this._transportBase + n) : this._transportBase + n;
                this._presented = frames;
                presentation = state.Measured
                    ? Presentation.Measured(binding.Frames(frames))
                    : Presentation.Estimated(binding.Frames(frames));
            }
            else
            {
                this._discontinuity = true;
            }
        }
        if (running.ObserveClock(new ClockObservation(binding, observedAt, presentation, this._discontinuity)) is not null)
            return EndpointError.Of(EndpointErrorKind.Clock);
        this._lastClock = observedAt;
        this._discontinuity = false;
        return null;
    }

    /// <summary>
    /// One bounded playback turn: writes what the ring takes, or drains it before a
    /// format change. <paramref name="committed"/> is the renderer's position at the start of the
    /// turn, <paramref name="state"/> and <paramref name="failure"/> what the library gave this
    /// turn. With <paramref name="batches"/> the content batches that fit in the free frames read
    /// at the start of the turn all go in it. Content that is late plays out of the ring: silence
    /// goes in only once the ring holds less than two periods
    /// </summary>
    /// <param name="running">The running executor</param>
    /// <param name="now">The time of the turn</param>
    /// <param name="committed">The renderer's position at the start of the turn</param>
    /// <param name="failure">The failure of the status read this turn</param>
    /// <param name="state">The status read this turn</param>
    /// <param name="batches">Whether every content batch that fits goes in this turn</param>
    /// <param name="progress">What the turn did</param>
    /// <param name="need">The format the next stream needs, with <see cref="Progress.Format"/></param>
    /// <returns>The error, null when the turn succeeded</returns>
    public EndpointError? Step(
        Running running, MonotonicTime now, PositionSnapshot committed, OutputFailure? failure, in OutputState state,
        bool batches, out Progress progress, out FormatNeed? need)
    {
        progress = Progress.Idle;
        need = null;
        OutputBinding binding = this.Opened.Binding;
        if (committed.Binding != binding)
        {
            progress = Progress.Unbound;
            return null;
        }
        if (failure is { } statusFailure)
            return EndpointError.FromNative(statusFailure);
        PlayingStream.Underruns(state.Underruns);
        if (state.Lost != OutputStatus.Ok)
            return EndpointError.FromNative(this.Output.Lost() ?? new OutputFailure(state.Lost, "the output is lost"));
        if (this._draining is { } format)
        {
            // Core Audio waits for the device, failing only when it cannot tell when the frames
            // play; the others bound the drain. OSS and Android check the bound first, ALSA, WASAPI
            // and ASIO after a last look at the device.
            bool expired = this._backend != OutputTarget.CoreAudio
                          && (now.CheckedDurationSince(this._drainingSince) is not { } waited
                              || waited >= (ulong)this._limits.DrainTimeout.Ticks * 100);
            if (expired && (this._backend == OutputTarget.Oss || this._backend == OutputTarget.Android))
                return EndpointError.CompletionUnavailable(false);
            // A flush cancels the change. OSS and Android discard the accepted queue; on WASAPI and
            // ALSA the queue already written plays; Core Audio and ASIO complete the change.
            if (committed.Playback != format.Context.Playback
                && (this._backend == OutputTarget.Oss || this._backend == OutputTarget.Android
                    || this._backend == OutputTarget.Wasapi || this._backend == OutputTarget.Alsa))
            {
                if (this._backend == OutputTarget.Oss || this._backend == OutputTarget.Android)
                {
                    if (this.Output.Flush() is { } flushFailure)
                        return EndpointError.FromNative(flushFailure);
                    this.Start(running);
                }
                this._draining = null;
                return null;
            }
            // Every backend but OSS reopens when the frames drained have no known end
            if (this.Output.Drained(out bool drained) is { } drainFailure)
                return drainFailure.Status == OutputStatus.Completion
                    ? EndpointError.CompletionUnavailable(true)
                    : EndpointError.FromNative(drainFailure);
            if (!drained)
                return expired ? EndpointError.CompletionUnavailable(true) : null;
            progress = Progress.Format;
            need = format;
            return null;
        }
        // One turn of the ring from the frames it takes to the frames written
        // The free frames read once bound the turn: the ring only gains room while it runs
        using RingTurn ring = this.Output.Begin();
        ulong avail = ring.Free;
        while (avail >= this.Output.Opened.PeriodFrames)
        {
            ulong frames = Math.Min(avail, this._limits.MaximumFrames);
            PrepareMode mode = this._silence ? PrepareMode.Silence : PrepareMode.Content;
            this._silence = false;
            if (running.PrepareAt(new PrepareRequest(binding, mode, binding.Frames(frames)), now, out PrepareResult prepared) is { } error)
                return error == RenderError.NeedsPump ? null : EndpointError.FromRender(error);
            switch (prepared.Outcome)
            {
                case PrepareOutcome.FormatRequired:
                    if (running.CheckedFormatNeed(prepared.Required, out FormatNeed? required) is { } controlError)
                        return EndpointError.FromControl(controlError);
                    if (required is not null)
                    {
                        this._draining = required;
                        this.Drained = true;
                        this._drainingSince = now;
                    }
                    return null;
                case PrepareOutcome.Unbound:
                    progress = Progress.Unbound;
                    return null;
                case PrepareOutcome.Deferred:
                case PrepareOutcome.AwaitingInput:
                case PrepareOutcome.Drained:
                    // After a skip, the new content is asked for at once, with no silence
                    if (running.SkipAdvanced)
                    {
                        progress = Progress.Skipped;
                        return null;
                    }
                    this.Drained |= prepared.Outcome == PrepareOutcome.Drained;
                    this._silence = mode == PrepareMode.Content
                                    && (prepared.Outcome != PrepareOutcome.AwaitingInput
                                        || this.Output.Opened.BufferFrames - Math.Min(avail, this.Output.Opened.BufferFrames)
                                        < 2 * this.Output.Opened.PeriodFrames);
                    return null;
                case PrepareOutcome.Batch:
                    break;
            }
            if (EndpointOwner.Pack(
                    prepared.Batch, binding, this._representation, this._stride, frames, this._bytes, out BatchId id,
                    out OutputFrames packed) is { } packError)
                return packError;
            ulong written = ring.Write(this._bytes.AsSpan(0, (int)(packed.Count * this._stride)));
            if (written > packed.Count)
                return EndpointError.Of(EndpointErrorKind.PartialFrame);
            if (running.Commit(id, binding, binding.Frames(written), out _) is { } commitError)
                return EndpointError.FromCommit(commitError);
            this._submitted += written;
            // Content written after the end of a stream starts the next one
            this.Drained &= mode == PrepareMode.Silence;
            if (written == 0)
                return null;
            progress = Progress.Written;
            if (!batches || mode != PrepareMode.Content)
                return null;
            avail -= written;
        }
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The open output
    /// </summary>
    public IAudioOutput Output { get; }

    /// <summary>
    /// What the output opened, with its latency as last reported
    /// </summary>
    public OpenedEndpoint Opened { get; set; }

    /// <summary>
    /// The open output as it stands after the device reported another latency, until the
    /// owner reports it
    /// </summary>
    public OpenedEndpoint? Changed { get; set; }

    /// <summary>
    /// Whether the library was last told that the player plays; null until it is
    /// told
    /// </summary>
    public bool? Playing { get; set; }

    /// <summary>
    /// The renderer played out the end of its stream, or of the format of the output: the silence that follows until the
    /// epoch ends or the output closes is no underrun
    /// </summary>
    public bool Drained { get; private set; }

    #endregion
}

/// <summary>
/// Owner of a native output: opens the device, serves its hardware volume and feeds its ring
/// </summary>
internal sealed class NativeOwner : EndpointOwner
{
    #region Fields

    /// <summary>
    /// The device the owner opens
    /// </summary>
    private readonly IOutputDevice _device;

    /// <summary>
    /// What an open asks the library for
    /// </summary>
    private readonly NativeRequests _requests;

    /// <summary>
    /// The bounds of the owner loop
    /// </summary>
    private readonly NativeLimits _limits;

    /// <summary>
    /// The hardware-volume client the running executor pumps with
    /// </summary>
    private readonly VolumeClient _volumeClient;

    /// <summary>
    /// The owner side of the hardware-volume exchange
    /// </summary>
    private readonly VolumeServer _volume;

    /// <summary>
    /// Applies a hardware-volume request to the open output
    /// </summary>
    private readonly Func<HardwareVolumeRequest, HardwareVolumeResult> _apply;

    /// <summary>
    /// The open output
    /// </summary>
    private NativeStream? _stream;

    #endregion

    #region Constructor

    /// <summary>
    /// An owner over <paramref name="device"/> and its connected ports. Nothing is
    /// opened until the owner runs and receives a command. <paramref name="reactor"/> wakes the
    /// control loop after an event or a position.
    /// </summary>
    /// <param name="device">The device to open</param>
    /// <param name="requests">What an open asks the library for</param>
    /// <param name="limits">The bounds of the owner loop</param>
    /// <param name="reactor">Wakes the control loop</param>
    /// <param name="ports">The connected ports</param>
    public NativeOwner(
        IOutputDevice device, NativeRequests requests, NativeLimits limits, Action reactor, out EndpointPorts ports)
        : base("output", limits.OwnerPoll, reactor)
    {
        this._device = device;
        this._requests = requests;
        this._limits = limits;
        this._volumeClient = VolumeClient.Connect(out this._volume);
        ports = EndpointPorts.Native(this._volumeClient, this.Wake);
        this.Ports = ports;
        this._apply = request =>
        {
            if (this._stream is not { } open || request.Context.Binding != open.Opened.Binding
                || requests.Volume != VolumeMode.Hardware)
                return new HardwareVolumeResult(request, null, OutputStatus.Volume);
            return open.Output.SetVolume(request.Left.Raw, request.Right.Raw, out HardwareLevel level) is { } failure
                ? new HardwareVolumeResult(request, null, failure.Status)
                : new HardwareVolumeResult(request, level, null);
        };
    }

    #endregion

    #region Public methods

    /// <inheritdoc/>
    public override EndpointError? Step(MonotonicTime now, out bool worked)
    {
        if (this.Deliver(out worked))
            return null;
        if (this.TakeCommand(out EndpointError? commandError))
            return commandError;
        if (this._volume.Service(this._apply))
            this.Reactor();
        if (this.Running is not { } current)
        {
            worked = false;
            return null;
        }
        if (current.PumpWithVolume(now, this._volumeClient) is { } pumpError)
            return this.Park(null, EndpointError.FromControl(pumpError));
        if (current.Service(out _) is { } serviceError)
            return this.Park(null, EndpointError.FromRender(serviceError));
        if (this._stream is not { } open)
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        PositionSnapshot committed = current.PositionSnapshot().Committed;
        if (committed.Binding != open.Opened.Binding)
            return this.Park(null, null);
        // The player plays while the renderer runs or skips: held, paused, waiting for a start
        // time or past the end of its stream it does not, and the library counts an empty ring as
        // an underrun only while it plays
        ExecutionStateKind kind = current.ExecutionSnapshot().State.Kind;
        bool playing = (kind == ExecutionStateKind.Running || kind == ExecutionStateKind.Skipping) && !open.Drained;
        if (open.Playing != playing)
        {
            if (open.Output.SetPlaying(playing) is { } playingFailure)
                return this.Park(null, EndpointError.FromNative(playingFailure));
            open.Playing = playing;
        }
        // One status of the library serves the clock observation and the playback turn
        OutputFailure? statusFailure = open.Output.Status(out OutputState state);
        if (open.Observe(current, now, statusFailure, state) is { } observeError)
            return this.Park(null, observeError);
        if (open.Changed is { } changed)
        {
            open.Opened = changed;
            open.Changed = null;
            if (this.Emit(EndpointEvent.ChangedTo(changed)) is { } changedError)
                return this.Park(null, changedError);
        }
        // While the renderer runs, the batches that fit in the ring go in one turn: the controls, the status, the clock
        // observation and the position around them are taken once per turn
        EndpointError? stepError = open.Step(
            current, now, committed, statusFailure, state, kind == ExecutionStateKind.Running, out Progress progress, out FormatNeed? need);
        if (this.Publish(this.Ports.Positions, current, now, out _) is { } sequenceError)
            return sequenceError;
        if (stepError is { } failure)
            return this.Park(null, failure);
        switch (progress)
        {
            case Progress.Idle:
                worked = false;
                return null;
            case Progress.Format:
                return this.Park(need, null);
            case Progress.Unbound:
                return this.Park(null, null);
            default:
                return null;
        }
    }

    #endregion

    #region Protected methods

    /// <inheritdoc/>
    protected override EndpointError? Open(OutputBinding binding, out OpenedEndpoint endpoint)
    {
        OutputFailure? openFailure = null;
        IAudioOutput? output = null;
        OutputRepresentation? representation = null;
        EndpointError? refused = null;
        OpenedOutput opened;
        OutputRepresentation played;
        StreamEncoding encoding;
        ulong startFrames;

        endpoint = null!;
        if (this._stream is not null)
            return EndpointError.Of(EndpointErrorKind.Busy);
        if (binding.IsBitstream)
        {
            openFailure = this._device.Open(new OutputRequest(binding.ClientRate, SampleKind.Dsd, (uint)this._requests.Dsd, 0), out output);
        }
        else
        {
            PcmFormat[] samples = this._requests.Backend == OutputTarget.Android
                ? AndroidSettings.PcmOrder
                : [(PcmFormat)this._requests.Pcm];
            // The first sample that opens; else the last failure other than a refusal,
            // or the refusal
            foreach (PcmFormat sample in samples)
            {
                OutputFailure? attempt = this._device.Open(new OutputRequest(binding.ClientRate, SampleKind.Pcm, (uint)sample, 0), out output);
                if (attempt is null)
                {
                    openFailure = null;
                    break;
                }
                if (openFailure is null || attempt.Value.Status != OutputStatus.Refused)
                    openFailure = attempt;
            }
        }
        if (openFailure is { } failed)
            return EndpointError.FromNative(failed);
        opened = output!.Opened;
        // The ring holds the format the library reports, in the mode of the binding
        if (opened.Kind == SampleKind.Pcm && !binding.IsBitstream)
        {
            representation = OutputRepresentation.Pcm((PcmFormat)opened.Format);
        }
        else if (opened.Kind == SampleKind.Dsd && binding.AsBitstream is { } dsd && ((DsdFormat)opened.Format).Mode == dsd.Mode)
        {
            if (dsd.Mode == BitstreamMode.Dop)
                representation = OutputRepresentation.Dop((DsdFormat)opened.Format);
            else
                representation = OutputRepresentation.NativeDsd((DsdFormat)opened.Format);
        }
        if (representation is null || opened.BufferFrames == 0 || opened.PeriodFrames == 0 || opened.PeriodFrames > opened.BufferFrames
            || opened.BufferFrames > ulong.MaxValue / 2 || (this._requests.Access == Access.Exclusive && opened.Access != Access.Exclusive))
            refused = EndpointError.Of(EndpointErrorKind.InvalidInput);
        else if (this._requests.Volume == VolumeMode.Hardware && !opened.HardwareVolume)
            refused = EndpointError.Of(EndpointErrorKind.Volume);
        if (refused is { } openError)
        {
            output.Dispose();
            return openError;
        }
        // The output fills the device buffer as it starts, and a second one waits behind it. ASIO
        // reports its ring of driver buffers, which are its periods: two of them
        startFrames = this._requests.Backend == OutputTarget.Asio ? 2 * opened.PeriodFrames : 2 * opened.BufferFrames;
        endpoint = new OpenedEndpoint(binding, binding.Frames(startFrames), opened);
        played = representation!.Value;
        this._stream = new NativeStream(output, endpoint, played, this._limits, this._requests.Backend);
        switch (played.Kind)
        {
            case RepresentationKind.Pcm:
                encoding = StreamEncoding.Pcm;
                break;
            case RepresentationKind.Dop:
                encoding = StreamEncoding.Dop;
                break;
            default:
                encoding = StreamEncoding.NativeDsd;
                break;
        }
        PlayingStream.Opened(new PlayerStream(
            binding.ClientRate, encoding, played.Kind == RepresentationKind.Pcm ? played.PcmFormat : null,
            played.Kind == RepresentationKind.Pcm ? null : played.DsdFormat, binding.AsBitstream?.Bitrate.Value, 0), output);
        return null;
    }

    /// <inheritdoc/>
    protected override void Start(Running executor) => this._stream!.Start(executor);

    /// <inheritdoc/>
    protected override void CloseOutput()
    {
        this._stream?.Output.Dispose();
        this._stream = null;
        PlayingStream.Closed();
    }

    #endregion

    #region Properties

    /// <inheritdoc/>
    protected override EndpointPorts Ports { get; }

    /// <inheritdoc/>
    protected override OutputBinding? Bound => this._stream?.Opened.Binding;

    #endregion
}
