// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Player.Outputs;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;
using System.Diagnostics;
using System.Net;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// What the player last declared to the server: in <c>Hello</c>, then in <c>CapabilitiesChanged</c> and
/// <c>PlayerInfoChanged</c>
/// </summary>
internal sealed class Declared
{
    #region Constructor

    /// <summary>
    /// The declaration of <c>Hello</c>
    /// </summary>
    /// <param name="capabilities">The formats the player accepts</param>
    /// <param name="info">The information of the player</param>
    /// <param name="selection">The formats the output took at its first read</param>
    public Declared(Capabilities capabilities, PlayerInfo info, Selection selection)
    {
        this.Capabilities = capabilities;
        this.Info = info;
        this.Selection = selection;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The formats the player accepts
    /// </summary>
    public Capabilities Capabilities { get; set; }

    /// <summary>
    /// The information of the player
    /// </summary>
    public PlayerInfo Info { get; set; }

    /// <summary>
    /// The formats the output took at its last read, reused by each epoch until an output failure, a loss or a format
    /// it does not offer asks for a new read
    /// </summary>
    public Selection? Selection { get; set; }

    /// <summary>
    /// The binding the output opened at in the last epoch: the next epoch that opens another one changes format, and
    /// the delay of that change goes half before its open, counted from when the last output closed, and half after it
    /// </summary>
    public OutputBinding? Binding { get; set; }

    /// <summary>
    /// When the output of the last epoch closed, as a <see cref="Stopwatch"/> timestamp
    /// </summary>
    public long? ClosedAt { get; set; }

    /// <summary>
    /// The server of this session has the level the hardware control holds
    /// </summary>
    public bool VolumeReported { get; set; }

    #endregion
}

/// <summary>
/// The volume the player applies when an output opens: the last acknowledged one, zero until the server sends one
/// </summary>
internal sealed class Gains
{
    /// <summary>
    /// Left gain in 16.16
    /// </summary>
    public int Left { get; set; }

    /// <summary>
    /// Right gain in 16.16
    /// </summary>
    public int Right { get; set; }
}

/// <summary>
/// The middleware client: reads the output, advertises its formats to the LuxDSP server, then plays each epoch the
/// server prepares, reporting status, credit and control results
/// </summary>
internal sealed class Client
{
    #region Constants

    /// <summary>The HTTP port of the server when <c>-w</c> gives none</summary>
    private const int ServerPort = 8790;

    #endregion

    #region Static fields

    /// <summary>The pause of a polling loop</summary>
    public static readonly TimeSpan IoWait = TimeSpan.FromMilliseconds(2);

    /// <summary>The longest a control loop waits with no event: the timers of the engine and the positions of the output are served at least this often</summary>
    public static readonly TimeSpan TurnWait = TimeSpan.FromMilliseconds(100);

    /// <summary>How long the server has to answer during connection and handshake</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long the output owner has to qualify, open or stop</summary>
    public static readonly TimeSpan OutputTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a queued control has to be applied</summary>
    public static readonly TimeSpan ApplyTimeout = TimeSpan.FromSeconds(2);

    /// <summary>The first pause before reconnecting to the server, doubled after each failure up to <see cref="s_reconnectMax"/></summary>
    private static readonly TimeSpan s_reconnectFirst = TimeSpan.FromMilliseconds(250);

    /// <summary>The longest pause before reconnecting to the server</summary>
    private static readonly TimeSpan s_reconnectMax = TimeSpan.FromSeconds(10);

    /// <summary>1 when the application asked to reconnect, until the client takes the request</summary>
    private static int s_reconnect;

    #endregion

    #region Fields

    /// <summary>
    /// The range of the latest level of the ALSA <c>-V</c> control the client read, in hundredths of a dB: the
    /// device scale hardware volume maps the neutral volume of the music server onto. Null until the first read, and with
    /// the backends that report no level of their own
    /// </summary>
    private DeviceRange? _deviceRange;

    /// <summary>The pause before the next reconnection</summary>
    private TimeSpan _backoff;

    #endregion

    #region Constructor

    /// <summary>
    /// The client of a player whose output was read
    /// </summary>
    /// <param name="config">The configuration of the player</param>
    /// <param name="clock">The clock of the player</param>
    /// <param name="journal">The log lines on their way to the server</param>
    /// <param name="declared">What the player declares in <c>Hello</c></param>
    private Client(AppConfig config, IClockPort clock, Journal journal, Declared declared)
    {
        this.Config = config;
        this.Clock = clock;
        this.Journal = journal;
        this.Declared = declared;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// A <see cref="Stopwatch"/> timestamp <paramref name="span"/> from now
    /// </summary>
    /// <param name="span">The time from now</param>
    /// <returns>The timestamp</returns>
    public static long After(TimeSpan span)
    {
        return Stopwatch.GetTimestamp() + (long)(span.TotalSeconds * Stopwatch.Frequency);
    }

    /// <summary>
    /// Whether the <see cref="Stopwatch"/> timestamp <paramref name="deadline"/> has passed
    /// </summary>
    /// <param name="deadline">The timestamp</param>
    /// <returns>Whether it has passed</returns>
    public static bool Passed(long deadline)
    {
        return Stopwatch.GetTimestamp() >= deadline;
    }

    /// <summary>
    /// <paramref name="value"/> plus <paramref name="more"/>, at most <see cref="ulong.MaxValue"/>
    /// </summary>
    /// <param name="value">The first addend</param>
    /// <param name="more">The second addend</param>
    /// <returns>The saturated sum</returns>
    public static ulong Saturating(ulong value, ulong more)
    {
        return value > ulong.MaxValue - more ? ulong.MaxValue : value + more;
    }

    /// <summary>
    /// Runs the player in middleware mode until a termination signal or a fatal error, which it throws as a
    /// <see cref="PlayerException"/>. A lost connection resumes its session; a session that ends is opened again with
    /// a backoff doubling from 250 ms up to 10 s
    /// </summary>
    /// <param name="config">The configuration of the player</param>
    /// <param name="sink">Receives the log, or null for stderr</param>
    public static void Run(AppConfig config, Action<LogRecord>? sink)
    {
        Services services;
        IOException? written = null;
        Exception? crashed = null;
        Thread servicesThread;
        MonotonicClock clock;
        Action<FollowedVolume>? deviceVolumeChanged;
        Journal journal;

        services = new Services(config.Logs, sink);
        // Started first, so that the log drains while the device is read
        servicesThread = new Thread(() =>
        {
            try
            {
                written = services.Run();
            }
            catch (Exception error)
            {
                crashed = error;
            }
        }) { Name = "services" };
        servicesThread.Start();
        clock = new MonotonicClock();
        Wakeup.Open();
        // A level the hardware control took is followed by the control loop, which it wakes
        deviceVolumeChanged = config.DeviceVolumeChanged;
        NativeEvents.DeviceVolumeChanged = followed =>
        {
            deviceVolumeChanged?.Invoke(followed);
            Wakeup.Set();
        };
        NativeEvents.Install(config.Logs[LogComponent.Output], Log.Native);
        journal = new Journal(services, clock, config.LogLevelChanged);
        try
        {
            Client client = Start(config, clock, journal);
            Uri address = ControlAddress(config.Middleware!);

            LogDevice(client.Declared.Info.Device);
            client.Serve(address);
        }
        finally
        {
            journal.Stop();
            servicesThread.Join();
            // The embedder's callback is not held past the run
            NativeEvents.DeviceVolumeChanged = null;
        }
        if (crashed is { } crash)
            throw new PlayerException($"services worker failed: {crash.Message}");
        if (written is { } writeFailure)
            throw new PlayerException(writeFailure.Message);
    }

    /// <summary>
    /// The selection of the output: stdout once its owner confirms it is ready, any other output from what
    /// <paramref name="query"/> read
    /// </summary>
    /// <param name="config">The configuration of the player</param>
    /// <param name="ports">The ports of the output owner</param>
    /// <param name="failure">How the device read failed, if it did</param>
    /// <param name="query">What the device read found</param>
    /// <param name="selection">The selection, null on an error</param>
    /// <returns>The error, null when the selection is made</returns>
    public static string? QualifySelection(
        AppConfig config, EndpointPorts ports, EndpointError? failure, DeviceQuery? query, out Selection selection)
    {
        selection = null!;
        if (config.Output == OutputTarget.Stdout)
        {
            long deadline;
            EndpointEvent? qualified;

            if (!ports.TrySend(EndpointCommand.Of(EndpointCommandKind.QualifySink)))
                return "stdout qualification command full";
            deadline = After(OutputTimeout);
            while ((qualified = ports.Poll()) is null)
            {
                if (Passed(deadline))
                    return "output qualification timeout";
                Wakeup.Wait(IoWait);
            }
            if (qualified.Value.Kind != EndpointEventKind.QualifiedSink)
                return "unexpected stdout qualification event";
        }
        return Selection.Create(config, failure, query, out selection)?.ToString();
    }

    /// <summary>
    /// The formats the player advertises for <paramref name="selection"/>. Each rate is offered with stereo PCM at the
    /// depth of the deepest sample the device takes at that rate, with <c>-D</c> raw stereo DSD in both bit orders
    /// at the rates the bitstream mode binds, and with <see cref="AppConfig.DecodesOpus"/> stereo Opus when the device
    /// plays PCM at 48 kHz
    /// </summary>
    /// <param name="config">The configuration of the player</param>
    /// <param name="selection">The selection of the output</param>
    /// <param name="capabilities">The formats, null on an error</param>
    /// <returns>The error, null when the formats are valid</returns>
    public static string? Capabilities(AppConfig config, Selection selection, out Capabilities capabilities)
    {
        List<AudioFormat> formats = new List<AudioFormat>();

        capabilities = null!;
        if (AddPcmFormats(selection, formats) is { } pcmError)
            return pcmError;
        if (config.DeclaresDsd && AddDsdFormats(config, selection, formats) is { } dsdError)
            return dsdError;
        if (config.DecodesOpus && AddOpusFormat(selection, formats) is { } opusError)
            return opusError;
        capabilities = new Capabilities { Formats = [.. formats], MaxAudioPayload = RawStream.BlockBytes };
        return capabilities.Validate()?.ToString();
    }

    /// <summary>
    /// The latest level the ALSA <c>-V</c> control took outside the player, once; with hardware volume on ALSA only
    /// </summary>
    /// <returns>The level, null when there is none to take</returns>
    public FollowedVolume? FollowedVolume()
    {
        if (!this.FollowsDevice || NativeEvents.TakeFollowedVolume() is not { } followed)
            return null;
        this._deviceRange = new DeviceRange(followed.MinimumCentiDb, followed.MaximumCentiDb);
        return followed;
    }

    /// <summary>
    /// Once per session, when the volume returns to the music server, tells the server the level the ALSA <c>-V</c> control
    /// holds, once its card has been opened, and takes it as the volume of the player
    /// </summary>
    /// <param name="link">The connection to the server</param>
    /// <param name="returns">Whether the volume of the player returns to the music server</param>
    public void ReportDeviceVolume(Link link, bool returns)
    {
        if (this.Declared.VolumeReported || !returns || !this.FollowsDevice || NativeOutput.DeviceVolume() is not { } level)
            return;
        this._deviceRange = new DeviceRange(level.MinimumCentiDb, level.MaximumCentiDb);
        SendDeviceVolume(link, level);
        this.Gains.Left = level.LeftGain;
        this.Gains.Right = level.RightGain;
        this.Declared.VolumeReported = true;
    }

    /// <summary>
    /// What the hardware control holds, as the protocol carries it
    /// </summary>
    /// <param name="level">The level of the hardware control</param>
    /// <returns>The level, null for a control that did not read back</returns>
    public static DeviceVolume? DeviceVolume(HardwareLevel level)
    {
        return level.Kind switch
        {
            LevelKind.Decibels => new DeviceVolume.Decibels
            {
                LeftCentiDb = level.Left == int.MinValue ? null : level.Left,
                RightCentiDb = level.Right == int.MinValue ? null : level.Right,
                Muted = level.Muted,
            },
            LevelKind.Steps => new DeviceVolume.Steps
            {
                Left = level.Left, Right = level.Right, Minimum = level.Minimum, Maximum = level.Maximum, Muted = level.Muted,
            },
            _ => null,
        };
    }

    /// <summary>
    /// The 16.16 gain of a neutral volume on a device scale, linear in dB from <paramref name="minimumDb"/> at 0 to
    /// <paramref name="maximumDb"/>, at most 0 dB, at <see cref="ProtocolLimits.MaxVolume"/>; rounded down, so that
    /// it sets at most the level of the volume
    /// </summary>
    /// <param name="volume">The neutral volume</param>
    /// <param name="minimumDb">The bottom of the scale in dB</param>
    /// <param name="maximumDb">The top of the scale in dB</param>
    /// <returns>The gain, 16.16 fixed point</returns>
    internal static int NeutralGain(int volume, double minimumDb, double maximumDb)
    {
        double decibels = minimumDb + volume * (maximumDb - minimumDb) / ProtocolLimits.MaxVolume;
        return (int)Math.Floor(Math.Pow(10.0, decibels / 20.0) * FixedGain.Unity.Raw);
    }

    /// <summary>
    /// The neutral volume of a level on the device scale of <see cref="NeutralGain"/>: where it lies between
    /// <paramref name="minimumDb"/> and <paramref name="maximumDb"/>, rounded and within 0 to
    /// <see cref="ProtocolLimits.MaxVolume"/>. Minus infinity is 0; on a scale of a single level any other level is
    /// the top
    /// </summary>
    /// <param name="decibels">The level in dB</param>
    /// <param name="minimumDb">The bottom of the scale in dB</param>
    /// <param name="maximumDb">The top of the scale in dB</param>
    /// <returns>The neutral volume</returns>
    internal static int NeutralVolume(double decibels, double minimumDb, double maximumDb)
    {
        if (double.IsNegativeInfinity(decibels))
            return 0;
        if (maximumDb <= minimumDb)
            return ProtocolLimits.MaxVolume;
        double volume = Math.Round((decibels - minimumDb) / (maximumDb - minimumDb) * ProtocolLimits.MaxVolume,
            MidpointRounding.AwayFromZero);
        return (int)Math.Clamp(volume, 0, ProtocolLimits.MaxVolume);
    }

    /// <summary>
    /// Tells the server of a level the hardware control took outside the player, as its neutral volume on the range
    /// of the control: that of the quieter channel the control reads back, or for a control without a dB scale that
    /// of the quieter gain the player adopts; 0 when muted or at minus infinity
    /// </summary>
    /// <param name="link">The connection to the server</param>
    /// <param name="followed">The level taken</param>
    public static void SendDeviceVolume(Link link, FollowedVolume followed)
    {
        HardwareLevel level = followed.Level;
        int gain = Math.Min(followed.LeftGain, followed.RightGain);
        double decibels;

        if (DeviceVolume(level) is not { } device)
            return;
        if (level.Muted)
            decibels = double.NegativeInfinity;
        else if (level.Kind == LevelKind.Decibels)
            decibels = level.Left == int.MinValue || level.Right == int.MinValue
                ? double.NegativeInfinity
                : Math.Min(level.Left, level.Right) / 100.0;
        else
            decibels = gain > 0 ? 20.0 * Math.Log10((double)gain / FixedGain.Unity.Raw) : double.NegativeInfinity;
        int volume = NeutralVolume(decibels, followed.MinimumCentiDb / 100.0, followed.MaximumCentiDb / 100.0);
        SendDeviceVolume(link, new VolumeReport(volume, device));
    }

    /// <summary>
    /// Tells the server of a neutral volume the player reported, with what the device holds
    /// </summary>
    /// <param name="link">The connection to the server</param>
    /// <param name="reported">The neutral volume and what the device holds</param>
    public static void SendDeviceVolume(Link link, VolumeReport reported)
    {
        link.Send(new ControlMessage.DeviceVolumeChanged
        {
            Session = link.Session, NeutralVolume = reported.NeutralVolume, Device = reported.Device,
        });
    }

    /// <summary>
    /// Whether the volume of the player returns to the music server, as the server tells it: without return the player
    /// follows the volume of the music server one way, and sends the server no level of its own
    /// </summary>
    /// <param name="returns">Whether the volume returns</param>
    public void VolumeReturns(bool returns)
    {
        if (returns)
        {
            Log.Write(LogComponent.Middleware, LogLevel.Info, $"the volume of the player returns to the music server");
            return;
        }
        Log.Write(LogComponent.Middleware, LogLevel.Info, $"the volume of the music server is followed one way");
        // None of the levels the application reported before stands for this music server: the latest goes again once the
        // volume returns
        if (this.Config.FollowsMusicServer)
            this.Config.EmbedderVolume?.Connected();
    }

    /// <summary>
    /// The gains the player applies for a volume of the music server. An embedding application that owns the volume
    /// applies its own gain, after the volume reached it when the player follows the music server. Otherwise the
    /// player keeps the gain it holds for the volume the server marks as the level it reported, and stays at unity for
    /// a fixed output level. Else it takes from the gains of the music server only gain 0, the music server muting the
    /// channel, and writes the level of the neutral volume on its device scale: from
    /// <see cref="ProtocolLimits.SoftwareVolumeMinDb"/> to 0 dB with software volume, the range of the ALSA <c>-V</c>
    /// control with hardware volume. A hardware control whose range the client has not read, before the first read or
    /// on a backend that reports no level, takes the gains of the music server.
    /// </summary>
    /// <param name="message">The control of the server</param>
    /// <returns>The control to apply: other messages as they are</returns>
    public ControlMessage ApplyMusicServerVolume(ControlMessage message)
    {
        double minimumDb;
        double maximumDb;
        int gain;

        if (message is not ControlMessage.Volume level)
            return message;
        if (this.Config.EmbedderVolume is { } volume)
        {
            if (this.Config.FollowsMusicServer)
                volume.MusicServer(level);
            StereoGain application = volume.Gain;
            return level with { LeftGainQ16_16 = application.Left, RightGainQ16_16 = application.Right };
        }
        if (level.Reported)
            return level with { LeftGainQ16_16 = this.Gains.Left, RightGainQ16_16 = this.Gains.Right };
        if (level.Fixed)
            return level;
        if (this.Config.Volume == VolumeMode.Software)
        {
            minimumDb = ProtocolLimits.SoftwareVolumeMinDb;
            maximumDb = 0.0;
        }
        else if (this.Config.Volume == VolumeMode.Hardware && this._deviceRange is { } range)
        {
            minimumDb = range.MinimumCentiDb / 100.0;
            maximumDb = range.MaximumCentiDb / 100.0;
        }
        else
        {
            return level;
        }
        gain = NeutralGain(level.NeutralVolume, minimumDb, maximumDb);
        return level with
        {
            LeftGainQ16_16 = level.LeftGainQ16_16 == 0 ? 0 : gain,
            RightGainQ16_16 = level.RightGainQ16_16 == 0 ? 0 : gain,
        };
    }

    /// <summary>
    /// Sends the server the buttons the embedding application pressed, at the clock of the player, for LMS
    /// </summary>
    /// <param name="link">The connection to the server</param>
    public void SendPresses(Link link)
    {
        if (this.Config.EmbedderRemote is not { } remote)
            return;
        while (link.Up && remote.TakePress() is { } code)
            link.Send(new ControlMessage.Ir { Session = link.Session, PlayerJiffies = this.Clock.Now().WireJiffies().Value, Code = code });
    }

    /// <summary>
    /// The epoch a control message belongs to
    /// </summary>
    /// <param name="message">The control message</param>
    /// <returns>The epoch, null for the messages that carry none</returns>
    public static WireU64? MessageEpoch(ControlMessage message)
    {
        return message switch
        {
            ControlMessage.Prepare m => m.Epoch,
            ControlMessage.Prepared m => m.Epoch,
            ControlMessage.PrepareFailed m => m.Epoch,
            ControlMessage.Start m => m.Epoch,
            ControlMessage.Pause m => m.Epoch,
            ControlMessage.Resume m => m.Epoch,
            ControlMessage.PauseFor m => m.Epoch,
            ControlMessage.Skip m => m.Epoch,
            ControlMessage.ResumeAt m => m.Epoch,
            ControlMessage.ControlResult m => m.Epoch,
            ControlMessage.Flush m => m.Epoch,
            ControlMessage.Flushed m => m.Epoch,
            ControlMessage.Stop m => m.Epoch,
            ControlMessage.Stopped m => m.Epoch,
            ControlMessage.EndOfStream m => m.Epoch,
            ControlMessage.Credit m => m.Epoch,
            ControlMessage.PlaybackStatus m => m.Epoch,
            ControlMessage.Volume m => m.Epoch,
            ControlMessage.VolumeApplied m => m.Epoch,
            ControlMessage.Error m => m.Epoch,
            _ => null,
        };
    }

    /// <summary>
    /// The delay between rendering a sample and presenting it at the DAC, when the backend knows it: the device buffer
    /// plus the latency on Core Audio, unknown until the device reports a latency; the output latency on ASIO; the
    /// device buffer on the other native outputs. Stdout and the Android drivers, which report no latency, have none
    /// </summary>
    /// <param name="opened">The opened output</param>
    /// <param name="output">The kind of output</param>
    /// <returns>The delay, null when unknown</returns>
    public static TimeSpan? DeviceDelay(OpenedEndpoint opened, OutputTarget output)
    {
        double rate;

        if (opened.Native is not { } native)
            return null;
        rate = opened.Binding.ClientRate;
        switch (output)
        {
            case OutputTarget.Stdout:
            case OutputTarget.Android:
                return null;
            case OutputTarget.CoreAudio:
                if (native.LatencySeconds is { } latency && KnownDuration(native.BufferFrames / rate) is { } buffer)
                    return buffer + (KnownDuration(latency) ?? TimeSpan.Zero);
                return null;
            case OutputTarget.Asio:
                return KnownDuration(native.LatencyFrames / rate);
            default:
                return KnownDuration(native.BufferFrames / rate);
        }
    }

    /// <summary>
    /// The control lane of the server at <c>-w</c>: <c>ws://host:port/player/control</c> for an address or a host name
    /// with or without a port, on port 8790 when none is given, or a <c>ws://</c> or <c>wss://</c> URL, whose scheme,
    /// host and port the lanes take
    /// </summary>
    /// <param name="value">The value of <c>-w</c></param>
    /// <returns>The URL of the control lane</returns>
    public static Uri ControlAddress(string value)
    {
        string host;
        int port = ServerPort;
        Uri? address;

        if (value.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? url) || string.IsNullOrEmpty(url.Host))
                throw new PlayerException($"-w {value}: not a valid URL");
            return new Uri(url, PlayerPaths.Control);
        }
        if (IPEndPoint.TryParse(value, out IPEndPoint? endpoint) && endpoint.Port != 0)
        {
            host = endpoint.Address.ToString();
            port = endpoint.Port;
        }
        else if (IPAddress.TryParse(value, out IPAddress? bare))
        {
            host = bare.ToString();
        }
        else
        {
            int colon = value.LastIndexOf(':');

            if (colon > 0 && ushort.TryParse(value.AsSpan(colon + 1), out ushort named) && named != 0)
            {
                host = value.Substring(0, colon);
                port = named;
            }
            else
            {
                host = value;
            }
            if (Uri.CheckHostName(host) != UriHostNameType.Dns)
                throw new PlayerException($"-w {value}: not an address or a host name");
        }
        // An IPv6 address goes in brackets in the URL
        if (host.Contains(':'))
            host = $"[{host}]";
        if (!Uri.TryCreate($"ws://{host}:{port}{PlayerPaths.Control}", UriKind.Absolute, out address))
            throw new PlayerException($"-w {value}: not an address or a host name");
        return address;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Reads the device once and checks the output on it: the client of a player whose output takes what it declares
    /// </summary>
    /// <param name="config">The configuration of the player</param>
    /// <param name="clock">The clock of the player</param>
    /// <param name="journal">The log lines on their way to the server</param>
    /// <returns>The client</returns>
    private static Client Start(AppConfig config, MonotonicClock clock, Journal journal)
    {
        // One read of the device gives its information and what the output takes
        EndpointError? failure = Endpoints.QueryDevice(config, out DeviceQuery? query);
        PlayerInfo info = Info.PlayerInfo(config, failure, query);
        // What the output accepts, as the device read found it, and its selection
        Capabilities capabilities = null!;
        Selection selection = null!;
        OutputWorker worker;
        string? preflightError = null;

        if (Endpoints.Create(config, clock, Wakeup.Output, out EndpointPorts ports, out Func<EndpointError?> run) is { } createError)
            throw new PlayerException(createError.ToString());
        worker = OutputWorker.Start(run);
        try
        {
            Preflight(config, ports, worker, failure, query, out selection, out capabilities);
        }
        catch (PlayerException primary)
        {
            preflightError = primary.Message;
            ports.Abort();
            while (!worker.Finished)
            {
                ports.Poll();
                Wakeup.Wait(IoWait);
            }
        }
        worker.Join();
        if (preflightError is not null)
            throw new PlayerException(preflightError);
        if (worker.Crashed)
            throw new PlayerException("output preflight panicked");
        if (worker.Error is { } ownerError)
            throw new PlayerException($"output preflight: {ownerError}");
        return new Client(config, clock, journal, new Declared(capabilities, info, selection));
    }

    /// <summary>
    /// Qualifies the output, takes its selection and the formats it advertises, then shuts its owner down
    /// </summary>
    /// <param name="config">The configuration of the player</param>
    /// <param name="ports">The ports of the output owner</param>
    /// <param name="worker">The thread of the output owner</param>
    /// <param name="failure">How the device read failed, if it did</param>
    /// <param name="query">What the device read found</param>
    /// <param name="selection">The selection of the output</param>
    /// <param name="capabilities">The formats the player advertises</param>
    private static void Preflight(
        AppConfig config, EndpointPorts ports, OutputWorker worker, EndpointError? failure, DeviceQuery? query,
        out Selection selection, out Capabilities capabilities)
    {
        long deadline;

        if (QualifySelection(config, ports, failure, query, out selection) is { } refused)
            throw new PlayerException(refused);
        // -D keeps the DSD representation it requests: an output that takes it at no rate announces no DSD, and the
        // player keeps running
        if (config.Dop && !config.DeclaresDsd)
        {
            Log.Write(LogComponent.Middleware, LogLevel.Info, $"-D with software volume: DSD is not announced, the server sends PCM");
        }
        else if (config.Dop && !selection.HasBitstream)
        {
            Log.Write(LogComponent.Middleware, LogLevel.Warn,
                $"-D: the output takes no DSD at the rates [{string.Join(", ", selection.PcmRates)}]; DSD is not announced");
        }
        if (Capabilities(config, selection, out capabilities) is { } invalid)
            throw new PlayerException(invalid);
        deadline = After(OutputTimeout);
        if (!ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Shutdown)))
            throw new PlayerException("output preflight shutdown command full");
        while (true)
        {
            if (ports.Poll() is { } endpointEvent)
            {
                if (endpointEvent.Kind == EndpointEventKind.Stopped)
                    return;
                continue;
            }
            if (worker.Finished || Passed(deadline))
                throw new PlayerException("output preflight did not stop");
            Wakeup.Wait(IoWait);
        }
    }

    /// <summary>
    /// Logs what the read of the device found, or why it failed
    /// </summary>
    /// <param name="device">The device as its read found it</param>
    private static void LogDevice(DeviceInfo device)
    {
        if (device.Capabilities is { } read)
        {
            string pcm = string.Join(", ", read.Pcm.AsSpan().ToArray()
                .Select(support => $"({support.Sample}, [{string.Join(", ", support.RatesHz.AsSpan().ToArray())}])"));
            string native = string.Join(", ", read.NativeDsd.AsSpan().ToArray()
                .Select(support => $"({support.Word}, [{string.Join(", ", support.BitRatesHz.AsSpan().ToArray())}])"));
            string dop = string.Join(", ", read.Dop.AsSpan().ToArray()
                .Select(support => $"({support.Carrier}, [{string.Join(", ", support.BitRatesHz.AsSpan().ToArray())}])"));

            Log.Write(LogComponent.Middleware, LogLevel.Info,
                $"device {device.Id} ({device.Name ?? "unnamed"}): PCM [{pcm}]; native DSD [{native}]; DoP [{dop}]");
        }
        else if (device.QueryError is { } error)
        {
            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"device {device.Id} could not be read: {error}");
        }
    }

    /// <summary>
    /// Serves the sessions of the server at <paramref name="address"/>, reconnecting after each that ends with the
    /// backoff, until a termination signal. A refusal of the server ends the player, except
    /// <see cref="RejectCode.DuplicatePlayerId"/>: another client holds a session with the same player id, so the
    /// player retries with the backoff
    /// </summary>
    /// <param name="address">The URL of the control lane</param>
    private void Serve(Uri address)
    {
        this._backoff = s_reconnectFirst;
        while (true)
        {
            try
            {
                this.RunSession(address);
            }
            catch (ClientException ended)
            {
                long retry;

                if (ended.Kind == ClientErrorKind.Shutdown)
                {
                    Log.Write(LogComponent.Middleware, LogLevel.Info, $"middleware client stopped: shutdown");
                    return;
                }
                if (ended.Kind == ClientErrorKind.Rejected && ended.Rejection != RejectCode.DuplicatePlayerId)
                {
                    Log.Write(LogComponent.Middleware, LogLevel.Error, $"middleware client stopped: {ended.Message}");
                    throw new PlayerException(ended.Message) { Rejection = ended.Rejection, SessionRefused = ended.SessionRefused };
                }
                this.Config.EmbedderRemote?.Reset(false);
                Log.Write(LogComponent.Middleware, LogLevel.Warn,
                    $"middleware session ended: {ended.Message}; reconnecting in {(long)this._backoff.TotalMilliseconds} ms");
                retry = After(this._backoff);
                while (!Passed(retry) && !Shutdown.Stopping)
                {
                    if (TakeReconnect())
                    {
                        this._backoff = TimeSpan.Zero;
                        break;
                    }
                    Wakeup.Wait(Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), retry));
                }
                if (Shutdown.Stopping)
                {
                    Log.Write(LogComponent.Middleware, LogLevel.Info, $"middleware client stopped: shutdown");
                    return;
                }
                this._backoff = this._backoff == TimeSpan.Zero
                    ? s_reconnectFirst
                    : this._backoff * 2 < s_reconnectMax ? this._backoff * 2 : s_reconnectMax;
            }
        }
    }

    /// <summary>
    /// One session: the handshake on both lanes, then the epochs the server prepares, until the session ends with a
    /// <see cref="ClientException"/>
    /// </summary>
    /// <param name="address">The URL of the control lane</param>
    private void RunSession(Uri address)
    {
        // The credit window of an epoch, the pool or the Opus queue with one block more, bounded by the output budget
        ulong window = Math.Max(this.Config.OutputBytes, OpusStream.QUEUE_BYTES) + RawStream.BlockBytes;
        Connection? control = null;
        Connection? audio = null;
        ControlMessage.Welcome welcome;
        SessionId session;
        ControlMessage.Prepare? next = null;

        Log.Write(LogComponent.Middleware, LogLevel.Debug, $"connecting to {address}");
        try
        {
            ControlMessage attached;

            control = Connection.Connect(address, "control", window, this.Config.Cookie, this.Config.CertificateCheck);
            control.Send(this.Hello(null));
            welcome = Welcomed(WaitControl(control, HandshakeTimeout));
            session = welcome.Session;
            audio = Connection.Connect(new Uri(address, PlayerPaths.Audio), "audio", window, this.Config.Cookie, this.Config.CertificateCheck);
            audio.Send(new ControlMessage.AttachAudio { Session = session, AudioToken = welcome.AudioToken });
            attached = WaitControl(audio, HandshakeTimeout);
            if (attached is not ControlMessage.AudioAttached confirmed || confirmed.Session != session)
                throw ClientException.Network($"expected AudioAttached, received {attached}");
            WaitSessionReady(control, session);
        }
        catch
        {
            audio?.Dispose();
            control?.Dispose();
            throw;
        }
        using Link link = new Link(this, address, window, welcome, control, audio);

        this._backoff = s_reconnectFirst;
        // A reconnection asked for before the session was ready is served by this one
        TakeReconnect();
        Log.Write(LogComponent.Middleware, LogLevel.Info, $"session {session} ready on {address}");
        this.Declared.VolumeReported = false;
        // The server of a new session holds none of the levels the application reported: the latest goes again
        if (this.Config.FollowsMusicServer)
            this.Config.EmbedderVolume?.Connected();
        this.Config.EmbedderRemote?.Reset(true);
        link.Send(new ControlMessage.ClockStatus { Session = session, PlayerJiffies = this.Clock.Now().WireJiffies().Value });
        while (true)
        {
            ControlMessage.Prepare prepare = next ?? link.NextPrepare(null);

            next = null;
            try
            {
                next = new OutputRun(this, link).Run(prepare);
            }
            catch (ClientException failed)
            {
                // The output did not set up for the epoch it was prepared for
                link.CloseEpochFailed(prepare.Epoch, failed);
            }
        }
    }

    /// <summary>
    /// The <c>Hello</c> that introduces the player, resuming a session with <paramref name="resume"/>
    /// </summary>
    /// <param name="resume">What the player holds of the session it resumes, null for a new session</param>
    /// <returns>The <c>Hello</c></returns>
    public ControlMessage.Hello Hello(SessionResume? resume)
    {
        string playerId = this.Config.PlayerId!;

        return new ControlMessage.Hello
        {
            PlayerId = playerId,
            Name = string.IsNullOrEmpty(this.Config.Name) ? playerId : this.Config.Name,
            Info = this.Declared.Info,
            Capabilities = this.Declared.Capabilities,
            PlayerJiffies = this.Clock.Now().WireJiffies().Value,
            ProtocolVersion = ProtocolVersion.Current,
            Resume = resume,
        };
    }

    /// <summary>
    /// The <c>Welcome</c> the server answered <c>Hello</c> with, which must speak the protocol version of the player
    /// </summary>
    /// <param name="greeting">The answer of the server</param>
    /// <returns>The <c>Welcome</c></returns>
    public static ControlMessage.Welcome Welcomed(ControlMessage greeting)
    {
        if (greeting is ControlMessage.Welcome accepted)
        {
            if (accepted.ProtocolVersion != ProtocolVersion.Current)
            {
                throw new ClientException(ClientErrorKind.Rejected,
                    $"middleware protocol version {accepted.ProtocolVersion}, player protocol version {ProtocolVersion.Current}: " +
                    $"update the {(accepted.ProtocolVersion > ProtocolVersion.Current ? "player" : "server")}");
            }
            return accepted;
        }
        if (greeting is ControlMessage.Reject rejected)
            throw new ClientException(ClientErrorKind.Rejected, $"middleware rejected player ({rejected.Code}): {rejected.Message}") { Rejection = rejected.Code };
        throw ClientException.Network($"expected Welcome, received {greeting}");
    }

    /// <summary>
    /// Asks the client to give its lanes up and resume the session on new ones at once, as after a change of network;
    /// without a session, to connect at once
    /// </summary>
    public static void Reconnect()
    {
        Interlocked.Exchange(ref s_reconnect, 1);
        Wakeup.Set();
    }

    /// <summary>
    /// Takes the reconnection the application asked for
    /// </summary>
    /// <returns>Whether one was asked for</returns>
    public static bool TakeReconnect()
    {
        return Interlocked.Exchange(ref s_reconnect, 0) == 1;
    }

    /// <summary>
    /// Waits for the <c>SessionReady</c> of <paramref name="session"/>, answering the heartbeats meanwhile
    /// </summary>
    /// <param name="control">The control lane</param>
    /// <param name="session">The session</param>
    private static void WaitSessionReady(Connection control, SessionId session)
    {
        long readyDeadline = After(HandshakeTimeout);

        while (true)
        {
            TimeSpan remaining = TimeSpan.FromSeconds((double)(readyDeadline - Stopwatch.GetTimestamp()) / Stopwatch.Frequency);
            ControlMessage message;

            if (remaining <= TimeSpan.Zero)
                throw ClientException.Network("SessionReady timeout");
            message = WaitControl(control, remaining);
            if (message is ControlMessage.SessionReady ready && ready.Session == session)
                return;
            if (message is ControlMessage.Heartbeat heartbeat && heartbeat.Session == session)
            {
                control.Send(new ControlMessage.Heartbeat { Session = session, Nonce = heartbeat.Nonce });
                continue;
            }
            throw ClientException.Network($"expected SessionReady, received {message}");
        }
    }

    /// <summary>
    /// Adds the PCM formats of <paramref name="selection"/>: at each rate, stereo PCM at the depth the device takes.
    /// SoX in the server writes that depth, and the player fills the container of the device with it
    /// </summary>
    /// <param name="selection">The selection of the output</param>
    /// <param name="formats">The formats advertised</param>
    /// <returns>The error, null when the formats are valid</returns>
    private static string? AddPcmFormats(Selection selection, List<AudioFormat> formats)
    {
        EndpointEpoch endpoint = new EndpointEpoch(0);

        foreach (uint rate in selection.PcmRates)
        {
            ushort validBits;
            ushort slotBits;
            AudioFormat.Pcm format;

            if (selection.PcmSample(rate) is not { } sample)
                continue;
            switch (Info.Sample(sample))
            {
                case DeviceSample.S16Le:
                case DeviceSample.S16Be:
                    validBits = 16;
                    slotBits = 16;
                    break;
                case DeviceSample.S24PackedLe:
                case DeviceSample.S24PackedBe:
                    validBits = 24;
                    slotBits = 24;
                    break;
                case DeviceSample.S24In32Le:
                case DeviceSample.F32Le:
                    validBits = 24;
                    slotBits = 32;
                    break;
                default:
                    validBits = 32;
                    slotBits = 32;
                    break;
            }
            format = new AudioFormat.Pcm
            {
                SampleType = PcmSampleType.SignedInteger,
                ValidBits = validBits,
                SlotBits = slotBits,
                Endianness = Endianness.Little,
                SampleRateHz = rate,
                Channels = RawStream.StreamChannels,
            };
            if (RawStream.CanonicalFormat(format, out CanonicalAudioFormat canonical) is { } formatError)
                return formatError.ToString();
            if (selection.BindingFor(canonical, endpoint) is { IsBitstream: false })
                formats.Add(format);
        }
        return null;
    }

    /// <summary>
    /// Adds stereo Opus at 48 kHz when <paramref name="selection"/> plays PCM at 48 kHz, which the player decodes Opus to
    /// </summary>
    /// <param name="selection">The selection of the output</param>
    /// <param name="formats">The formats advertised</param>
    /// <returns>The error, null when the formats are valid</returns>
    private static string? AddOpusFormat(Selection selection, List<AudioFormat> formats)
    {
        AudioFormat.Opus format = new AudioFormat.Opus { SampleRateHz = 48_000, Channels = RawStream.StreamChannels };

        if (OpusStream.CanonicalFormat(format, out CanonicalAudioFormat canonical) is { } formatError)
            return formatError.ToString();
        if (selection.BindingFor(canonical, new EndpointEpoch(0)) is { IsBitstream: false })
            formats.Add(format);
        return null;
    }

    /// <summary>
    /// Adds the DSD formats of <paramref name="selection"/>: raw stereo DSD in both bit orders, at the rates the
    /// bitstream mode of the output binds
    /// </summary>
    /// <param name="config">The configuration of the player</param>
    /// <param name="selection">The selection of the output</param>
    /// <param name="formats">The formats advertised</param>
    /// <returns>The error, null when the formats are valid</returns>
    private static string? AddDsdFormats(AppConfig config, Selection selection, List<AudioFormat> formats)
    {
        EndpointEpoch endpoint = new EndpointEpoch(0);
        BitstreamMode mode;

        switch (config.Output)
        {
            case OutputTarget.Stdout:
                mode = config.Stdout.DsdMode;
                break;
            case OutputTarget.Alsa:
                mode = config.Alsa.Bitstream.Mode;
                break;
            case OutputTarget.Wasapi:
                mode = config.Wasapi.Dop.Mode;
                break;
            case OutputTarget.Asio:
                mode = config.Asio.DsdMode;
                break;
            case OutputTarget.Android:
                mode = config.Android.Bitstream.Mode;
                break;
            default:
                mode = BitstreamMode.Dop;
                break;
        }
        foreach (uint bitRate in selection.BitstreamRates(mode))
        {
            foreach (DsdBitOrder order in (ReadOnlySpan<DsdBitOrder>)[DsdBitOrder.MsbFirst, DsdBitOrder.LsbFirst])
            {
                AudioFormat.Dsd format = new AudioFormat.Dsd
                {
                    Packing = DsdPacking.Raw,
                    Layout = DsdLayout.Interleaved,
                    BitRateHz = bitRate,
                    Channels = RawStream.StreamChannels,
                    BitOrder = order,
                };

                if (RawStream.CanonicalFormat(format, out CanonicalAudioFormat canonical) is { } formatError)
                    return formatError.ToString();
                if (selection.BindingFor(canonical, endpoint)?.AsBitstream is { } binding
                    && binding.Mode == mode && binding.Bitrate.Value == bitRate)
                    formats.Add(format);
            }
        }
        return null;
    }

    /// <summary>
    /// The next control message of the handshake
    /// </summary>
    /// <param name="connection">The lane the message arrives on</param>
    /// <param name="timeout">How long the message may take</param>
    /// <returns>The message</returns>
    private static ControlMessage WaitControl(Connection connection, TimeSpan timeout)
    {
        long deadline = After(timeout);

        while (true)
        {
            if (Shutdown.Stopping)
                throw ClientException.Shutdown();
            if (connection.Next(true) is { } frame)
            {
                if (frame.Kind != FrameKind.Control)
                    throw ClientException.Network("audio before handshake");
                return frame.Control!;
            }
            if (Passed(deadline))
                throw ClientException.Network("handshake timeout");
        }
    }

    /// <summary>
    /// A duration of <paramref name="seconds"/>, unknown when out of range
    /// </summary>
    /// <param name="seconds">The duration in seconds</param>
    /// <returns>The duration, null when unknown</returns>
    private static TimeSpan? KnownDuration(double seconds)
    {
        if (double.IsFinite(seconds) && seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds)
            return TimeSpan.FromSeconds(seconds);
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The configuration of the player
    /// </summary>
    public AppConfig Config { get; }

    /// <summary>
    /// The clock of the player
    /// </summary>
    public IClockPort Clock { get; }

    /// <summary>
    /// The log lines on their way to the server
    /// </summary>
    public Journal Journal { get; }

    /// <summary>
    /// What the player last declared
    /// </summary>
    public Declared Declared { get; }

    /// <summary>
    /// The volume starts at the minimum: nothing plays until the server sends one
    /// </summary>
    public Gains Gains { get; } = new Gains();

    /// <summary>
    /// The player follows the level of the ALSA <c>-V</c> control: hardware volume on ALSA
    /// </summary>
    private bool FollowsDevice
    {
        get { return this.Config.Output == OutputTarget.Alsa && this.Config.Volume == VolumeMode.Hardware; }
    }

    #endregion

    #region Nested types

    /// <summary>
    /// The range of a hardware control, in hundredths of a dB
    /// </summary>
    /// <param name="MinimumCentiDb">The bottom of the range</param>
    /// <param name="MaximumCentiDb">The top of the range</param>
    private readonly record struct DeviceRange(int MinimumCentiDb, int MaximumCentiDb);

    #endregion
}

/// <summary>
/// The output owner's thread, running the function <see cref="Endpoints.Create"/> returned
/// </summary>
internal sealed class OutputWorker
{
    #region Fields

    /// <summary>The thread of the owner</summary>
    private readonly Thread _thread;

    /// <summary>The function the owner runs</summary>
    private readonly Func<EndpointError?> _run;

    #endregion

    #region Constructor

    /// <summary>
    /// A worker for <paramref name="run"/>, not started
    /// </summary>
    /// <param name="run">The function the owner runs</param>
    private OutputWorker(Func<EndpointError?> run)
    {
        this._run = run;
        this._thread = new Thread(this.Body) { Name = "output" };
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Starts <paramref name="run"/> on a thread of its own
    /// </summary>
    /// <param name="run">The function the owner runs</param>
    /// <returns>The started worker</returns>
    public static OutputWorker Start(Func<EndpointError?> run)
    {
        OutputWorker worker = new OutputWorker(run);

        worker._thread.Start();
        return worker;
    }

    /// <summary>
    /// Waits for the owner's thread to end
    /// </summary>
    public void Join()
    {
        this._thread.Join();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Runs the owner, recording how it ended
    /// </summary>
    private void Body()
    {
        try
        {
            this.Error = this._run();
        }
        catch (Exception error)
        {
            this.Crashed = true;
            Log.Write(LogComponent.Output, LogLevel.Warn, $"output worker panicked: {error}");
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// Whether the owner's thread has ended
    /// </summary>
    public bool Finished
    {
        get { return !this._thread.IsAlive; }
    }

    /// <summary>
    /// How the owner ended, after <see cref="Join"/>
    /// </summary>
    public EndpointError? Error { get; private set; }

    /// <summary>
    /// Whether the owner ended on an exception, after <see cref="Join"/>
    /// </summary>
    public bool Crashed { get; private set; }

    #endregion
}
