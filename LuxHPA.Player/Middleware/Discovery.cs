// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Discovery;
using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// Finds the LuxDSP server of the local network for a player started without <c>-w</c>: a request goes to the
/// broadcast address of each active IPv4 interface and to 255.255.255.255, and the servers answer the sender
/// </summary>
internal static class Discovery
{
    #region Static fields

    /// <summary>How long the answers to a request are collected</summary>
    private static readonly TimeSpan s_collect = TimeSpan.FromSeconds(1);

    /// <summary>The pause before the next request after one that found no server to connect to</summary>
    private static readonly TimeSpan s_retry = TimeSpan.FromSeconds(5);

    /// <summary>The longest a wait for an answer goes without looking at a termination signal</summary>
    private static readonly TimeSpan s_poll = TimeSpan.FromMilliseconds(100);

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
            List<Found> found = Ask();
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

    #region Private methods

    /// <summary>
    /// Sends a request and collects the answers for 1 s, one for each server, known by its name and its port: a server
    /// reached through several interfaces answers each request, from the address of each, and the first one counts
    /// </summary>
    /// <returns>The servers that answered</returns>
    private static List<Found> Ask()
    {
        using Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        byte[] request = new DiscoverRequest().ToBytes();
        byte[] buffer = new byte[2048];
        List<Found> found = new List<Found>();
        long deadline = Client.After(s_collect);

        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        foreach (IPAddress broadcast in Broadcasts())
        {
            try
            {
                socket.SendTo(request, new IPEndPoint(broadcast, DiscoverRequest.Port));
            }
            catch (SocketException failed)
            {
                Log.Write(LogComponent.Middleware, LogLevel.Debug, $"discovery request to {broadcast}: {failed.Message}");
            }
        }
        while (!Shutdown.Stopping && !Client.Passed(deadline))
        {
            EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
            int received;

            if (!socket.Poll(s_poll, SelectMode.SelectRead))
                continue;
            try
            {
                received = socket.ReceiveFrom(buffer, ref sender);
            }
            catch (SocketException failed)
            {
                // An ICMP refusal of one of the requests, on the platforms that report it on the socket
                Log.Write(LogComponent.Middleware, LogLevel.Debug, $"discovery answer: {failed.Message}");
                continue;
            }
            if (DiscoverAnswer.Read(buffer.AsSpan(0, received)) is not { } answer)
                continue;
            // The control lane of a server found by IPv4 broadcast listens on IPv4
            if (answer.Address is { } given && IPAddress.Parse(given).AddressFamily != AddressFamily.InterNetwork)
            {
                Log.Write(LogComponent.Middleware, LogLevel.Debug, $"discovery answer of {answer.Name} with the address {given} left out: not IPv4");
                continue;
            }
            string address = answer.Address ?? ((IPEndPoint)sender).Address.ToString();
            if (!found.Any(known => known.Answer.Name == answer.Name && known.Answer.Port == answer.Port))
                found.Add(new Found(answer, address));
        }
        return found;
    }

    /// <summary>
    /// The broadcast addresses of the active IPv4 interfaces, and 255.255.255.255
    /// </summary>
    /// <returns>The addresses, without repeats</returns>
    private static IEnumerable<IPAddress> Broadcasts()
    {
        HashSet<IPAddress> broadcasts = new HashSet<IPAddress> { IPAddress.Broadcast };

        foreach (NetworkInterface network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (UnicastIPAddressInformation unicast in network.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.PrefixLength is <= 0 or >= 32)
                    continue;
                byte[] address = unicast.Address.GetAddressBytes();
                BinaryPrimitives.WriteUInt32BigEndian(address,
                    BinaryPrimitives.ReadUInt32BigEndian(address) | (uint.MaxValue >> unicast.PrefixLength));
                broadcasts.Add(new IPAddress(address));
            }
        }
        return broadcasts;
    }

    #endregion

    #region Nested types

    /// <summary>
    /// A server that answered
    /// </summary>
    /// <param name="Answer">Its answer</param>
    /// <param name="Address">The address its control lane listens on: the one of its answer, or the one it answered
    /// from</param>
    private sealed record Found(DiscoverAnswer Answer, string Address)
    {
        /// <inheritdoc />
        public override string ToString() => $"{this.Answer.Name} at {this.Address}:{this.Answer.Port}";
    }

    #endregion
}
