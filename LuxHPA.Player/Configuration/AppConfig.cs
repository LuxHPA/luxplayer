// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Protocol;
using System.Text;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// Everything the command line sets, and what an embedding application sets for an
/// <see cref="App.EmbeddedPlayer"/>, which validates it at the start. The backend settings hold the options
/// of each output; the volume and access modes are shared by all of them.
/// </summary>
public sealed class AppConfig
{
    #region Constants

    /// <summary>
    /// Block size in frames. An output pool slot holds <c>8 * Block</c> bytes, and the render batch sizes are
    /// multiples of it.
    /// </summary>
    internal const int Block = 2048;

    /// <summary>
    /// Default output buffer size of <c>-b</c>, in KB
    /// </summary>
    internal const ulong DEFAULT_OUTPUT_KB = 4096;

    /// <summary>
    /// Bytes of an output pool slot
    /// </summary>
    private const ulong SLOT_BYTES = 8 * Block;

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
    /// Checks the configuration against the platform and the combinations the options allow, including the
    /// settings of the selected output and the output buffer
    /// </summary>
    /// <exception cref="PlayerException">The configuration is not valid</exception>
    internal void Validate()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsFreeBSD() && this.PidFile is not null)
            throw new PlayerException("-P requires Linux or FreeBSD");
        switch (this.Output)
        {
            case OutputTarget.Asio when this.Volume == VolumeMode.Hardware && this.Asio.VolumeEndpoint is null:
                throw new PlayerException(
                    "ASIO has no volume of its own: hardware volume requires -V <endpoint>, the WASAPI render " +
                    "endpoint of the same DAC (-L lists the usable ones)");
            case OutputTarget.Alsa:
                if ((this.Alsa.BufferMs == 0 && this.Alsa.BufferFrames == 0) || (this.Alsa.PeriodCount == 0 && this.Alsa.PeriodFrames == 0))
                    throw new PlayerException("-a ALSA buffer and period must be greater than zero");
                if (this.Volume == VolumeMode.Hardware && this.Alsa.Mixer is null)
                    throw new PlayerException("ALSA hardware volume requires -V <control>[,<index>]");
                break;
            case OutputTarget.Oss:
                // The buffer is checked once -o is resolved into the device, when the configuration is checked again
                if (this.OutputDevice is null && (this.Oss.BufferMs == 0 || this.Oss.BufferMs > 1000))
                    throw new PlayerException("-a OSS buffer must be 1..1000 ms");
                break;
            case OutputTarget.Android:
            {
                if (this.Android.Driver is not { } driver || driver < Backend.AndroidUsb || driver > Backend.AndroidOpenSl
                    || string.IsNullOrEmpty(this.Android.OutputId))
                    throw new PlayerException("the Android output needs the driver and the output it plays on");
                string? provider = this.Android.Name;
                if (string.IsNullOrWhiteSpace(provider) || Encoding.UTF8.GetByteCount(provider) > ProtocolLimits.MaxInfoText
                    || provider.Any(char.IsControl))
                    throw new PlayerException(
                        $"the Android output name must have 1..{ProtocolLimits.MaxInfoText} bytes and no control characters");
                break;
            }
        }
        if (this.Output == OutputTarget.Stdout && this.Volume == VolumeMode.Hardware)
            throw new PlayerException("stdout supports software and fixed volume, not -g hardware");
        if (this.Middleware is null != this.PlayerId is null)
            throw new PlayerException("-w and -I are required: the player plays from the LuxDSP server");
        if (this.PlayerId is not null
            && (this.PlayerId.Length == 0 || this.PlayerId.Length > 128
                || !this.PlayerId.All(c => char.IsAsciiLetterOrDigit(c) || c == '.' || c == '_' || c == '-')))
            throw new PlayerException("player ID must be 1..128 ASCII characters from [A-Za-z0-9._-]");
        if (this.Name is not null && this.Name.Any(char.IsControl))
            throw new PlayerException("name must contain no control characters");

        // One slot at least, and twice the payload plus 16 must fit the 32-bit buffer field of the status
        ulong slots = this.OutputBytes / SLOT_BYTES;
        if (slots < 1)
            throw new PlayerException("output budget must hold one block of 16 KiB");
        if ((UInt128)slots * SLOT_BYTES * 2 + 16 > uint.MaxValue)
            throw new PlayerException("output budget exceeds wire capacity");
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
    public LogFilters Logs { get; } = new LogFilters();

    /// <summary>
    /// Volume mode, from <c>-g</c> and <c>-V</c>
    /// </summary>
    public VolumeMode Volume { get; set; }

    /// <summary>
    /// Device access, from the exclusive field of <c>-a</c>
    /// </summary>
    public Access Access { get; set; } = Access.Shared;

    /// <summary>
    /// Pause after a sample-rate change, in ms (<c>-r :&lt;delay&gt;</c>)
    /// </summary>
    public uint RateDelayMs { get; set; }

    /// <summary>
    /// Pause after a switch between PCM and DSD, in ms (<c>-D &lt;delay&gt;</c>)
    /// </summary>
    public uint DsdDelayMs { get; set; }

    /// <summary>
    /// Backend selected by <c>-o</c>
    /// </summary>
    public OutputTarget Output { get; set; } = DefaultOutput;

    /// <summary>
    /// The <c>-o</c> name, list number or ID, until it is resolved into the device of the backend. Null
    /// selects the default device or stdout.
    /// </summary>
    public string? OutputDevice { get; internal set; }

    /// <summary>
    /// The Core Audio device UID once <c>-o</c> is resolved; null for the default device
    /// </summary>
    public string? CoreAudioDevice { get; internal set; }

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
    /// The <c>-r</c> rates in descending order; null reads them from the device
    /// </summary>
    public IReadOnlyList<uint>? Rates { get; internal set; }

    /// <summary>
    /// <c>-D</c> was given: the output carries DSD
    /// </summary>
    public bool Dop { get; set; }

    /// <summary>
    /// Whether the player declares DSD to the LuxDSP server: with <c>-D</c> and a volume that is not software, since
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
    /// The output buffer size of <c>-b</c>, in bytes; <see cref="DEFAULT_OUTPUT_KB"/> KB by default
    /// </summary>
    public ulong OutputBytes { get; set; } = DEFAULT_OUTPUT_KB * 1024;

    /// <summary>
    /// The <c>-C</c> idle time before the output closes, in seconds; zero keeps it open
    /// </summary>
    public ulong IdleSeconds { get; set; }

    /// <summary>
    /// <c>-n</c>: player name, which the command line cuts to 64 bytes of UTF-8 at a character boundary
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
    /// <c>-I</c>: stable player ID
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
