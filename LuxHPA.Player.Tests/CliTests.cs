// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Cli;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Middleware;
using LuxHPA.Protocol;
using System.Diagnostics;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Command-line parsing and the actions of the executable: help and version, invalid invocations, defaults and
/// option groups for each backend
/// </summary>
public sealed class CliTests
{
    #region Static fields

    /// <summary>
    /// The options every run requires
    /// </summary>
    private static readonly string[] s_server = ["-w", "127.0.0.1", "-I", "room"];

    #endregion

    #region Public methods

    /// <summary>
    /// Help and version print their text and exit with 0
    /// </summary>
    [Fact]
    public void HelpAndVersionAreTheOnlySuccessfulBootstrapCommands()
    {
        foreach (string option in new[] { "-?", "-h", "--help" })
        {
            ProcessResult result = Run(option);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("Usage: luxplayer", result.Stdout);
            Assert.Contains("(default 4096)", result.Stdout);
        }
        foreach (string option in new[] { "-t", "--version" })
        {
            ProcessResult result = Run(option);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("luxplayer 0.1.0", result.Stdout);
        }
    }

    /// <summary>
    /// Unknown, combined and incomplete options fail with exit code 1, and a run requires the LuxDSP server
    /// </summary>
    [Fact]
    public void PlaybackUnknownMultipleAndEmptyInvocationsFailWithoutCrashing()
    {
        AssertRejected("playback");
        AssertRejected("--unknown");
        AssertRejected("-?", "-t");
        AssertRejected("-l", "-o", "default");
        AssertRejected("-r", "48000", "--rates", "96000");
        AssertRejected("-a", "::2", "-o", "-");
        // The LuxDSP server drives playback
        AppConfig config = ParsedConfig("-b", ":4000", "-n", "Room", "-C", "5");
        Assert.Equal("127.0.0.1", config.Middleware);
        Assert.Equal(4000UL * 1024, config.OutputBytes);
        Assert.Equal(5UL, config.IdleSeconds);
        AssertParseError("-w and -I are required: the player plays from the LuxDSP server", "-w", "127.0.0.1");
        AssertParseError("-w and -I are required: the player plays from the LuxDSP server", "-I", "room");
        AssertParseError("-w and -I are required: the player plays from the LuxDSP server");
    }

    /// <summary>
    /// <c>-w</c> gives the URL of the control lane: an address or a host name with or without a port, on the HTTP
    /// port 8790 by default, or a <c>ws://</c> or <c>wss://</c> URL whose path is the path of the lane
    /// </summary>
    [Fact]
    public void MiddlewareAddressBecomesTheControlLaneUrl()
    {
        Assert.Contains("(port 8790 by default)", Run("-h").Stdout);
        Assert.Equal(new Uri("ws://127.0.0.1:8790/player/control"), Client.ControlAddress("127.0.0.1"));
        Assert.Equal(new Uri("ws://127.0.0.1:9000/player/control"), Client.ControlAddress("127.0.0.1:9000"));
        Assert.Equal(new Uri("ws://[::1]:8790/player/control"), Client.ControlAddress("::1"));
        Assert.Equal(new Uri("ws://[fe80::1]:9000/player/control"), Client.ControlAddress("[fe80::1]:9000"));
        // The scope of a link-local address stays in the host the WebSocket connects to
        Assert.Equal("fe80::1%3", Client.ControlAddress("fe80::1%3").IdnHost);
        Assert.Equal("fe80::1%3", new Uri(Client.ControlAddress("fe80::1%3"), PlayerPaths.Audio).IdnHost);
        Assert.Equal(new Uri("ws://luxdsp.local:8790/player/control"), Client.ControlAddress("luxdsp.local"));
        Assert.Equal(new Uri("ws://luxdsp.local:9000/player/control"), Client.ControlAddress("luxdsp.local:9000"));
        Assert.Equal(new Uri("wss://luxdsp.example.org/player/control"), Client.ControlAddress("wss://luxdsp.example.org"));
        Assert.Equal(new Uri("ws://luxdsp.local:9000/player/control"), Client.ControlAddress("WS://luxdsp.local:9000/other"));
        Assert.Equal("-w luxdsp:port: not an address or a host name",
            Assert.Throws<PlayerException>(() => Client.ControlAddress("luxdsp:port")).Message);
        Assert.Equal("-w wss://: not a valid URL", Assert.Throws<PlayerException>(() => Client.ControlAddress("wss://")).Message);
    }

    /// <summary>
    /// The parser keeps the defaults and the process options
    /// </summary>
    [Fact]
    public void PureParserKeepsDefaultsAndProcessOptions()
    {
        AppConfig defaults = ParsedConfig();
        if (OperatingSystem.IsWindows())
            Assert.Equal(OutputTarget.Wasapi, defaults.Output);
        Assert.Equal(4096UL * 1024, defaults.OutputBytes);
        Assert.Null(defaults.Rates);
        Assert.False(defaults.Dop);
        Assert.Equal(0u, defaults.RateDelayMs);
        Assert.Equal(0u, defaults.DsdDelayMs);
        Assert.Null(defaults.Name);
        Assert.Null(defaults.OutputDevice);

        if (OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD())
        {
            AppConfig process = ParsedConfig("-P", "player.pid", "-o", "null");
            Assert.Equal("player.pid", process.PidFile);
            Assert.Equal("null", process.OutputDevice);
            AssertParseError("-?, -t and -l must be used alone", "-P", "player.pid", "-?");
        }
        else
        {
            AssertParseError("-P requires Linux or FreeBSD", "-P", "player.pid");
        }
    }

    /// <summary>
    /// The parser keeps the rates, the DSD flag and the delays, up to their limits
    /// </summary>
    [Fact]
    public void PureParserKeepsRatesDsdFlagAndDelays()
    {
        // Standard output takes DSD on every platform
        AppConfig flags = ParsedConfig("-o", "-", "-D", "-r", "48000,96000,48000");
        Assert.True(flags.Dop);
        Assert.Equal([96000u, 48000u], flags.Rates);
        Assert.True(ParsedConfig("-o", "-", "--dsd", "--rates", "48000").Dop);

        AppConfig delayed = ParsedConfig("-o", "-", "-r", "44100-96000:12", "-D", "34", "-g", "fixed");
        Assert.Equal(12u, delayed.RateDelayMs);
        Assert.Equal(34u, delayed.DsdDelayMs);
        Assert.True(delayed.Dop);
        Assert.Equal(VolumeMode.Fixed, delayed.Volume);
        Assert.Equal(96000u, delayed.Rates![0]);
        // -D takes the next argument only when it does not start with '-'
        AppConfig bare = ParsedConfig("-o", "-", "-D", "-r", "48000");
        Assert.True(bare.Dop);
        Assert.Equal(0u, bare.DsdDelayMs);
        // A single rate is the maximum one
        Assert.Equal(48000u, bare.Rates![0]);

        AppConfig maximum = ParsedConfig("-o", "-", "-r", "48000:4294967295", "-D", "4294967295");
        Assert.Equal(uint.MaxValue, maximum.RateDelayMs);
        Assert.Equal(uint.MaxValue, maximum.DsdDelayMs);
        foreach (string[] args in new[]
                 {
                     new[] { "-r", "48000:-1" }, ["-D", "4294967296"], ["-r", "1:1", "-r", "2:2"], ["-D", "1", "-D", "2"],
                 })
            AssertRunRejected(args);

        IReadOnlyList<uint> rates = ParsedConfig("-r", "48000-2000000").Rates!;
        Assert.Equal(2_000_000u, rates[0]);
        Assert.Contains(1_536_000u, rates);
        Assert.Contains(48_000u, rates);
        for (int i = 1; i < rates.Count; i++)
            Assert.True(rates[i - 1] > rates[i]);
        Assert.Equal(rates, ParsedConfig("-r", "2000000-48000").Rates);

        // A list takes at most 20 rates
        string[] twenty = Enumerable.Range(1, 20).Select(i => (i * 1000).ToString()).ToArray();
        Assert.Equal(20, ParsedConfig("-r", string.Join(',', twenty)).Rates!.Count);
        AssertParseError("-r takes at most 20 rates", [.. s_server, "-r", string.Join(',', twenty) + ",21000"]);
    }

    /// <summary>
    /// The parser keeps the stdout output, its sample formats and DSD modes, and refuses the values stdout lacks
    /// </summary>
    [Fact]
    public void PureParserKeepsStdoutOptionGroups()
    {
        AppConfig stdout = ParsedConfig("-o", "-");
        Assert.Equal(OutputTarget.Stdout, stdout.Output);
        Assert.Equal(PcmFormat.S32Le, stdout.Stdout.Format);
        Assert.Equal(BitstreamMode.Dop, stdout.Stdout.DsdMode);
        Assert.Null(stdout.Rates);

        AppConfig stdoutRates = ParsedConfig("--output", "-", "-r", "96000,44100");
        Assert.Equal(OutputTarget.Stdout, stdoutRates.Output);
        Assert.Equal([96000u, 44100u], stdoutRates.Rates);
        Assert.Equal(PcmFormat.S16Le, ParsedConfig("-o", "-", "-a", "16").Stdout.Format);
        Assert.Equal(PcmFormat.S24PackedLe, ParsedConfig("-o", "-", "-a", "24").Stdout.Format);
        Assert.Equal(PcmFormat.S32Le, ParsedConfig("-o", "-", "-a", "32").Stdout.Format);
        Assert.Equal(BitstreamMode.Dop, ParsedConfig("-o", "-", "-D", ":dop").Stdout.DsdMode);
        Assert.Equal(BitstreamMode.Native8, ParsedConfig("-o", "-", "-D", ":u8").Stdout.DsdMode);
        Assert.Equal(BitstreamMode.Native16, ParsedConfig("-o", "-", "-D", ":u16le").Stdout.DsdMode);
        Assert.Equal(BitstreamMode.Native32, ParsedConfig("-o", "-", "-D", ":u32le").Stdout.DsdMode);
        Assert.True(ParsedConfig("-o", "-", "-D", ":u8").Dop);
        foreach (string[] args in new[]
                 {
                     new[] { "-o", "-", "-g", "hardware" }, ["-o", "-", "-a", "32:1"], ["-o", "-", "-o", "-"],
                     ["-o", "-", "-a", "16", "-a", "32"], ["-o", "-", "-a", "8"], ["-o", "-", "-D", ":u24"],
                     ["-o", "-", "-D", ":u16be"], ["-o", "-", "-D", ":native"], ["-o", ""],
                 })
            AssertRunRejected(args);
    }

    /// <summary>
    /// The parser keeps the output buffer and cuts the name to 64 bytes
    /// </summary>
    [Fact]
    public void PureParserKeepsOutputBufferAndNameLimit()
    {
        AppConfig outputOnly = ParsedConfig("-b", ":4000");
        Assert.Equal(4000UL * 1024, outputOnly.OutputBytes);
        AssertParseError("-b requires :<output> in KB", "-b", ":");
        AssertParseError("-b requires :<output> in KB", "-b", "500");
        AssertParseError("-b requires :<output> in KB", "-b", "500:4000");

        Assert.Equal(new string('n', 64), ParsedConfig("-n", new string('n', 64)).Name);
        string sixtyFiveBytes = string.Concat(Enumerable.Repeat("é", 32)) + "a";
        Assert.Equal(65, System.Text.Encoding.UTF8.GetByteCount(sixtyFiveBytes));
        Assert.Equal(string.Concat(Enumerable.Repeat("é", 32)), ParsedConfig("-n", sixtyFiveBytes).Name);
    }

    /// <summary>
    /// The log levels default to info, apply in argument order, and an unknown level or component is refused
    /// </summary>
    [Fact]
    public void LogLevelsApplyInOrderAndRefuseUnknownLevelsAndComponents()
    {
        AppConfig config = ParsedConfig("-d", "all=debug", "-d", "output=error", "-d", "middleware=warn");
        Assert.Equal(LogLevel.Warn, config.Logs[LogComponent.Middleware]);
        Assert.Equal(LogLevel.Error, config.Logs[LogComponent.Output]);
        Assert.Equal(LogLevel.Info, ParsedConfig().Logs[LogComponent.Middleware]);
        Assert.Equal(LogLevel.Info, ParsedConfig().Logs[LogComponent.Output]);
        AssertParseError("log requires COMPONENT=LEVEL", "-d", "debug");
        AssertParseError("-d level must be error, warn, info or debug", [.. s_server, "-d", "middleware=loud"]);
        AssertParseError("-d level must be error, warn, info or debug", [.. s_server, "-d", "all="]);
        AssertParseError("-d level must be error, warn, info or debug", [.. s_server, "-d", "all=sdebug"]);
        AssertParseError("-d log must be all, output or middleware", [.. s_server, "-d", "stream=info"]);
        AssertRejected("-d", "stream=info");
    }

    /// <summary>
    /// The parser keeps the ALSA device and every field of <c>-a</c>, <c>-D</c>, <c>-V</c> and <c>-p</c>
    /// </summary>
    [Fact]
    public void PureParserKeepsAlsaOutputAndAllAlsaOptionGroups()
    {
        if (!OperatingSystem.IsLinux())
            return;
        AppConfig config = ParsedConfig("-o", "null", "-a", "1024:256:24_3:0:3:0", "-D", ":u16be", "-p", "50");
        Assert.Equal(OutputTarget.Alsa, config.Output);
        Assert.Equal("null", config.OutputDevice);
        Assert.Equal(PcmFormat.S24PackedLe, config.Alsa.Pcm);
        Assert.Equal(AlsaIo.Rw, config.Alsa.Io);
        Assert.Equal(1024UL, config.Alsa.BufferFrames);
        Assert.Equal(256UL, config.Alsa.PeriodFrames);
        Assert.Equal(DsdFormat.U16Be, config.Alsa.Bitstream);
        Assert.True(ParsedConfig("-o", "null", "-D", ":native").Alsa.NativeDsd);
        Assert.Equal(50u, config.Alsa.Priority);
        Assert.Equal(AlsaFlags.DoubleOpen | AlsaFlags.PcmBridge, config.Alsa.Flags);
        Assert.Equal(Access.Shared, config.Access);

        // Thresholds: buffer below 500 is ms, period below 50 is a count
        AppConfig thresholds = ParsedConfig("-a", "499:49::1::1");
        Assert.Equal(499u, thresholds.Alsa.BufferMs);
        Assert.Equal(0UL, thresholds.Alsa.BufferFrames);
        Assert.Equal(49u, thresholds.Alsa.PeriodCount);
        Assert.Equal(0UL, thresholds.Alsa.PeriodFrames);
        Assert.Equal(AlsaIo.Mmap, thresholds.Alsa.Io);
        Assert.Equal(Access.Exclusive, thresholds.Access);
        AppConfig frames = ParsedConfig("-a", "500:50");
        Assert.Equal(500UL, frames.Alsa.BufferFrames);
        Assert.Equal(50UL, frames.Alsa.PeriodFrames);

        AppConfig mixer = ParsedConfig("-V", "Master,1");
        Assert.Equal(new AlsaMixer("Master", 1), mixer.Alsa.Mixer);
        Assert.Equal(VolumeMode.Hardware, mixer.Volume);

        AssertParseError("-V requires a control name, as -V <control>[,<index>]", "-V", ",1");
        AssertParseError("ALSA hardware volume requires -V <control>[,<index>]", "-g", "hardware");
        AssertParseError(
            "-V selects the hardware volume and conflicts with -g software or fixed", "-V", "Master", "-g", "software");
        foreach (string[] args in new[]
                 {
                     new[] { "-a", "40:4:16:0:0:0:0" }, ["-a", "0"], ["-a", ":0"], ["-a", "::8"], ["-a", ":::2"],
                     ["-o", "-", "-p", "50"], ["-p", "100"], ["-o", "-", "-V", "Master"],
                 })
            AssertRunRejected(args);
        Assert.IsType<CliAction.ListMixers>(Options.Parse(["-L", "-o", "hw:0"]));
        AssertParseError(
            "-L lists the volume controls of an ALSA output, or the WASAPI endpoints usable by -V with an ASIO output",
            "-L", "-o", "-");
    }

    /// <summary>
    /// The prefix of a backend of the build selects it on every OS, a prefix of a backend outside the build is
    /// refused, and a device whose colon follows no backend name keeps it
    /// </summary>
    [Fact]
    public void PureParserTakesTheBackendPrefixOnEveryOs()
    {
        Backend backend = NativeOutput.Backends[0];
        string name = backend.ToString().ToLowerInvariant();
        AppConfig prefixed = ParsedConfig("-o", $"{name}:22");
        Assert.Equal(name, prefixed.Output.ToString().ToLowerInvariant());
        Assert.Equal("22", prefixed.OutputDevice);

        if (!NativeOutput.Backends.Contains(Backend.Wasapi))
            AssertParseError("wasapi output is not available in this build", "-o", "wasapi:id");
        if (NativeOutput.Backends.Count == 1)
            Assert.Equal("hw:CARD=AUDIO,DEV=0", ParsedConfig("-o", "hw:CARD=AUDIO,DEV=0").OutputDevice);
    }

    /// <summary>
    /// The parser keeps the ASIO device, the DSD mode and the volume endpoint, and refuses fields ASIO lacks
    /// </summary>
    [Fact]
    public void PureParserKeepsAsioDevicesModesAndRejectsSharedControls()
    {
        if (!OperatingSystem.IsWindows() || !NativeOutput.Backends.Contains(Backend.Asio))
            return;
        AppConfig dop = ParsedConfig("-o", "asio:{12345678-1234-1234-1234-123456789abc}");
        Assert.Equal(OutputTarget.Asio, dop.Output);
        Assert.Equal("{12345678-1234-1234-1234-123456789abc}", dop.OutputDevice);
        Assert.Equal(BitstreamMode.Dop, dop.Asio.DsdMode);

        Assert.Equal(BitstreamMode.Native32, ParsedConfig("-o", "asio:USB DAC", "-D", ":native").Asio.DsdMode);
        AssertParseError("-D ASIO format must be dop or native", "-o", "asio:USB DAC", "-D", ":u8");

        AssertParseError(
            "ASIO has no volume of its own: hardware volume requires -V <endpoint>, the WASAPI render endpoint of the " +
            "same DAC (-L lists the usable ones)",
            [.. s_server, "-o", "asio:{12345678-1234-1234-1234-123456789abc}", "-g", "hardware"]);
        AppConfig hardware = ParsedConfig("-o", "asio:1", "-V", "Speakers (USB DAC)");
        Assert.Equal(VolumeMode.Hardware, hardware.Volume);
        Assert.Equal("Speakers (USB DAC)", hardware.Asio.VolumeEndpoint);
        AssertParseError("-V requires the name or ID of a WASAPI render endpoint", "-o", "asio:1", "-V", "");
        AssertParseError("-a takes <l> for this output", "-o", "asio:1", "-a", "::1");
        Assert.Equal(40UL, ParsedConfig("-o", "asio:1", "-a", "40").Asio.LatencyMs);
    }

    /// <summary>
    /// The parser keeps the WASAPI endpoint, latency, format and DoP container, and refuses invalid values
    /// </summary>
    [Fact]
    public void PureParserKeepsWasapiValuesAndBackendConstraints()
    {
        if (!OperatingSystem.IsWindows())
            return;
        AppConfig config = ParsedConfig("-o", "wasapi:endpoint-id", "-a", "10::24");
        Assert.Equal(OutputTarget.Wasapi, config.Output);
        Assert.Equal("endpoint-id", config.OutputDevice);
        Assert.Equal(PcmFormat.S24PackedLe, config.Wasapi.Pcm);
        Assert.Equal(10UL, config.Wasapi.LatencyMs);

        AppConfig dop = ParsedConfig("-o", "wasapi:endpoint-id", "-a", ":1", "-D", ":dop24");
        Assert.Equal(Access.Exclusive, dop.Access);
        Assert.Equal(DsdFormat.DopPacked24Le, dop.Wasapi.Dop);

        AssertParseError("-a WASAPI sample format must be 16, 24 or 32", "-a", "::8");
        AssertParseError("-a WASAPI latency must be positive and fit signed 100ns units", "-a", "0");
        AssertParseError("-a WASAPI latency must be positive and fit signed 100ns units", "-a", "922337203685478");
        AssertParseError("-D WASAPI format must be dop or dop24", "-a", ":1", "-D", ":u8");
        // DSD on WASAPI requires exclusive access, with the format or without it
        Assert.True(ParsedConfig("-a", ":1", "-D").Dop);
        AssertParseError("-D on WASAPI requires exclusive access (-a :1)", [.. s_server, "-D", ":dop24"]);
        AssertParseError("-D on WASAPI requires exclusive access (-a :1)", [.. s_server, "-D"]);
        AssertParseError("-D on WASAPI requires exclusive access (-a :1)", [.. s_server, "-a", ":0", "-D", "20"]);
    }

    /// <summary>
    /// An invalid run configuration fails before the player starts
    /// </summary>
    [Fact]
    public void InvalidRunConfigurationIsRejectedBeforeWorkerStart()
    {
        ProcessResult result = Run("-o", "");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("-o takes default, -, or", result.Stderr);
    }

    /// <summary>
    /// An argument that is not UTF-8 fails as an unknown option
    /// </summary>
    [Fact]
    public void NonUtf8ArgumentIsRejectedWithoutCrashing()
    {
        // The shell passes the byte 0xff, which no string argument can carry
        if (OperatingSystem.IsWindows())
            return;
        ProcessStartInfo start = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("exec \"$0\" \"$(printf '%s\\377' --)\"");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "luxplayer"));
        ProcessResult result = Finish(start);
        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith("luxplayer: unknown option: --", result.Stderr);
    }

    /// <summary>
    /// The parser keeps the error messages of the option values, the actions and the options every output takes
    /// </summary>
    [Fact]
    public void PureParserKeepsCommonOptionErrorsAndActions()
    {
        Assert.IsType<CliAction.Help>(Options.Parse(["-h"]));
        Assert.IsType<CliAction.Version>(Options.Parse(["--version"]));
        Assert.IsType<CliAction.ListDevices>(Options.Parse(["-l"]));
        AssertParseError("-L lists the controls of the -o device: use it alone or with -o", "-L", "-n", "Room");

        AssertParseError("missing value: -o", "-o");
        AssertParseError("duplicate option: -o", "-o", "-", "--output", "-");
        AssertParseError("-g must be software, hardware or fixed", "-g", "loud");
        AssertParseError("expected unsigned decimal integer: 1x", "-C", "1x");
        AssertParseError("expected unsigned decimal integer: ", "-C", "");
        AssertParseError("integer overflow", "-C", "18446744073709551616");
        AssertParseError("buffer size overflow", "-b", ":18014398509481984");
        AssertParseError("delay milliseconds overflow", "-r", "48000:4294967296");
        AssertParseError("delay milliseconds overflow", "-D", "4294967296:dop");
        if (OperatingSystem.IsLinux())
        {
            AssertParseError("-p requires an ALSA output", [.. s_server, "-o", "-", "-p", "50"]);
        }
        else
        {
            AssertParseError("-p sets the ALSA output thread priority and requires Linux", "-p", "50");
        }
        AssertParseError(
            "-o takes default, -, or [<backend>:]<device>, where <device> is the name or number shown by -l or the full device ID",
            "-o", "a\0b");

        AppConfig rates = ParsedConfig("-o", "-", "-r", "48000:", "-D", "12:");
        Assert.Equal(0u, rates.RateDelayMs);
        Assert.Equal(12u, rates.DsdDelayMs);
        Assert.True(rates.Dop);
        AppConfig defaultOutput = ParsedConfig("-o", "default", "-g", "software");
        Assert.Null(defaultOutput.OutputDevice);
        Assert.Equal(VolumeMode.Software, defaultOutput.Volume);

        AppConfig stdout = ParsedConfig("-o", "-", "-a", "16", "-D", ":dop");
        Assert.Equal(Access.Shared, stdout.Access);
        Assert.Equal(BitstreamMode.Dop, stdout.Stdout.DsdMode);
        AssertParseError("-a stdout sample format must be 16, 24 or 32", [.. s_server, "-o", "-", "-a", "8"]);
        AssertParseError("-a takes <f> for this output", [.. s_server, "-o", "-", "-a", "16:1"]);
        AssertParseError("-D stdout format must be dop, u8, u16le or u32le", [.. s_server, "-o", "-", "-D", ":dop24"]);
        AssertParseError(
            "-V selects an ALSA mixer control, or the WASAPI endpoint that controls an ASIO DAC; other outputs use " +
            "their own control with -g hardware",
            [.. s_server, "-o", "-", "-V", "Master"]);
        AssertParseError(
            "-V selects the hardware volume and conflicts with -g software or fixed", "-V", "Master", "-g", "fixed");
    }

    /// <summary>
    /// The parser reports the first error in argument order, and the output-dependent errors before the checks
    /// of the whole configuration
    /// </summary>
    [Fact]
    public void PureParserKeepsErrorPrecedence()
    {
        // Each argument is read and applied before the next one
        AssertParseError("-g must be software, hardware or fixed", "-g", "loud", "--unknown");
        AssertParseError("-g must be software, hardware or fixed", "-g", "loud", "-g", "x");
        AssertParseError("-g must be software, hardware or fixed", "-?", "-g", "loud");
        // The last action wins
        AssertParseError("-?, -t and -l must be used alone", "-L", "-?");
        AssertParseError("-L lists the controls of the -o device: use it alone or with -o", "-?", "-L");
        // A duplicate is named after the first option with the same long name
        AssertParseError("duplicate option: -h", "-?", "-h");
        AssertParseError("duplicate option: -?", "--help", "--help");
        // -a, then -D, then -V, then the configuration
        AssertParseError("-a stdout sample format must be 16, 24 or 32", "-o", "-", "-a", "8");
        AssertParseError("-a stdout sample format must be 16, 24 or 32", "-o", "-", "-a", "8", "-D", ":u24");
        AssertParseError("-D stdout format must be dop, u8, u16le or u32le", "-o", "-", "-D", ":u24", "-V", "x");
    }

    /// <summary>
    /// The parser keeps the CoreAudio device and exclusive access, and refuses the fields and formats CoreAudio
    /// lacks
    /// </summary>
    [Fact]
    public void PureParserKeepsCoreAudioOptionGroups()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        AppConfig config = ParsedConfig("-o", "Built-in Output", "-a", "1", "-D", ":dop");
        Assert.Equal(OutputTarget.CoreAudio, config.Output);
        Assert.Equal("Built-in Output", config.OutputDevice);
        Assert.Equal(Access.Exclusive, config.Access);
        Assert.True(config.Dop);
        Assert.Equal(Access.Shared, ParsedConfig("-a", "0").Access);

        AssertParseError("-a exclusive access must be 0 or 1", [.. s_server, "-a", "2"]);
        AssertParseError("-a takes <e> for this output", [.. s_server, "-a", "1:1"]);
        AssertParseError("-D format must be dop on this output", [.. s_server, "-D", ":u8"]);
        AssertParseError(
            "-L lists the volume controls of an ALSA output, or the WASAPI endpoints usable by -V with an ASIO output",
            "-L");
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Runs the executable with <paramref name="args"/>
    /// </summary>
    /// <param name="args">The command-line arguments</param>
    /// <returns>The exit code and what the process wrote on stdout and stderr</returns>
    private static ProcessResult Run(params string[] args)
    {
        ProcessStartInfo start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "luxplayer.exe" : "luxplayer"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        return Finish(start);
    }

    /// <summary>
    /// Starts <paramref name="start"/> and waits for it to end
    /// </summary>
    /// <param name="start">The process to run, with stdout and stderr redirected</param>
    /// <returns>The exit code and what the process wrote on stdout and stderr</returns>
    private static ProcessResult Finish(ProcessStartInfo start)
    {
        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return new ProcessResult(process.ExitCode, stdout.Result, stderr);
    }

    /// <summary>
    /// Both the parser and the executable reject <paramref name="args"/>, without crashing
    /// </summary>
    /// <param name="args">The command-line arguments</param>
    private static void AssertRejected(params string[] args)
    {
        Assert.Throws<PlayerException>(() => Options.Parse(args));
        ProcessResult result = Run(args);
        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith("luxplayer: ", result.Stderr);
    }

    /// <summary>
    /// The configuration of a run with the server options and <paramref name="args"/>
    /// </summary>
    /// <param name="args">The arguments after the server options</param>
    /// <returns>The parsed configuration</returns>
    private static AppConfig ParsedConfig(params string[] args) =>
        Assert.IsType<CliAction.Run>(Options.Parse([.. s_server, .. args])).Config;

    /// <summary>
    /// A run with the server options and <paramref name="args"/> is refused
    /// </summary>
    /// <param name="args">The arguments after the server options</param>
    private static void AssertRunRejected(params string[] args) =>
        Assert.Throws<PlayerException>(() => Options.Parse([.. s_server, .. args]));

    /// <summary>
    /// The parser refuses <paramref name="args"/> with <paramref name="expected"/>
    /// </summary>
    /// <param name="expected">The message of the error</param>
    /// <param name="args">The command-line arguments</param>
    private static void AssertParseError(string expected, params string[] args) =>
        Assert.Equal(expected, Assert.Throws<PlayerException>(() => Options.Parse(args)).Message);

    #endregion

    #region Nested types

    /// <summary>
    /// The outcome of a run of the executable
    /// </summary>
    /// <param name="ExitCode">The exit code</param>
    /// <param name="Stdout">What the process wrote on stdout</param>
    /// <param name="Stderr">What the process wrote on stderr</param>
    private readonly record struct ProcessResult(int ExitCode, string Stdout, string Stderr);

    #endregion
}
