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
/// Command-line parsing and the actions of the executable: help and version, ignored and invalid arguments, the
/// process options and the listings
/// </summary>
public sealed class CliTests
{
    #region Static fields

    /// <summary>
    /// The server of every run
    /// </summary>
    private static readonly string[] s_server = ["-w", "127.0.0.1"];

    #endregion

    #region Public methods

    /// <summary>
    /// Help and version print their text and exit with 0, and the help lists only the options of the command line
    /// </summary>
    [Fact]
    public void HelpAndVersionAreTheOnlySuccessfulBootstrapCommands()
    {
        foreach (string option in new[] { "-?", "-h", "--help" })
        {
            ProcessResult result = Run(option);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("Usage: luxplayer", result.Stdout);
            Assert.Contains("--stdout", result.Stdout);
            Assert.DoesNotContain("--output", result.Stdout);
            Assert.DoesNotContain("--player-id", result.Stdout);
        }
        foreach (string option in new[] { "-t", "--version" })
        {
            ProcessResult result = Run(option);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("luxplayer 0.1.0", result.Stdout);
        }
    }

    /// <summary>
    /// Unknown options and the words that are not the value of an option are ignored and kept in order for the
    /// warning of the run, without a list of the options the player dropped; a known option that repeats, misses its
    /// value or comes with an action still fails. Without <c>-w</c> the player looks for the server
    /// </summary>
    [Fact]
    public void UnknownArgumentsAreIgnoredAndKnownOptionsStillFail()
    {
        AppConfig config = ParsedConfig("-I", "living-room", "-o", "default", "-W", "-d", "middleware=debug", "stray");
        Assert.Equal(["-I", "living-room", "-o", "default", "-W", "stray"], config.Ignored);
        Assert.Equal(LogLevel.Debug, config.Logs[LogComponent.Middleware]);
        Assert.Equal("127.0.0.1", config.Middleware);
        Assert.Empty(ParsedConfig().Ignored);
        Assert.IsType<CliAction.Version>(Options.Parse(["-t", "-r", "48000"]));

        AssertParseError("duplicate option: -w", [.. s_server, "--middleware", "127.0.0.2"]);
        AssertParseError("missing value: -w", "-w");
        AssertParseError("-?, -t and -l must be used alone", "-?", "-t");
        AssertParseError("-?, -t and -l must be used alone", "-l", "--stdout");
        Assert.Null(Assert.IsType<CliAction.Run>(Options.Parse(["-I", "room"])).Config.Middleware);
        AssertRejected("-l", "-w", "127.0.0.1");
        AssertRejected("--stdout", "--stdout");
    }

    /// <summary>
    /// <c>--stdout</c> leaves the device to the server and takes only stdout from it
    /// </summary>
    [Fact]
    public void StdoutKeepsTheTestsOffTheDevices()
    {
        AppConfig config = ParsedConfig("--stdout");
        Assert.Equal(OutputTarget.Stdout, config.Output);
        Assert.True(config.StdoutOnly);
        Assert.False(ParsedConfig().StdoutOnly);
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
    /// The parser keeps the process options, and <c>-P</c> only where the player runs as a service
    /// </summary>
    [Fact]
    public void PureParserKeepsTheProcessOptions()
    {
        AppConfig config = ParsedConfig("-f", "player.log");
        Assert.Equal("player.log", config.LogFile);
        Assert.Null(config.PidFile);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD())
            Assert.Equal("player.pid", ParsedConfig("-P", "player.pid").PidFile);
        else
            AssertParseError("-P requires Linux or FreeBSD", [.. s_server, "-P", "player.pid"]);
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
    /// <c>-L</c> takes its device as its own value, alone, with the backend prefix on every OS, and lists only the
    /// controls of ALSA and ASIO
    /// </summary>
    [Fact]
    public void ListMixersTakesItsDevice()
    {
        AssertParseError("missing value: -L", "-L");
        AssertParseError("-L must be used alone", "-L", "default", "-f", "player.log");
        AssertParseError(
            "-L takes default or [<backend>:]<device>, where <device> is the name or number shown by -l or the full device ID",
            "-L", "a\0b");
        if (NativeOutput.Backends.Contains(Backend.Alsa))
        {
            AppConfig prefixed = Assert.IsType<CliAction.ListMixers>(Options.Parse(["-L", "alsa:hw:CARD=AUDIO,DEV=0", "-x"])).Config;
            Assert.Equal(OutputTarget.Alsa, prefixed.Output);
            Assert.Equal("hw:CARD=AUDIO,DEV=0", prefixed.OutputDevice);
        }
        else
        {
            AssertParseError("alsa output is not available in this build", "-L", "alsa:hw:0");
        }
        if (OperatingSystem.IsMacOS())
        {
            AssertParseError(
                "-L lists the volume controls of an ALSA device, or the WASAPI endpoints of the DAC of an ASIO driver",
                "-L", "default");
        }
    }

    /// <summary>
    /// An argument that is not UTF-8 is ignored as any other unknown argument
    /// </summary>
    [Fact]
    public void NonUtf8ArgumentIsIgnoredWithoutCrashing()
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
        start.ArgumentList.Add("exec \"$0\" -t \"$(printf '%s\\377' --)\"");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "luxplayer"));
        ProcessResult result = Finish(start);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("luxplayer 0.1.0", result.Stdout);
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
