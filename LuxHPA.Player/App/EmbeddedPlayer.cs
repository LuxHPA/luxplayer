// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Middleware;
using LuxHPA.Player.Outputs;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player.App;

/// <summary>
/// A player running inside another application, on a thread of its own, as the player of a LuxDSP server. The
/// process services of the command line stay off: no signal handlers, no PID file and no stderr redirection.
/// The log and the stop request are process-wide, so one player runs at a time; once stopped, a new one can
/// start in the same process.
/// </summary>
/// <remarks>The application sets the properties of an <see cref="AppConfig"/>, which <see cref="Start"/>
/// validates, and either chooses the output itself, as one of the Android drivers in <see cref="AppConfig.Android"/>, or
/// leaves it to the server, as the command line does. It can hand
/// the configuration an <see cref="EmbedderVolume"/>, which owns the volume, an <see cref="EmbedderRemote"/>,
/// whose buttons reach LMS as IR codes, and an <see cref="OutputRelease"/>, which gives the device to others
/// for a while: the output closes as soon as playback is held and opens again at the next control that plays,
/// with the connection to the LuxDSP server kept.</remarks>
public sealed class EmbeddedPlayer : IDisposable
{
    #region Static fields

    /// <summary>
    /// 1 while an embedded player exists, 0 otherwise
    /// </summary>
    private static int s_running;

    #endregion

    #region Fields

    /// <summary>
    /// The configuration the player runs with
    /// </summary>
    private readonly AppConfig _config;

    /// <summary>
    /// Receives the log lines; null writes them to stderr
    /// </summary>
    private readonly Action<LogRecord>? _log;

    /// <summary>
    /// Who configures the output
    /// </summary>
    private readonly ConfigSource _source;

    /// <summary>
    /// The thread the player runs on
    /// </summary>
    private readonly Thread _thread;

    /// <summary>
    /// Why the run ended, null when it ended cleanly; written by the player thread before it ends
    /// </summary>
    private string? _failure;

    /// <summary>
    /// Why the server refused the player, when its refusal ended the run; written by the player thread before it ends
    /// </summary>
    private RejectCode? _rejection;

    /// <summary>
    /// The server answered the upgrade with 401 or 403, which ended the run; written by the player thread before it
    /// ends
    /// </summary>
    private bool _sessionRefused;

    /// <summary>
    /// The player thread has been joined
    /// </summary>
    private bool _joined;

    #endregion

    #region Constructor

    /// <summary>
    /// Builds the player and its thread, not started
    /// </summary>
    /// <param name="config">The validated configuration</param>
    /// <param name="log">Receives the log lines; null writes them to stderr</param>
    /// <param name="source">Who configures the output</param>
    private EmbeddedPlayer(AppConfig config, Action<LogRecord>? log, ConfigSource source)
    {
        this._config = config;
        this._log = log;
        this._source = source;
        this._thread = new Thread(this.Run) { Name = "luxplayer" };
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Validates <paramref name="config"/> and starts the player. Its log lines go to <paramref name="log"/>,
    /// or else to stderr.
    /// </summary>
    /// <param name="config">The configuration of the player</param>
    /// <param name="log">Receives the log lines; null writes them to stderr</param>
    /// <param name="source">Who configures the output: the application, in <paramref name="config"/>, or the server,
    /// where the player stays without an output until the user activates it</param>
    /// <returns>The running player</returns>
    /// <exception cref="PlayerException">The configuration is not valid for an embedded player, or a player
    /// already runs in this process</exception>
    public static EmbeddedPlayer Start(AppConfig config, Action<LogRecord>? log, ConfigSource source = ConfigSource.Player)
    {
        if (config.PidFile is not null || config.LogFile is not null)
            throw new PlayerException("an embedded player has no PID file or log file");
        if (config.Middleware is null)
            throw new PlayerException("an embedded player requires the LuxDSP server (-w)");
        config.Validate();
        if (Interlocked.CompareExchange(ref s_running, 1, 0) != 0)
            throw new PlayerException("a player is already running in this process");
        Shutdown.Clear();
        Engine.FadeOut.Clear();
        EmbeddedPlayer player = new EmbeddedPlayer(config, log, source);
        PlayingStream.Changed = stream => player.StreamChanged?.Invoke(stream);
        try
        {
            player._thread.Start();
        }
        catch (OutOfMemoryException error)
        {
            PlayingStream.Changed = null;
            Volatile.Write(ref s_running, 0);
            throw new PlayerException($"player thread not started: {error.Message}");
        }
        return player;
    }

    /// <summary>
    /// Adds a line of the application to the log of the player, which sends it to the LuxDSP server with its own
    /// lines, whatever the level: the application filters its lines itself. The line comes back to the log
    /// callback of <see cref="Start"/>. It waits while the queue of the log is full: never call it from a thread
    /// that plays audio.
    /// </summary>
    /// <param name="record">The line, with the moment it was written</param>
    /// <returns>Whether the log took the line; false before the log of the run starts and after it ends</returns>
    public bool Write(LogRecord record) => Log.Inject(record);

    /// <summary>
    /// Gives the connection to the server up at once and resumes the session on a new one, without waiting for the
    /// old one to time out: the application calls it when the network of the device changes. Playback goes on from
    /// what the player holds meanwhile.
    /// </summary>
    public void Reconnect() => Client.Reconnect();

    /// <summary>
    /// Brings the PCM the player plays to silence in 50 ms and waits until the device plays the silence, before
    /// <see cref="Stop"/>, which cuts what plays. DSD, whose level is part of the signal, plays on until the stop
    /// </summary>
    public void FadeOut()
    {
        if (this.Stream is not { Encoding: StreamEncoding.Pcm } stream || this.Output is not { } output)
            return;
        Engine.FadeOut.Ask(stream.Rate, output.BufferFrames);
        // Twice the time of the device: past it, the output takes no frames
        long patience = 100 + (long)(output.BufferFrames * 2000 / stream.Rate);
        long asked = Environment.TickCount64;
        while (!Engine.FadeOut.Silent && Environment.TickCount64 - asked < patience)
            Thread.Sleep(5);
    }

    /// <summary>
    /// Stops the player, waits for its thread and returns how the run ended
    /// </summary>
    /// <returns>Null when the run ended cleanly, else the error</returns>
    public string? Stop()
    {
        if (this._joined)
            return this._failure;
        this._joined = true;
        Shutdown.Request();
        this._thread.Join();
        PlayingStream.Changed = null;
        Volatile.Write(ref s_running, 0);
        return this._failure;
    }

    /// <summary>
    /// Stops the player, as <see cref="Stop"/>
    /// </summary>
    public void Dispose() => this.Stop();

    #endregion

    #region Private methods

    /// <summary>
    /// The body of the player thread: resolves the output and runs the player until it stops, recording why
    /// it failed
    /// </summary>
    private void Run()
    {
        try
        {
            if (this._source == ConfigSource.Player)
                Actions.ResolveOutput(this._config);
            Client.Run(this._config, this._log, this._source, new NativeDeviceReader());
        }
        catch (Exception error)
        {
            this._failure = error is PlayerException || error is OutputException
                ? error.Message
                : $"the player panicked: {error.GetType().Name}: {error.Message}";
            this._rejection = (error as PlayerException)?.Rejection;
            this._sessionRefused = (error as PlayerException)?.SessionRefused == true;
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// What the open output plays and the underruns counted on it; null while no output is open. Reading it
    /// does not allocate.
    /// </summary>
    public PlayerStream? Stream => PlayingStream.Read();

    /// <summary>
    /// What the library opened the open output with: access, physical rate, hardware volume; null while no
    /// output is open
    /// </summary>
    public OpenedOutput? Output => PlayingStream.Output()?.Opened;

    /// <summary>
    /// Why the server refused the player, when its refusal ended the run; read after <see cref="Stop"/>
    /// </summary>
    public RejectCode? Rejection => this._rejection;

    /// <summary>
    /// The server answered the WebSocket upgrade with 401 or 403, which ended the run: the session the
    /// <c>Cookie</c> of <see cref="AppConfig.Cookie"/> gives is missing or no longer valid. Read after
    /// <see cref="Stop"/>
    /// </summary>
    public bool SessionRefused => this._sessionRefused;

    /// <summary>
    /// Whether the player has ended on its own; <see cref="Stop"/> then returns why
    /// </summary>
    public bool Finished => !this._thread.IsAlive;

    /// <summary>
    /// Raised with <see cref="Stream"/> when the output opens, when it closes, with null, and when the underruns
    /// counted on it change; on the output thread of the player, which the handler must leave at once
    /// </summary>
    public event Action<PlayerStream?>? StreamChanged;

    #endregion
}
