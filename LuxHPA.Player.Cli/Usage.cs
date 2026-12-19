// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using System.Reflection;
using System.Text;

namespace LuxHPA.Player.Cli;

/// <summary>
/// The usage text: only the options of this platform
/// </summary>
public static class Usage
{
    #region Constants

    /// <summary>
    /// Width of the option column
    /// </summary>
    private const int OPTION_WIDTH = 34;

    /// <summary>
    /// Indent of the description rows, after the option column
    /// </summary>
    private const int DESCRIPTION_INDENT = OPTION_WIDTH + 3;

    /// <summary>
    /// Width of the description rows, which wrap at 100 columns
    /// </summary>
    private const int DESCRIPTION_WIDTH = 100 - DESCRIPTION_INDENT;

    #endregion

    #region Public methods

    /// <summary>
    /// The text of <c>-h</c>
    /// </summary>
    /// <returns>The usage text, one line per row</returns>
    public static string Text()
    {
        bool linux = OperatingSystem.IsLinux();
        bool macOs = OperatingSystem.IsMacOS();
        bool freeBsd = OperatingSystem.IsFreeBSD();
        bool windows = OperatingSystem.IsWindows();
        bool asio = windows && NativeOutput.Backends.Contains(Backend.Asio);
        StringBuilder usage = new StringBuilder(
            $"luxplayer {Version} - network audio player for LuxDSP\n\nUsage: luxplayer [options]\n");

        if (windows)
        {
            AppendOption(usage, "-o, --output <device>",
                "Specify output device, default \"default\" (the WASAPI default endpoint), - = output to stdout; " +
                "otherwise wasapi:<device> or asio:<device>, where <device> is the name or number shown by -l or the full ID");
        }
        else
        {
            AppendOption(usage, "-o, --output <device>",
                "Specify output device, default \"default\", - = output to stdout; otherwise the name or number " +
                "shown by -l, or the full device ID");
        }
        AppendOption(usage, "-l, --list-devices", "List output devices, numbered, with name and backend");
        if (linux)
            AppendOption(usage, "-L, --list-mixers", "List volume controls for the output device given with -o");
        if (asio)
            AppendOption(usage, "-L, --list-mixers", "With an ASIO -o, list the WASAPI endpoints usable with -V");
        if (linux)
            AppendOption(usage, "-a, --output-params <b>:<p>:<f>:<m>:<r>:<e>",
                "Specify ALSA params to open output device: b = buffer time in ms if below 500, otherwise size in frames " +
                "(default 40 ms); p = period count if below 50, otherwise size in frames (default 4); f = sample format " +
                "(16|24|24_3|32, default tries 32, 24, 24_3, 16); m = use mmap (0|1, default tries mmap, then RW); " +
                "r = flags (1 = open the device twice before playing, 2 = open PCM at 44.1 kHz before native DSD); " +
                "e = exclusive access (0|1, requires a PCM that opens the hardware directly)");
        if (macOs)
            AppendOption(usage, "-a, --output-params <e>", "Specify CoreAudio params: e = exclusive access, hog mode (0|1)");
        if (freeBsd)
            AppendOption(usage, "-a, --output-params <b>:<f>:<e>",
                "Specify OSS params: b = buffer in ms as four fragments (1-1000, default 40); f = sample format " +
                "(16|24_3|32, default tries 32, 24_3, 16); e = exclusive access (0|1, requires sysctl " +
                "dev.pcm.N.bitperfect=1 and dev.pcm.N.play.vchans=0)");
        if (windows)
            AppendOption(usage, "-a, --output-params <l>:<e>:<f>",
                "Specify WASAPI params: l = latency in ms on top of one device period (default one more device " +
                "period); e = exclusive access (0|1); f = sample format (16|24|32, 24 packed, default tries 32, 24, 16)");
        if (asio)
            AppendOption(usage, "-a, --output-params <l>",
                "With an ASIO -o: l = latency in ms (default the largest buffer of the driver)");
        AppendOption(usage, "-a, --output-params <f>",
            "Specify sample format (16|24|32, default 32) of output file when using -o - to output samples to stdout " +
            "(interleaved little endian only, 24 packed)");
        AppendOption(usage, "-b, --buffers :<output>", $"Specify the output buffer size in Kbytes (default {AppConfig.DEFAULT_OUTPUT_KB})");
        AppendOption(usage, "-C, --idle-seconds <timeout>",
            "Close output device when idle after timeout seconds, default is to keep it open while player is 'on'");
        AppendOption(usage, "-d, --log <log>=<level>",
            "Set logging level, logs: all|output|middleware, level: error|warn|info|debug " +
            "(default info); repeatable");
        AppendOption(usage, "-f, --log-file <logfile>",
            "Write debug to logfile: stderr is appended to it; if it does not open, the log stays on stderr");
        AppendOption(usage, "-n, --name <name>", "Set the player name (cut to 64 bytes, no control characters)");
        if (linux)
            AppendOption(usage, "-p, --priority <priority>", "Set real time priority of output thread (1-99, default 45)");
        if (linux || freeBsd)
            AppendOption(usage, "-P, --pid-file <filename>", "Store the process id (PID) in filename, removed at exit");
        AppendOption(usage, "-r, --rates <rates>[:<delay>]",
            "Sample rates offered, among those the device takes (default all of them; stdout plays at these, " +
            "default 44100); rates = " +
            "<maxrate>|<minrate>-<maxrate>|<rate1>,<rate2>,<rate3> (at most 20); delay = optional delay switching " +
            "rates in ms");
        AppendOption(usage, "-D, --dsd [delay][:format]",
            "Output device supports DSD, delay = optional delay switching between PCM and DSD in ms");
        List<string> formats = new List<string>();
        if (linux)
            formats.Add("ALSA dop (default), dop24, dop24_3, native (native DSD in the word the device declares), u8, " +
                        "u16le, u16be, u32le or u32be");
        if (macOs)
            formats.Add("CoreAudio dop");
        if (freeBsd)
            formats.Add("OSS dop");
        if (windows)
            formats.Add("WASAPI dop (32-bit, default) or dop24, with exclusive access");
        if (asio)
            formats.Add("ASIO dop (default) or native (native DSD)");
        formats.Add(
            "stdout dop (default, 24 or 32-bit container), u8, u16le or u32le (32-bit container), in the -a " +
            "container and aligned to its high end");
        AppendOption(usage, "", $"format = {string.Join("; ", formats)}");
        if (linux)
            AppendOption(usage, "-V, --mixer <control>[,<index>]",
                "Use ALSA control for volume adjustment (implies -g hardware), otherwise use software volume adjustment; " +
                "the output opens only on a card that has the control, and at each open the other playback controls " +
                "are unmuted and set to full volume");
        if (asio)
            AppendOption(usage, "-V, --mixer <endpoint>",
                "With ASIO, use the hardware volume of this WASAPI render endpoint of the same DAC, by name or ID " +
                "(implies -g hardware)");
        AppendOption(usage, "-g, --volume software|hardware|fixed",
            "Volume mode: software (default, on the samples), hardware (the device control) or fixed (unity gain)");
        AppendOption(usage, "-w, --middleware <host>[:<port>]|<url>",
            "Connect to the LuxDSP server (port 8790 by default), or to a ws:// or wss:// URL; required, with -I");
        AppendOption(usage, "-I, --player-id <id>", "Stable player ID, 1-128 characters from [A-Za-z0-9._-]");
        AppendOption(usage, "-t, --version", "Print the version");
        AppendOption(usage, "-?, -h, --help", "Display this help text");
        usage.Append($"\nBuild features: {(asio ? "asio" : "none")}\n");
        return usage.ToString();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Appends an option and its description, wrapped under the option column
    /// </summary>
    /// <param name="usage">The usage text</param>
    /// <param name="options">The option names and value, or empty for a description that continues the previous
    /// option</param>
    /// <param name="description">The description, wrapped at word boundaries</param>
    private static void AppendOption(StringBuilder usage, string options, string description)
    {
        List<string> rows = new List<string>();
        foreach (string word in description.Split(' '))
        {
            if (rows.Count > 0 && rows[rows.Count - 1].Length + 1 + word.Length <= DESCRIPTION_WIDTH)
            {
                rows[rows.Count - 1] += " " + word;
            }
            else
            {
                rows.Add(word);
            }
        }
        if (options.Length > OPTION_WIDTH)
        {
            usage.Append($"  {options}\n");
        }
        else
        {
            usage.Append($"  {options.PadRight(OPTION_WIDTH)} {rows[0]}\n");
            rows.RemoveAt(0);
        }
        foreach (string row in rows)
            usage.Append(new string(' ', DESCRIPTION_INDENT)).Append(row).Append('\n');
    }

    #endregion

    #region Properties

    /// <summary>
    /// The version of the player
    /// </summary>
    public static string Version { get; } =
        typeof(Usage).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    #endregion
}
