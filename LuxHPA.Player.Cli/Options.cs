// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.App;
using LuxHPA.Player.Configuration;

namespace LuxHPA.Player.Cli;

/// <summary>
/// Command-line parsing. The output comes from the LuxDSP server; the command line sets the process, the log, the
/// server and the listings. The device of <c>-L</c> is resolved later, against the device list.
/// </summary>
public static class Options
{
    #region Static fields

    /// <summary>
    /// The options
    /// </summary>
    private static readonly OptionSpec[] s_options =
    [
        new OptionSpec("-w", "--middleware", true),
        new OptionSpec("-f", "--log-file", true),
        new OptionSpec("-P", "--pid-file", true),
        new OptionSpec("-d", "--log", true),
        new OptionSpec("-l", "--list-devices", false),
        new OptionSpec("-L", "--list-mixers", true),
        new OptionSpec("-t", "--version", false),
        new OptionSpec("-?", "--help", false),
        new OptionSpec("-h", "--help", false),
        new OptionSpec("--stdout", "--stdout", false),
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

    #region Nested types

    /// <summary>
    /// A command-line option
    /// </summary>
    /// <param name="Short">The short name</param>
    /// <param name="Long">The long name, which identifies the option</param>
    /// <param name="TakesValue">Whether a value follows the option</param>
    private readonly record struct OptionSpec(string Short, string Long, bool TakesValue);

    /// <summary>
    /// The options of one command line, each applied as it is read. Unknown options and words that are not the value
    /// of an option are ignored and kept, for the run to report them: the option files of installed services keep
    /// working when the player drops an option.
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
        /// The arguments ignored, in order
        /// </summary>
        private readonly List<string> _ignored = new List<string>();

        /// <summary>
        /// The long name of the last action option: help, version or a list
        /// </summary>
        private string? _action;

        /// <summary>
        /// The number of known options read
        /// </summary>
        private int _count;

        #endregion

        #region Public methods

        /// <summary>
        /// Reads the options and applies each one in argument order
        /// </summary>
        /// <param name="args">The command-line arguments</param>
        /// <exception cref="PlayerException">An option is repeated, misses its value or has an invalid value</exception>
        public void Read(IReadOnlyList<string> args)
        {
            for (int i = 0; i < args.Count; i++)
            {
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
                {
                    this._ignored.Add(arg);
                    continue;
                }
                this._count++;
                if (option.Long != "--log" && !this._seen.Add(option.Long))
                    throw new PlayerException($"duplicate option: {option.Short}");
                string? text = null;
                if (option.TakesValue)
                {
                    if (++i == args.Count)
                        throw new PlayerException($"missing value: {option.Short}");
                    text = args[i];
                }
                this.Apply(option.Long, text);
            }
        }

        /// <summary>
        /// Gives the action of the command line and validates its configuration
        /// </summary>
        /// <returns>The action the command line asks for</returns>
        /// <exception cref="PlayerException">The options do not fit together or the configuration is
        /// invalid</exception>
        public CliAction ToAction()
        {
            if (this._action == "--list-mixers")
            {
                if (this._count != 1)
                    throw new PlayerException("-L must be used alone");
                if (this._config.Output != OutputTarget.Alsa && this._config.Output != OutputTarget.Asio)
                    throw new PlayerException(
                        "-L lists the volume controls of an ALSA device, or the WASAPI endpoints of the DAC of an ASIO driver");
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
            this._config.Validate();
            if (this._config.Middleware is null)
                throw new PlayerException("-w is required: the player plays from the LuxDSP server");
            this._config.Ignored = [.. this._ignored];
            return new CliAction.Run(this._config);
        }

        #endregion

        #region Private methods

        /// <summary>
        /// Applies an option to the configuration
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
                    this._action = key;
                    break;
                case "--list-mixers":
                    this._action = key;
                    this.SetMixersDevice(value);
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
                case "--stdout":
                    this._config.Output = OutputTarget.Stdout;
                    this._config.StdoutOnly = true;
                    break;
                case "--log":
                    this._config.Logs.Set(value);
                    break;
            }
        }

        /// <summary>
        /// Sets the output and the device of <c>-L</c>. <c>default</c> is the system default; any other value is a
        /// device name, list number or ID, resolved later, after the prefix of its backend as <c>-l</c> shows it, when it
        /// has one. Without a prefix, the output is the one of the <c>-l</c> device the value names.
        /// </summary>
        /// <param name="value">The value of <c>-L</c></param>
        /// <exception cref="PlayerException">The value names no output or device, or its prefix a backend outside
        /// this build</exception>
        private void SetMixersDevice(string value)
        {
            const string deviceError =
                "-L takes default or [<backend>:]<device>, where <device> is the name or number shown by -l or the full " +
                "device ID";
            if (string.IsNullOrEmpty(value) || value.Contains('\0'))
                throw new PlayerException(deviceError);
            this._config.Output = AppConfig.DefaultOutput;
            if (value == "default")
                return;
            string device = value;
            if (Actions.Prefixed(value) is { } prefixed)
                (this._config.Output, device) = prefixed;
            else if (NativeOutput.Backends.Count > 1)
                this._config.Output = Actions.OutputOf(NativeOutput.Devices(), value);
            if (string.IsNullOrEmpty(device))
                throw new PlayerException(deviceError);
            this._config.OutputDevice = device;
        }

        #endregion
    }

    #endregion
}
