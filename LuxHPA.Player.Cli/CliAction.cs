// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Configuration;

namespace LuxHPA.Player.Cli;

/// <summary>
/// What the command line asks the executable to do
/// </summary>
public abstract record CliAction
{
    /// <summary>
    /// Restricts the actions to the nested records
    /// </summary>
    private CliAction()
    {
    }

    /// <summary>
    /// Print the usage text (<c>-?</c>, <c>-h</c>, <c>--help</c>)
    /// </summary>
    public sealed record Help : CliAction;

    /// <summary>
    /// Print the version and the license notice (<c>-t</c>)
    /// </summary>
    public sealed record Version : CliAction;

    /// <summary>
    /// List the output devices (<c>-l</c>)
    /// </summary>
    public sealed record ListDevices : CliAction;

    /// <summary>
    /// List the volume controls of the <c>-o</c> device (<c>-L</c>)
    /// </summary>
    /// <param name="Config">The configuration with the <c>-o</c> output</param>
    public sealed record ListMixers(AppConfig Config) : CliAction;

    /// <summary>
    /// Start the player with the parsed configuration
    /// </summary>
    /// <param name="Config">The validated configuration</param>
    public sealed record Run(AppConfig Config) : CliAction;
}
