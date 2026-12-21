// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using System.Text;

namespace LuxHPA.Player.App;

/// <summary>
/// The listings of <c>-l</c> and <c>-L</c>, and the resolution of the <c>-L</c> device
/// </summary>
public static class Actions
{
    #region Static fields

    /// <summary>
    /// The backends <c>-L</c> names by their prefix, as <c>-l</c> shows them, with the output that plays on each
    /// </summary>
    private static readonly (Backend Backend, OutputTarget Output)[] s_outputs =
    [
        (Backend.Alsa, OutputTarget.Alsa), (Backend.CoreAudio, OutputTarget.CoreAudio), (Backend.Oss, OutputTarget.Oss),
        (Backend.Wasapi, OutputTarget.Wasapi), (Backend.Asio, OutputTarget.Asio),
    ];

    #endregion

    #region Public methods

    /// <summary>
    /// Prints the output devices of this build to stdout, numbered as <c>-L</c> takes them
    /// </summary>
    public static void ListDevices()
    {
        Console.Out.Write("Output devices:\n");
        IReadOnlyList<Device> devices = NativeOutput.Devices();
        for (int i = 0; i < devices.Count; i++)
            Console.Out.Write($"{DeviceLine(i + 1, devices[i])}\n");
        Console.Out.Write("\n");
    }

    /// <summary>
    /// Prints the volume controls of the <c>-L</c> device. With ASIO, whose hardware volume is a WASAPI endpoint
    /// of the same DAC, prints the endpoints that offer a hardware volume.
    /// </summary>
    /// <param name="config">The configuration with the <c>-L</c> output</param>
    /// <exception cref="PlayerException">The device does not resolve, or no card has its name</exception>
    public static void ListMixers(AppConfig config)
    {
        ResolveOutput(config);
        StringBuilder listing = new StringBuilder();
        if (config.Output == OutputTarget.Alsa)
        {
            IReadOnlyList<MixerControl> mixers;
            string control = AlsaControl(config.Alsa.Device);
            try
            {
                mixers = NativeOutput.Mixers(new OutputConfig { Backend = Backend.Alsa, Device = control });
            }
            catch (OutputException e)
            {
                // -ENOENT and -ENODEV: no card answers to this name
                throw new PlayerException(e.NativeCode == -2 || e.NativeCode == -19
                    ? $"{control}: no card with mixer controls has this name"
                    : $"{control}: {e.Message}");
            }
            listing.Append($"Volume controls for {control}\n");
            foreach (MixerControl mixer in mixers)
                listing.Append(mixer.Index == 0 ? $"   {mixer.Name}\n" : $"   {mixer.Name},{mixer.Index}\n");
        }
        else
        {
            listing.Append($"WASAPI endpoints with a hardware volume, for ASIO {config.Asio.Clsid}\n");
            foreach (MixerControl endpoint in NativeOutput.Mixers(new OutputConfig { Backend = Backend.Asio, Device = config.Asio.Clsid }))
                listing.Append($"   {endpoint.Name} {endpoint.Id}\n");
        }
        Console.Out.Write(listing.Append('\n').ToString());
    }

    #endregion

    #region Internal methods

    /// <summary>
    /// The control device of the ALSA PCM <paramref name="pcm"/>, the card whose controls the mixer of the output
    /// opens: <c>hw:CARD=X</c> for a CARD argument, <c>hw:N</c> for a card number, the PCM itself otherwise
    /// </summary>
    /// <param name="pcm">The ALSA PCM</param>
    /// <returns>The control device</returns>
    internal static string AlsaControl(string pcm)
    {
        int colon = pcm.IndexOf(':');
        string? card = pcm.Split(':', ',').FirstOrDefault(arg => arg.StartsWith("CARD=", StringComparison.Ordinal));
        string number = colon < 0 ? "" : pcm.Substring(colon + 1).Split(',')[0];

        if (card is not null)
            return $"hw:{card}";
        if (number.Length > 0 && number.All(char.IsAsciiDigit))
            return $"hw:{number}";
        return pcm;
    }

    /// <summary>
    /// The output and the device of a <c>-L</c> value that starts with the prefix of a backend, as <c>-l</c> shows
    /// it: <c>alsa:</c>, <c>coreaudio:</c>, <c>oss:</c>, <c>wasapi:</c> or <c>asio:</c>
    /// </summary>
    /// <param name="value">The value of <c>-L</c></param>
    /// <returns>The output and the device after the prefix, null without a prefix</returns>
    /// <exception cref="PlayerException">The prefix names a backend outside this build</exception>
    internal static (OutputTarget Output, string Device)? Prefixed(string value)
    {
        int colon = value.IndexOf(':');

        foreach ((Backend backend, OutputTarget output) in s_outputs)
        {
            string name = backend.ToString().ToLowerInvariant();

            if (colon != name.Length || !value.StartsWith(name, StringComparison.Ordinal))
                continue;
            if (!NativeOutput.Backends.Contains(backend))
                throw new PlayerException($"{name} output is not available in this build");
            return (output, value.Substring(colon + 1));
        }
        return null;
    }

    /// <summary>
    /// The output of the device of <paramref name="devices"/>, the <c>-l</c> list, that answers to the <c>-L</c>
    /// <paramref name="selector"/>: the full ID first, then the number, then the name
    /// </summary>
    /// <param name="devices">The output devices, in the order of <c>-l</c></param>
    /// <param name="selector">The <c>-L</c> name, number or ID</param>
    /// <returns>The output that plays on the device</returns>
    /// <exception cref="PlayerException">No device answers to the selector, or devices of several backends
    /// do</exception>
    internal static OutputTarget OutputOf(IReadOnlyList<Device> devices, string selector)
    {
        List<int> answering = new List<int>();

        for (int i = 0; i < devices.Count; i++)
        {
            if (SameId(devices[i].Id, selector))
                answering.Add(i);
        }
        if (answering.Count == 0 && selector.Length > 0 && selector.All(char.IsAsciiDigit)
            && int.TryParse(selector, out int number) && number >= 1 && number <= devices.Count)
            answering.Add(number - 1);
        if (answering.Count == 0)
        {
            for (int i = 0; i < devices.Count; i++)
            {
                if (devices[i].Name == selector)
                    answering.Add(i);
            }
        }
        if (answering.Count == 0)
            throw new PlayerException($"no output device has the name, number or ID \"{selector}\"; -l lists the output devices");
        Backend backend = devices[answering[0]].Backend;
        if (answering.Any(index => devices[index].Backend != backend))
        {
            StringBuilder message = new StringBuilder(
                $"\"{selector}\" names devices of several backends; use the number, or the prefix of the backend:");
            foreach (int index in answering)
                message.Append('\n').Append(DeviceLine(index + 1, devices[index]));
            throw new PlayerException(message.ToString());
        }
        return s_outputs.First(entry => entry.Backend == backend).Output;
    }

    /// <summary>
    /// Turns the <c>-L</c> name, number or ID into the device of the backend: the full ID first, then the
    /// number of the <c>-l</c> list, then the name. Any ALSA PCM name is taken as it is.
    /// </summary>
    /// <param name="config">The configuration whose <see cref="AppConfig.OutputDevice"/> is resolved</param>
    /// <exception cref="PlayerException">No device, or several, answer to the selector</exception>
    internal static void ResolveOutput(AppConfig config)
    {
        Backend? backend = null;
        bool numbered;
        string id;

        if (config.OutputDevice is not { } selector)
            return;
        config.OutputDevice = null;
        foreach ((Backend listed, OutputTarget output) in s_outputs)
        {
            if (output == config.Output)
                backend = listed;
        }
        if (backend is null)
            return;
        numbered = selector.Length > 0 && selector.All(char.IsAsciiDigit);
        id = config.Output == OutputTarget.Alsa && !numbered ? selector : FindDevice(backend.Value, selector, numbered);
        switch (config.Output)
        {
            case OutputTarget.CoreAudio:
                config.CoreAudioDevice = id;
                break;
            case OutputTarget.Alsa:
                config.Alsa.Device = id;
                break;
            case OutputTarget.Oss:
                config.Oss.Device = id;
                break;
            case OutputTarget.Wasapi:
                config.Wasapi.Endpoint = id;
                break;
            case OutputTarget.Asio:
                config.Asio.Clsid = id;
                break;
        }
        config.Validate();
    }

    /// <summary>
    /// Whether a device ID is the one a selector names: Windows IDs compare ignoring the case of ASCII letters only,
    /// the others exactly
    /// </summary>
    /// <param name="id">The ID of a listed device</param>
    /// <param name="selector">The <c>-L</c> selector</param>
    /// <returns>True when the selector is the ID</returns>
    internal static bool SameId(string id, string selector)
    {
        if (id.Length != selector.Length)
            return false;
        bool windows = OperatingSystem.IsWindows();
        for (int i = 0; i < id.Length; i++)
        {
            char left = id[i];
            char right = selector[i];
            if (windows && char.IsAsciiLetterUpper(left))
                left = (char)(left | 0x20);
            if (windows && char.IsAsciiLetterUpper(right))
                right = (char)(right | 0x20);
            if (left != right)
                return false;
        }
        return true;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The line of a device in the <c>-l</c> list
    /// </summary>
    /// <param name="number">The number of the device in the list</param>
    /// <param name="device">The device</param>
    /// <returns>Number, name, backend, ID when it differs from the name, and the description lines</returns>
    private static string DeviceLine(int number, Device device)
    {
        StringBuilder line = new StringBuilder($"  {number} - {device.Name} [{device.Backend.ToString().ToLowerInvariant()}]");
        if (device.Id != device.Name)
            line.Append($" {device.Id}");
        foreach (string part in (device.Description ?? "").Split('\n'))
        {
            string text = part.EndsWith('\r') ? part.Substring(0, part.Length - 1) : part;
            if (text.Length > 0)
                line.Append($" - {text}");
        }
        return line.ToString();
    }

    /// <summary>
    /// Finds the device of <paramref name="backend"/> that answers to <paramref name="selector"/> in the <c>-l</c>
    /// list: the full ID first, then the number, then the name
    /// </summary>
    /// <param name="backend">The backend of the <c>-L</c> output</param>
    /// <param name="selector">The <c>-L</c> name, number or ID</param>
    /// <param name="numbered">Whether the selector is all decimal digits</param>
    /// <returns>The ID of the device</returns>
    /// <exception cref="PlayerException">The number is a device of another backend, or no device or several
    /// answer to the name</exception>
    private static string FindDevice(Backend backend, string selector, bool numbered)
    {
        IReadOnlyList<Device> devices = NativeOutput.Devices();
        List<int> named = new List<int>();

        foreach (Device device in devices)
        {
            if (device.Backend == backend && SameId(device.Id, selector))
                return device.Id;
        }
        if (numbered && int.TryParse(selector, out int number) && number >= 1 && number <= devices.Count)
        {
            Device device = devices[number - 1];
            if (device.Backend != backend)
            {
                string other = device.Backend.ToString().ToLowerInvariant();
                throw new PlayerException($"device {selector} of -l is a {other} device: use {selector} or {other}:{selector}");
            }
            return device.Id;
        }
        for (int i = 0; i < devices.Count; i++)
        {
            if (devices[i].Backend == backend && devices[i].Name == selector)
                named.Add(i);
        }
        if (named.Count == 1)
            return devices[named[0]].Id;
        if (named.Count == 0)
        {
            throw new PlayerException(
                $"no {backend.ToString().ToLowerInvariant()} output device has the name, number or ID \"{selector}\"; -l lists the output devices");
        }
        StringBuilder message = new StringBuilder($"several output devices are named \"{selector}\"; use the number or the ID:");
        foreach (int index in named)
            message.Append('\n').Append(DeviceLine(index + 1, devices[index]));
        throw new PlayerException(message.ToString());
    }

    #endregion
}
