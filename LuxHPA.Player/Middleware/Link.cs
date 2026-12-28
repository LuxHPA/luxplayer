// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Configuration;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Framing;
using LuxHPA.Protocol.Messages;
using System.Diagnostics;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// The connection to the server, from one epoch to the next. A lane that breaks, or a server silent for two
/// heartbeats, suspends the link: what the player sends meanwhile is dropped, and the session is resumed on new lanes
/// in the background while the output plays on
/// </summary>
internal sealed class Link : IDisposable
{
    #region Static fields

    /// <summary>The first pause between attempts to resume after the immediate one, doubled after each</summary>
    private static readonly TimeSpan s_retryFirst = TimeSpan.FromMilliseconds(250);

    /// <summary>The longest pause between attempts while the server still holds the session</summary>
    private static readonly TimeSpan s_retryInGrace = TimeSpan.FromSeconds(2);

    /// <summary>The longest pause between attempts once the grace of the session has passed</summary>
    private static readonly TimeSpan s_retryMax = TimeSpan.FromSeconds(10);

    /// <summary>How often the handshake of a resume looks for the answer of the server</summary>
    private static readonly TimeSpan s_handshakePoll = TimeSpan.FromMilliseconds(10);

    #endregion

    #region Fields

    /// <summary>The client the connection belongs to</summary>
    private readonly Client _client;

    /// <summary>The URL of the control lane</summary>
    private readonly Uri _address;

    /// <summary>The bytes a lane takes unread</summary>
    private readonly ulong _window;

    /// <summary>The session of the connection</summary>
    private readonly SessionId _session;

    /// <summary>The token that resumes the session</summary>
    private readonly ResumeToken _token;

    /// <summary>How often the player sends a heartbeat and a status</summary>
    private readonly TimeSpan _heartbeat;

    /// <summary>How long the server holds the session of a lost link</summary>
    private readonly TimeSpan _grace;

    /// <summary>The control lane</summary>
    private Connection _control;

    /// <summary>The audio lane</summary>
    private Connection _audio;

    /// <summary>The audio lane of a lost link, kept until the block it lent to the epoch is pushed</summary>
    private Connection? _retired;

    /// <summary>Whether the lanes are up</summary>
    private bool _up = true;

    /// <summary>When the link was lost, as a <see cref="Stopwatch"/> timestamp</summary>
    private long _lostAt;

    /// <summary>The pause after the next failed attempt to resume</summary>
    private TimeSpan _backoff;

    /// <summary>When the next attempt to resume starts, as a <see cref="Stopwatch"/> timestamp</summary>
    private long _retryAt;

    /// <summary>The attempt to resume under way: the new lanes, control then audio, or null when the server did not resume</summary>
    private Task<Connection[]?>? _attempt;

    /// <summary>Gives up the attempt under way</summary>
    private CancellationTokenSource? _abandon;

    /// <summary>The epoch that plays, whose figures the resume carries</summary>
    private Epoch? _open;

    /// <summary>The last answer that closed an epoch, sent again when a resumed session repeats what it answers</summary>
    private ControlMessage? _closing;

    /// <summary>The resumes of the link when <see cref="_closing"/> was sent</summary>
    private int _closingGeneration;

    /// <summary>The failed epoch, answered at its Stop or Flush</summary>
    private FailedEpoch? _failed;

    /// <summary>The last epoch prepared: what the server still sends for it, or for an older one, is dropped</summary>
    private ulong _lastEpoch;

    /// <summary>The audio of a later epoch that comes before its Prepare</summary>
    private readonly EarlyFrames _early = new EarlyFrames();

    /// <summary>When the last heartbeat went, as a <see cref="Stopwatch"/> timestamp</summary>
    private long _lastHeartbeat = Stopwatch.GetTimestamp();

    #endregion

    #region Constructor

    /// <summary>
    /// Holds the lanes of the session <paramref name="welcome"/> opened and its timing
    /// </summary>
    /// <param name="client">The client the connection belongs to</param>
    /// <param name="address">The URL of the control lane</param>
    /// <param name="window">The bytes a lane takes unread</param>
    /// <param name="welcome">The <c>Welcome</c> of the session</param>
    /// <param name="control">The control lane</param>
    /// <param name="audio">The audio lane</param>
    public Link(Client client, Uri address, ulong window, ControlMessage.Welcome welcome, Connection control, Connection audio)
    {
        this._client = client;
        this._address = address;
        this._window = window;
        this._session = welcome.Session;
        this._token = welcome.ResumeToken;
        this._heartbeat = TimeSpan.FromMilliseconds(welcome.HeartbeatIntervalMs);
        this._grace = TimeSpan.FromMilliseconds(welcome.GraceMs);
        this._control = control;
        this._audio = audio;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Follows the link at each turn: a server silent for two heartbeats, or a reconnection the application asked for,
    /// suspends it, and a link that is up sends what the service of the devices has ready; a suspended link starts the next attempt to resume when it is due, and takes the new lanes of an
    /// attempt that resumed. A server that does not resume the session ends it
    /// </summary>
    public void Turn()
    {
        Connection[]? lanes;

        if (this._up)
        {
            if (Client.TakeReconnect())
                this.Lose("reconnection requested");
            else if (Client.Passed(this.Deadline))
                this.Lose("middleware heartbeat timeout");
            else
                this._client.ServeDevices(this);
            return;
        }
        if (Client.TakeReconnect())
        {
            this.Abandon();
            this._backoff = TimeSpan.Zero;
            this._retryAt = Stopwatch.GetTimestamp();
        }
        if (this._attempt is null)
        {
            if (!Client.Passed(this._retryAt))
                return;
            SessionResume resume = this._open?.Figures(this._token)
                                   ?? new SessionResume { Token = this._token, Epoch = null, NextSequence = 0UL, TotalGrantedBytes = 0UL };
            CancellationTokenSource abandon = new CancellationTokenSource();
            this._abandon = abandon;
            this._attempt = Task.Run(() => this.Handshake(resume, abandon.Token));
            return;
        }
        if (!this._attempt.IsCompleted)
            return;
        Task<Connection[]?> attempt = this._attempt;
        this._attempt = null;
        this._abandon!.Dispose();
        this._abandon = null;
        try
        {
            lanes = attempt.GetAwaiter().GetResult();
        }
        catch (ClientException failed) when (failed.Kind == ClientErrorKind.Network || failed.Rejection == RejectCode.DuplicatePlayerId)
        {
            this._backoff = this._backoff == TimeSpan.Zero
                ? s_retryFirst
                : TimeSpan.FromTicks(Math.Min(this._backoff.Ticks * 2,
                    (Stopwatch.GetElapsedTime(this._lostAt) < this._grace ? s_retryInGrace : s_retryMax).Ticks));
            this._retryAt = Client.After(this._backoff);
            Log.Write(LogComponent.Middleware, LogLevel.Warn,
                $"session {this._session} not resumed: {failed.Message}; retrying in {(long)this._backoff.TotalMilliseconds} ms");
            return;
        }
        if (lanes is null)
            throw ClientException.Network($"the server did not resume session {this._session}");
        this._control = lanes[0];
        this._audio = lanes[1];
        this._up = true;
        this.Generation++;
        Log.Write(LogComponent.Middleware, LogLevel.Info,
            $"session {this._session} resumed after {(long)Stopwatch.GetElapsedTime(this._lostAt).TotalMilliseconds} ms");
        // The server may have missed the levels the application reported while the link was down
        if (this._client.Declared is { } declared)
            declared.VolumeReported = false;
        if (this._client.Config.FollowsMusicServer)
            this._client.Config.EmbedderVolume?.Connected();
        this.Send(new ControlMessage.ClockStatus { Session = this._session, PlayerJiffies = this._client.Clock.Now().WireJiffies().Value });
    }

    /// <summary>
    /// Sends <paramref name="message"/> on the control lane, or drops it while the link is down; a lane that fails
    /// the write suspends the link. The answer that closes an epoch is kept, for the server that asks again
    /// </summary>
    /// <param name="message">The control message</param>
    /// <returns>Whether the lane took the message</returns>
    public bool Send(ControlMessage message)
    {
        if (message is ControlMessage.Stopped or ControlMessage.Flushed or ControlMessage.PrepareFailed)
        {
            this._closing = message;
            this._closingGeneration = this.Generation;
        }
        if (!this._up)
            return false;
        try
        {
            this._control.Send(message);
            return true;
        }
        catch (ClientException failed) when (failed.Kind == ClientErrorKind.Network)
        {
            this.Lose(failed.Message);
            return false;
        }
    }

    /// <summary>
    /// Sends a credit on the control lane, or drops it while the link is down; a lane that fails the write suspends
    /// the link
    /// </summary>
    /// <param name="epoch">The epoch of the credit</param>
    /// <param name="totalGrantedBytes">The cumulative credit</param>
    public void SendCredit(WireU64 epoch, WireU64 totalGrantedBytes)
    {
        if (!this._up)
            return;
        try
        {
            this._control.SendCredit(this._session, epoch, totalGrantedBytes);
        }
        catch (ClientException failed) when (failed.Kind == ClientErrorKind.Network)
        {
            this.Lose(failed.Message);
        }
    }

    /// <summary>
    /// The next frame of the control lane, null when it holds none or the link is down
    /// </summary>
    /// <returns>The frame</returns>
    public DecodedFrame? NextControl() => this.Next(this._control);

    /// <summary>
    /// The next frame of the audio lane, null when it holds none or the link is down. An audio block borrows the lane
    /// until the next call, which also lets go of a lost lane whose block was pushed
    /// </summary>
    /// <returns>The frame</returns>
    public DecodedFrame? NextAudio()
    {
        this._retired?.Dispose();
        this._retired = null;
        return this.Next(this._audio);
    }

    /// <summary>
    /// Holds <paramref name="epoch"/> as the one that plays, null once it ends
    /// </summary>
    /// <param name="epoch">The epoch</param>
    public void Open(Epoch? epoch)
    {
        this._open = epoch;
        if (epoch is null)
        {
            this._retired?.Dispose();
            this._retired = null;
        }
    }

    /// <summary>
    /// Gives the session up with its lanes, and the attempt to resume under way
    /// </summary>
    public void Dispose()
    {
        if (this._up)
        {
            this._control.Leave();
            this._audio.Leave();
        }
        this._retired?.Dispose();
        this.Abandon();
    }

    /// <summary>
    /// Waits for the next <c>Prepare</c>, answering what the server sends meanwhile
    /// </summary>
    /// <param name="turn">Runs at every pass: it serves the output kept open between epochs</param>
    /// <returns>The <c>Prepare</c> of the next epoch</returns>
    public ControlMessage.Prepare NextPrepare(Action? turn)
    {
        try
        {
            while (true)
            {
                if (Shutdown.Stopping)
                    throw ClientException.Shutdown();
                turn?.Invoke();
                this.Turn();
                // The next frame of either lane, the control lane first
                if ((this.NextControl() ?? this.NextAudio()) is not { } frame)
                {
                    this.Idle();
                    continue;
                }
                if (frame.Kind == FrameKind.Audio)
                {
                    if (frame.AudioHeader.Epoch.Value > this._lastEpoch)
                        this._early.Drop(frame.AudioHeader.Epoch.Value);
                    continue;
                }
                if (this.Answer(frame.Control!) is { } prepare)
                    return prepare;
            }
        }
        finally
        {
            this._early.Report();
        }
    }

    /// <summary>
    /// Records how <paramref name="epoch"/> ended: with <paramref name="failedAt"/> it failed before the server's Stop
    /// or Flush for it, which is then answered with that position
    /// </summary>
    /// <param name="epoch">The epoch that ended</param>
    /// <param name="failedAt">The position the failed epoch reached, null for an epoch that finished</param>
    public void CloseEpoch(WireU64 epoch, WireU64? failedAt)
    {
        if (failedAt is { } position)
        {
            this._failed = new FailedEpoch(epoch, position);
        }
        else
        {
            Log.Write(LogComponent.Middleware, LogLevel.Info, $"epoch {epoch.Value} finished");
        }
        this._lastEpoch = epoch.Value;
    }

    /// <summary>
    /// Records <paramref name="epoch"/> ended by <paramref name="error"/>: a failed setup of its output is its
    /// <c>PrepareFailed</c>, and the output is retried at the next epoch. Any other error ends the connection
    /// </summary>
    /// <param name="epoch">The epoch that ended</param>
    /// <param name="error">The error that ended it</param>
    public void CloseEpochFailed(WireU64 epoch, ClientException error)
    {
        if (error.Kind != ClientErrorKind.Prepare)
            throw error;
        Log.Write(LogComponent.Middleware, LogLevel.Warn, $"epoch {epoch.Value} output failed: {error.Message}");
        this.Send(new ControlMessage.PrepareFailed
        {
            Session = this._session, Epoch = epoch, Code = ErrorCode.DeviceOpenFailed, Message = error.Message,
        });
        this._lastEpoch = epoch.Value;
    }

    /// <summary>
    /// Waits until <paramref name="deadline"/> for a wake: data on the control lane, on the audio lane with
    /// <paramref name="withAudio"/>, or another thread
    /// </summary>
    /// <param name="withAudio">Whether data on the audio lane ends the wait</param>
    /// <param name="deadline">The <see cref="Stopwatch"/> timestamp the wait ends at</param>
    public void Wait(bool withAudio, long deadline)
    {
        if (this._up)
            this._audio.Wakes = withAudio;
        Wakeup.Wait(deadline);
    }

    /// <summary>
    /// <paramref name="span"/> in <see cref="Stopwatch"/> ticks
    /// </summary>
    /// <param name="span">The duration</param>
    /// <returns>The ticks of the duration</returns>
    public static long Ticks(TimeSpan span)
    {
        return (long)(span.TotalSeconds * Stopwatch.Frequency);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A pass with nothing received. Between epochs the ALSA mixer control is followed here: the server takes its level as the
    /// volume of the player, stopped as while playing. The levels and the buttons of the application go out, the
    /// heartbeat goes when due, then the log lines, and the pass waits for the server, the application or the next
    /// deadline. While the link is down the levels, the buttons and the log lines wait for it
    /// </summary>
    private void Idle()
    {
        AppConfig config = this._client.Config;

        Wakeup.FollowOutput(false);
        if (!this._up)
        {
            this.Wait(false, Math.Min(this.Deadline, Client.After(Client.TurnWait)));
            return;
        }
        this._client.ReportDeviceVolume(this, this.VolumeReturns);
        if (this._client.FollowedVolume() is { } followed)
        {
            if (this.VolumeReturns)
                Client.SendDeviceVolume(this, followed);
            this._client.Gains.Left = followed.LeftGain;
            this._client.Gains.Right = followed.RightGain;
        }
        if (this.VolumeReturns && config.ReportedVolume() is { } reported)
            Client.SendDeviceVolume(this, reported);
        config.EmbedderVolume?.Restore();
        this._client.SendPresses(this);
        if (Stopwatch.GetElapsedTime(this._lastHeartbeat) >= this._heartbeat)
        {
            this.Send(new ControlMessage.Heartbeat
            {
                Session = this._session, Nonce = (ulong)Stopwatch.GetElapsedTime(this._lastHeartbeat).Ticks * 100,
            });
            this.Send(new ControlMessage.ClockStatus
            {
                Session = this._session, PlayerJiffies = this._client.Clock.Now().WireJiffies().Value,
            });
            this._lastHeartbeat = Stopwatch.GetTimestamp();
        }
        this._client.Journal.Send(this);
        // Between epochs nothing in the output needs following at once: the server, the application and the timeouts
        // wake the wait
        this.Wait(true, Math.Min(Math.Min(this._lastHeartbeat + Ticks(this._heartbeat), this.Deadline), Client.After(Client.TurnWait)));
    }

    /// <summary>
    /// Answers a control message between epochs: the Stop or Flush of the failed epoch, the log level, the requests
    /// about the devices, a heartbeat and the return of the volume. The Stop, Flush or Prepare of the epoch that closed last, which a
    /// session resumed since its answer repeats when the answer was lost, gets the answer again; anything else that
    /// belongs to an epoch that ended is dropped
    /// </summary>
    /// <param name="message">The control message</param>
    /// <returns>The <c>Prepare</c> of the next epoch, null for any other message</returns>
    private ControlMessage.Prepare? Answer(ControlMessage message)
    {
        if (this._failed is { } failure)
        {
            if (message is ControlMessage.Stop stop && stop.Session == this._session && stop.Epoch == failure.Epoch)
            {
                this._failed = null;
                this.Send(new ControlMessage.Stopped { Session = this._session, Epoch = failure.Epoch, Position = failure.Position });
                return null;
            }
            if (message is ControlMessage.Flush flush && flush.Session == this._session && flush.Epoch == failure.Epoch)
            {
                this._failed = null;
                this.Send(new ControlMessage.Flushed { Session = this._session, Epoch = failure.Epoch });
                return null;
            }
        }
        if (message is ControlMessage.Stop or ControlMessage.Flush or ControlMessage.Prepare
            && this._closing is { } closing && Client.MessageEpoch(message) is { } repeated
            && repeated == Client.MessageEpoch(closing) && repeated.Value <= this._lastEpoch && this._closingGeneration != this.Generation)
        {
            this.Send(closing);
            return null;
        }
        if (Client.MessageEpoch(message) is { } epochOf && epochOf.Value <= this._lastEpoch)
            return null;
        if (this._client.Journal.Reply(message, this._session) is { } reply)
        {
            this.LevelSet = true;
            this.Send(reply);
            return null;
        }
        if (this._client.Request(message, this))
            return null;
        switch (message)
        {
            case ControlMessage.Prepare prepare:
                return this.Admit(prepare);
            case ControlMessage.Heartbeat beat when beat.Session == this._session:
                this.Send(new ControlMessage.Heartbeat { Session = this._session, Nonce = beat.Nonce });
                return null;
            case ControlMessage.MusicServerVolume musicServer when musicServer.Session == this._session:
                this.VolumeReturns = musicServer.Returns;
                this._client.VolumeReturns(this.VolumeReturns);
                return null;
            default:
                Log.Limited($"{message.GetType().Name} dropped: no epoch is active", LogComponent.Middleware, LogLevel.Warn, $"{message} dropped: no epoch is active");
                return null;
        }
    }

    /// <summary>
    /// Admits the epoch of <paramref name="prepare"/>, or answers it with <c>PrepareFailed</c>: an epoch of another
    /// session, or in a format the player did not advertise, which also ends it. A player the server has not
    /// configured advertises none
    /// </summary>
    /// <param name="prepare">The <c>Prepare</c></param>
    /// <returns>The <c>Prepare</c>, null when it failed</returns>
    private ControlMessage.Prepare? Admit(ControlMessage.Prepare prepare)
    {
        if (prepare.Session != this._session)
        {
            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"rejected epoch {prepare.Epoch.Value} of session {prepare.Session}");
            this.Send(new ControlMessage.PrepareFailed
            {
                Session = this._session, Epoch = prepare.Epoch, Code = ErrorCode.InvalidState, Message = "epoch of another session",
            });
            return null;
        }
        if (this._client.Declared?.Capabilities.Formats.AsSpan().Contains(prepare.Format) != true)
        {
            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"rejected epoch {prepare.Epoch.Value}: format {prepare.Format} was not advertised");
            this.Send(new ControlMessage.PrepareFailed
            {
                Session = this._session, Epoch = prepare.Epoch, Code = ErrorCode.UnsupportedFormat,
                Message = "format was not advertised by this player",
            });
            // The epoch is over: what the server still sends for it is dropped
            this._lastEpoch = prepare.Epoch.Value;
            return null;
        }
        Log.Write(LogComponent.Middleware, LogLevel.Info,
            $"new track: epoch {prepare.Epoch.Value}, {prepare.Format}, from position {prepare.StartPosition.Value}, latency {prepare.LatencyUnits.Value} units");
        return prepare;
    }

    /// <summary>
    /// Suspends the link: both lanes are given up at once, and the first attempt to resume starts at the next turn.
    /// The audio lane stays readable until the epoch pushed the block it lent: the resume asks for the blocks after it
    /// </summary>
    /// <param name="reason">Why the link was lost</param>
    private void Lose(string reason)
    {
        Log.Write(LogComponent.Middleware, LogLevel.Warn, $"middleware link lost: {reason}; resuming session {this._session}");
        this._up = false;
        this._lostAt = Stopwatch.GetTimestamp();
        this._backoff = TimeSpan.Zero;
        this._retryAt = this._lostAt;
        this._control.Abort();
        this._audio.Abort();
        this._control.Dispose();
        // A lane lost before the block of an earlier one was pushed lends nothing
        if (this._open?.Parked == true && this._retired is null)
            this._retired = this._audio;
        else
            this._audio.Dispose();
    }

    /// <summary>
    /// The next frame of <paramref name="lane"/>, null when it holds none or the link is down; a lane that ended or
    /// sent a broken frame suspends the link
    /// </summary>
    /// <param name="lane">The lane</param>
    /// <returns>The frame</returns>
    private DecodedFrame? Next(Connection lane)
    {
        if (!this._up)
            return null;
        try
        {
            return lane.Next(false);
        }
        catch (ClientException failed) when (failed.Kind == ClientErrorKind.Network)
        {
            this.Lose(failed.Message);
            return null;
        }
    }

    /// <summary>
    /// Gives up the attempt to resume under way: lanes it still opens are closed
    /// </summary>
    private void Abandon()
    {
        if (this._attempt is not { } attempt)
            return;
        this._abandon!.Cancel();
        attempt.ContinueWith(ended =>
        {
            if (ended.IsCompletedSuccessfully && ended.Result is { } lanes)
            {
                lanes[1].Dispose();
                lanes[0].Dispose();
            }
        }, TaskScheduler.Default);
        this._attempt = null;
        this._abandon = null;
    }

    /// <summary>
    /// Resumes the session on new lanes, off the control loop: <c>Hello</c> with <paramref name="resume"/>, then,
    /// when the server resumes it, the audio lane and <c>SessionReady</c>. What the server sends after
    /// <c>SessionReady</c> stays on the lanes for the control loop
    /// </summary>
    /// <param name="resume">What the player holds of the session</param>
    /// <param name="abandon">Gives the attempt up</param>
    /// <returns>The control and audio lanes, null when the server did not resume the session</returns>
    private Connection[]? Handshake(SessionResume resume, CancellationToken abandon)
    {
        AppConfig config = this._client.Config;
        Connection? control = null;
        Connection? audio = null;

        try
        {
            ControlMessage.Welcome welcome;

            control = Connection.Connect(this._address, "control", this._window, config.Cookie, config.CertificateCheck, abandon);
            control.Send(this._client.Hello(resume));
            welcome = Client.Welcomed(Poll(control, abandon));
            if (!welcome.Resumed || welcome.Session != this._session)
            {
                control.Dispose();
                return null;
            }
            audio = Connection.Connect(new Uri(this._address, PlayerPaths.Audio), "audio", this._window, config.Cookie, config.CertificateCheck, abandon);
            audio.Send(new ControlMessage.AttachAudio { Session = this._session, AudioToken = welcome.AudioToken });
            if (Poll(audio, abandon) is not ControlMessage.AudioAttached attached || attached.Session != this._session)
                throw ClientException.Network("expected AudioAttached");
            while (true)
            {
                ControlMessage message = Poll(control, abandon);

                if (message is ControlMessage.SessionReady ready && ready.Session == this._session)
                    return [control, audio];
                if (message is not ControlMessage.Heartbeat heartbeat || heartbeat.Session != this._session)
                    throw ClientException.Network($"expected SessionReady, received {message}");
                control.Send(new ControlMessage.Heartbeat { Session = this._session, Nonce = heartbeat.Nonce });
            }
        }
        catch
        {
            audio?.Dispose();
            control?.Dispose();
            throw;
        }
        finally
        {
            // The control loop takes the outcome at its next turn
            Wakeup.Set();
        }
    }

    /// <summary>
    /// The next control message on <paramref name="lane"/>, within the handshake timeout
    /// </summary>
    /// <param name="lane">The lane</param>
    /// <param name="abandon">Gives the wait up</param>
    /// <returns>The message</returns>
    private static ControlMessage Poll(Connection lane, CancellationToken abandon)
    {
        long deadline = Client.After(Client.HandshakeTimeout);

        while (true)
        {
            if (lane.Next(false) is { } frame)
                return frame.Control ?? throw ClientException.Network("audio before the session was ready");
            if (Shutdown.Stopping)
                throw ClientException.Shutdown();
            if (abandon.IsCancellationRequested)
                throw ClientException.Network("resume given up");
            if (Client.Passed(deadline))
                throw ClientException.Network("resume handshake timeout");
            abandon.WaitHandle.WaitOne(s_handshakePoll);
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// The session of the connection
    /// </summary>
    public SessionId Session { get { return this._session; } }

    /// <summary>
    /// Whether the lanes are up: while they are down, what the player sends is dropped
    /// </summary>
    public bool Up { get { return this._up; } }

    /// <summary>
    /// Whether the last write on the control lane had to wait for the network
    /// </summary>
    public bool Congested { get { return this._up && this._control.Congested; } }

    /// <summary>
    /// The number of resumes: each sends the server again what the epoch that plays declared
    /// </summary>
    public int Generation { get; private set; }

    /// <summary>
    /// The <see cref="Stopwatch"/> timestamp the link needs a turn at: when the server will have been silent on both
    /// lanes for two heartbeats, or the next attempt to resume is due
    /// </summary>
    public long Deadline
    {
        get
        {
            if (this._up)
                return Math.Max(this._control.LastReceived, this._audio.LastReceived) + Ticks(2 * this._heartbeat);
            return this._attempt is null ? this._retryAt : long.MaxValue;
        }
    }

    /// <summary>
    /// How often the player sends a heartbeat and a status
    /// </summary>
    public TimeSpan Heartbeat { get { return this._heartbeat; } }

    /// <summary>
    /// The volume of the player returns to the music server until the server turns the return off; the player then
    /// follows the volume of the music server one way, and sends the server no level of its own
    /// </summary>
    public bool VolumeReturns { get; set; } = true;

    /// <summary>
    /// Whether the server has set the log level of the session: the configuration it has saved comes before, and what
    /// comes after is a change the user is making
    /// </summary>
    public bool LevelSet { get; private set; }

    #endregion

    #region Nested types

    /// <summary>
    /// An epoch that failed before the Stop or Flush of the server for it
    /// </summary>
    /// <param name="Epoch">The epoch</param>
    /// <param name="Position">The position it reached, for its <c>Stopped</c></param>
    private readonly record struct FailedEpoch(WireU64 Epoch, WireU64 Position);

    #endregion
}
