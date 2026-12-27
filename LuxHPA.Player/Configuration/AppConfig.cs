// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Protocol;
using System.Text;
using ConfigError = LuxHPA.Protocol.Messages.ConfigError;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// Everything the command line sets with the output the LuxDSP server gives, and what an embedding application sets
/// for an <see cref="App.EmbeddedPlayer"/>, which validates it at the start. The backend settings hold the options
/// of each output; the volume and access modes are shared by all of them.
/// </summary>
public sealed partial class AppConfig
{
    #region Constants

    /// <summary>
    /// Block size in frames. An output pool slot holds <c>8 * Block</c> bytes, and the render batch sizes are
    /// multiples of it.
    /// </summary>
    internal const int Block = 2048;

    /// <summary>
    /// Bytes of an output pool slot
    /// </summary>
    private const ulong SLOT_BYTES = 8 * Block;

    /// <summary>
    /// The largest output budget: whole slots, whose twice the payload plus 16 fits the 32-bit buffer field of the status
    /// </summary>
    internal const ulong MaxOutputBytes = (uint.MaxValue - 16) / (2 * SLOT_BYTES) * SLOT_BYTES;

    #endregion

    #region Public methods

    /// <summary>
    /// Sets <see cref="Middleware"/> to a LuxDSP server known by the root of its interface: the player connects to its
    /// host and its port, over TLS when the address is https
    /// </summary>
    /// <param name="server">The root of the interface</param>
    public void ConnectTo(Uri server) =>
        this.Middleware = $"{(server.Scheme == Uri.UriSchemeHttps ? "wss" : "ws")}://{server.Authority}{PlayerPaths.Control}";

    #endregion

    #region Internal methods

    /// <summary>
    /// The latest neutral volume the embedding application reported, with what it stands for as a device, once,
    /// while the player follows the music server
    /// </summary>
    /// <returns>The neutral volume to send to the server with what the device holds, or null when there is none to
    /// send</returns>
    internal VolumeReport? ReportedVolume() => this.FollowsMusicServer ? this.EmbedderVolume?.TakeReport() : null;

    /// <summary>
    /// Whether <paramref name="id"/> is a player id: 1 to 128 ASCII letters, digits, <c>.</c>, <c>_</c> or <c>-</c>
    /// </summary>
    /// <param name="id">The id</param>
    /// <returns>Whether it is valid</returns>
    internal static bool IsPlayerId(string id) =>
        id.Length > 0 && id.Length <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '.' || c == '_' || c == '-');

    /// <summary>
    /// Checks the configuration against the platform and the combinations the settings allow, including the
    /// settings of the selected output and the output buffer
    /// </summary>
    /// <returns>Null when the configuration is valid, otherwise why it is not</returns>
    internal (ConfigError Code, string Message)? Check()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsFreeBSD() && this.PidFile is not null)
            return (ConfigError.InvalidValue, "-P requires Linux or FreeBSD");
        switch (this.Output)
        {
            case OutputTarget.Asio when this.Volume == VolumeMode.Hardware && this.Asio.VolumeEndpoint is null:
                return (ConfigError.InvalidValue,
                    "ASIO has no volume of its own: hardware volume requires the WASAPI render endpoint of the same DAC");
            case OutputTarget.Alsa:
                if ((this.Alsa.BufferMs == 0 && this.Alsa.BufferFrames == 0) || (this.Alsa.PeriodCount == 0 && this.Alsa.PeriodFrames == 0))
                    return (ConfigError.InvalidValue, "ALSA buffer and period must be greater than zero");
                if (this.Volume == VolumeMode.Hardware && this.Alsa.Mixer is null)
                    return (ConfigError.InvalidValue, "ALSA hardware volume requires a mixer control");
                break;
            case OutputTarget.Oss:
                if (this.Oss.BufferMs == 0 || this.Oss.BufferMs > 1000)
                    return (ConfigError.InvalidValue, "OSS buffer must be 1..1000 ms");
                break;
            case OutputTarget.Android:
            {
                if (this.Android.Driver is not { } driver || driver < Backend.AndroidUsb || driver > Backend.AndroidOpenSl
                    || string.IsNullOrEmpty(this.Android.OutputId))
                    return (ConfigError.InvalidValue, "the Android output needs the driver and the output it plays on");
                string? provider = this.Android.Name;
                if (string.IsNullOrWhiteSpace(provider) || Encoding.UTF8.GetByteCount(provider) > ProtocolLimits.MaxInfoText
                    || provider.Any(char.IsControl))
                    return (ConfigError.InvalidValue,
                        $"the Android output name must have 1..{ProtocolLimits.MaxInfoText} bytes and no control characters");
                break;
            }
        }
        if (this.Output == OutputTarget.Stdout && this.Volume == VolumeMode.Hardware)
            return (ConfigError.InvalidValue, "stdout supports software and fixed volume, not hardware");
        if (this.PlayerId is not null && !IsPlayerId(this.PlayerId))
            return (ConfigError.InvalidValue, "player ID must be 1..128 ASCII characters from [A-Za-z0-9._-]");
        if (this.Name is not null && this.Name.Any(char.IsControl))
            return (ConfigError.InvalidValue, "name must contain no control characters");

        ulong slots = this.OutputBytes / SLOT_BYTES;
        if (slots < 1)
            return (ConfigError.InvalidValue, "output budget must hold one block of 16 KiB");
        if (slots * SLOT_BYTES > MaxOutputBytes)
            return (ConfigError.InvalidValue, "output budget exceeds wire capacity");
        return null;
    }

    /// <summary>
    /// Checks the configuration as <see cref="Check"/> does
    /// </summary>
    /// <exception cref="PlayerException">The configuration is not valid</exception>
    internal void Validate()
    {
        if (this.Check() is { } invalid)
            throw new PlayerException(invalid.Message);
    }

    #endregion

    #region Properties

    /// <summary>
    /// The native backend of the platform
    /// </summary>
    internal static OutputTarget DefaultOutput =>
        OperatingSystem.IsLinux() ? OutputTarget.Alsa
        : OperatingSystem.IsFreeBSD() ? OutputTarget.Oss
        : OperatingSystem.IsWindows() ? OutputTarget.Wasapi
        : OutputTarget.CoreAudio;

    /// <summary>
    /// <c>-P</c>: file that holds the process ID, removed at exit
    /// </summary>
    public string? PidFile { get; internal set; }

    /// <summary>
    /// <c>-f</c>: file that takes the log
    /// </summary>
    public string? LogFile { get; internal set; }

    /// <summary>
    /// Log levels per component, from <c>-d</c>
    /// </summary>
    public LogFilters Logs { get; private init; } = new LogFilters();

    /// <summary>
    /// Volume mode
    /// </summary>
    public VolumeMode Volume { get; set; }

    /// <summary>
    /// Device access
    /// </summary>
    public Access Access { get; set; } = Access.Shared;

    /// <summary>
    /// Pause after a sample-rate change, in ms
    /// </summary>
    public uint RateDelayMs { get; set; }

    /// <summary>
    /// Pause after a switch between PCM and DSD, in ms
    /// </summary>
    public uint DsdDelayMs { get; set; }

    /// <summary>
    /// The backend of the output
    /// </summary>
    public OutputTarget Output { get; set; } = DefaultOutput;

    /// <summary>
    /// The <c>-L</c> name, list number or ID, until it is resolved into the device of the backend. Null
    /// selects the default device or stdout.
    /// </summary>
    public string? OutputDevice { get; internal set; }

    /// <summary>
    /// The Core Audio device UID; null for the default device
    /// </summary>
    public string? CoreAudioDevice { get; internal set; }

    /// <summary>
    /// <c>--stdout</c>: the output of the server can only be stdout, so that a test never plays on a device
    /// </summary>
    public bool StdoutOnly { get; internal set; }

    /// <summary>
    /// The arguments the command line ignored: unknown options and words that are not the value of an option
    /// </summary>
    public IReadOnlyList<string> Ignored { get; internal set; } = [];

    /// <summary>
    /// Settings of the stdout output
    /// </summary>
    public StdoutSettings Stdout { get; } = new StdoutSettings();

    /// <summary>
    /// Settings of the ALSA output
    /// </summary>
    public AlsaSettings Alsa { get; } = new AlsaSettings();

    /// <summary>
    /// Settings of the OSS output
    /// </summary>
    public OssSettings Oss { get; } = new OssSettings();

    /// <summary>
    /// Settings of the WASAPI output
    /// </summary>
    public WasapiSettings Wasapi { get; } = new WasapiSettings();

    /// <summary>
    /// Settings of the ASIO output
    /// </summary>
    public AsioSettings Asio { get; } = new AsioSettings();

    /// <summary>
    /// Settings of the output of the Android drivers
    /// </summary>
    public AndroidSettings Android { get; } = new AndroidSettings();

    /// <summary>
    /// The rates the player declares, in descending order; null reads them from the device
    /// </summary>
    public IReadOnlyList<uint>? Rates { get; internal set; }

    /// <summary>
    /// The output carries DSD
    /// </summary>
    public bool Dop { get; set; }

    /// <summary>
    /// Whether the player declares DSD to the LuxDSP server: with <see cref="Dop"/> and a volume that is not software, since
    /// the player cannot attenuate DSD. Hardware and fixed volume leave the level to the device, or to what
    /// follows it, and DSD plays at full scale.
    /// </summary>
    public bool DeclaresDsd => this.Dop && this.Volume != VolumeMode.Software;

    /// <summary>
    /// Whether the player decodes Opus, which it then declares to the LuxDSP server when its output plays PCM at
    /// 48 kHz: an embedding application gives <see cref="OpusDecoders"/>, the command line does not
    /// </summary>
    public bool DecodesOpus => this.OpusDecoders is not null;

    /// <summary>
    /// Creates the Opus decoder of an output, at the start of a stream, or throws <see cref="OpusDecodeException"/>;
    /// null when the player does not decode Opus
    /// </summary>
    public Func<IOpusDecoder>? OpusDecoders { get; set; }

    /// <summary>
    /// The output buffer size, in bytes; <see cref="OutputDefaults.OutputBufferKib"/> KiB by default
    /// </summary>
    public ulong OutputBytes { get; set; } = OutputDefaults.OutputBufferKib * 1024UL;

    /// <summary>
    /// The idle time before the output closes, in seconds; zero keeps it open
    /// </summary>
    public ulong IdleSeconds { get; set; }

    /// <summary>
    /// The name of a player that configures itself, given by the embedding application
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// <c>-w</c>: address of the LuxDSP server, as <c>host[:port]</c> or a <c>ws://</c> or <c>wss://</c> URL
    /// </summary>
    public string? Middleware { get; set; }

    /// <summary>
    /// Gives the <c>Cookie</c> header of an embedding application for the WebSocket upgrade of each lane, at every
    /// connection attempt; null or empty sends none. The command line sets no hook
    /// </summary>
    public Func<CancellationToken, ValueTask<string?>>? Cookie { get; set; }

    /// <summary>
    /// Checks the certificate of a <c>wss://</c> server for an embedding application, in place of the checks of the
    /// system; null keeps those. The command line sets no hook
    /// </summary>
    public System.Net.Security.RemoteCertificateValidationCallback? CertificateCheck { get; set; }

    /// <summary>
    /// Stable player ID: the one of the state directory for the command line, the one of the embedding application
    /// otherwise
    /// </summary>
    public string? PlayerId { get; set; }

    /// <summary>
    /// The volume of an embedding application, which owns it
    /// </summary>
    public EmbedderVolume? EmbedderVolume { get; set; }

    /// <summary>
    /// Receives every level a hardware control of the output took on its own, such as with the keys of a USB
    /// DAC, from every backend that reports one, on the service thread of the output library, which it must not
    /// block. The application that owns the volume follows it and reports the level it keeps, as a neutral volume,
    /// in <see cref="EmbedderVolume.Report"/>.
    /// </summary>
    public Action<FollowedVolume>? DeviceVolumeChanged { get; set; }

    /// <summary>
    /// Receives every log level the LuxDSP server sets, once the player applies it, on the control thread, which
    /// it must not block
    /// </summary>
    public Action<LogLevel>? LogLevelChanged { get; set; }

    /// <summary>
    /// The player aligns its volume to the volume of the music server, which holds it at unity when the music server
    /// sets a fixed output level; only an embedding application clears it
    /// </summary>
    public bool FollowsMusicServer { get; set; } = true;

    /// <summary>
    /// The remote of an embedding application, whose buttons reach LMS
    /// </summary>
    public EmbedderRemote? EmbedderRemote { get; set; }

    /// <summary>
    /// The release of the output by an embedding application
    /// </summary>
    public OutputRelease? OutputRelease { get; set; }

    #endregion
}
