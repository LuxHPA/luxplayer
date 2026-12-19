// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.App;
using LuxHPA.Player.Configuration;
using System.Globalization;
using System.Text;

namespace LuxHPA.Player.Cli;

/// <summary>
/// Command-line parsing. The device name or number given to <c>-o</c> is resolved later, against the device
/// list.
/// </summary>
public static class Options
{
    #region Static fields

    /// <summary>
    /// The options. <c>-D</c> takes an optional value.
    /// </summary>
    private static readonly OptionSpec[] s_options =
    [
        new OptionSpec("-o", "--output", true),
        new OptionSpec("-l", "--list-devices", false),
        new OptionSpec("-L", "--list-mixers", false),
        new OptionSpec("-a", "--output-params", true),
        new OptionSpec("-b", "--buffers", true),
        new OptionSpec("-C", "--idle-seconds", true),
        new OptionSpec("-d", "--log", true),
        new OptionSpec("-f", "--log-file", true),
        new OptionSpec("-n", "--name", true),
        new OptionSpec("-p", "--priority", true),
        new OptionSpec("-P", "--pid-file", true),
        new OptionSpec("-r", "--rates", true),
        new OptionSpec("-D", "--dsd", false),
        new OptionSpec("-V", "--mixer", true),
        new OptionSpec("-g", "--volume", true),
        new OptionSpec("-w", "--middleware", true),
        new OptionSpec("-I", "--player-id", true),
        new OptionSpec("-t", "--version", false),
        new OptionSpec("-?", "--help", false),
        new OptionSpec("-h", "--help", false),
    ];

    #endregion

    #region Public methods

    /// <summary>
    /// Parses the arguments, without the program name, and validates the resulting configuration
    /// </summary>
    /// <param name="args">The command-line arguments</param>
    /// <returns>The action the command line asks for</returns>
    /// <exception cref="PlayerException">The arguments are invalid</exception>
    public static CliAction Parse(IReadOnlyList<string> args)
    {
        CommandLine commandLine = new CommandLine();
        commandLine.Read(args);
        return commandLine.ToAction();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A field of <c>-a</c>
    /// </summary>
    /// <param name="fields">The <c>-a</c> fields</param>
    /// <param name="index">The position of the field</param>
    /// <returns>The field, or null when it is missing or empty</returns>
    private static string? Field(string[] fields, int index) =>
        index < fields.Length && !string.IsNullOrEmpty(fields[index]) ? fields[index] : null;

    /// <summary>
    /// A field of <c>-a</c> that takes 0 or 1
    /// </summary>
    /// <param name="fields">The <c>-a</c> fields</param>
    /// <param name="index">The position of the field</param>
    /// <param name="name">The name of the field in the error message</param>
    /// <returns>The flag, or null when the field is missing or empty</returns>
    /// <exception cref="PlayerException">The field is neither 0 nor 1</exception>
    private static bool? Flag(string[] fields, int index, string name) => Field(fields, index) switch
    {
        null => null,
        "0" => false,
        "1" => true,
        _ => throw new PlayerException($"-a {name} must be 0 or 1"),
    };

    /// <summary>
    /// The device access of the exclusive field of <c>-a</c>
    /// </summary>
    /// <param name="fields">The <c>-a</c> fields</param>
    /// <param name="index">The position of the exclusive field</param>
    /// <returns>Exclusive access when the field is 1, shared access otherwise</returns>
    private static Access Exclusive(string[] fields, int index) =>
        Flag(fields, index, "exclusive access") == true ? Access.Exclusive : Access.Shared;

    /// <summary>
    /// Refuses more <c>-a</c> fields than the output takes
    /// </summary>
    /// <param name="fields">The <c>-a</c> fields</param>
    /// <param name="count">The number of fields the output takes</param>
    /// <param name="syntax">The fields of the output, for the error message</param>
    /// <exception cref="PlayerException">There are more fields than <paramref name="count"/></exception>
    private static void AtMost(string[] fields, int count, string syntax)
    {
        if (fields.Length > count)
            throw new PlayerException($"-a takes {syntax} for this output");
    }

    /// <summary>
    /// Parses an unsigned decimal integer, digits only
    /// </summary>
    /// <param name="value">The text to parse</param>
    /// <returns>The number</returns>
    /// <exception cref="PlayerException">The text is not a decimal integer or does not fit 64 bits</exception>
    private static ulong ParseNumber(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.All(char.IsAsciiDigit))
            throw new PlayerException($"expected unsigned decimal integer: {value}");
        return ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong number)
            ? number
            : throw new PlayerException("integer overflow");
    }

    #endregion

    #region Nested types

    /// <summary>
    /// A command-line option
    /// </summary>
    /// <param name="Short">The short name</param>
    /// <param name="Long">The long name, which identifies the option</param>
    /// <param name="TakesValue">Whether a value follows the option</param>
    private readonly record struct OptionSpec(string Short, string Long, bool TakesValue);

    /// <summary>
    /// The options of one command line. Each option is applied as it is read; the values whose meaning depends on
    /// the output are kept and interpreted once the whole command line, and so <c>-o</c>, is known.
    /// </summary>
    private sealed class CommandLine
    {
        #region Fields

        /// <summary>
        /// The configuration the options build
        /// </summary>
        private readonly AppConfig _config = new AppConfig();

        /// <summary>
        /// The long names of the options read, to refuse duplicates
        /// </summary>
        private readonly HashSet<string> _seen = new HashSet<string>();

        /// <summary>
        /// The value of <c>-a</c>
        /// </summary>
        private string? _outputParams;

        /// <summary>
        /// The value of <c>-D</c>
        /// </summary>
        private string? _dsd;

        /// <summary>
        /// The <c>-o</c> device has no backend prefix: on a build of several backends, the <c>-l</c> device it names
        /// gives the output
        /// </summary>
        private bool _unprefixed;

        /// <summary>
        /// The value of <c>-V</c>
        /// </summary>
        private string? _mixer;

        /// <summary>
        /// The volume mode of <c>-g</c>
        /// </summary>
        private VolumeMode? _volume;

        /// <summary>
        /// The long name of the last action option: help, version or a list
        /// </summary>
        private string? _action;

        /// <summary>
        /// The number of options read
        /// </summary>
        private int _count;

        #endregion

        #region Public methods

        /// <summary>
        /// Reads the options and applies each one in argument order
        /// </summary>
        /// <param name="args">The command-line arguments</param>
        /// <exception cref="PlayerException">An option is unknown, repeated, misses its value or has an invalid
        /// value</exception>
        public void Read(IReadOnlyList<string> args)
        {
            for (int i = 0; i < args.Count; i++)
            {
                this._count++;
                string arg = args[i];
                OptionSpec? match = null;
                foreach (OptionSpec candidate in s_options)
                {
                    if (candidate.Short == arg || candidate.Long == arg)
                    {
                        match = candidate;
                        break;
                    }
                }
                if (match is not { } option)
                    throw new PlayerException($"unknown option: {arg}");
                if (option.Long != "--log" && !this._seen.Add(option.Long))
                    throw new PlayerException($"duplicate option: {option.Short}");
                if (option.Long == "--priority" && !OperatingSystem.IsLinux())
                    throw new PlayerException("-p sets the ALSA output thread priority and requires Linux");
                string? text = null;
                if (option.TakesValue)
                {
                    if (++i == args.Count)
                        throw new PlayerException($"missing value: {option.Short}");
                    text = args[i];
                }
                else if (option.Long == "--dsd" && i + 1 < args.Count && !args[i + 1].StartsWith('-'))
                {
                    // The next argument is the value of -D unless it starts with '-'
                    text = args[++i];
                }
                this.Apply(option.Long, text);
            }
        }

        /// <summary>
        /// Interprets the output-dependent values against the selected output and validates the configuration
        /// </summary>
        /// <returns>The action the command line asks for</returns>
        /// <exception cref="PlayerException">The options do not fit together or the configuration is
        /// invalid</exception>
        public CliAction ToAction()
        {
            if (this._unprefixed && (this._action is null or "--list-mixers") && NativeOutput.Backends.Count > 1)
                this._config.Output = Actions.OutputOf(NativeOutput.Devices(), this._config.OutputDevice!);
            if (this._action == "--list-mixers")
            {
                if (this._count != 1 + (this._seen.Contains("--output") ? 1 : 0))
                    throw new PlayerException("-L lists the controls of the -o device: use it alone or with -o");
                if (this._config.Output != OutputTarget.Alsa && this._config.Output != OutputTarget.Asio)
                    throw new PlayerException(
                        "-L lists the volume controls of an ALSA output, or the WASAPI endpoints usable by -V " +
                        "with an ASIO output");
                return new CliAction.ListMixers(this._config);
            }
            if (this._action is not null)
            {
                if (this._count != 1)
                    throw new PlayerException("-?, -t and -l must be used alone");
                return this._action switch
                {
                    "--help" => new CliAction.Help(),
                    "--version" => new CliAction.Version(),
                    _ => new CliAction.ListDevices(),
                };
            }
            if (this._seen.Contains("--priority") && this._config.Output != OutputTarget.Alsa)
                throw new PlayerException("-p requires an ALSA output");

            Access access = this._config.Access;
            if (this._outputParams is not null)
                access = this.ApplyOutputParams(this._outputParams.Split(':'));
            if (this._config.Dop)
                this.ApplyDsd(this._dsd ?? "", access);
            this._config.Volume = this._volume ?? VolumeMode.Software;
            if (this._mixer is not null)
                this.ApplyMixer(this._mixer);
            this._config.Access = access;

            this._config.Validate();
            if (this._config.Middleware is null)
                throw new PlayerException("-w and -I are required: the player plays from the LuxDSP server");
            return new CliAction.Run(this._config);
        }

        #endregion

        #region Private methods

        /// <summary>
        /// Applies an option to the configuration, or keeps its value when its meaning depends on the output
        /// </summary>
        /// <param name="key">The long name of the option</param>
        /// <param name="text">The value, or null when the option has none</param>
        private void Apply(string key, string? text)
        {
            string value = text ?? "";
            switch (key)
            {
                case "--help":
                case "--version":
                case "--list-devices":
                case "--list-mixers":
                    this._action = key;
                    break;
                case "--pid-file":
                    this._config.PidFile = text;
                    break;
                case "--log-file":
                    this._config.LogFile = text;
                    break;
                case "--middleware":
                    this._config.Middleware = value;
                    break;
                case "--player-id":
                    this._config.PlayerId = value;
                    break;
                case "--output":
                    this.SetOutput(value);
                    break;
                case "--output-params":
                    this._outputParams = text;
                    break;
                case "--dsd":
                    this._config.Dop = true;
                    this._dsd = text;
                    break;
                case "--mixer":
                    this._mixer = text;
                    break;
                case "--volume":
                    this._volume = value switch
                    {
                        "software" => VolumeMode.Software,
                        "hardware" => VolumeMode.Hardware,
                        "fixed" => VolumeMode.Fixed,
                        _ => throw new PlayerException("-g must be software, hardware or fixed"),
                    };
                    break;
                case "--rates":
                    this.SetRates(value);
                    break;
                case "--buffers":
                    this.SetBuffers(value);
                    break;
                case "--idle-seconds":
                    this._config.IdleSeconds = ParseNumber(value);
                    break;
                case "--priority":
                {
                    ulong priority = ParseNumber(value);
                    this._config.Alsa.Priority = priority >= 1 && priority <= 99
                        ? (uint)priority
                        : throw new PlayerException("-p priority must be 1..99");
                    break;
                }
                case "--name":
                    this.SetName(value);
                    break;
                case "--log":
                    this._config.Logs.Set(value);
                    break;
            }
        }

        /// <summary>
        /// Sets the output and the device of <c>-o</c>. <c>-</c> is stdout and <c>default</c> the system default;
        /// any other value is a device name, list number or ID, resolved later, after the prefix of its backend as
        /// <c>-l</c> shows it, when it has one. Without a prefix, the output is the one of the <c>-l</c> device the
        /// value names, which <see cref="ToAction"/> finds on a build of several backends.
        /// </summary>
        /// <param name="value">The value of <c>-o</c></param>
        /// <exception cref="PlayerException">The value names no output or device, or its prefix a backend outside
        /// this build</exception>
        private void SetOutput(string value)
        {
            const string outputError =
                "-o takes default, -, or [<backend>:]<device>, where <device> is the name or number shown by -l or " +
                "the full device ID";
            if (string.IsNullOrEmpty(value) || value.Contains('\0'))
                throw new PlayerException(outputError);
            if (value == "-")
            {
                this._config.Output = OutputTarget.Stdout;
                return;
            }
            this._config.Output = AppConfig.DefaultOutput;
            if (value == "default")
                return;
            string device = value;
            if (Actions.Prefixed(value) is { } prefixed)
                (this._config.Output, device) = prefixed;
            else
                this._unprefixed = true;
            if (string.IsNullOrEmpty(device))
                throw new PlayerException(outputError);
            this._config.OutputDevice = device;
        }

        /// <summary>
        /// Sets the rates of <c>-r &lt;rates&gt;[:&lt;delay&gt;]</c> and the delay switching rates
        /// </summary>
        /// <param name="value">The value of <c>-r</c></param>
        /// <exception cref="PlayerException">The rates or the delay are invalid</exception>
        private void SetRates(string value)
        {
            int colon = value.IndexOf(':');
            this._config.Rates = Rates.Parse(colon < 0 ? value : value.Substring(0, colon));
            if (colon >= 0 && colon + 1 < value.Length)
            {
                ulong delay = ParseNumber(value.Substring(colon + 1));
                this._config.RateDelayMs = delay <= uint.MaxValue
                    ? (uint)delay
                    : throw new PlayerException("delay milliseconds overflow");
            }
        }

        /// <summary>
        /// Sets the player name of <c>-n</c>, cut to 64 bytes at a character boundary
        /// </summary>
        /// <param name="value">The value of <c>-n</c></param>
        private void SetName(string value)
        {
            int bytes = 0;
            int end = 0;
            foreach (Rune rune in value.EnumerateRunes())
            {
                if (bytes + rune.Utf8SequenceLength > 64)
                    break;
                bytes += rune.Utf8SequenceLength;
                end += rune.Utf16SequenceLength;
            }
            this._config.Name = value.Substring(0, end);
        }

        /// <summary>
        /// Sets the output buffer size of <c>-b</c>, <c>:&lt;output&gt;</c> in KB
        /// </summary>
        /// <param name="value">The value of <c>-b</c></param>
        /// <exception cref="PlayerException">The value is not <c>:&lt;output&gt;</c>, or the size is invalid</exception>
        private void SetBuffers(string value)
        {
            if (value.Length < 2 || value[0] != ':')
                throw new PlayerException("-b requires :<output> in KB");
            ulong kib = ParseNumber(value.Substring(1));
            this._config.OutputBytes = kib <= ulong.MaxValue / 1024
                ? kib * 1024
                : throw new PlayerException("buffer size overflow");
        }

        /// <summary>
        /// Applies the <c>-a</c> fields of the selected output; an empty field keeps the default
        /// </summary>
        /// <param name="fields">The <c>-a</c> fields</param>
        /// <returns>The device access the fields select</returns>
        /// <exception cref="PlayerException">A field is invalid or the output takes fewer fields</exception>
        private Access ApplyOutputParams(string[] fields)
        {
            switch (this._config.Output)
            {
                case OutputTarget.Alsa:
                    return this.ApplyAlsaParams(fields);
                case OutputTarget.Oss:
                    return this.ApplyOssParams(fields);
                case OutputTarget.CoreAudio:
                    AtMost(fields, 1, "<e>");
                    return Exclusive(fields, 0);
                case OutputTarget.Wasapi:
                    return this.ApplyWasapiParams(fields);
                case OutputTarget.Asio:
                    AtMost(fields, 1, "<l>");
                    if (Field(fields, 0) is { } asioLatency)
                    {
                        ulong ms = ParseNumber(asioLatency);
                        this._config.Asio.LatencyMs = ms > 0 && ms <= uint.MaxValue / 1_000
                            ? ms
                            : throw new PlayerException("-a ASIO latency must be positive and fit u32 microseconds");
                    }
                    return Access.Shared;
                default:
                    AtMost(fields, 1, "<f>");
                    if (Field(fields, 0) is { } stdoutFormat)
                        this._config.Stdout.Format = stdoutFormat switch
                        {
                            "16" => PcmFormat.S16Le,
                            "24" => PcmFormat.S24PackedLe,
                            "32" => PcmFormat.S32Le,
                            _ => throw new PlayerException("-a stdout sample format must be 16, 24 or 32"),
                        };
                    return Access.Shared;
            }
        }

        /// <summary>
        /// Applies the ALSA fields of <c>-a</c>: <c>&lt;b&gt;:&lt;p&gt;:&lt;f&gt;:&lt;m&gt;:&lt;r&gt;:&lt;e&gt;</c>
        /// </summary>
        /// <param name="fields">The <c>-a</c> fields</param>
        /// <returns>The device access of the exclusive field</returns>
        /// <exception cref="PlayerException">A field is invalid or there are more than six</exception>
        private Access ApplyAlsaParams(string[] fields)
        {
            AtMost(fields, 6, "<b>:<p>:<f>:<m>:<r>:<e>");
            if (Field(fields, 0) is { } alsaBuffer)
            {
                // Below 500 a time in ms, otherwise a size in frames
                ulong n = ParseNumber(alsaBuffer);
                this._config.Alsa.BufferMs = n < 500 ? (uint)n : 0;
                this._config.Alsa.BufferFrames = n < 500 ? 0 : n;
            }
            if (Field(fields, 1) is { } alsaPeriod)
            {
                // Below 50 a period count, otherwise a size in frames
                ulong n = ParseNumber(alsaPeriod);
                this._config.Alsa.PeriodCount = n < 50 ? (uint)n : 0;
                this._config.Alsa.PeriodFrames = n < 50 ? 0 : n;
            }
            if (Field(fields, 2) is { } alsaFormat)
                this._config.Alsa.Pcm = alsaFormat switch
                {
                    "16" => PcmFormat.S16Le,
                    "24" => PcmFormat.S24In32Le,
                    "24_3" => PcmFormat.S24PackedLe,
                    "32" => PcmFormat.S32Le,
                    _ => throw new PlayerException("-a ALSA sample format must be 16, 24, 24_3 or 32"),
                };
            if (Flag(fields, 3, "mmap") is { } mmap)
                this._config.Alsa.Io = mmap ? AlsaIo.Mmap : AlsaIo.Rw;
            // Bit 1 opens the device twice, bit 2 opens PCM at 44.1 kHz on a native DSD transition
            if (Field(fields, 4) is { } alsaFlags)
            {
                ulong flags = ParseNumber(alsaFlags);
                this._config.Alsa.Flags = ((flags & 1) != 0 ? AlsaFlags.DoubleOpen : AlsaFlags.None)
                                          | ((flags & 2) != 0 ? AlsaFlags.PcmBridge : AlsaFlags.None);
            }
            return Exclusive(fields, 5);
        }

        /// <summary>
        /// Applies the OSS fields of <c>-a</c>: <c>&lt;b&gt;:&lt;f&gt;:&lt;e&gt;</c>
        /// </summary>
        /// <param name="fields">The <c>-a</c> fields</param>
        /// <returns>The device access of the exclusive field</returns>
        /// <exception cref="PlayerException">A field is invalid or there are more than three</exception>
        private Access ApplyOssParams(string[] fields)
        {
            AtMost(fields, 3, "<b>:<f>:<e>");
            if (Field(fields, 0) is { } ossBuffer)
            {
                ulong ms = ParseNumber(ossBuffer);
                this._config.Oss.BufferMs = ms <= uint.MaxValue ? (uint)ms : throw new PlayerException("OSS buffer overflow");
            }
            if (Field(fields, 1) is { } ossFormat)
                this._config.Oss.Pcm = ossFormat switch
                {
                    "16" => PcmFormat.S16Le,
                    "24_3" => PcmFormat.S24PackedLe,
                    "32" => PcmFormat.S32Le,
                    _ => throw new PlayerException("-a OSS sample format must be 16, 24_3 or 32"),
                };
            return Exclusive(fields, 2);
        }

        /// <summary>
        /// Applies the WASAPI fields of <c>-a</c>: <c>&lt;l&gt;:&lt;e&gt;:&lt;f&gt;</c>
        /// </summary>
        /// <param name="fields">The <c>-a</c> fields</param>
        /// <returns>The device access of the exclusive field</returns>
        /// <exception cref="PlayerException">A field is invalid or there are more than three</exception>
        private Access ApplyWasapiParams(string[] fields)
        {
            AtMost(fields, 3, "<l>:<e>:<f>");
            if (Field(fields, 0) is { } wasapiLatency)
            {
                ulong ms = ParseNumber(wasapiLatency);
                this._config.Wasapi.LatencyMs = ms > 0 && ms <= long.MaxValue / 10_000
                    ? ms
                    : throw new PlayerException("-a WASAPI latency must be positive and fit signed 100ns units");
            }
            if (Field(fields, 2) is { } wasapiFormat)
                this._config.Wasapi.Pcm = wasapiFormat switch
                {
                    "16" => PcmFormat.S16Le,
                    "24" => PcmFormat.S24PackedLe,
                    "32" => PcmFormat.S32Le,
                    _ => throw new PlayerException("-a WASAPI sample format must be 16, 24 or 32"),
                };
            return Exclusive(fields, 1);
        }

        /// <summary>
        /// Applies <c>-D [delay][:format]</c>: the delay, and the format of the selected output, which refuses the
        /// formats it lacks; WASAPI takes DSD only with exclusive access
        /// </summary>
        /// <param name="dsd">The value of <c>-D</c></param>
        /// <param name="access">The device access <c>-a</c> selects</param>
        /// <exception cref="PlayerException">The delay or the format is invalid, or the WASAPI access is
        /// shared</exception>
        private void ApplyDsd(string dsd, Access access)
        {
            int colon = dsd.IndexOf(':');
            string delay = colon < 0 ? dsd : dsd.Substring(0, colon);
            if (!string.IsNullOrEmpty(delay))
            {
                ulong ms = ParseNumber(delay);
                this._config.DsdDelayMs = ms <= uint.MaxValue ? (uint)ms : throw new PlayerException("delay milliseconds overflow");
            }
            if (this._config.Output == OutputTarget.Wasapi && access != Access.Exclusive)
                throw new PlayerException("-D on WASAPI requires exclusive access (-a :1)");
            if (colon < 0 || colon + 1 >= dsd.Length)
                return;
            string format = dsd.Substring(colon + 1);
            switch (this._config.Output)
            {
                case OutputTarget.Alsa:
                    this._config.Alsa.NativeDsd = format == "native";
                    this._config.Alsa.Bitstream = format switch
                    {
                        "dop" => DsdFormat.DopS32LeftLe,
                        "dop24" => DsdFormat.Dop24In32Le,
                        "dop24_3" => DsdFormat.DopPacked24Le,
                        "u8" => DsdFormat.U8,
                        "u16le" => DsdFormat.U16Le,
                        "u16be" => DsdFormat.U16Be,
                        "u32le" => DsdFormat.U32Le,
                        "u32be" => DsdFormat.U32Be,
                        "native" => null,
                        _ => throw new PlayerException(
                            "-D ALSA format must be native, dop, dop24, dop24_3, u8, u16le, u16be, u32le or u32be"),
                    };
                    break;
                case OutputTarget.Stdout:
                    this._config.Stdout.DsdMode = format switch
                    {
                        "dop" => BitstreamMode.Dop,
                        "u8" => BitstreamMode.Native8,
                        "u16le" => BitstreamMode.Native16,
                        "u32le" => BitstreamMode.Native32,
                        "native" => throw new PlayerException(
                            "-D :native takes the word the device declares, and stdout has no device: use dop, u8, u16le or u32le"),
                        _ => throw new PlayerException("-D stdout format must be dop, u8, u16le or u32le"),
                    };
                    break;
                case OutputTarget.Wasapi:
                    this._config.Wasapi.Dop = format switch
                    {
                        "dop" => DsdFormat.DopS32LeftLe,
                        "dop24" => DsdFormat.DopPacked24Le,
                        _ => throw new PlayerException("-D WASAPI format must be dop or dop24"),
                    };
                    break;
                case OutputTarget.Asio:
                    this._config.Asio.DsdMode = format switch
                    {
                        "dop" => BitstreamMode.Dop,
                        // The driver takes eight DSD bits per byte; the player packs them in 32-bit words
                        "native" => BitstreamMode.Native32,
                        _ => throw new PlayerException("-D ASIO format must be dop or native"),
                    };
                    break;
                default:
                    if (format != "dop")
                        throw new PlayerException("-D format must be dop on this output");
                    break;
            }
        }

        /// <summary>
        /// Applies <c>-V</c>, which selects the hardware volume: an ALSA mixer control, or the WASAPI endpoint that
        /// controls an ASIO DAC
        /// </summary>
        /// <param name="mixer">The value of <c>-V</c></param>
        /// <exception cref="PlayerException"><c>-g</c> selects another volume mode, the output has no such control
        /// or the value is invalid</exception>
        private void ApplyMixer(string mixer)
        {
            if (this._volume is not null && this._volume != VolumeMode.Hardware)
                throw new PlayerException("-V selects the hardware volume and conflicts with -g software or fixed");
            this._config.Volume = VolumeMode.Hardware;
            switch (this._config.Output)
            {
                case OutputTarget.Alsa:
                {
                    // <control>[,<index>]
                    int comma = mixer.IndexOf(',');
                    string name = comma < 0 ? mixer : mixer.Substring(0, comma);
                    if (string.IsNullOrEmpty(name) || name.Contains('\0'))
                        throw new PlayerException("-V requires a control name, as -V <control>[,<index>]");
                    ulong index = comma < 0 ? 0 : ParseNumber(mixer.Substring(comma + 1));
                    this._config.Alsa.Mixer = new AlsaMixer(
                        name, index <= uint.MaxValue ? (uint)index : throw new PlayerException("mixer index overflow"));
                    break;
                }
                case OutputTarget.Asio:
                    if (string.IsNullOrEmpty(mixer) || mixer.Contains('\0'))
                        throw new PlayerException("-V requires the name or ID of a WASAPI render endpoint");
                    this._config.Asio.VolumeEndpoint = mixer;
                    break;
                default:
                    throw new PlayerException(
                        "-V selects an ALSA mixer control, or the WASAPI endpoint that controls an ASIO DAC; " +
                        "other outputs use their own control with -g hardware");
            }
        }

        #endregion
    }

    #endregion
}
