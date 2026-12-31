// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Player.Outputs;
using LuxHPA.Player.Platform;
using LuxHPA.Player.Session;
using LuxHPA.Protocol.Flow;
using LuxHPA.Protocol.Messages;
using System.Diagnostics;
using BitstreamMode = LuxHPA.Player.Configuration.BitstreamMode;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// A position projected from the output for the server
/// </summary>
/// <param name="Position">The content position of the epoch</param>
/// <param name="Quality">How the position was obtained</param>
/// <param name="Jiffies">When it was captured, on the wire clock</param>
/// <param name="Capture">The capture it comes from</param>
internal readonly record struct Projection(WireU64 Position, PositionQuality Quality, uint Jiffies, ObservationSeq Capture);

/// <summary>
/// Plays the epochs the server prepares on one output, which stays open from one epoch to the next: it reopens for
/// another format, conversion or profile, closes after the idle time, and is torn down after a failure, a
/// lost device, a broken connection or a termination signal
/// </summary>
internal sealed class OutputRun
{
    #region Fields

    /// <summary>The client the output plays for</summary>
    private readonly Client _client;

    /// <summary>The link to the server the epochs come from</summary>
    private readonly Link _link;

    /// <summary>The configuration of the player</summary>
    private readonly AppConfig _config;

    /// <summary>The slots of the output pool</summary>
    private readonly ulong _slots;

    /// <summary>The parts of the output pool, set by <see cref="Run"/></summary>
    private PoolParts _parts = null!;

    /// <summary>The storage of the renderer, set by <see cref="Run"/></summary>
    private RenderStorage _render = null!;

    /// <summary>The output coordinator, set by <see cref="Run"/></summary>
    private OutputCoordinator _coordinator = null!;

    /// <summary>The engine of the output, set by <see cref="Run"/></summary>
    private RawPlayback _model = null!;

    /// <summary>The owner of the engine's controls, set by <see cref="Run"/></summary>
    private ControlOwner _owner = null!;

    /// <summary>The thread of the output owner, set by <see cref="Run"/></summary>
    private OutputWorker _worker = null!;

    /// <summary>The producer of the output pool, set by <see cref="Run"/></summary>
    private PoolProducer _producer = null!;

    /// <summary>The format of the epoch, set when it opens</summary>
    private CanonicalAudioFormat _format;

    /// <summary>The processing of the epoch the open output played last</summary>
    private ulong? _processing;

    /// <summary>The stream of the epoch playing, until it ends</summary>
    private IAudioStream? _stream;

    /// <summary>The Opus decoder of the output, created for its first Opus epoch</summary>
    private IOpusDecoder? _opusDecoder;

    #endregion

    #region Constructor

    /// <summary>
    /// Creates the run of an output for <paramref name="client"/> on <paramref name="link"/>
    /// </summary>
    /// <param name="client">The client the output plays for</param>
    /// <param name="link">The link to the server the epochs come from</param>
    public OutputRun(Client client, Link link)
    {
        this._client = client;
        this._link = link;
        this._config = client.Config;
        this._slots = this._config.OutputBytes / (8 * AppConfig.Block);
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Plays the epochs from <paramref name="prepare"/> on. An error is the setup of the output for
    /// <paramref name="prepare"/>
    /// </summary>
    /// <param name="prepare">The first epoch to play</param>
    /// <returns>A <c>Prepare</c> in a format the kept read does not offer, for a new read; null otherwise</returns>
    public ControlMessage.Prepare? Run(ControlMessage.Prepare prepare)
    {
        Declared declared = this._client.Declared!;
        // The selection of the last read serves while it offers this format
        Selection? cached = declared.Selection;
        EndpointError? failure = null;
        DeviceQuery? query = null;
        RunEnd end;

        declared.Selection = null;
        if (cached is not null && (AudioStreams.CanonicalFormat(prepare.Format, out CanonicalAudioFormat format) is not null
                                   || cached.BindingFor(format, new EndpointEpoch(2)) is null))
            cached = null;
        // A new read comes before the output, which opens what the read resolved
        if (cached is null)
        {
            failure = Endpoints.QueryDevice(this._client.Outputs, this._config, out query);
            if (this._client.Missing(failure))
            {
                this._client.LoseDevice(this._link);
                throw ClientException.Prepare("the device of the output is missing");
            }
            if (failure is null)
                this.KeepRead(query!);
        }
        try
        {
            this.CreateOutput(out EndpointPorts ports, out Parked parked);
            if (this.SetUp(cached, failure, query, ports, parked, out Selection selection, out PcmBinding binding)
                is { } setupFailure)
            {
                this.Abort(ports, parked);
                end = new RunEnd(prepare.Epoch, setupFailure, null, null);
            }
            else
            {
                this._coordinator = new OutputCoordinator(ports, parked, selection, binding);
                end = this.Close(this.PlayEpochs(prepare));
            }
        }
        finally
        {
            this._opusDecoder?.Dispose();
        }
        return this.Recover(end);
    }

    /// <summary>
    /// One epoch turn: an output fault closes the epoch with <c>failed</c>, a lost device stays in the epoch and
    /// retries
    /// </summary>
    public void DriveEpoch()
    {
        EndpointError? native;

        if (this.Drive() is { } driveError)
            throw ClientException.Playback(driveError);
        native = this._coordinator.TakeNativeFailure();
        if (this._model.OutputAdmissionClosed)
            throw ClientException.Playback(native?.ToString() ?? "output failed");
        if (native is { } nativeError)
            Log.Write(LogComponent.Output, LogLevel.Warn, $"output: {nativeError}");
    }

    /// <summary>
    /// Opens the output the engine has closed, by the engine's path for playback after an idle close: the open
    /// applies a Hold, so nothing plays until a control resumes it. A default device the system moved is declared
    /// before the open, which fails at once when that device does not offer the format. An output that does not open, or
    /// whose default does not read, is retried every 5 s, and the last cause goes in the error if it is still closed
    /// after the output timeout
    /// </summary>
    /// <param name="fail">Builds the exception thrown for an error text</param>
    public void OpenOutput(Func<string, ClientException> fail)
    {
        long deadline = Client.After(Client.OutputTimeout);
        long openAt = Stopwatch.GetTimestamp();
        string? refused = null;
        CommandSeq? hold = null;
        bool queued = false;

        while (true)
        {
            EngineController controller;

            if (Shutdown.Stopping)
                throw ClientException.Shutdown();
            if (this.Drive() is { } driveError)
                throw fail(driveError);
            if (this._coordinator.TakeNativeFailure() is { } native)
            {
                Log.Write(LogComponent.Output, LogLevel.Warn, $"output open: {native}");
                refused = native.ToString();
            }
            controller = this._model.Controller;
            // A close in flight completes first
            if (!queued && !controller.PowerBusy && Client.Passed(openAt))
            {
                if (!controller.OutputRequiresOpen)
                    return;
                if (this.FollowDefault() is { } unread)
                {
                    Log.Write(LogComponent.Output, LogLevel.Warn, $"output open: {unread}");
                    refused = unread.ToString();
                    openAt = Client.After(TimeSpan.FromMicroseconds(OutputCoordinator.ReopenInterval / 1000));
                }
                else
                {
                    this.OfferedBinding(fail);
                    if (controller.QueueOffHoldTracked() is { } rejected)
                        throw fail(rejected.ToString());
                    queued = true;
                }
            }
            if (controller.TakeOffHoldAdmission() is { } admission)
            {
                if (admission.Sequence is not { } sequence)
                    throw fail(refused ?? "the output open was withdrawn");
                hold = sequence;
            }
            if (hold is { } held && this._model.OutputApplied(held) && this._coordinator.Opened is not null)
                return;
            if (Client.Passed(deadline) || this._worker.Finished)
                throw fail(refused ?? "output Prepare did not produce a real Opened receipt");
            Wakeup.Wait(Client.IoWait);
        }
    }

    /// <summary>
    /// Writes the volume on the open output and waits up to the apply timeout for it: the gain of the embedding
    /// application, which owns the volume, or else the last acknowledged volume, zero until the server sends one,
    /// so the epoch stays silent until then. A gain the application set while no epoch ran stays pending, and the
    /// pending controls acknowledge it. On DSD software volume 0 plays silence and any other gain leaves the stream
    /// at full scale. Fixed volume ignores the gain. The device of an output that has just opened holds a level of its
    /// own: a first hardware volume that does not reach it is an error, and nothing plays.
    /// </summary>
    /// <param name="fail">Builds the exception thrown for an error text</param>
    public void ApplyVolume(Func<string, ClientException> fail)
    {
        StereoGain gain = this._config.EmbedderVolume?.Gain ?? new StereoGain(this._client.Gains.Left, this._client.Gains.Right);
        PcmControls controls = new PcmControls(new FixedGain(gain.Left), new FixedGain(gain.Right));
        CommandSeq sequence;
        SessionError? queued;
        long deadline;
        bool applied;

        if (this._config.Volume == VolumeMode.Software)
        {
            queued = this._model.QueuePcmVolume(this._owner, controls, out sequence);
        }
        else if (this._config.Volume == VolumeMode.Hardware)
        {
            queued = this._model.QueueHardwareVolume(this._owner, controls, out sequence);
        }
        else
        {
            return;
        }
        if (queued is { } queueError)
            throw fail(queueError.ToString());
        deadline = Client.After(Client.ApplyTimeout);
        while (!(applied = this._model.OutputOrderedApplied(sequence)))
        {
            if (this.Drive() is { } driveError)
                throw fail(driveError);
            if (Client.Passed(deadline))
            {
                Log.Write(LogComponent.Middleware, LogLevel.Warn, $"retained volume not applied within 2s");
                break;
            }
            Wakeup.Wait(Client.IoWait);
        }
        // An output lost meanwhile gets the volume again when it reopens
        if (this._config.Volume == VolumeMode.Hardware && this._coordinator.VolumeOwed
            && (!applied || this._model.OutputExecution is { HardwareVolumeFailed: true }))
            throw fail("the device did not take the volume");
        this._coordinator.VolumeWritten();
    }

    /// <summary>
    /// Releases the output of the engine while the embedding application has released it
    /// </summary>
    public void FollowRelease()
    {
        if (this._config.OutputRelease is { } release)
            this._model.Controller.ReleaseOutput(release.Released);
    }

    /// <summary>
    /// Declares the buffer the open output applied when it differs from the one declared
    /// </summary>
    public void ReportApplied()
    {
        Declared declared = this._client.Declared!;

        if (this._coordinator.Opened is not { } opened
            || Info.Applied(opened, this._config.Output, declared.Info.Device!.Applied) is not { } applied
            || ReferenceEquals(applied, declared.Info.Device.Applied))
            return;
        declared.Info = declared.Info with { Device = declared.Info.Device with { Applied = applied } };
        this._link.Send(new ControlMessage.PlayerInfoChanged { Session = this._link.Session, Info = declared.Info });
    }

    /// <summary>
    /// The position the output reports for the playback epoch <paramref name="epoch"/> that began at
    /// <paramref name="start"/>, with its quality
    /// </summary>
    /// <param name="start">The content position the epoch began at</param>
    /// <param name="epoch">The playback epoch</param>
    /// <returns>The projected position, null when the output has none for the epoch</returns>
    public Projection? EnginePositionProjection(WireU64 start, PlaybackEpoch epoch)
    {
        bool stdout = this._config.Output == OutputTarget.Stdout;
        PositionSample? sample = null;
        ControlContext context;

        if (stdout)
            sample = this._coordinator.WrittenPosition;
        else if (this._coordinator.Position is { } position)
            sample = new PositionSample(position.Sequence, position.CapturedAt, position.Context, position.Position);
        if (sample is not { } capture || capture.Context.Playback != epoch
            || capture.Position.Committed.Playback != capture.Context.Playback
            || capture.Position.Committed.Endpoint != capture.Context.Endpoint
            || capture.Position.Committed.Binding != capture.Context.Binding)
            return null;
        context = capture.Context;
        if (!stdout && capture.Position.Presented.AsKnown is { } mapped && capture.Position.Clock is { } clock
            && mapped.Playback == context.Playback && mapped.Endpoint == context.Endpoint && mapped.Binding == context.Binding
            && clock.Committed.Playback == context.Playback && clock.Committed.Endpoint == context.Endpoint
            && clock.Committed.Binding == context.Binding && clock.Observation.Binding == mapped.Binding)
        {
            // With the device lost, the last presented position is reported as Unavailable
            PositionQuality quality = this._coordinator.OutputLost
                ? PositionQuality.Unavailable
                : clock.Observation.Presentation.Kind switch
                {
                    PresentationKind.Measured => PositionQuality.Measured,
                    PresentationKind.Estimated => PositionQuality.Estimated,
                    _ => PositionQuality.Unavailable,
                };
            if (quality != PositionQuality.Unavailable || this._coordinator.OutputLost)
                return new Projection(
                    Client.Saturating(start.Value, mapped.Content.Count), quality, capture.CapturedAt.WireJiffies().Value,
                    capture.Sequence);
        }
        // On stdout the written position is the best estimate of what is heard: the consumer reads the pipe as it
        // plays
        return new Projection(
            Client.Saturating(start.Value, capture.Position.Committed.Content.Count),
            stdout ? PositionQuality.Estimated : PositionQuality.Unavailable,
            capture.CapturedAt.WireJiffies().Value, capture.Sequence);
    }

    /// <summary>
    /// Whether the output played all <paramref name="accepted"/> units of the playback epoch
    /// <paramref name="epoch"/>
    /// </summary>
    /// <param name="epoch">The playback epoch</param>
    /// <param name="accepted">The units the epoch accepted</param>
    /// <returns>True when the output played them all</returns>
    public bool LogicalOutputDrained(PlaybackEpoch epoch, ulong accepted)
    {
        if (this._config.Output == OutputTarget.Stdout)
            return this._coordinator.DrainedPosition is { } drained && drained.Context.Playback == epoch
                   && drained.Position.Committed.Content.Count >= accepted;
        // An output that presents no position ends once all is written to it
        if (this._coordinator.Position is { } capture && capture.Context.Playback == epoch
            && !capture.Position.Presented.IsKnown && capture.Position.Presented.Reason == PositionUnknown.ClockUnavailable
            && this._coordinator.LastPresentedPosition?.Context.Playback != epoch)
            return capture.Position.Committed.Playback == epoch && capture.Position.Committed.Content.Count >= accepted;
        return this._coordinator.LastPresentedPosition is { } presented && presented.Context.Playback == epoch
               && presented.Position.Presented.AsKnown is { } mapped
               && mapped.Playback == epoch && mapped.Endpoint == presented.Context.Endpoint
               && mapped.Binding == presented.Context.Binding && mapped.Content.Count >= accepted;
    }

    /// <summary>
    /// How long before presentation rendering must start: the device delay plus the epoch's DSP latency not yet
    /// output
    /// </summary>
    /// <param name="latencyUnits">The DSP latency of the epoch, in units</param>
    /// <returns>The lead, zero while no output is open</returns>
    public TimeSpan PresentationLead(ulong latencyUnits)
    {
        OutputBinding binding;
        ulong unitsPerSecond;
        ulong committed;
        ulong pending;
        UInt128 nanoseconds;

        if (this._coordinator.Opened is not { } opened)
            return TimeSpan.Zero;
        binding = opened.Binding;
        unitsPerSecond = binding.ClientRate * (binding.AsBitstream is { } bitstream ? bitstream.Mode.Quantum : 1);
        committed = this._coordinator.Position?.Position.Committed.Content.Count
                    ?? this._coordinator.WrittenPosition?.Position.Committed.Content.Count
                    ?? 0;
        pending = latencyUnits - Math.Min(latencyUnits, committed);
        nanoseconds = (UInt128)pending * 1_000_000_000 / unitsPerSecond;
        return (Client.DeviceDelay(opened, this._config.Output) ?? TimeSpan.Zero)
               + TimeSpan.FromTicks((long)UInt128.Min(nanoseconds / 100, long.MaxValue));
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Creates the pool, the renderer and the controls of the output, and starts the thread of its owner
    /// </summary>
    /// <param name="ports">The ports of the output owner</param>
    /// <param name="parked">The executor, parked until the output opens</param>
    private void CreateOutput(out EndpointPorts ports, out Parked parked)
    {
        ulong segments = this._slots + 2;
        Renderer renderer;

        if (new PoolLayout(
                new SlotCount(this._slots), new StorageBytes(RawStream.BlockBytes), new SegmentCount(segments),
                new RecordCount(this._slots), new RecordCount(this._slots + 2 * segments), new FactCount(segments),
                new FactCount(segments)).Validate(out ValidatedPoolLayout layout) is { } layoutError)
            throw ClientException.Prepare(layoutError.ToString());
        this._parts = new PoolStorage(layout).Split();
        // A turn is bounded by the frames it plays
        if (RenderStorage.Create(layout, new RenderLimits(
                new PcmFrames(AppConfig.Block), new RecordCount(2 * this._slots + 2 * segments + 2), new DsdBits(32 * AppConfig.Block)),
                out RenderStorage render) is { } renderError)
            throw ClientException.Prepare(renderError.ToString());
        this._render = render.WithDelays(new DelayPolicy(this._config.RateDelayMs, this._config.DsdDelayMs));
        if (ControlStorage.Create(new ControlLimits(new RecordCount(32), new RecordCount(8)), out ControlStorage controls)
            is { } controlsError)
            throw ClientException.Prepare(controlsError.ToString());
        // The output numbers its playback epochs itself: one more at the end of each epoch
        if (Renderer.AttachHeld(
                this._render, this._parts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), this._config.Volume, out renderer)
            is { } attachError)
            throw ClientException.Prepare(attachError.ToString());
        if (controls.Split().Wrap(renderer, out this._owner, out parked) is { } wrapError)
            throw ClientException.Prepare(wrapError.ToString());
        this._producer = this._parts.Producer;
        if (Endpoints.Create(
                this._client.Outputs, this._config, this._client.Clock, Wakeup.Output, out ports, out Func<EndpointError?> run)
            is { } createError)
            throw ClientException.Prepare(createError.ToString());
        this._worker = OutputWorker.Start(run);
    }

    /// <summary>
    /// Takes the selection: <paramref name="cached"/> when there is one, else that of the new read, whose formats and
    /// device are declared again when they changed. Then sets the engine up on it
    /// </summary>
    /// <param name="cached">The selection of the last read, null when the run read the device again</param>
    /// <param name="failure">How the new read failed, if it did</param>
    /// <param name="query">What the new read found</param>
    /// <param name="ports">The ports of the output owner</param>
    /// <param name="parked">The parked executor</param>
    /// <param name="selection">The selection taken</param>
    /// <param name="binding">The binding the engine starts with</param>
    /// <returns>The error of the setup, null when the engine is set up</returns>
    private ClientException? SetUp(
        Selection? cached, EndpointError? failure, DeviceQuery? query, EndpointPorts ports, Parked parked,
        out Selection selection, out PcmBinding binding)
    {
        binding = default;
        if (cached is not null)
            selection = cached;
        else if (Client.QualifySelection(this._config, ports, failure, query, out selection) is { } refused)
            return ClientException.Prepare(refused);
        try
        {
            if (cached is null)
                this.DeclareRead(selection, failure, query);
            binding = this.CreateEngine(parked, selection);
        }
        catch (ClientException setupError)
        {
            return setupError;
        }
        return null;
    }

    /// <summary>
    /// Declares the formats a new read found, when they replace what was declared, and the device as it found it, when
    /// its formats or its id changed; and the DSD output of the start options, when the read resolved another word
    /// </summary>
    /// <param name="selection">The selection of the read</param>
    /// <param name="failure">How the device read failed, if it did</param>
    /// <param name="query">What the device read found</param>
    private void DeclareRead(Selection selection, EndpointError? failure, DeviceQuery? query)
    {
        Declared declared = this._client.Declared!;
        SessionId session = this._link.Session;
        PlayerInfo info = declared.Info with
        {
            Options = declared.Info.Options! with { Dsd = Info.Options(this._config).Dsd },
        };
        DeviceInfo device = Info.Device(this._config, failure, query);
        bool changed = Client.Capabilities(this._config, selection, out Capabilities accepted) is null
                       && accepted != declared.Capabilities;

        if (changed)
        {
            declared.Capabilities = accepted;
            this._link.Send(new ControlMessage.CapabilitiesChanged { Session = session, Capabilities = accepted });
        }
        // The device as that read found it, with the buffer of the last open
        if (changed || device.Id != declared.Info.Device!.Id)
            info = info with { Device = device with { Applied = declared.Info.Device!.Applied } };
        if (info == declared.Info)
            return;
        declared.Info = info;
        this._link.Send(new ControlMessage.PlayerInfoChanged { Session = session, Info = info });
    }

    /// <summary>
    /// Keeps what a read of the device found, as <see cref="Client.KeepRead"/>; the epoch playing drops the volumes of
    /// the last device when the volume went to 0
    /// </summary>
    /// <param name="query">What the read found</param>
    /// <returns>Whether the volume went to 0</returns>
    private bool KeepRead(DeviceQuery query)
    {
        bool silenced = this._client.KeepRead(query);

        if (silenced)
            this.Silenced?.Invoke();
        return silenced;
    }

    /// <summary>
    /// Reads the default device of the system again when it moved since the last read, and declares it, so that the
    /// server knows the device before it opens; one that is another device plays only once its volume 0 is written. A
    /// default that does not read may be another device, at any level: it does not open until it reads
    /// </summary>
    /// <returns>Why the default does not read, null when the output may open</returns>
    private EndpointError? FollowDefault()
    {
        Declared declared = this._client.Declared!;

        if (!Endpoints.DefaultMoved(this._client.Outputs, this._config, declared.Query?.Id))
            return null;
        if (Endpoints.QueryDevice(this._client.Outputs, this._config, out DeviceQuery? query) is { } unread)
            return unread;
        if (Selection.Create(this._config, null, query, out Selection selection) is { } unusable)
            return unusable;
        if (this.KeepRead(query!))
            this._coordinator.AwaitVolume();
        this._coordinator.Selection = selection;
        this.DeclareRead(selection, null, query);
        return null;
    }

    /// <summary>
    /// The binding the output plays the format of the epoch in, as the last read found it
    /// </summary>
    /// <param name="fail">Builds the exception thrown when the output does not offer the format</param>
    /// <returns>The binding</returns>
    private OutputBinding OfferedBinding(Func<string, ClientException> fail)
    {
        return this._coordinator.Selection.BindingFor(this._format, new EndpointEpoch(2))
               ?? throw fail("the output does not offer this format now");
    }

    /// <summary>
    /// Powers the engine as the idle time asks, off with one and stopped without, and creates its controller
    /// </summary>
    /// <param name="parked">The parked executor</param>
    /// <param name="selection">The selection of the output</param>
    /// <returns>The binding the engine starts with</returns>
    private PcmBinding CreateEngine(Parked parked, Selection selection)
    {
        IClockPort clock = this._client.Clock;
        EngineController controller;

        if (SampleRate.Create(selection.PcmRates[0], out SampleRate rate) is { } rateError)
            throw ClientException.Prepare(rateError.ToString());
        if (parked.InitializePower(this._owner, new PowerConfig(
                this._config.IdleSeconds == 0 ? InitialPower.Stopped : InitialPower.Off, clock.Now(),
                this._config.IdleSeconds * 1_000_000_000), out PowerInitialized token) is { } powerError)
            throw ClientException.Prepare(powerError.ToString());
        if (EngineController.WithOutput(
                this._parts.Ledger, new PlaybackEpoch(1), new CommandSeq(1), this._owner, out controller)
            is { } outputError)
            throw ClientException.Prepare(outputError.ToString());
        if (controller.ConfigurePower(token, clock.Now(), this._owner) is { } configureError)
            throw ClientException.Prepare(configureError.ToString());
        this._model = new RawPlayback(controller);
        return new PcmBinding(new EndpointEpoch(1), rate);
    }

    /// <summary>
    /// Plays the epochs on the open output, from <paramref name="prepare"/> on, while the server prepares them in a
    /// format the kept selection offers
    /// </summary>
    /// <param name="prepare">The first epoch to play</param>
    /// <returns>How the epochs end</returns>
    private Closing PlayEpochs(ControlMessage.Prepare prepare)
    {
        SessionId session = this._link.Session;

        while (true)
        {
            WireU64 epoch = prepare.Epoch;
            // The output's first frame follows the pre-skip of Opus, which the stream drops and counts as played
            WireU64 startPosition = prepare.StartPosition.Value + (prepare.CodecDelayUnits ?? 0);
            PlaybackEpoch playback = this._model.Controller.PlaybackEpoch;
            ulong underrunsBefore = this._model.OutputUnderruns;
            // The epoch as it closes with the output; the bytes it consumed are read where it closes
            ClosedEpoch thisEpoch = new ClosedEpoch(epoch, startPosition, playback, 0, underrunsBefore);
            Epoch? current = null;
            bool flushed;
            long deadline;
            string? ended;
            WireU64 position;
            ControlMessage.Prepare following;

            try
            {
                current = this.OpenEpoch(prepare, playback, underrunsBefore);
                flushed = current.Run();
            }
            catch (ClientException epochError)
            {
                ClosedEpoch failed = thisEpoch with { ConsumedBytes = current?.ConsumedBytes ?? 0 };

                if (epochError.Kind == ClientErrorKind.Playback)
                    return new Closing(failed, null, epochError.Message, null, null);
                return new Closing(failed, null, null, epochError, null);
            }
            // An output lost during the epoch is read again
            if (this._coordinator.OutputWasLost)
                return new Closing(thisEpoch with { ConsumedBytes = current.ConsumedBytes }, flushed, null, null, null);
            // The epoch ends with the output held after its last written batch, its stream released and the
            // engine moved to the next playback epoch
            deadline = Client.After(Client.OutputTimeout);
            ended = this.EndStream(this._stream, deadline);
            // The position the epoch stopped at, before the engine leaves its epoch
            position = this.ConfirmedStoppedPosition(startPosition, playback);
            ended ??= this.LeaveEpoch(deadline);
            if (ended is { } cleanupError)
            {
                return new Closing(
                    thisEpoch with { ConsumedBytes = current.ConsumedBytes }, flushed, $"cleanup: {cleanupError}", null, null);
            }
            this._stream = null;
            this._link.Send(flushed
                ? new ControlMessage.Flushed { Session = session, Epoch = epoch }
                : new ControlMessage.Stopped { Session = session, Epoch = epoch, Position = position });
            this._link.CloseEpoch(epoch, null);
            // Between epochs the output stays open, held, until the idle time closes it; a fault or a lost
            // device tears it down
            try
            {
                following = this._link.NextPrepare(this.BetweenEpochs);
            }
            catch (ClientException betweenError)
            {
                if (betweenError.Kind == ClientErrorKind.Playback)
                    return new Closing(null, null, betweenError.Message, null, null);
                return new Closing(null, null, null, betweenError, null);
            }
            if (AudioStreams.CanonicalFormat(following.Format, out CanonicalAudioFormat nextFormat) is not null
                || this._coordinator.Selection.BindingFor(nextFormat, new EndpointEpoch(2)) is null)
                return new Closing(null, null, null, null, following);
            prepare = following;
        }
    }

    /// <summary>
    /// Opens the output for the epoch of <paramref name="prepare"/>: reopens it when the format, the conversion or the
    /// profile changes, waits for half the delay of a format change, prepares the stream, applies the volume and
    /// declares the output with <c>Prepared</c> and the initial credit
    /// </summary>
    /// <param name="prepare">The <c>Prepare</c> of the epoch</param>
    /// <param name="playback">The playback epoch of the engine</param>
    /// <param name="underrunsBefore">The output underruns before the epoch</param>
    /// <returns>The epoch, ready to run</returns>
    private Epoch OpenEpoch(ControlMessage.Prepare prepare, PlaybackEpoch playback, ulong underrunsBefore)
    {
        SessionId session = this._link.Session;
        Declared declared = this._client.Declared!;
        OutputBinding binding;
        TimeSpan? changeDelay;
        WireLayout wire;
        OpenedEndpoint opened;
        OutputBinding openedBinding;
        ulong poolBytes;
        MonotonicTime? startNotBefore;
        ControlMessage.Prepared prepared;

        if (AudioStreams.CanonicalFormat(prepare.Format, out CanonicalAudioFormat canonical) is { } canonicalError)
            throw ClientException.Prepare(canonicalError.ToString());
        this._format = canonical;
        // This epoch's read can miss a format announced at startup
        binding = this.OfferedBinding(ClientException.Prepare);
        // An open output plays the next epoch as it is, unless its format, conversion or profile changes: then it
        // reopens
        if (this._owner.Context.Binding is { } open
            && (this._coordinator.Selection.BindingFor(canonical, open.Endpoint) != open
                || this._processing != prepare.Processing.Value)
            && this.CloseOutput(Client.After(Client.OutputTimeout)) is { } closeError)
            throw ClientException.Prepare(closeError);
        changeDelay = this.ChangeDelay(binding);
        if (changeDelay is { } delay && (this._model.ClosedAt ?? declared.ClosedAt) is { } closedAt)
        {
            while (Stopwatch.GetElapsedTime(closedAt) < delay / 2)
            {
                if (Shutdown.Stopping)
                    throw ClientException.Shutdown();
                Wakeup.Wait(delay / 2 - Stopwatch.GetElapsedTime(closedAt));
            }
        }
        wire = binding.AsBitstream is { } bitstream ? WireLayout.Dsd(bitstream.Mode, bitstream.Bitrate) : WireLayout.Pcm;
        if (prepare.Format is AudioFormat.Opus)
        {
            try
            {
                this._opusDecoder ??= this._config.OpusDecoders?.Invoke();
            }
            catch (OpusDecodeException createError)
            {
                throw ClientException.Prepare($"Opus decoder: {createError.Message}");
            }
        }
        if (AudioStreams.Prepare(this._model.Controller, this._producer, prepare, wire, this._opusDecoder, out IAudioStream stream)
            is { } streamError)
            throw ClientException.Prepare(streamError.ToString());
        this._stream = stream;
        this.OpenOutput(ClientException.Prepare);
        // A level the ALSA mixer control took outside the player, while no epoch ran or since this one opened, replaces the
        // last acknowledged volume before it is written again
        this._client.AdoptDeviceVolume(this._link);
        this.ApplyVolume(ClientException.Prepare);
        if (this._coordinator.Opened is not { } openedEndpoint || this._owner.Context.Binding is not { } openedContext)
            throw ClientException.Prepare("output Prepare did not produce a real Opened receipt");
        opened = openedEndpoint;
        openedBinding = openedContext;
        poolBytes = this._slots * (ulong)stream.BlockBytesOfSlot;
        stream.SetDeviceNeed(opened.StartFrames.Count, poolBytes);
        startNotBefore = changeDelay is { } change
            ? new MonotonicTime(this._client.Clock.Now().Nanoseconds + (ulong)change.Ticks * 100 / 2)
            : null;
        declared.Binding = openedBinding;
        this._processing = prepare.Processing.Value;
        this.ReportApplied();
        prepared = new ControlMessage.Prepared
        {
            Session = session, Epoch = prepare.Epoch, Format = prepare.Format, LatencyUnits = prepare.LatencyUnits,
            Output = this.DescribeOutput(opened),
        };
        // The level the application reported goes before the server knows the epoch is prepared: the volumes the server
        // sends for the epoch are then newer than that level
        this._client.ReportVolume(this._link);
        this._config.EmbedderVolume?.Prepared();
        this._link.Send(prepared);
        // The credit covers the window of the stream and one block more
        if (FlowReceiver.Create(session, prepare.Epoch, prepare.Format, RawStream.BlockBytes,
                stream.CreditWindow(poolBytes) + (ulong)stream.BlockBytesOfSlot, prepare.StartPosition, out FlowReceiver? flow) is { } flowError)
            throw ClientException.Playback(flowError.ToString());
        this._link.Send(new ControlMessage.Credit
        {
            Session = session, Epoch = prepare.Epoch, TotalGrantedBytes = flow!.InitialCredit.TotalGrantedBytes,
        });
        return new Epoch(this._client, this, this._link, prepare, prepared, playback, flow, stream, underrunsBefore, startNotBefore);
    }

    /// <summary>
    /// The delay of the change from the format of the last epoch played to <paramref name="binding"/>: a switch between
    /// PCM and bitstream takes the DSD delay, any other change of output format the rate delay. The first open of the player follows no format, so it has none.
    /// </summary>
    /// <param name="binding">The binding of the epoch</param>
    /// <returns>The delay, null when there is none</returns>
    private TimeSpan? ChangeDelay(OutputBinding binding)
    {
        uint millis = 0;
        string kind = "rate change";

        if (this._client.Declared!.Binding is not { } previous)
            return null;
        if (previous.IsBitstream != binding.IsBitstream)
        {
            millis = this._config.DsdDelayMs;
            kind = "DSD switch";
        }
        else if (previous.AsBitstream is { } a && binding.AsBitstream is { } b)
        {
            if (a.Mode != b.Mode || a.Bitrate != b.Bitrate)
                millis = this._config.RateDelayMs;
        }
        else if (previous.AsPcm!.Value.Rate != binding.AsPcm!.Value.Rate)
        {
            millis = this._config.RateDelayMs;
        }
        if (millis == 0)
            return null;
        Log.Write(LogComponent.Middleware, LogLevel.Info, $"{kind} delay {millis} ms");
        return TimeSpan.FromMilliseconds(millis);
    }

    /// <summary>
    /// The output the backend opened, as <c>Prepared</c> declares it: the format on the device, with the PCM sample,
    /// the hardware rate and the access mode a native output reports
    /// </summary>
    /// <param name="opened">The opened endpoint</param>
    /// <returns>The output device</returns>
    private OutputDevice DescribeOutput(OpenedEndpoint opened)
    {
        PcmFormat? storage;
        uint? deviceRate = null;
        DeviceAccess? access = null;
        DeviceFormat deviceFormat;

        if (opened.Native is { } native)
        {
            storage = native.Kind == SampleKind.Pcm ? (PcmFormat)native.Format : null;
            deviceRate = native.PhysicalRate == 0 ? null : native.PhysicalRate;
            access = this._config.Output == OutputTarget.Asio ? DeviceAccess.Exclusive : Info.Access(native.Access);
        }
        else
        {
            storage = this._config.Stdout.Format;
        }
        if (opened.Binding.AsBitstream is { } bitstream)
        {
            DsdTransport transport;

            switch (bitstream.Mode)
            {
                case BitstreamMode.Native8:
                    transport = DsdTransport.Native8;
                    break;
                case BitstreamMode.Native16:
                    transport = DsdTransport.Native16;
                    break;
                case BitstreamMode.Native32:
                    transport = DsdTransport.Native32;
                    break;
                default:
                    transport = DsdTransport.Dop;
                    break;
            }
            deviceFormat = new DeviceFormat.Dsd { Transport = transport, BitRateHz = bitstream.Bitrate.Value };
        }
        else
        {
            deviceFormat = new DeviceFormat.Pcm
            {
                SampleRateHz = opened.Binding.ClientRate, Sample = Info.Sample(storage ?? PcmFormat.S32Le), DeviceRateHz = deviceRate,
            };
        }
        return new OutputDevice
        {
            Format = deviceFormat,
            Access = access,
            Volume = Info.Volume(this._config.Volume),
            DelayUs = Client.DeviceDelay(opened, this._config.Output) is { } deviceDelay
                ? (uint)Math.Min(deviceDelay.Ticks / 10, uint.MaxValue)
                : null,
        };
    }

    /// <summary>
    /// Drives the output until the blocks of the ended stream are back in the pool and the engine passed the barrier
    /// into its next playback epoch
    /// </summary>
    /// <param name="deadline">The <see cref="Stopwatch"/> timestamp the wait ends at</param>
    /// <returns>The text of the error, null when the engine left the epoch</returns>
    private string? LeaveEpoch(long deadline)
    {
        bool barrier = false;

        while (true)
        {
            if (this.Drive() is { } driveError)
                return driveError;
            // The blocks of the ended stream come back to the pool here: the next stream of this pool would take
            // them for its own
            if (this._stream is not null)
            {
                while (true)
                {
                    if (this._stream.Reclaim(this._producer, out ulong reclaimed) is { } reclaimError)
                        return reclaimError.ToString();
                    if (reclaimed == 0)
                        break;
                }
            }
            if (barrier)
            {
                if (this._model.Controller.ProgressBarrier(this._owner, out _) is { } progressError)
                    return progressError.ToString();
                if (this._model.Controller.TakeBarrierCompletion(this._owner, out BarrierCompleted? completed)
                    is { } takeError)
                    return takeError.ToString();
                if (completed is not null)
                    return null;
            }
            else if (this._model.Controller.RawReleased && this._stream?.HoldsSlots != true)
            {
                SessionError? requested = this._model.RequestBarrier(this._owner);

                if (requested is null)
                {
                    barrier = true;
                }
                else if (requested.Value.Kind != SessionErrorKind.Barrier
                         || requested.Value.Barrier.Kind != BarrierErrorKind.Busy)
                {
                    return requested.Value.ToString();
                }
            }
            if (Client.Passed(deadline) || this._worker.Finished)
                return "the output did not end the epoch";
            Wakeup.Wait(Client.IoWait);
        }
    }

    /// <summary>
    /// Closes the output the epochs played on and answers how they ended: the output owner stops, the selection is
    /// kept for the next run while the output stays well, and an epoch closing with the output is answered with its
    /// Stop or Flush, or failed
    /// </summary>
    /// <param name="closing">How the epochs ended</param>
    /// <returns>How the run ends</returns>
    private RunEnd Close(Closing closing)
    {
        string? failureText = closing.Failure;
        ClientException? terminal = closing.Terminal;
        long stopDeadline = Client.After(Client.OutputTimeout);
        string? cleanup = this.StopOwner(stopDeadline);
        WireU64? stoppedPosition;
        bool lost;
        Parked? returned = null;
        string? joined;

        if (cleanup is not null)
        {
            // A failed cleanup also closes only the track, an output that did not open is retried at the next epoch
            // and a broken connection is reconnected
            if (terminal is null)
            {
                failureText = failureText is { } primary ? $"{primary}; cleanup: {cleanup}" : $"cleanup: {cleanup}";
            }
            else if (terminal.Kind == ClientErrorKind.Shutdown)
            {
                Log.Write(LogComponent.Middleware, LogLevel.Warn, $"cleanup: {cleanup}");
            }
            else
            {
                terminal = terminal.WithCleanup(cleanup);
            }
            this.Teardown(stopDeadline);
        }
        stoppedPosition = closing.Epoch is { } closedEpoch
            ? this.ConfirmedStoppedPosition(closedEpoch.StartPosition, closedEpoch.Playback)
            : null;
        lost = this._coordinator.OutputWasLost;
        if (terminal is null && cleanup is null)
        {
            returned = this._coordinator.IntoParked();
            if (returned is null)
            {
                this.Teardown(stopDeadline);
                failureText = "output owner did not return Parked";
            }
        }
        this._client.Declared!.ClosedAt = Stopwatch.GetTimestamp();
        this._worker.Join();
        if (this._worker.Crashed)
            joined = "output worker panicked";
        else if (this._worker.Error is { } ownerError)
            joined = $"output worker: {ownerError}";
        else
            joined = null;
        if (joined is not null)
            failureText = failureText is { } primary ? $"{primary}; {joined}" : joined;
        // The executor comes back to be disposed before the timeline and the pool recover
        (returned ?? this._coordinator.IntoParked())?.Dispose();
        // An output that failed or vanished is read again at the next epoch
        if (terminal is null && failureText is null && !lost)
            this._client.Declared!.Selection = this._coordinator.Selection;
        if (closing.Epoch is not { } closed || stoppedPosition is not { } stopped)
        {
            if (failureText is not null)
                Log.Write(LogComponent.Middleware, LogLevel.Warn, $"output failed between epochs: {failureText}");
            return new RunEnd(null, terminal, null, closing.Next);
        }
        if (terminal is not null)
            return new RunEnd(closed.Epoch, terminal, null, null);
        return this.AnswerClosed(closed, stopped, closing.Requested, failureText);
    }

    /// <summary>
    /// Ends the stream, closes the output and shuts its owner down, waiting for it to acknowledge
    /// </summary>
    /// <param name="deadline">The <see cref="Stopwatch"/> timestamp the stop ends at</param>
    /// <returns>The text of the error, null when the owner stopped</returns>
    private string? StopOwner(long deadline)
    {
        if ((this.EndStream(this._stream, deadline) ?? this.CloseOutput(deadline)) is { } closeError)
            return closeError;
        while (true)
        {
            if (this._coordinator.ShutdownStep() is { } shutdownError)
                return shutdownError.ToString();
            if (this._coordinator.Stopped)
                return null;
            if (Client.Passed(deadline))
                return "output owner did not acknowledge shutdown";
            Wakeup.Wait(Client.IoWait);
        }
    }

    /// <summary>
    /// Answers the epoch that closed with the output: a failed one reports its failure and, unless the Stop or Flush
    /// of the server was already read, waits for it; the others get their <c>Stopped</c> or <c>Flushed</c>
    /// </summary>
    /// <param name="closed">The epoch that closed</param>
    /// <param name="stopped">The position the output confirmed for it</param>
    /// <param name="requested">The Stop (false) or Flush (true) of the server already read</param>
    /// <param name="failureText">The failure of the output, null when it closed well</param>
    /// <returns>How the run ends</returns>
    private RunEnd AnswerClosed(ClosedEpoch closed, WireU64 stopped, bool? requested, string? failureText)
    {
        SessionId session = this._link.Session;

        if (failureText is not null)
        {
            // The track fails, the player stays connected and answers the Stop or Flush of this epoch, already read
            // or still to come
            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"epoch {closed.Epoch.Value} failed: {failureText}");
            this._link.Send(new ControlMessage.Error
            {
                Session = session, Epoch = closed.Epoch, Code = ErrorCode.DeviceIo, Message = failureText, Fatal = false,
            });
            this._link.Send(new ControlMessage.PlaybackStatus
            {
                Session = session,
                Epoch = closed.Epoch,
                State = PlaybackState.Failed,
                Position = stopped,
                PositionQuality = PositionQuality.Unavailable,
                BufferedUnits = 0UL,
                TotalConsumedBytes = closed.ConsumedBytes,
                Underruns = this._model.OutputUnderruns - closed.UnderrunsBefore,
                PlayerJiffies = this._client.Clock.Now().WireJiffies().Value,
                ObservedJiffies = this._client.Clock.Now().WireJiffies().Value,
            });
            if (requested is null)
                return new RunEnd(closed.Epoch, null, stopped, null);
        }
        this._link.Send(requested == true
            ? new ControlMessage.Flushed { Session = session, Epoch = closed.Epoch }
            : new ControlMessage.Stopped { Session = session, Epoch = closed.Epoch, Position = stopped });
        return new RunEnd(closed.Epoch, null, null, null);
    }

    /// <summary>
    /// Recovers the timeline and the pool of the output, then records how the epoch of <paramref name="end"/> ended.
    /// The pool and timeline belong to the output: a failed recovery is logged and reported to the server with the
    /// epoch that closes, and the player keeps running
    /// </summary>
    /// <param name="end">How the run ends</param>
    /// <returns>The <c>Prepare</c> a new read serves, null when there is none</returns>
    private ControlMessage.Prepare? Recover(RunEnd end)
    {
        HandleError? recovery = this._render.RecoverTimelineNonRt(this._parts.Receiver);
        bool poolRecovered = this._parts.Recover().Complete;
        List<string> problems = new List<string>();

        if (recovery is { } recoveryError)
            problems.Add($"timeline recovery: {recoveryError}");
        if (!poolRecovered)
            problems.Add("pool recovery incomplete");
        if (problems.Count > 0)
        {
            string message = $"cleanup: {string.Join("; ", problems)}";

            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"output {message}");
            if (end.Error is null && end.Last is { } epoch)
                this._link.Send(new ControlMessage.Error
                {
                    Session = this._link.Session, Epoch = epoch, Code = ErrorCode.DeviceIo, Message = message, Fatal = false,
                });
        }
        if (end.Last is { } finished)
        {
            if (end.Error is not null)
            {
                this._link.CloseEpochFailed(finished, end.Error);
            }
            else
            {
                this._link.CloseEpoch(finished, end.FailedAt);
            }
        }
        else if (end.Error is not null)
        {
            throw end.Error;
        }
        return end.Next;
    }

    /// <summary>
    /// One control turn of the output. A lost output that follows the default of the system reopens on the device the
    /// default names by then, declared first
    /// </summary>
    /// <returns>The text of the error, null when the turn succeeded</returns>
    private string? Drive()
    {
        MonotonicTime now = this._client.Clock.Now();

        if (this._coordinator.ReopenDue(this._model, now))
        {
            if (this.FollowDefault() is { } unread)
                this._coordinator.PutOffReopen(unread, now);
            // The device that opens holds a level of its own, even the one that left: it gets the volume before it plays
            if (this._config.Volume == VolumeMode.Hardware)
                this._coordinator.AwaitVolume();
        }
        if (this._coordinator.Service(this._model, this._owner, now) is { } serviceError)
            return serviceError.ToString();
        return this._model.Drive(now, this._owner, this._coordinator)?.ToString();
    }

    /// <summary>
    /// One turn between epochs, while the output stays open and held: it follows the release of the embedding
    /// application, drives the epoch controls and declares the buffer the output applied. A lost output ends the
    /// wait as a playback fault
    /// </summary>
    private void BetweenEpochs()
    {
        this.FollowRelease();
        this.DriveEpoch();
        if (this._coordinator.OutputLost)
            throw ClientException.Playback("output lost");
        this.ReportApplied();
    }

    /// <summary>
    /// Stops the output owner of an epoch that failed before playing, and waits for its thread
    /// </summary>
    /// <param name="ports">The ports of the output endpoint</param>
    /// <param name="parked">The parked executor, disposed once the thread ended</param>
    private void Abort(EndpointPorts ports, Parked parked)
    {
        ports.Abort();
        while (!this._worker.Finished)
        {
            ports.Poll();
            Wakeup.Wait(Client.IoWait);
        }
        this._worker.Join();
        parked.Dispose();
    }

    /// <summary>
    /// Aborts the output after a failed cleanup and tears it down
    /// </summary>
    /// <param name="deadline">The <see cref="Stopwatch"/> timestamp the teardown ends at</param>
    private void Teardown(long deadline)
    {
        this._coordinator.Abort();
        while (!this._coordinator.Stopped && !this._worker.Finished && !Client.Passed(deadline))
        {
            if (this._coordinator.TeardownStep() is { } teardownError)
                Log.Write(LogComponent.Output, LogLevel.Warn, $"native teardown: {teardownError}");
            Wakeup.Wait(Client.IoWait);
        }
    }

    /// <summary>
    /// Holds the output after the last written batch and ends the stream
    /// </summary>
    /// <param name="stream">The stream of the epoch, null when it has none</param>
    /// <param name="deadline">The <see cref="Stopwatch"/> timestamp the wait for the Hold ends at</param>
    /// <returns>The text of the error, null when the stream ended</returns>
    private string? EndStream(IAudioStream? stream, long deadline)
    {
        // The output applies the Hold only at the start of a turn, so after the commit of the last written batch.
        // Cancelling earlier would reject a batch already in the device.
        CommandSeq? hold = this._model.QueueExecution(this._owner, ExecutionAction.Hold, out CommandSeq queued) is null
            ? queued
            : null;

        while (this._owner.Context.Binding is not null && !(hold is { } held && this._model.OutputApplied(held))
               && !Client.Passed(deadline) && !this._worker.Finished)
        {
            if (this.Drive() is { } driveError)
                return driveError;
            if (hold is null && this._model.QueueExecution(this._owner, ExecutionAction.Hold, out CommandSeq retried) is null)
                hold = retried;
            Wakeup.Wait(Client.IoWait);
        }
        this._model.Controller.CancelRaw();
        return stream?.Fail(this._producer)?.ToString();
    }

    /// <summary>
    /// Powers the output off and waits for its endpoint to close
    /// </summary>
    /// <param name="deadline">The <see cref="Stopwatch"/> timestamp the close ends at</param>
    /// <returns>The text of the error, null when the endpoint closed</returns>
    private string? CloseOutput(long deadline)
    {
        // An open or close in flight completes first, unless the output faulted
        while (this._model.Controller.PowerBusy && !this._model.OutputAdmissionClosed)
        {
            if (this.Drive() is { } driveError)
                return driveError;
            if (Client.Passed(deadline) || this._worker.Finished)
                return "output power did not settle";
            Wakeup.Wait(Client.IoWait);
        }
        // The faulted output has already asked to close the orphan endpoint: wait for that, as for Stop
        if (this._model.DisableOutput(this._client.Clock.Now(), this._owner) is { } disableError
            && !(disableError.Kind == SessionErrorKind.Power && disableError.Power.Kind == PowerErrorKind.Busy
                 && this._model.OutputAdmissionClosed))
            return disableError.ToString();
        while (this._owner.Context.Binding is not null)
        {
            if (this.Drive() is { } driveError)
                return driveError;
            if (Client.Passed(deadline) || this._worker.Finished)
                return "output Stop did not return a real Parked/close ACK";
            Wakeup.Wait(Client.IoWait);
        }
        return null;
    }

    /// <summary>
    /// <c>Stopped.position</c>: the last content position the output confirmed. Native outputs use only a mapped
    /// presentation, since committed progress measures what the renderer accepted
    /// </summary>
    /// <param name="start">The content position the epoch began at</param>
    /// <param name="epoch">The playback epoch</param>
    /// <returns>The confirmed position, <paramref name="start"/> when the output confirmed none</returns>
    private WireU64 ConfirmedStoppedPosition(WireU64 start, PlaybackEpoch epoch)
    {
        if (this._config.Output == OutputTarget.Stdout)
            return this._coordinator.WrittenPosition is { } sample && sample.Context.Playback == epoch
                   && sample.Position.Committed.Playback == sample.Context.Playback
                   && sample.Position.Committed.Endpoint == sample.Context.Endpoint
                   && sample.Position.Committed.Binding == sample.Context.Binding
                ? Client.Saturating(start.Value, sample.Position.Committed.Content.Count)
                : start;
        return this._coordinator.LastPresentedPosition is { } capture && capture.Context.Playback == epoch
               && capture.Position.Presented.AsKnown is { } mapped
               && mapped.Playback == capture.Context.Playback && mapped.Endpoint == capture.Context.Endpoint
               && mapped.Binding == capture.Context.Binding
            ? Client.Saturating(start.Value, mapped.Content.Count)
            : start;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The output coordinator
    /// </summary>
    public OutputCoordinator Coordinator { get { return this._coordinator; } }

    /// <summary>
    /// What the epoch playing does when its output moves to another device, which starts at volume 0
    /// </summary>
    public Action? Silenced { private get; set; }

    /// <summary>
    /// The engine of the output
    /// </summary>
    public RawPlayback Model { get { return this._model; } }

    /// <summary>
    /// The owner of the engine's controls
    /// </summary>
    public ControlOwner Owner { get { return this._owner; } }

    /// <summary>
    /// The producer of the output pool
    /// </summary>
    public PoolProducer Producer { get { return this._producer; } }

    #endregion

    #region Nested types

    /// <summary>
    /// An epoch closing with the teardown of its output
    /// </summary>
    /// <param name="Epoch">The epoch of the server</param>
    /// <param name="StartPosition">The content position of the first frame the output plays</param>
    /// <param name="Playback">The playback epoch of the engine</param>
    /// <param name="ConsumedBytes">The bytes the epoch consumed</param>
    /// <param name="UnderrunsBefore">The output underruns before the epoch</param>
    private readonly record struct ClosedEpoch(
        WireU64 Epoch, WireU64 StartPosition, PlaybackEpoch Playback, ulong ConsumedBytes, ulong UnderrunsBefore);

    /// <summary>
    /// How the epochs of an output end
    /// </summary>
    /// <param name="Epoch">The epoch closing with the teardown, if one was playing</param>
    /// <param name="Requested">The Stop (false) or Flush (true) of the server already read, answered after the
    /// teardown, also after a failure</param>
    /// <param name="Failure">A fault of the output, with which the epoch fails and the player stays</param>
    /// <param name="Terminal">An error that ends the epoch as it is</param>
    /// <param name="Next">The <c>Prepare</c> a new read of the output serves</param>
    private readonly record struct Closing(
        ClosedEpoch? Epoch, bool? Requested, string? Failure, ClientException? Terminal, ControlMessage.Prepare? Next);

    /// <summary>
    /// How a run of the output ends
    /// </summary>
    /// <param name="Last">The epoch that ended with the run, if one did</param>
    /// <param name="Error">The error that ended it</param>
    /// <param name="FailedAt">The position a failed epoch reached, answered at the Stop or Flush still to come</param>
    /// <param name="Next">The <c>Prepare</c> a new read of the output serves</param>
    private readonly record struct RunEnd(WireU64? Last, ClientException? Error, WireU64? FailedAt, ControlMessage.Prepare? Next);

    #endregion
}
