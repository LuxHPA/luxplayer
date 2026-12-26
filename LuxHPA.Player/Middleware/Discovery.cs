// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Discovery;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// Finds the LuxDSP server of the local network for a player started without <c>-w</c>
/// </summary>
internal static class Discovery
{
    #region Static fields

    /// <summary>The pause before the next request after one that found no server to connect to</summary>
    private static readonly TimeSpan s_retry = TimeSpan.FromSeconds(5);

    #endregion

    #region Public methods

    /// <summary>
    /// Asks until one server alone answers with the protocol version of the player, and gives its control lane.
    /// Several servers, or one of another version, are logged and the player asks again every 5 s: it connects to
    /// none of them. Each outcome is logged when it differs from the one before
    /// </summary>
    /// <returns>The URL of the control lane, null at a termination signal</returns>
    public static Uri? Find()
    {
        string? reported = null;

        while (!Shutdown.Stopping)
        {
            List<DiscoveredServer> found = DiscoverySearch.Ask(
                () => Shutdown.Stopping, message => Log.Write(LogComponent.Middleware, LogLevel.Debug, $"{message}"));
            string outcome;
            LogLevel level = LogLevel.Warn;

            if (Shutdown.Stopping)
                return null;
            if (found.Count == 1 && found[0].Answer.ProtocolVersion == ProtocolVersion.Current)
            {
                Log.Write(LogComponent.Middleware, LogLevel.Info, $"LuxDSP {found[0]} found");
                return Client.ControlAddress($"{found[0].Address}:{found[0].Answer.Port}");
            }
            if (found.Count == 0)
            {
                outcome = $"no LuxDSP answered on the local network";
                level = LogLevel.Info;
            }
            else if (found.Count == 1)
            {
                outcome = $"LuxDSP {found[0]} speaks protocol version {found[0].Answer.ProtocolVersion}, the player " +
                          $"{ProtocolVersion.Current}: update the {(found[0].Answer.ProtocolVersion > ProtocolVersion.Current ? "player" : "server")}";
            }
            else
            {
                outcome = $"several LuxDSP answered, the player connects to none: {string.Join(", ", found)}; start it with -w";
            }
            if (outcome != reported)
                Log.Write(LogComponent.Middleware, level, $"{outcome}; asking again every {s_retry.TotalSeconds:0} s");
            reported = outcome;
            long retry = Client.After(s_retry);
            while (!Shutdown.Stopping && !Client.Passed(retry))
                Wakeup.Wait(retry);
        }
        return null;
    }

    #endregion
}
