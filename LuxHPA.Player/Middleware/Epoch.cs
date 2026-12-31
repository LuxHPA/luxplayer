// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Player.Platform;
using LuxHPA.Player.Session;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Flow;
using LuxHPA.Protocol.Framing;
using LuxHPA.Protocol.Messages;
using System.Buffers;
using System.Diagnostics;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// One playback epoch as its controls and reports see it: whose it is, the lane its replies and status go out on, and
/// the stream its audio fills
/// </summary>
internal sealed class Epoch
{
    #region Constants

    /// <summary>The most controls queued behind an action or volume change, the volume beside them</summary>
    internal const int MaxDeferred = 64;

    #endregion

    #region Fields

    /// <summary>The client of the player</summary>
    private readonly Client _client;

    /// <summary>The output the epoch plays on</summary>
    private readonly OutputRun _output;

    /// <summary>The connection to the server</summary>
    private readonly Link _link;

    /// <summary>The playback epoch of the output</summary>
    private readonly PlaybackEpoch _playback;

    /// <summary>The flow control of the audio lane</summary>
    private readonly FlowReceiver _flow;

    /// <summary>The stream the audio fills</summary>
    private readonly IAudioStream _stream;

    /// <summary>The underruns of the output before the epoch</summary>
    private readonly ulong _underrunsBefore;

    /// <summary>The earliest time the playback starts at, if any</summary>
    private readonly MonotonicTime? _startNotBefore;

    /// <summary>The session of the epoch</summary>
    private readonly SessionId _session;

    /// <summary>The number of the epoch</summary>
    private readonly WireU64 _epoch;

    /// <summary>The content position of the first frame the output plays: the start of the epoch past the pre-skip
    /// of Opus, which the stream drops and counts as played</summary>
    private readonly WireU64 _startPosition;

    /// <summary>How the volume applies</summary>
    private readonly VolumeMode _volumeMode;

    /// <summary>The DSP latency units the epoch starts with, before the content</summary>
    private readonly ulong _latencyUnits;

    /// <summary>The units the output plays per second</summary>
    private readonly ulong _unitsPerSecond;

    /// <summary>The bytes of the pool the server may fill</summary>
    private readonly ulong _poolBytes;

    /// <summary>The bytes played that make a credit go: an eighth of the pool, at least one block</summary>
    private readonly ulong _creditBatch;

    /// <summary>The controls queued while an action or volume change is still being applied</summary>
    private readonly Queue<DeferredControl> _deferred = new Queue<DeferredControl>();

    /// <summary>The state of the playback</summary>
    private PlaybackState _playbackState = PlaybackState.Buffering;

    /// <summary>The action queued in the engine</summary>
    private PendingAction? _action;

    /// <summary>The volume queued in the engine</summary>
    private PendingVolume? _volume;

    /// <summary>The timed control applied and not yet completed</summary>
    private TimedControl? _activeTimed;

    /// <summary>The last finite command ID taken</summary>
    private ulong _lastCommandId;

    /// <summary>Whether the server stopped or flushed the epoch</summary>
    private bool _stopping;

    /// <summary>Whether the epoch ends with a Flush</summary>
    private bool _flushed;

    /// <summary>Start arrived and waits for the device's need to be received</summary>
    private bool _startPending;

    /// <summary>When the last playback status went, as a <see cref="Stopwatch"/> timestamp</summary>
    private long _reportedAt = Stopwatch.GetTimestamp();

    /// <summary>The output observation of the last status sent</summary>
    private ObservationSeq? _reportedCapture;

    /// <summary>The state of the last status sent</summary>
    private PlaybackState _reportedState = PlaybackState.Buffering;

    /// <summary>The position of the last status sent</summary>
    private WireU64 _reportedPosition;

    /// <summary>The buffered units of the last status sent</summary>
    private ulong? _reportedBuffered;

    /// <summary>A presented position past the start has been reported</summary>
    private bool _trackStarted;

    /// <summary>The bytes the output played since the last credit</summary>
    private ulong _uncredited;

    /// <summary>The audio bytes pushed into the stream</summary>
    private ulong _receivedBytes;

    /// <summary>The credit of the bytes played</summary>
    private CreditUpdate _credit;

    /// <summary>An audio block admitted waits for room in the stream</summary>
    private bool _parked;

    /// <summary>What the player declared for the epoch, sent again after a resume</summary>
    private readonly ControlMessage.Prepared _prepared;

    /// <summary>The resumes of the link the epoch has declared itself again after</summary>
    private int _generation;

    /// <summary>Whether a resume asks for the status at once</summary>
    private bool _restated;

    /// <summary>
    /// Whether the output is held because the pool ran empty while the epoch played: it resumes once the stream holds
    /// what the device needs to start, as at the start of the epoch. A start or resume of the server leaves it held
    /// </summary>
    private bool _refilling;

    /// <summary>The audio of a later epoch that comes before its Prepare</summary>
    private readonly EarlyFrames _early = new EarlyFrames();

    /// <summary>The data of the waiting block still to push</summary>
    private ReadOnlySequence<byte> _pending;

    /// <summary>The units of the waiting block</summary>
    private uint _pendingUnits;

    /// <summary>The admission of the waiting block</summary>
    private Admission _admission;

    #endregion

    #region Constructor

    /// <summary>
    /// An epoch of <paramref name="link"/> that <paramref name="prepare"/> prepared
    /// </summary>
    /// <param name="client">The client of the player</param>
    /// <param name="output">The output the epoch plays on</param>
    /// <param name="link">The connection to the server</param>
    /// <param name="prepare">The <c>Prepare</c> of the epoch</param>
    /// <param name="prepared">The <c>Prepared</c> the player declared the epoch with</param>
    /// <param name="playback">The playback epoch of the output</param>
    /// <param name="flow">The flow control of the audio lane</param>
    /// <param name="stream">The stream the audio fills</param>
    /// <param name="underrunsBefore">The underruns of the output before the epoch</param>
    /// <param name="startNotBefore">The earliest time the playback starts at, if any</param>
    public Epoch(
        Client client, OutputRun output, Link link, ControlMessage.Prepare prepare, ControlMessage.Prepared prepared, PlaybackEpoch playback,
        FlowReceiver flow, IAudioStream stream, ulong underrunsBefore, MonotonicTime? startNotBefore)
    {
        this._client = client;
        this._output = output;
        this._link = link;
        this._prepared = prepared;
        this._generation = link.Generation;
        this._playback = playback;
        this._flow = flow;
        this._stream = stream;
        this._underrunsBefore = underrunsBefore;
        this._startNotBefore = startNotBefore;
        this._session = link.Session;
        this._epoch = prepare.Epoch;
        this._startPosition = prepare.StartPosition.Value + (prepare.CodecDelayUnits ?? 0);
        this._reportedPosition = this._startPosition;
        this._volumeMode = client.Config.Volume;
        this._latencyUnits = prepare.LatencyUnits.Value;
        this._unitsPerSecond = UnitsPerSecond(prepare.Format);
        this._poolBytes = flow.InitialCredit.TotalGrantedBytes.Value;
        this._creditBatch = Math.Max(this._poolBytes / 8, (ulong)stream.BlockBytesOfSlot);
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Plays the epoch until the server stops or flushes it: audio goes into the stream, controls are reduced and the
    /// playback is reported
    /// </summary>
    /// <remarks>
    /// Each turn drains what the lanes hold, takes back what the output played and pushes the audio that fits, then
    /// the thread sleeps until the server sends, the output or the application wakes it, or the next deadline: a
    /// heartbeat, a status, a delayed start, or the time the output takes to play an eighth of the pool. The output's
    /// events wake it only while a control, the start or the end of the stream waits on them
    /// </remarks>
    /// <returns>Whether the epoch ended with a Flush</returns>
    public bool Run()
    {
        IClockPort clock = this._client.Clock;
        long lastHeartbeat = Stopwatch.GetTimestamp();
        ulong acceptedUnits = 0;
        bool endedSent = false;
        List<TimedControl> superseded;

        this._link.Open(this);
        this._output.Silenced = this.DropVolumes;
        try
        {
            while (!this._stopping)
            {
                if (Shutdown.Stopping)
                    throw ClientException.Shutdown();
                this._link.Turn();
                // A resumed session may have lost what the epoch declared: it goes again, and the status at once
                if (this._generation != this._link.Generation)
                {
                    this._generation = this._link.Generation;
                    this._link.Send(this._prepared);
                    this._link.SendCredit(this._epoch, this._flow.TotalGranted);
                    this._uncredited = 0;
                    this._restated = true;
                }
                // Followed from before the turn: an event of the output during it ends the wait at once
                Wakeup.FollowOutput(true);
                this._output.DriveEpoch();
                this._output.ReportApplied();
                this.ProgressPendingControls(clock.Now());
                this.Reclaim();
                if (this._stream.TryFlush(this._output.Producer) is { } flushError)
                    throw ClientException.Playback(flushError.ToString());
                this.TryFinishStream();
                while (!this._stopping && this._link.NextControl() is { } frame)
                    this.Receive(frame, clock.Now());
                while (!this._stopping && this.PushAudio(ref acceptedUnits))
                {
                }
                if (this._stopping)
                    break;
                this.FollowRefill();

                if (Stopwatch.GetElapsedTime(lastHeartbeat) >= this._link.Heartbeat)
                {
                    this._link.Send(new ControlMessage.Heartbeat
                    {
                        Session = this._session, Nonce = (ulong)Stopwatch.GetElapsedTime(lastHeartbeat).Ticks * 100,
                    });
                    lastHeartbeat = Stopwatch.GetTimestamp();
                }
                if (!endedSent && this._flow.IsFinished && this._stream.Finished
                    && this._output.LogicalOutputDrained(this._playback, acceptedUnits - Math.Min(acceptedUnits, this._stream.DroppedUnits))
                    && this._output.EnginePositionProjection(this._startPosition, this._playback) is { } projection)
                {
                    this._playbackState = PlaybackState.Ended;
                    this.ReportPlayback(acceptedUnits, projection);
                    endedSent = true;
                }
                this.ReportPlayback(acceptedUnits, null);
                this._client.Journal.Send(this._link);
                this.Wait(acceptedUnits, Math.Min(lastHeartbeat + Link.Ticks(this._link.Heartbeat), this._link.Deadline));
            }
        }
        finally
        {
            this._link.Open(null);
            this._output.Silenced = null;
            // The frames of a later epoch dropped so far are counted once, however the epoch ends
            this._early.Report();
        }

        // The timed controls still open are superseded by the end of the epoch, each once
        superseded = new List<TimedControl>(3);
        foreach (TimedControl? timed in (ReadOnlySpan<TimedControl?>)[this._action?.Supersedes, this._action?.Timed, this._activeTimed])
        {
            if (timed is { } control && !superseded.Contains(control))
                superseded.Add(control);
        }
        this._action = null;
        this._activeTimed = null;
        foreach (TimedControl timed in superseded)
            this.SendControlResult(timed, ControlPhase.Superseded);
        // So are the queued finite controls
        while (this._deferred.TryDequeue(out DeferredControl queued))
        {
            if (FiniteCommandId(queued.Message) is { } commandId)
                this.SendCommandResult(commandId, ControlPhase.Superseded, null);
        }
        return this._flushed;
    }

    /// <summary>
    /// What the player holds of the epoch, for the <c>Hello</c> that resumes its session: the next block it takes, after
    /// the one waiting for room, and the credit it granted
    /// </summary>
    /// <param name="token">The token of the session</param>
    /// <returns>The figures of the resume</returns>
    public SessionResume Figures(ResumeToken token)
    {
        return new SessionResume
        {
            Token = token, Epoch = this._epoch, NextSequence = this._flow.NextSequence.Value + (this._parked ? 1UL : 0UL),
            TotalGrantedBytes = this._flow.TotalGranted,
        };
    }

    /// <summary>
    /// The units the output plays per second in <paramref name="format"/>: the frames of PCM and of the PCM that Opus
    /// decodes to, the bits per channel of DSD
    /// </summary>
    /// <param name="format">The wire format of the epoch</param>
    /// <returns>The units per second</returns>
    public static ulong UnitsPerSecond(AudioFormat format) => format switch
    {
        AudioFormat.Pcm pcm => pcm.SampleRateHz,
        AudioFormat.Dsd dsd => dsd.BitRateHz,
        AudioFormat.Opus opus => opus.SampleRateHz,
        _ => throw ClientException.Prepare($"unknown audio format {format}"),
    };

    /// <summary>
    /// How long the output takes to play the bytes still due for the next credit, at the units per byte received in
    /// the epoch: wire bytes for PCM and DSD, compressed bytes for Opus
    /// </summary>
    /// <param name="creditBatch">The bytes played that make a credit go</param>
    /// <param name="uncredited">The bytes played since the last credit</param>
    /// <param name="acceptedUnits">The units of the blocks pushed whole</param>
    /// <param name="receivedBytes">The audio bytes pushed into the stream, nonzero</param>
    /// <param name="unitsPerSecond">The units the output plays per second</param>
    /// <returns>The time to the next credit</returns>
    public static TimeSpan CreditWait(
        ulong creditBatch, ulong uncredited, ulong acceptedUnits, ulong receivedBytes, ulong unitsPerSecond) =>
        TimeSpan.FromSeconds((double)(creditBatch - Math.Min(creditBatch, uncredited)) * acceptedUnits / receivedBytes / unitsPerSecond);

    #endregion

    #region Private methods

    /// <summary>
    /// Takes a control the server sent: the log level is answered by the journal, the requests about the devices go to
    /// the client, the rest is reduced on the epoch. An audio block on the control lane is dropped
    /// </summary>
    /// <param name="frame">The frame received</param>
    /// <param name="sampledAt">When the turn sampled the clock</param>
    private void Receive(DecodedFrame frame, MonotonicTime sampledAt)
    {
        if (frame.Kind != FrameKind.Control)
            return;
        if (this._client.Journal.Reply(frame.Control!, this._session) is { } reply)
        {
            this._link.Send(reply);
            return;
        }
        if (this._client.Request(frame.Control!, this._link))
            return;
        this.ReduceControl(this._client.ApplyMusicServerVolume(frame.Control!), sampledAt, false);
    }

    /// <summary>
    /// Pushes the next audio block into the stream, the one waiting for room first
    /// </summary>
    /// <param name="acceptedUnits">The units of the blocks pushed whole, increased by this one</param>
    /// <returns>False when the audio lane holds no block or the stream has no room for it, which then waits</returns>
    private bool PushAudio(ref ulong acceptedUnits)
    {
        if (!this._parked)
        {
            AudioHeader header;

            if (this._link.NextAudio() is not { } frame)
                return false;
            if (frame.Kind == FrameKind.Control)
            {
                this.Receive(frame, this._client.Clock.Now());
                return true;
            }
            header = frame.AudioHeader;
            if (header.Epoch.Value < this._epoch.Value)
                return true;
            if (header.Epoch != this._epoch)
            {
                this._early.Drop(header.Epoch.Value);
                return true;
            }
            if (this._flow.Admit(in header, frame.AudioData, out this._admission) is { } admitError)
                throw ClientException.Playback(admitError.ToString());
            if (this._stream.Declare(this._output.Producer, header.Units) is { } declareError)
                throw ClientException.Playback(declareError.ToString());
            // The block borrows the audio lane until its next read, which waits for the push
            this._pending = frame.AudioData;
            this._pendingUnits = header.Units;
            this._parked = true;
        }
        while (!this._pending.IsEmpty)
        {
            if (this._stream.Push(this._output.Producer, this._pending.FirstSpan, out int copied) is { } pushError)
                throw ClientException.Playback(pushError.ToString());
            if (copied == 0)
                return false;
            this._pending = this._pending.Slice(copied);
            this._receivedBytes += (ulong)copied;
        }
        this._parked = false;
        if (this._flow.Commit(in this._admission) is { } commitError)
            throw ClientException.Playback(commitError.ToString());
        if (acceptedUnits > ulong.MaxValue - this._pendingUnits)
            throw ClientException.Playback("buffered unit counter overflow");
        acceptedUnits += this._pendingUnits;
        this.TryFinishStream();
        return true;
    }

    /// <summary>
    /// Holds the output when the pool runs empty while the epoch plays, so it does not play silence, and resumes it
    /// once the stream holds what the device needs to start, as at the start of the epoch, or every block up to the
    /// end of the stream has come. An epoch that has received no audio yet has not run out of it. The epoch reports
    /// buffering meanwhile, at the position where the audio ran out
    /// </summary>
    private void FollowRefill()
    {
        CommandSeq sequence;

        // A volume taken in this turn stays in the command slot of the engine until the next one
        if (this._action is not null || this._volume is not null || this._activeTimed is not null)
            return;
        if (!this._refilling)
        {
            if (this._playbackState != PlaybackState.Playing || this._flow.IsFinished || this._receivedBytes == 0
                || this._receivedBytes != this.ConsumedBytes)
                return;
            Log.Write(LogComponent.Middleware, LogLevel.Info, $"epoch {this._epoch.Value} ran out of audio: holding the output until the stream holds what the device needs to start");
            if (this._output.Model.QueueExecution(this._output.Owner, ExecutionAction.Hold, out sequence) is { } holdError)
                throw ClientException.Playback(holdError.ToString());
            this._action = new PendingAction(sequence, PlaybackState.Buffering, null, null, Stopwatch.GetTimestamp());
            this._refilling = true;
            return;
        }
        if (!this._stream.StartReady && !this._flow.IsFinished)
            return;
        Log.Write(LogComponent.Middleware, LogLevel.Info, $"epoch {this._epoch.Value} refilled: resuming the output");
        // The output held for the refill may have closed for the idle time
        this.Wake();
        if (this._output.Model.QueueExecution(this._output.Owner, ExecutionAction.Resume, out sequence) is { } resumeError)
            throw ClientException.Playback(resumeError.ToString());
        this._action = new PendingAction(
            sequence, this._flow.IsFinished ? PlaybackState.Draining : PlaybackState.Playing, null, null, Stopwatch.GetTimestamp());
        this._refilling = false;
    }

    /// <summary>
    /// Sleeps until <paramref name="deadline"/> or sooner: until the status is due, a delayed start, or the output
    /// played the rest of a credit batch. A stream that plays with less than half the pool may need its staged bytes
    /// published before the output runs short of them: the wait stays as short as a polling turn. A stream that plays
    /// with half the pool or more leaves the audio that arrives on its lane until the next turn, which takes it all at
    /// once: waking for each message of a burst costs far more CPU than the audio
    /// </summary>
    /// <param name="acceptedUnits">The units of the blocks pushed whole</param>
    /// <param name="deadline">The <see cref="Stopwatch"/> timestamp of the heartbeat or the timeout</param>
    private void Wait(ulong acceptedUnits, long deadline)
    {
        long now = Stopwatch.GetTimestamp();
        bool filled = false;

        deadline = Math.Min(Math.Min(deadline, this._reportedAt + Link.Ticks(this._link.Heartbeat)), now + Link.Ticks(Client.TurnWait));
        if (this._startPending && this._startNotBefore is { } at)
        {
            deadline = Math.Min(deadline, now + Link.Ticks(TimeSpan.FromTicks(
                (long)((at.Nanoseconds - Math.Min(at.Nanoseconds, this._client.Clock.Now().Nanoseconds)) / 100))));
        }
        if (this._playbackState == PlaybackState.Playing && !this._flow.IsFinished)
        {
            TimeSpan rest;

            filled = this._receivedBytes - this.ConsumedBytes >= this._poolBytes / 2 && acceptedUnits != 0;
            rest = filled
                ? CreditWait(this._creditBatch, this._uncredited, acceptedUnits, this._receivedBytes, this._unitsPerSecond)
                : Client.IoWait;
            deadline = Math.Min(deadline, now + Link.Ticks(rest));
        }
        Wakeup.FollowOutput(this._startPending || this._action is not null || this._volume is not null || this._activeTimed is not null
                            || this._deferred.Count != 0 || this._flow.IsFinished
                            || this._playbackState == PlaybackState.Scheduled || this._playbackState == PlaybackState.Skipping
                            || this._playbackState == PlaybackState.Draining
                            || (this._playbackState == PlaybackState.Playing && !this._trackStarted));
        this._link.Wait(!this._parked && !filled, deadline);
    }

    /// <summary>
    /// Reports the playback: at once on a change of state, the first played frame or an emptied buffer, else at the
    /// heartbeat
    /// </summary>
    /// <param name="acceptedUnits">The units of the blocks pushed whole</param>
    /// <param name="terminal">The final position, null while the epoch plays</param>
    private void ReportPlayback(ulong acceptedUnits, Projection? terminal)
    {
        IClockPort clock = this._client.Clock;
        ulong underruns = this._output.Model.OutputUnderruns - this._underrunsBefore;
        Projection? projection = terminal ?? this._output.EnginePositionProjection(this._startPosition, this._playback);
        bool stateChange;
        ulong buffered;
        bool started;
        bool reportEvent;
        PositionReport? status = null;
        uint observed = 0;

        // Initial playback is reported at the first output observation, ahead of the heartbeat
        stateChange = this._reportedState != this._playbackState
                      && (projection is not null || this._reportedCapture is not null || this._playbackState == PlaybackState.Paused);
        buffered = this.BufferedUnits(acceptedUnits);
        // The first played frame of the track is reported at once: the first observation may be silence, still at the
        // start, and a written position the output has not presented is not played
        started = !this._trackStarted && projection is { } first
                  && first.Position != this._startPosition && first.Quality != PositionQuality.Unavailable;
        // An emptied buffer is also reported at the event, unless the refill reports it with its change to buffering:
        // LuxDSP takes two empty statuses in a row as a player waiting on the end of the stream
        reportEvent = stateChange || started || this._restated
                      || (buffered == 0 && !this._refilling && this._reportedBuffered is { } before && before != 0);
        if (terminal is null && !reportEvent && Stopwatch.GetElapsedTime(this._reportedAt) < this._link.Heartbeat)
            return;

        if (projection is { } seen)
        {
            if (reportEvent || this._reportedCapture != seen.Capture)
            {
                status = new PositionReport(seen.Position, seen.Quality);
                observed = seen.Jiffies;
                this._reportedCapture = seen.Capture;
            }
        }
        else if (reportEvent)
        {
            status = new PositionReport(this._reportedPosition, PositionQuality.Unavailable);
            observed = clock.Now().WireJiffies().Value;
        }
        if (status is { } report)
        {
            // The server measures the buffer by the credit it holds against the bytes consumed
            this.SendCredit();
            this._link.Send(new ControlMessage.PlaybackStatus
            {
                Session = this._session,
                Epoch = this._epoch,
                State = this._playbackState,
                Position = report.Position,
                PositionQuality = report.Quality,
                BufferedUnits = buffered,
                TotalConsumedBytes = this.ConsumedBytes,
                Underruns = underruns,
                PlayerJiffies = clock.Now().WireJiffies().Value,
                ObservedJiffies = observed,
            });
            this._reportedState = this._playbackState;
            this._reportedPosition = report.Position;
            this._restated = false;
            this._trackStarted |= report.Position != this._startPosition && report.Quality != PositionQuality.Unavailable;
            this._reportedBuffered = buffered;
        }
        else
        {
            this._link.Send(new ControlMessage.ClockStatus { Session = this._session, PlayerJiffies = clock.Now().WireJiffies().Value });
        }
        this._reportedAt = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// The units the player still buffers. Units the stream holds back until more audio or End do not count, so a
    /// buffer holding only them reports empty: LuxDSP finishes the stream of a player that reports an empty buffer
    /// twice in a row, and a last track shorter than what its DSP chain holds plays only then
    /// </summary>
    /// <param name="acceptedUnits">The units of the blocks pushed whole</param>
    /// <returns>The units accepted and not yet passed, zero once the epoch ended</returns>
    private ulong BufferedUnits(ulong acceptedUnits)
    {
        if (this._playbackState == PlaybackState.Ended)
            return 0;
        return acceptedUnits - Math.Min(acceptedUnits, this._stream.PassedUnits);
    }

    /// <summary>
    /// Follows the queued action and volume to their acknowledgement, takes the gain of the hardware control, and
    /// reduces the next deferred control
    /// </summary>
    /// <param name="sampledAt">When the turn sampled the clock</param>
    private void ProgressPendingControls(MonotonicTime sampledAt)
    {
        this._output.FollowRelease();
        if (this._startPending && this._action is null && this._stream.StartReady && (this._startNotBefore is not { } at || sampledAt >= at))
        {
            this.Wake();
            if (this._output.Model.QueueExecution(this._output.Owner, ExecutionAction.Resume, out CommandSeq sequence) is { } resumeError)
                throw ClientException.Playback(resumeError.ToString());
            this._stream.SetPlaying();
            this._startPending = false;
            this._action = new PendingAction(sequence, PlaybackState.Playing, null, this._activeTimed, Stopwatch.GetTimestamp());
        }
        if (this._action is { } pending)
            this.ProgressAction(pending);
        if (this._activeTimed is { } active && this.TimedCompleted(active))
        {
            this.SendControlResult(active, ControlPhase.Completed);
            this._activeTimed = null;
            if (this._action is { } queued && queued.Supersedes == active)
                this._action = queued with { Supersedes = null };
            if (this._playbackState != PlaybackState.Ended)
                this._playbackState = PlaybackState.Playing;
        }
        if (this._volume is { } pendingVolume)
            this.ProgressVolume(pendingVolume);
        // A lost output that reopened plays once its device has the volume
        if (this._action is null && this._volume is null && this._output.Coordinator.VolumeDue
            && !this._output.Model.Controller.PowerBusy)
            this._output.ApplyVolume(ClientException.Playback);
        this.FollowPlayerVolume(sampledAt);
        if (this._action is null && this._volume is null && this._deferred.TryDequeue(out DeferredControl next))
            this.ReduceControl(next.Message, sampledAt, next.FiniteIdReserved);
    }

    /// <summary>
    /// Follows the queued action: once the output applied it, the timed control it replaces is superseded and the one
    /// it carries applied; one the output did not apply within the apply timeout reopens the output
    /// </summary>
    /// <param name="pending">The queued action</param>
    private void ProgressAction(PendingAction pending)
    {
        this._action = null;
        if (this._output.Model.OutputApplied(pending.Sequence))
        {
            if (pending.Supersedes is { } superseded)
            {
                this.SendControlResult(superseded, ControlPhase.Superseded);
                if (this._activeTimed == superseded)
                    this._activeTimed = null;
            }
            // The output confirms a command at its next observation: a short stream can drain before that, and its
            // end stays the state
            if (this._playbackState != PlaybackState.Ended)
                this._playbackState = pending.Timed is { } done && this.TimedCompleted(done) ? PlaybackState.Playing : pending.State;
            if (pending.Timed is { } timed)
            {
                this.SendControlResult(timed, ControlPhase.Applied);
                this._activeTimed = timed;
            }
        }
        else if (Stopwatch.GetElapsedTime(pending.QueuedAt) >= Client.ApplyTimeout)
        {
            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"playback control not applied within 2s: reopening the output");
            this._output.Coordinator.Reopen(this._output.Owner);
            this._action = pending with { QueuedAt = Stopwatch.GetTimestamp() };
        }
        else
        {
            this._action = pending;
        }
    }

    /// <summary>
    /// Follows the queued volume: once the output applied it, it becomes the volume of the player and the server gets
    /// its <c>VolumeApplied</c>; one the output did not apply within the apply timeout stays the volume the next epoch
    /// applies
    /// </summary>
    /// <param name="pendingVolume">The queued volume</param>
    private void ProgressVolume(PendingVolume pendingVolume)
    {
        this._volume = null;
        if (this._output.Model.OutputOrderedApplied(pendingVolume.Sequence))
        {
            ExecutionSnapshot? execution;
            DeviceVolume? device;
            bool playerSilence;

            this._client.Gains.Set(pendingVolume.Left, pendingVolume.Right);
            execution = this._output.Model.OutputExecution;
            // Only a hardware write leaves a level on a device control
            device = this._volumeMode == VolumeMode.Hardware && execution?.HardwareLevel is { } level
                ? Client.DeviceVolume(level)
                : null;
            playerSilence = execution?.PlayerSilence ?? false;
            Log.Write(LogComponent.Middleware, LogLevel.Debug,
                $"volume applied: gain {new FixedGain(pendingVolume.Left).DecibelsText()}/{new FixedGain(pendingVolume.Right).DecibelsText()} dB, {this._volumeMode}, device {(device is null ? "None" : $"Some({device})")}, player silence {(playerSilence ? "true" : "false")}");
            this._link.Send(new ControlMessage.VolumeApplied
            {
                Session = this._session, Epoch = this._epoch, LeftGainQ16_16 = pendingVolume.Left,
                RightGainQ16_16 = pendingVolume.Right, Device = device, PlayerSilence = playerSilence,
            });
        }
        else if (Stopwatch.GetElapsedTime(pendingVolume.QueuedAt) >= Client.ApplyTimeout)
        {
            // Still queued in the engine: it is the level the next epoch reapplies
            this._client.Gains.Set(pendingVolume.Left, pendingVolume.Right);
            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"volume not applied within 2s");
        }
        else
        {
            this._volume = pendingVolume;
        }
    }

    /// <summary>
    /// Drops the volume still queued when the output moves to another device, which starts at volume 0: the server
    /// sent it for the last one. The one already in the engine ends as volume 0, which is written behind it
    /// </summary>
    private void DropVolumes()
    {
        this.ReplaceVolume(null);
        if (this._volume is { } pending)
            this._volume = pending with { Left = 0, Right = 0 };
    }

    /// <summary>
    /// Follows the levels of the player: those the application or the hardware control reported go to the server, the
    /// buttons the application pressed too, and a gain of the application, or one the hardware control took outside
    /// the player, is reduced as a volume
    /// </summary>
    /// <param name="sampledAt">When the turn sampled the clock</param>
    private void FollowPlayerVolume(MonotonicTime sampledAt)
    {
        StereoGain? gains;

        // While the link is down the levels and the buttons wait for it
        if (!this._link.Up)
            return;
        // A gain of the application, or one the hardware control took outside the player, goes the way of one of the
        // music server and reaches the server in VolumeApplied. The server takes a level of the hardware control, or
        // one the application reported, as the volume of the player at once.
        if (this._link.VolumeReturns && this._client.Config.ReportedVolume() is { } reported)
            Client.SendDeviceVolume(this._link, reported);
        this._client.SendPresses(this._link);
        gains = this._client.Config.EmbedderVolume?.Take();
        // A level of the hardware control is taken when it applies at once, so that a newer change replaces one that
        // waits
        if (gains is null && this._action is null && this._volume is null && this._client.FollowDevice(this._link) is { } followed)
            gains = new StereoGain(followed.LeftGain, followed.RightGain);
        if (gains is { } gain)
        {
            // A level of the player, which no level of the music server holds fixed and the player applies by its
            // gains alone
            this.ReduceControl(new ControlMessage.Volume
            {
                Session = this._session, Epoch = this._epoch, LeftGainQ16_16 = gain.Left, RightGainQ16_16 = gain.Right,
                NeutralVolume = 0, Fixed = false, Reported = false,
            }, sampledAt, false);
        }
    }

    /// <summary>
    /// Applies a control of the server to the epoch, or queues it behind the action or volume still being applied
    /// </summary>
    /// <param name="message">The control</param>
    /// <param name="sampledAt">When the turn sampled the clock</param>
    /// <param name="finiteIdReserved">Whether its finite command ID was already checked and recorded</param>
    private void ReduceControl(ControlMessage message, MonotonicTime sampledAt, bool finiteIdReserved)
    {
        WireU64? incomingFinite;

        if (!this.Admits(message, finiteIdReserved, out incomingFinite))
            return;
        if (!(message is ControlMessage.Stop || message is ControlMessage.Flush || message is ControlMessage.Heartbeat
              || message is ControlMessage.MusicServerVolume)
            && (this._action is not null || this._volume is not null))
        {
            this.Defer(message, incomingFinite, finiteIdReserved);
            return;
        }
        switch (message)
        {
            case ControlMessage.Start start when start.Session == this._session:
                Log.Write(LogComponent.Middleware, LogLevel.Debug, $"start of epoch {this._epoch.Value}");
                this.Resume();
                break;
            case ControlMessage.Resume resume when resume.Session == this._session:
                Log.Write(LogComponent.Middleware, LogLevel.Debug, $"resume of epoch {this._epoch.Value}");
                this.Resume();
                break;
            case ControlMessage.Pause pause when pause.Session == this._session:
            {
                Log.Write(LogComponent.Middleware, LogLevel.Debug, $"pause of epoch {this._epoch.Value}");
                this.Wake();
                this._client.Config.EmbedderRemote?.SetPlayback(RemotePlayback.Paused);
                this._startPending = false;
                this._refilling = false;
                if (this._output.Model.QueueExecution(this._output.Owner, ExecutionAction.Hold, out CommandSeq sequence) is { } holdError)
                    throw ClientException.Playback(holdError.ToString());
                this._action = new PendingAction(sequence, PlaybackState.Paused, null, this._activeTimed, Stopwatch.GetTimestamp());
                break;
            }
            case ControlMessage.PauseFor timed when timed.Session == this._session:
                Log.Write(LogComponent.Middleware, LogLevel.Debug,
                    $"pause of epoch {this._epoch.Value} for {timed.DurationMs} ms, command {timed.CommandId.Value}");
                this.Wake();
                this._refilling = false;
                this.QueueTimed(timed.CommandId, timed.DurationMs, TimedKind.PauseFor);
                break;
            case ControlMessage.Skip timed when timed.Session == this._session:
                Log.Write(LogComponent.Middleware, LogLevel.Debug,
                    $"skip of {timed.DurationMs} ms in epoch {this._epoch.Value}, command {timed.CommandId.Value}");
                this.Wake();
                this._refilling = false;
                this.QueueTimed(timed.CommandId, timed.DurationMs, TimedKind.Skip);
                break;
            case ControlMessage.ResumeAt timed when timed.Session == this._session:
                Log.Write(LogComponent.Middleware, LogLevel.Debug,
                    $"resume of epoch {this._epoch.Value} at jiffies {timed.DeadlineJiffies}, command {timed.CommandId.Value}");
                this.Wake();
                this._refilling = false;
                this.ScheduleResume(timed, sampledAt);
                break;
            case ControlMessage.EndOfStream end when end.Session == this._session:
                if (this._flow.End(end.NextSequence, end.EndPosition) is { } endError)
                    throw ClientException.Playback(endError.ToString());
                this.TryFinishStream();
                // A resumed session states the end again; a held refill drains once it resumes
                if (this._playbackState != PlaybackState.Ended && !this._refilling)
                    this._playbackState = PlaybackState.Draining;
                break;
            case ControlMessage.Volume level when level.Session == this._session:
                this.QueueVolume(level);
                break;
            case ControlMessage.Stop stop when stop.Session == this._session:
                Log.Write(LogComponent.Middleware, LogLevel.Debug, $"stop of epoch {this._epoch.Value}");
                this._client.Config.EmbedderRemote?.SetPlayback(RemotePlayback.Stopped);
                this._stopping = true;
                break;
            case ControlMessage.Flush flush when flush.Session == this._session:
                Log.Write(LogComponent.Middleware, LogLevel.Debug, $"flush of epoch {this._epoch.Value}");
                this._stopping = true;
                this._flushed = true;
                break;
            case ControlMessage.Heartbeat beat when beat.Session == this._session:
                this._link.Send(new ControlMessage.Heartbeat { Session = this._session, Nonce = beat.Nonce });
                break;
            case ControlMessage.MusicServerVolume musicServer when musicServer.Session == this._session:
                this._link.VolumeReturns = musicServer.Returns;
                this._client.VolumeReturns(this._link.VolumeReturns);
                break;
            default:
                Log.Limited($"{message.GetType().Name} dropped: not valid during an epoch", LogComponent.Middleware, LogLevel.Warn, $"{message} dropped: not valid during an epoch");
                break;
        }
    }

    /// <summary>
    /// Whether a control reaches the epoch: one of an older epoch is dropped silently, one of an epoch not prepared or
    /// a timed control of another session with a warning, and a finite control whose command ID is not newer than the
    /// last is rejected as stale. The command ID of the others is recorded
    /// </summary>
    /// <param name="message">The control</param>
    /// <param name="finiteIdReserved">Whether its finite command ID was already checked and recorded</param>
    /// <param name="incomingFinite">The finite command ID of the control, null for the other controls</param>
    /// <returns>Whether the control goes on</returns>
    private bool Admits(ControlMessage message, bool finiteIdReserved, out WireU64? incomingFinite)
    {
        incomingFinite = null;
        if (Client.MessageEpoch(message) is { } seenEpoch)
        {
            if (seenEpoch.Value < this._epoch.Value)
                return false;
            if (seenEpoch != this._epoch)
            {
                Log.Limited($"{message.GetType().Name} dropped: its epoch is not prepared", LogComponent.Middleware, LogLevel.Warn, $"{message} dropped: its epoch is not prepared");
                return false;
            }
        }
        if (message is ControlMessage.PauseFor pauseFor && pauseFor.Session != this._session
            || message is ControlMessage.Skip skip && skip.Session != this._session
            || message is ControlMessage.ResumeAt resumeAt && resumeAt.Session != this._session)
        {
            Log.Limited($"{message.GetType().Name} dropped: another session", LogComponent.Middleware, LogLevel.Warn, $"{message} dropped: another session");
            return false;
        }
        incomingFinite = FiniteCommandId(message);
        if (!finiteIdReserved && incomingFinite is { } commandId)
        {
            if (commandId.Value <= this._lastCommandId)
            {
                this.SendCommandResult(commandId, ControlPhase.Rejected, ErrorCode.StaleCommand);
                return false;
            }
            this._lastCommandId = commandId.Value;
        }
        return true;
    }

    /// <summary>
    /// Queues a control behind the action or volume still being applied. The queue holds one volume, the latest, in the
    /// place of the first, beside the other controls: a full queue rejects a finite control and reports any other as
    /// dropped
    /// </summary>
    /// <param name="message">The control</param>
    /// <param name="incomingFinite">The finite command ID of the control, null for the other controls</param>
    /// <param name="finiteIdReserved">Whether its finite command ID was already checked and recorded</param>
    private void Defer(ControlMessage message, WireU64? incomingFinite, bool finiteIdReserved)
    {
        bool volume = message is ControlMessage.Volume;

        if (volume && this.ReplaceVolume(message))
            return;
        if (volume || this._deferred.Count < MaxDeferred)
        {
            this._deferred.Enqueue(new DeferredControl(message, incomingFinite is not null || finiteIdReserved));
            return;
        }
        if (incomingFinite is { } overflowing)
        {
            this.SendCommandResult(overflowing, ControlPhase.Rejected, ErrorCode.BufferOverflow);
            return;
        }
        Log.Limited($"{message.GetType().Name} dropped: the control queue is full", LogComponent.Middleware, LogLevel.Warn, $"{message} dropped: the control queue is full");
        this._link.Send(new ControlMessage.Error
        {
            Session = this._session, Epoch = this._epoch, Code = ErrorCode.BufferOverflow,
            Message = $"{message} dropped: the control queue is full", Fatal = false,
        });
    }

    /// <summary>
    /// Puts <paramref name="latest"/> in the place of the volume queued, or drops that volume without one
    /// </summary>
    /// <param name="latest">The volume that takes its place, null for none</param>
    /// <returns>Whether a volume was queued</returns>
    private bool ReplaceVolume(ControlMessage? latest)
    {
        bool found = false;

        for (int queued = this._deferred.Count; queued > 0; queued--)
        {
            DeferredControl control = this._deferred.Dequeue();

            if (control.Message is not ControlMessage.Volume)
            {
                this._deferred.Enqueue(control);
                continue;
            }
            found = true;
            if (latest is not null)
                this._deferred.Enqueue(control with { Message = latest });
        }
        return found;
    }

    /// <summary>
    /// Starts or resumes the playback: before the stream holds what the device needs, once it does
    /// </summary>
    private void Resume()
    {
        CommandSeq sequence;

        // The output held for a refill already plays for the server
        if (this._refilling)
            return;
        if (this._playbackState == PlaybackState.Buffering)
        {
            this._client.Config.EmbedderRemote?.SetPlayback(RemotePlayback.Playing);
            this._startPending = true;
            return;
        }
        this.Wake();
        this._client.Config.EmbedderRemote?.SetPlayback(RemotePlayback.Playing);
        if (this._output.Model.QueueExecution(this._output.Owner, ExecutionAction.Resume, out sequence) is { } resumeError)
            throw ClientException.Playback(resumeError.ToString());
        this._action = new PendingAction(sequence, PlaybackState.Playing, null, this._activeTimed, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Queues the timed start of <paramref name="timed"/>, or rejects it. Its deadline is the instant the resume point
    /// reaches the DAC: rendering starts earlier by the device delay and the DSP latency still to be output
    /// </summary>
    /// <param name="timed">The timed resume</param>
    /// <param name="sampledAt">When the turn sampled the clock</param>
    private void ScheduleResume(ControlMessage.ResumeAt timed, MonotonicTime sampledAt)
    {
        ulong lead;
        MonotonicTime deadline;
        TimedControl control;

        if (new WireJiffies(timed.DeadlineJiffies).ResolveDeadline(sampledAt, out MonotonicTime resolved) is not null)
        {
            this.SendCommandResult(timed.CommandId, ControlPhase.Rejected, ErrorCode.InvalidState);
            return;
        }
        lead = (ulong)this._output.PresentationLead(this._latencyUnits).Ticks * 100;
        deadline = new MonotonicTime(resolved.Nanoseconds - Math.Min(resolved.Nanoseconds, lead));
        if (deadline < sampledAt)
            deadline = sampledAt;
        if (deadline < (this._startNotBefore ?? sampledAt))
            deadline = this._startNotBefore ?? sampledAt;
        if (this._output.Model.QueueExecution(this._output.Owner, ExecutionAction.StartAt(deadline), out CommandSeq sequence) is not null)
        {
            this.SendCommandResult(timed.CommandId, ControlPhase.Rejected, ErrorCode.InvalidState);
            return;
        }
        // A timed start is a start: the short flushes follow the renderer from here on
        this._stream.SetPlaying();
        control = new TimedControl(timed.CommandId, sequence, TimedKind.ResumeAt);
        this._action = new PendingAction(sequence, PlaybackState.Scheduled, control, this._activeTimed, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Queues the volume of <paramref name="level"/> in the engine. An output the idle time closed only takes the gain,
    /// which applies when the output opens again, and fixed volume stays at unity: both are acknowledged at once
    /// </summary>
    /// <param name="level">The volume control</param>
    private void QueueVolume(ControlMessage.Volume level)
    {
        RawPlayback model = this._output.Model;
        EngineController controller = model.Controller;
        PcmControls controls;
        CommandSeq sequence;
        SessionError? queued;

        if (this._volumeMode != VolumeMode.Fixed && (controller.PowerBusy || controller.OutputRequiresOpen))
        {
            this._client.Gains.Set(level.LeftGainQ16_16, level.RightGainQ16_16);
            Log.Write(LogComponent.Middleware, LogLevel.Debug,
                $"volume set: gain {new FixedGain(level.LeftGainQ16_16).DecibelsText()}/{new FixedGain(level.RightGainQ16_16).DecibelsText()} dB, output closed");
            this._link.Send(new ControlMessage.VolumeApplied
            {
                Session = this._session, Epoch = this._epoch, LeftGainQ16_16 = level.LeftGainQ16_16,
                RightGainQ16_16 = level.RightGainQ16_16, Device = null, PlayerSilence = false,
            });
            return;
        }
        if (this._volumeMode == VolumeMode.Fixed)
        {
            // The level stays at unity: the acknowledgement reports the applied gain
            Log.Write(LogComponent.Middleware, LogLevel.Debug, $"volume applied: fixed at unity");
            this._link.Send(new ControlMessage.VolumeApplied
            {
                Session = this._session, Epoch = this._epoch, LeftGainQ16_16 = FixedGain.Unity.Raw,
                RightGainQ16_16 = FixedGain.Unity.Raw, Device = null, PlayerSilence = false,
            });
            return;
        }
        // On DSD software volume 0 plays silence and any other gain leaves the stream at full scale
        controls = new PcmControls(new FixedGain(level.LeftGainQ16_16), new FixedGain(level.RightGainQ16_16));
        if (this._volumeMode == VolumeMode.Software)
            queued = model.QueuePcmVolume(this._output.Owner, controls, out sequence);
        else
            queued = model.QueueHardwareVolume(this._output.Owner, controls, out sequence);
        if (queued is { } volumeError)
            throw ClientException.Playback(volumeError.ToString());
        this._volume = new PendingVolume(sequence, level.LeftGainQ16_16, level.RightGainQ16_16, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Queues a pause or skip of <paramref name="durationMs"/>, or rejects it
    /// </summary>
    /// <param name="commandId">The command ID of the control</param>
    /// <param name="durationMs">How long the pause or skip lasts, in milliseconds</param>
    /// <param name="kind">A pause or a skip</param>
    private void QueueTimed(WireU64 commandId, uint durationMs, TimedKind kind)
    {
        SessionError? queued;

        // The frame count of the control, at the rate of the open output
        if (this._output.Owner.Context.Binding is not { } binding
            || !FrameControl.TryCreate(binding, binding.Frames((ulong)durationMs * binding.ClientRate / 1000), out FrameControl frames))
        {
            this.SendCommandResult(commandId, ControlPhase.Rejected, ErrorCode.InvalidState);
            return;
        }
        queued = this._output.Model.QueueExecution(
            this._output.Owner, kind == TimedKind.Skip ? ExecutionAction.Skip(frames) : ExecutionAction.PauseFor(frames), out CommandSeq sequence);
        if (queued is not null)
        {
            this.SendCommandResult(commandId, ControlPhase.Rejected, ErrorCode.InvalidState);
            return;
        }
        this._action = new PendingAction(
            sequence, kind == TimedKind.Skip ? PlaybackState.Skipping : PlaybackState.Paused,
            new TimedControl(commandId, sequence, kind), this._activeTimed, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Opens again, with its volume, an output the idle time closed during the epoch, so that a control applies to it
    /// </summary>
    private void Wake()
    {
        EngineController controller = this._output.Model.Controller;

        if (!controller.PowerBusy && !controller.OutputRequiresOpen)
            return;
        this._output.OpenOutput(ClientException.Playback);
        this._output.ApplyVolume(ClientException.Playback);
    }

    /// <summary>
    /// The position the output reports, or the start with an unavailable quality
    /// </summary>
    /// <returns>The position and its quality</returns>
    private PositionReport PositionOrStart()
    {
        if (this._output.EnginePositionProjection(this._startPosition, this._playback) is { } projection)
            return new PositionReport(projection.Position, projection.Quality);
        return new PositionReport(this._startPosition, PositionQuality.Unavailable);
    }

    /// <summary>
    /// Reports the phase of a timed control, with the position it reached
    /// </summary>
    /// <param name="timed">The timed control</param>
    /// <param name="phase">The phase it reached</param>
    private void SendControlResult(TimedControl timed, ControlPhase phase)
    {
        PositionReport reached = this.PositionOrStart();
        WireU64? advanced = null;

        // A completed or superseded skip reports the units it advanced, in the units of the wire
        if ((phase == ControlPhase.Completed || phase == ControlPhase.Superseded) && timed.Kind == TimedKind.Skip
            && this._output.Model.OutputExecution is { } snapshot)
        {
            if (snapshot.LastSkip is { } result && result.Sequence == timed.Sequence)
            {
                advanced = WireUnits(result.Advanced, result.Origin);
            }
            else if (snapshot.State.Kind == ExecutionStateKind.Skipping && snapshot.LastApplied == timed.Sequence)
            {
                advanced = WireUnits(snapshot.State.Advanced, snapshot.State.Origin);
            }
        }
        this._link.Send(new ControlMessage.ControlResult
        {
            Session = this._session, Epoch = this._epoch, CommandId = timed.CommandId, Phase = phase, Position = reached.Position,
            PositionQuality = reached.Quality, AdvancedUnits = advanced,
        });
    }

    /// <summary>
    /// Reports the rejected or superseded phase of the finite control <paramref name="commandId"/>, with the position
    /// of the output
    /// </summary>
    /// <param name="commandId">The command ID of the control</param>
    /// <param name="phase">Rejected or superseded</param>
    /// <param name="error">Why it was rejected, null when superseded</param>
    private void SendCommandResult(WireU64 commandId, ControlPhase phase, ErrorCode? error)
    {
        PositionReport reached = this.PositionOrStart();

        this._link.Send(new ControlMessage.ControlResult
        {
            Session = this._session, Epoch = this._epoch, CommandId = commandId, Phase = phase, Position = reached.Position,
            PositionQuality = reached.Quality, AdvancedUnits = null, Error = error,
        });
    }

    /// <summary>
    /// Returns to the pool every block the output played and counts it; the server gets the credit once an eighth of
    /// the pool came back
    /// </summary>
    private void Reclaim()
    {
        while (true)
        {
            if (this._stream.Reclaim(this._output.Producer, out ulong reclaimed) is { } reclaimError)
                throw ClientException.Playback(reclaimError.ToString());
            if (reclaimed == 0)
                break;
            if (this._flow.Consume(reclaimed, out this._credit) is { } consumeError)
                throw ClientException.Playback(consumeError.ToString());
            if (this.ConsumedBytes > ulong.MaxValue - reclaimed)
                throw ClientException.Playback("consumed byte counter overflow");
            this.ConsumedBytes += reclaimed;
            this._uncredited += reclaimed;
        }
        if (this._uncredited >= this._creditBatch)
            this.SendCredit();
    }

    /// <summary>
    /// Grants the server the credit of what the output played since the last grant
    /// </summary>
    private void SendCredit()
    {
        if (this._uncredited == 0)
            return;
        this._link.SendCredit(this._epoch, this._credit.TotalGrantedBytes);
        this._uncredited = 0;
    }

    /// <summary>
    /// Finishes the stream once the server ended it
    /// </summary>
    private void TryFinishStream()
    {
        if (this._flow.IsFinished && !this._stream.Finished && this._stream.TryFinish(this._output.Producer, out _) is { } finishError)
            throw ClientException.Playback(finishError.ToString());
    }

    /// <summary>
    /// Whether the output completed <paramref name="timed"/>: the skip has its result, the pause runs again
    /// </summary>
    /// <param name="timed">The timed control</param>
    /// <returns>Whether it completed</returns>
    private bool TimedCompleted(TimedControl timed)
    {
        if (this._output.Model.OutputExecution is not { } snapshot)
            return false;
        if (timed.Kind == TimedKind.Skip)
            return snapshot.LastSkip?.Sequence == timed.Sequence;
        return snapshot.LastApplied == timed.Sequence && snapshot.State.Kind == ExecutionStateKind.Running;
    }

    /// <summary>
    /// <paramref name="frames"/> in the units of the wire: bitstream frames count their quantum of units
    /// </summary>
    /// <param name="frames">The frames of a skip</param>
    /// <param name="origin">The binding the frames were counted for</param>
    /// <returns>The units, null when they overflow</returns>
    private static WireU64? WireUnits(ControlFrames frames, OutputBinding origin)
    {
        ulong quantum = origin.AsBitstream is { } bitstream ? bitstream.Mode.Quantum : 1;

        if (frames.Value > ulong.MaxValue / quantum)
            return null;
        return frames.Value * quantum;
    }

    /// <summary>
    /// The command ID of a finite control: a pause, a skip or a timed resume
    /// </summary>
    /// <param name="message">The control</param>
    /// <returns>The command ID, null for any other control</returns>
    private static WireU64? FiniteCommandId(ControlMessage message)
    {
        return message switch
        {
            ControlMessage.PauseFor timed => timed.CommandId,
            ControlMessage.Skip timed => timed.CommandId,
            ControlMessage.ResumeAt timed => timed.CommandId,
            _ => null,
        };
    }

    #endregion

    #region Properties

    /// <summary>
    /// The bytes the output consumed in the epoch: the <c>Failed</c> status sent after a failed epoch reports them
    /// </summary>
    public ulong ConsumedBytes { get; private set; }

    /// <summary>
    /// Whether a block read from the audio lane waits for room in the stream: the lane lends it until it is pushed
    /// </summary>
    public bool Parked { get { return this._parked; } }

    #endregion

    #region Nested types

    /// <summary>
    /// The kinds of timed control
    /// </summary>
    private enum TimedKind
    {
        /// <summary>A pause for a duration</summary>
        PauseFor,
        /// <summary>A skip of a duration</summary>
        Skip,
        /// <summary>A resume at a deadline</summary>
        ResumeAt,
    }

    /// <summary>
    /// A timed control queued in the engine
    /// </summary>
    /// <param name="CommandId">The command ID of the control</param>
    /// <param name="Sequence">The sequence of its command in the engine</param>
    /// <param name="Kind">What it does</param>
    private readonly record struct TimedControl(WireU64 CommandId, CommandSeq Sequence, TimedKind Kind);

    /// <summary>
    /// An action queued in the engine
    /// </summary>
    /// <param name="Sequence">The sequence of its command in the engine</param>
    /// <param name="State">The playback state once it applies</param>
    /// <param name="Timed">The timed control it carries, if any</param>
    /// <param name="Supersedes">The timed control it replaces, reported superseded once applied</param>
    /// <param name="QueuedAt">When it was queued, as a <see cref="Stopwatch"/> timestamp</param>
    private readonly record struct PendingAction(
        CommandSeq Sequence, PlaybackState State, TimedControl? Timed, TimedControl? Supersedes, long QueuedAt);

    /// <summary>
    /// A volume change queued in the engine
    /// </summary>
    /// <param name="Sequence">The sequence of its command in the engine</param>
    /// <param name="Left">The left gain in 16.16</param>
    /// <param name="Right">The right gain in 16.16</param>
    /// <param name="QueuedAt">When it was queued, as a <see cref="Stopwatch"/> timestamp</param>
    private readonly record struct PendingVolume(CommandSeq Sequence, int Left, int Right, long QueuedAt);

    /// <summary>
    /// A control queued while an action or volume change is still being applied
    /// </summary>
    /// <param name="Message">The control</param>
    /// <param name="FiniteIdReserved">Its command ID was already checked and recorded when it was queued</param>
    private readonly record struct DeferredControl(ControlMessage Message, bool FiniteIdReserved);

    /// <summary>
    /// A position reported to the server
    /// </summary>
    /// <param name="Position">The content position</param>
    /// <param name="Quality">How the position was obtained</param>
    private readonly record struct PositionReport(WireU64 Position, PositionQuality Quality);

    #endregion
}
