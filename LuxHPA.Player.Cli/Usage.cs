// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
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
        bool freeBsd = OperatingSystem.IsFreeBSD();
        bool asio = OperatingSystem.IsWindows() && NativeOutput.Backends.Contains(Backend.Asio);
        StringBuilder usage = new StringBuilder(
            $"luxplayer {Version} - network audio player for LuxDSP\n\nUsage: luxplayer [options]\n");

        AppendOption(usage, "-w, --middleware <host>[:<port>]|<url>",
            "Connect to the LuxDSP server (port 8790 by default), or to a ws:// or wss:// URL; without -w the player " +
            "looks for LuxDSP on the local network. LuxDSP configures the output");
        AppendOption(usage, "-l, --list-devices", "List output devices, numbered, with name and backend");
        if (linux)
            AppendOption(usage, "-L, --list-mixers <device>",
                "List the volume controls of an ALSA device: default, or [<backend>:]<device> as -l shows it");
        if (asio)
            AppendOption(usage, "-L, --list-mixers <device>",
                "List the WASAPI endpoints with a hardware volume of the DAC of an ASIO device, as -l shows it");
        AppendOption(usage, "-d, --log <log>=<level>",
            "Set logging level, logs: all|output|middleware, level: error|warn|info|debug " +
            "(default info); repeatable");
        AppendOption(usage, "-f, --log-file <logfile>",
            "Write debug to logfile: stderr is appended to it; if it does not open, the log stays on stderr");
        if (linux || freeBsd)
            AppendOption(usage, "-P, --pid-file <filename>", "Store the process id (PID) in filename, removed at exit");
        AppendOption(usage, "--stdout", "Write the audio to stdout instead of a device, for tests");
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
