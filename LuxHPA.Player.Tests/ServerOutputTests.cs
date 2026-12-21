// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Protocol.Messages;
using OutputConfig = LuxHPA.Protocol.Messages.OutputConfig;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The output configuration of the LuxDSP server on a configuration of the command line: the rules of the backends
/// refuse it with a code instead of stopping the player
/// </summary>
public sealed class ServerOutputTests
{
    #region Public methods

    /// <summary>
    /// The configuration of the server takes the output and keeps the local settings
    /// </summary>
    [Fact]
    public void TheServerOutputKeepsTheLocalSettings()
    {
        AppConfig local = new AppConfig { Middleware = "127.0.0.1", PlayerId = "luxplayer-0123456789abcdef", StdoutOnly = true };
        local.Logs.Set("middleware=debug");

        AppConfig? applied = local.With(Stdout() with { MaxRateHz = 96_000, Dsd = DsdChoice.U16le, Volume = VolumeControl.Fixed },
            out ConfigError? error, out string? message);

        Assert.Null(error);
        Assert.Null(message);
        Assert.NotNull(applied);
        Assert.Equal(OutputTarget.Stdout, applied.Output);
        Assert.Same(local.Logs, applied.Logs);
        Assert.Equal("luxplayer-0123456789abcdef", applied.PlayerId);
        Assert.Equal([96_000u, 88_200u, 48_000u, 44_100u, 32_000u, 24_000u, 22_500u, 16_000u, 12_000u, 11_025u, 8_000u], applied.Rates);
        Assert.Equal(BitstreamMode.Native16, applied.Stdout.DsdMode);
        Assert.True(applied.DeclaresDsd);
        Assert.Equal(4096UL * 1024, applied.OutputBytes);
    }

    /// <summary>
    /// What the backends refuse is an invalid value, and the configuration stays as it was: hardware volume on ALSA
    /// without a control, DSD with software volume, a highest rate with a list of rates
    /// </summary>
    [Fact]
    public void InvalidValuesAreRefusedWithoutThrowing()
    {
        AppConfig local = new AppConfig { StdoutOnly = true, Output = OutputTarget.Stdout };
        OutputConfig alsa = Stdout() with { Device = new DeviceRef { Backend = OutputBackend.Alsa, Id = "hw:0" }, Volume = VolumeControl.Hardware };

        AssertInvalid(local, alsa, "ALSA hardware volume requires a mixer control");
        AssertInvalid(local, Stdout() with { Dsd = DsdChoice.Dop }, "DSD plays at full scale and needs hardware or fixed volume, not software");
        AssertInvalid(local, Stdout() with { MaxRateHz = 96_000, RatesHz = [44_100] }, "a highest rate and a list of rates exclude each other");
        Assert.Equal(OutputTarget.Stdout, local.Output);
        Assert.Null(local.Rates);
    }

    /// <summary>
    /// <c>--stdout</c> takes only stdout, and a player without it never writes to stdout
    /// </summary>
    [Fact]
    public void StdoutIsTheOnlyOutputOfTheTests()
    {
        Assert.Null(new AppConfig { StdoutOnly = true }.With(
            Stdout() with { Device = new DeviceRef { Backend = OutputBackend.CoreAudio } }, out ConfigError? native, out string? message));
        Assert.Equal(ConfigError.BackendUnavailable, native);
        Assert.Equal("the Core Audio output is not available in this player", message);
        Assert.Null(new AppConfig().With(Stdout(), out ConfigError? stdout, out _));
        Assert.Equal(ConfigError.BackendUnavailable, stdout);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A configuration of stdout with software volume and every option at its default
    /// </summary>
    /// <returns>The configuration</returns>
    private static OutputConfig Stdout() => new OutputConfig
    {
        Device = new DeviceRef { Backend = OutputBackend.Stdout },
        Volume = VolumeControl.Software,
        Access = DeviceAccess.Shared,
        AlsaDoubleOpen = false,
        AlsaPcmBridge = false,
        RateChangeDelayMs = 0,
        DsdSwitchDelayMs = 0,
    };

    /// <summary>
    /// <paramref name="config"/> does not apply on <paramref name="local"/>, as an invalid value
    /// </summary>
    /// <param name="local">The configuration of the command line</param>
    /// <param name="config">The output configuration of the server</param>
    /// <param name="expected">The message</param>
    private static void AssertInvalid(AppConfig local, OutputConfig config, string expected)
    {
        Assert.Null(local.With(config, out ConfigError? error, out string? message));
        Assert.Equal(ConfigError.InvalidValue, error);
        Assert.Equal(expected, message);
    }

    #endregion
}
