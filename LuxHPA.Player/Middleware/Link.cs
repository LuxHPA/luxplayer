using LuxHPA.Player.Configuration;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;
using System.Diagnostics;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// The connection to the server, from one epoch to the next
/// </summary>
internal sealed class Link
{
    #region Fields

    /// <summary>The client the connection belongs to</summary>
    private readonly Client _client;

    /// <summary>The session of the connection</summary>
    private readonly SessionId _session;

    /// <summary>The control lane</summary>
    private readonly Connection _control;

    /// <summary>The audio lane</summary>
    private readonly Connection _audio;

    /// <summary>How often the player sends a heartbeat and a status</summary>
    private readonly TimeSpan _heartbeat;

    /// <summary>How long the server may stay silent</summary>
    private readonly TimeSpan _timeout;

    /// <summary>The failed epoch, answered at its Stop or Flush</summary>
    private FailedEpoch? _failed;

    /// <summary>The last epoch prepared: what the server still sends for it, or for an older one, is dropped</summary>
    private ulong _lastEpoch;

    /// <summary>The audio of a later epoch that comes before its Prepare</summary>
    private readonly EarlyFrames _early = new EarlyFrames();

    /// <summary>When the server last sent, as a <see cref="Stopwatch"/> timestamp</summary>
    private long _lastRx = Stopwatch.GetTimestamp();

    /// <summary>When the last heartbeat went, as a <see cref="Stopwatch"/> timestamp</summary>
    private long _lastHeartbeat = Stopwatch.GetTimestamp();

    #endregion

    #region Constructor

    /// <summary>
    /// Holds the lanes of <paramref name="session"/> and its timing
    /// </summary>
    /// <param name="client">The client the connection belongs to</param>
    /// <param name="session">The session of the connection</param>
    /// <param name="control">The control lane</param>
    /// <param name="audio">The audio lane</param>
    /// <param name="heartbeat">How often the player sends a heartbeat and a status</param>
    /// <param name="timeout">How long the server may stay silent before the connection counts as broken</param>
    public Link(Client client, SessionId session, Connection control, Connection audio, TimeSpan heartbeat, TimeSpan timeout)
    {
        this._client = client;
        this._session = session;
        this._control = control;
        this._audio = audio;
        this._heartbeat = heartbeat;
        this._timeout = timeout;
    }

    #endregion

    #region Public methods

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
                // The next frame of either lane, the control lane first
                if ((this._control.Next(false) ?? this._audio.Next(false)) is not { } frame)
                {
                    this.Idle();
                    continue;
                }
                this._lastRx = Stopwatch.GetTimestamp();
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
        this._lastRx = Stopwatch.GetTimestamp();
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
        this._control.Send(new ControlMessage.PrepareFailed
        {
            Session = this._session, Epoch = epoch, Code = ErrorCode.DeviceOpenFailed, Message = error.Message,
        });
        this._lastEpoch = epoch.Value;
        this._lastRx = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Waits until <paramref name="deadline"/> for a wake: data on the control lane, on the audio lane with
    /// <paramref name="withAudio"/>, or another thread
    /// </summary>
    /// <param name="withAudio">Whether data on the audio lane ends the wait</param>
    /// <param name="deadline">The <see cref="Stopwatch"/> timestamp the wait ends at</param>
    public void Wait(bool withAudio, long deadline)
    {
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
    /// A pass with nothing received: the connection breaks when the server stayed silent past its timeout. Between
    /// epochs the -V control is followed here: the server takes its level as the volume of the player, stopped as
    /// while playing. The levels and the buttons of the application go out, the heartbeat goes when due, then the log
    /// lines, and the pass waits for the server, the application or the next deadline
    /// </summary>
    private void Idle()
    {
        AppConfig config = this._client.Config;

        if (Stopwatch.GetElapsedTime(this._lastRx) >= this._timeout)
            throw ClientException.Network("middleware heartbeat timeout");
        this._client.ReportDeviceVolume(this._control, this._session, this.VolumeReturns);
        if (this._client.FollowedVolume() is { } followed)
        {
            if (this.VolumeReturns)
                Client.SendDeviceVolume(this._control, this._session, followed);
            this._client.Gains.Left = followed.LeftGain;
            this._client.Gains.Right = followed.RightGain;
        }
        if (this.VolumeReturns && config.ReportedVolume() is { } reported)
            Client.SendDeviceVolume(this._control, this._session, reported);
        config.EmbedderVolume?.Restore();
        this._client.SendPresses(this._control, this._session);
        if (Stopwatch.GetElapsedTime(this._lastHeartbeat) >= this._heartbeat)
        {
            this._control.Send(new ControlMessage.Heartbeat
            {
                Session = this._session, Nonce = (ulong)Stopwatch.GetElapsedTime(this._lastHeartbeat).Ticks * 100,
            });
            this._control.Send(new ControlMessage.ClockStatus
            {
                Session = this._session, PlayerJiffies = this._client.Clock.Now().WireJiffies().Value,
            });
            this._lastHeartbeat = Stopwatch.GetTimestamp();
        }
        this._client.Journal.Send(this._control, this._session);
        // Between epochs nothing in the output needs following at once: the server, the application and the timeouts
        // wake the wait
        Wakeup.FollowOutput(false);
        this.Wait(true, Math.Min(Math.Min(this._lastHeartbeat + Ticks(this._heartbeat), this._lastRx + Ticks(this._timeout)), Client.After(Client.TurnWait)));
    }

    /// <summary>
    /// Answers a control message between epochs: the Stop or Flush of the failed epoch, the log level,
    /// a heartbeat and the return of the volume. What belongs to an epoch that ended is dropped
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
                this._control.Send(new ControlMessage.Stopped { Session = this._session, Epoch = failure.Epoch, Position = failure.Position });
                return null;
            }
            if (message is ControlMessage.Flush flush && flush.Session == this._session && flush.Epoch == failure.Epoch)
            {
                this._failed = null;
                this._control.Send(new ControlMessage.Flushed { Session = this._session, Epoch = failure.Epoch });
                return null;
            }
        }
        if (Client.MessageEpoch(message) is { } epochOf && epochOf.Value <= this._lastEpoch)
            return null;
        if (this._client.Journal.Reply(message, this._session) is { } reply)
        {
            this._control.Send(reply);
            return null;
        }
        switch (message)
        {
            case ControlMessage.Prepare prepare:
                return this.Admit(prepare);
            case ControlMessage.Heartbeat beat when beat.Session == this._session:
                this._control.Send(new ControlMessage.Heartbeat { Session = this._session, Nonce = beat.Nonce });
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
    /// session, or in a format the player did not advertise, which also ends it
    /// </summary>
    /// <param name="prepare">The <c>Prepare</c></param>
    /// <returns>The <c>Prepare</c>, null when it failed</returns>
    private ControlMessage.Prepare? Admit(ControlMessage.Prepare prepare)
    {
        if (prepare.Session != this._session)
        {
            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"rejected epoch {prepare.Epoch.Value} of session {prepare.Session}");
            this._control.Send(new ControlMessage.PrepareFailed
            {
                Session = this._session, Epoch = prepare.Epoch, Code = ErrorCode.InvalidState, Message = "epoch of another session",
            });
            return null;
        }
        if (!this._client.Declared.Capabilities.Formats.AsSpan().Contains(prepare.Format))
        {
            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"rejected epoch {prepare.Epoch.Value}: format {prepare.Format} was not advertised");
            this._control.Send(new ControlMessage.PrepareFailed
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

    #endregion

    #region Properties

    /// <summary>
    /// The session of the connection
    /// </summary>
    public SessionId Session { get { return this._session; } }

    /// <summary>
    /// The control lane
    /// </summary>
    public Connection Control { get { return this._control; } }

    /// <summary>
    /// The audio lane
    /// </summary>
    public Connection Audio { get { return this._audio; } }

    /// <summary>
    /// How often the player sends a heartbeat and a status
    /// </summary>
    public TimeSpan Heartbeat { get { return this._heartbeat; } }

    /// <summary>
    /// How long the server may stay silent before the connection counts as broken
    /// </summary>
    public TimeSpan Timeout { get { return this._timeout; } }

    /// <summary>
    /// The volume of the player returns to the music server until the server turns the return off; the player then
    /// follows the volume of the music server one way, and sends the server no level of its own
    /// </summary>
    public bool VolumeReturns { get; set; } = true;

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
