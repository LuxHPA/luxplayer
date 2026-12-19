// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.App;
using LuxHPA.Player.Configuration;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The resolution of the <c>-o</c> device into the device of the backend, and the control device <c>-L</c> opens
/// for an ALSA PCM
/// </summary>
public sealed class ActionsTests
{
    #region Public methods

    /// <summary>
    /// Without a selector the configuration keeps its devices
    /// </summary>
    [Fact]
    public void WithoutASelectorTheDevicesStayAsTheyAre()
    {
        AppConfig config = new AppConfig { Output = OutputTarget.Alsa };

        Actions.ResolveOutput(config);

        Assert.Equal("default", config.Alsa.Device);
        Assert.Null(config.OutputDevice);
    }

    /// <summary>
    /// An ALSA selector that is not a number is the PCM name
    /// </summary>
    [Fact]
    public void AnAlsaPcmNameIsTakenAsItIs()
    {
        AppConfig config = new AppConfig { Output = OutputTarget.Alsa, OutputDevice = "hw:CARD=LuxNoSuchCard,0" };

        Actions.ResolveOutput(config);

        Assert.Equal("hw:CARD=LuxNoSuchCard,0", config.Alsa.Device);
        Assert.Null(config.OutputDevice);
    }

    /// <summary>
    /// Stdout and the Android output drop the selector and skip the validation
    /// </summary>
    [Fact]
    public void StdoutAndAndroidDropTheSelectorWithoutValidating()
    {
        AppConfig stdout = new AppConfig { Output = OutputTarget.Stdout, OutputDevice = "x" };
        AppConfig android = new AppConfig { Output = OutputTarget.Android, OutputDevice = "x" };

        Actions.ResolveOutput(stdout);
        Actions.ResolveOutput(android);

        Assert.Null(stdout.OutputDevice);
        Assert.Null(android.OutputDevice);
    }

    /// <summary>
    /// A selector that is no ID, number or name of the backend names the backend in the error, numbers out of the
    /// list and beyond an int included
    /// </summary>
    [Fact]
    public void AnUnknownSelectorNamesTheBackend()
    {
        foreach (string selector in new string[] { "luxplayer-no-such-device", "99999", "99999999999999999999" })
        {
            AppConfig config = new AppConfig { Output = OutputTarget.CoreAudio, OutputDevice = selector };

            PlayerException error = Assert.Throws<PlayerException>(() => Actions.ResolveOutput(config));

            Assert.Equal($"no coreaudio output device has the name, number or ID \"{selector}\"; -l lists the output devices", error.Message);
        }
    }

    /// <summary>
    /// The first device of <c>-l</c> resolves by its ID, by its number and by its name when no other device of the
    /// backend shares it; its number on another backend names its own backend
    /// </summary>
    [Fact]
    public void TheFirstListedDeviceResolvesByIdNumberAndName()
    {
        IReadOnlyList<Device> devices = NativeOutput.Devices();
        if (devices.Count == 0)
            return;
        Device first = devices[0];
        OutputTarget target = Target(first.Backend);
        int sameName = 0;
        foreach (Device device in devices)
        {
            if (device.Backend == first.Backend && device.Name == first.Name)
                sameName++;
        }

        List<string> selectors = new List<string> { first.Id, "1" };
        if (sameName == 1 && !first.Name.All(char.IsAsciiDigit) && !devices.Any(d => d.Backend == first.Backend && d.Id == first.Name))
            selectors.Add(first.Name);
        foreach (string selector in selectors)
        {
            AppConfig config = new AppConfig { Output = target, OutputDevice = selector };

            Actions.ResolveOutput(config);

            Assert.Equal(first.Id, Selected(config));
            Assert.Null(config.OutputDevice);
        }

        OutputTarget other = target == OutputTarget.CoreAudio ? OutputTarget.Wasapi : OutputTarget.CoreAudio;
        string backend = first.Backend.ToString().ToLowerInvariant();
        AppConfig mismatched = new AppConfig { Output = other, OutputDevice = "1" };
        PlayerException error = Assert.Throws<PlayerException>(() => Actions.ResolveOutput(mismatched));
        Assert.Equal($"device 1 of -l is a {backend} device: use 1 or {backend}:1", error.Message);
    }

    /// <summary>
    /// Without a prefix, the <c>-l</c> device a selector names gives the output: by its ID, its number or a name of
    /// one backend; a name of devices of several backends asks for the number or the prefix
    /// </summary>
    [Fact]
    public void TheListedDeviceGivesTheOutputOfASelectorWithoutPrefix()
    {
        Device[] devices =
        [
            new Device(Backend.Wasapi, "{0.0.0.00000000}.{a}", "Speakers (USB DAC)", null),
            new Device(Backend.Wasapi, "{0.0.0.00000000}.{b}", "USB DAC", null),
            new Device(Backend.Asio, "{12345678-1234-1234-1234-123456789ABC}", "USB DAC", null),
            new Device(Backend.Asio, "{87654321-1234-1234-1234-123456789ABC}", "Other ASIO", null),
        ];

        Assert.Equal(OutputTarget.Asio, Actions.OutputOf(devices, "3"));
        Assert.Equal(OutputTarget.Wasapi, Actions.OutputOf(devices, "1"));
        Assert.Equal(OutputTarget.Asio, Actions.OutputOf(devices, "{87654321-1234-1234-1234-123456789ABC}"));
        Assert.Equal(OutputTarget.Asio, Actions.OutputOf(devices, "Other ASIO"));
        Assert.Equal(OutputTarget.Wasapi, Actions.OutputOf(devices, "Speakers (USB DAC)"));
        PlayerException several = Assert.Throws<PlayerException>(() => Actions.OutputOf(devices, "USB DAC"));
        Assert.StartsWith("\"USB DAC\" names devices of several backends; use the number, or the prefix of the backend:", several.Message);
        Assert.Contains("  2 - USB DAC [wasapi]", several.Message);
        Assert.Contains("  3 - USB DAC [asio]", several.Message);
        PlayerException unknown = Assert.Throws<PlayerException>(() => Actions.OutputOf(devices, "5"));
        Assert.Equal("no output device has the name, number or ID \"5\"; -l lists the output devices", unknown.Message);
    }

    /// <summary>
    /// <c>-L</c> opens the control device of the ALSA PCM: <c>hw:CARD=X</c> for a CARD argument, <c>hw:N</c> for a
    /// card number, else the PCM itself
    /// </summary>
    /// <param name="pcm">The ALSA PCM of <c>-o</c></param>
    /// <param name="control">The control device <c>-L</c> opens</param>
    [Theory]
    [InlineData("hw:CARD=LuxNoSuchCard,0", "hw:CARD=LuxNoSuchCard")]
    [InlineData("plughw:DEV=0,CARD=LuxNoSuchCard", "hw:CARD=LuxNoSuchCard")]
    [InlineData("hw:97,0", "hw:97")]
    [InlineData("luxnosuchpcm", "luxnosuchpcm")]
    public void TheMixersOfAnAlsaPcmAreThoseOfItsCard(string pcm, string control)
    {
        AppConfig config = new AppConfig { Output = OutputTarget.Alsa, OutputDevice = pcm };

        PlayerException error = Assert.Throws<PlayerException>(() => Actions.ListMixers(config));

        Assert.StartsWith($"{control}: ", error.Message);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The <c>-o</c> backend of a device backend
    /// </summary>
    /// <param name="backend">The backend of a listed device</param>
    /// <returns>The output target that plays on it</returns>
    private static OutputTarget Target(Backend backend)
    {
        switch (backend)
        {
            case Backend.CoreAudio:
                return OutputTarget.CoreAudio;
            case Backend.Alsa:
                return OutputTarget.Alsa;
            case Backend.Oss:
                return OutputTarget.Oss;
            case Backend.Wasapi:
                return OutputTarget.Wasapi;
            case Backend.Asio:
                return OutputTarget.Asio;
            default:
                throw new ArgumentOutOfRangeException(nameof(backend));
        }
    }

    /// <summary>
    /// The device <c>-o</c> resolved into, in the settings of the selected backend
    /// </summary>
    /// <param name="config">The resolved configuration</param>
    /// <returns>The device of the backend</returns>
    private static string? Selected(AppConfig config)
    {
        switch (config.Output)
        {
            case OutputTarget.CoreAudio:
                return config.CoreAudioDevice;
            case OutputTarget.Alsa:
                return config.Alsa.Device;
            case OutputTarget.Oss:
                return config.Oss.Device;
            case OutputTarget.Wasapi:
                return config.Wasapi.Endpoint;
            default:
                return config.Asio.Clsid;
        }
    }

    #endregion
}
