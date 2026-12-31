// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Configuration;
using LuxHPA.Player.Middleware;
using LuxHPA.Player.Outputs;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player.App;

/// <summary>
/// The run of the command line: the process services around the player
/// </summary>
public static class Runner
{
    #region Public methods

    /// <summary>
    /// Runs the player of <paramref name="config"/> until a termination signal or a fatal error, which it
    /// throws as a <see cref="PlayerException"/>. Stderr goes to the <c>-f</c> log file, the player id comes from
    /// the state directory, the <c>-P</c> PID file lives as long as the run, and the first termination signal stops
    /// it cleanly.
    /// </summary>
    /// <param name="config">The validated configuration of the command line</param>
    public static void Run(AppConfig config)
    {
        // From here on stderr, with the log and every error, goes to -f
        if (config.LogFile is { } path)
        {
            try
            {
                ProcessFiles.RedirectStderr(path);
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is UnauthorizedAccessException))
                    throw;
                Console.Error.Write($"error opening logfile {path}: {error.Message}\n");
                config.LogFile = null;
            }
        }
        if (config.Ignored.Count > 0)
            Console.Error.Write($"luxplayer: ignored arguments: {string.Join(' ', config.Ignored)}\n");
        config.PlayerId = PlayerIdentity.Load(PlayerIdentity.StateDirectory());
        using IDisposable? pidFile = config.PidFile is { } pid ? ProcessFiles.WritePid(pid) : null;
        using Signals signals = Signals.Install();
        Client.Run(config, null, ConfigSource.Server, new NativeDevices());
    }

    #endregion
}
