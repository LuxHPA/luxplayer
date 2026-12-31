// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// The two lanes of a session the server is ready for, and the <c>Welcome</c> that opened it
/// </summary>
/// <param name="Welcome">The <c>Welcome</c> of the session</param>
/// <param name="Control">The control lane</param>
/// <param name="Audio">The audio lane</param>
internal sealed record Lanes(ControlMessage.Welcome Welcome, Connection Control, Connection Audio)
{
    #region Static fields

    /// <summary>How often the handshake looks for the answer of the server</summary>
    private static readonly TimeSpan s_poll = TimeSpan.FromMilliseconds(10);

    #endregion

    #region Public methods

    /// <summary>
    /// Opens a session, or resumes <paramref name="session"/> with <paramref name="resume"/>: <c>Hello</c> and
    /// <c>Welcome</c> on the control lane, the audio lane attached to the session, then <c>SessionReady</c>, with the
    /// heartbeats answered meanwhile. What the server sends after <c>SessionReady</c> stays on the lanes
    /// </summary>
    /// <param name="client">The client the session belongs to</param>
    /// <param name="address">The URL of the control lane</param>
    /// <param name="window">The bytes a lane takes unread</param>
    /// <param name="session">The session to resume, null for a new session</param>
    /// <param name="resume">What the player holds of the session it resumes, null for a new session</param>
    /// <param name="abandon">Gives the attempt up</param>
    /// <returns>The lanes, null when the server did not resume the session</returns>
    public static Lanes? Open(
        Client client, Uri address, ulong window, SessionId? session, SessionResume? resume, CancellationToken abandon)
    {
        Connection? control = null;
        Connection? audio = null;

        try
        {
            ControlMessage.Welcome welcome;
            SessionId opened;
            ControlMessage message;
            long deadline;

            control = Connect(address, "control");
            control.Send(client.Hello(resume));
            welcome = Welcomed(Answer(control, Client.After(Client.HandshakeTimeout), abandon));
            if (session is { } lost && (!welcome.Resumed || welcome.Session != lost))
            {
                control.Dispose();
                return null;
            }
            opened = welcome.Session;
            audio = Connect(new Uri(address, PlayerPaths.Audio), "audio");
            audio.Send(new ControlMessage.AttachAudio { Session = opened, AudioToken = welcome.AudioToken });
            message = Answer(audio, Client.After(Client.HandshakeTimeout), abandon);
            if (message is not ControlMessage.AudioAttached attached || attached.Session != opened)
                throw ClientException.Network($"expected AudioAttached, received {message}");
            deadline = Client.After(Client.HandshakeTimeout);
            while (true)
            {
                message = Answer(control, deadline, abandon);
                if (message is ControlMessage.SessionReady ready && ready.Session == opened)
                    return new Lanes(welcome, control, audio);
                if (message is not ControlMessage.Heartbeat heartbeat || heartbeat.Session != opened)
                    throw ClientException.Network($"expected SessionReady, received {message}");
                control.Send(new ControlMessage.Heartbeat { Session = opened, Nonce = heartbeat.Nonce });
            }
        }
        catch
        {
            audio?.Dispose();
            control?.Dispose();
            throw;
        }

        Connection Connect(Uri lane, string name) =>
            Connection.Connect(lane, name, window, client.Config.Cookie, client.Config.CertificateCheck, abandon);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The <c>Welcome</c> the server answered <c>Hello</c> with, which must speak the protocol version of the player
    /// </summary>
    /// <param name="greeting">The answer of the server</param>
    /// <returns>The <c>Welcome</c></returns>
    private static ControlMessage.Welcome Welcomed(ControlMessage greeting)
    {
        if (greeting is ControlMessage.Welcome accepted)
        {
            if (accepted.ProtocolVersion != ProtocolVersion.Current)
            {
                throw new ClientException(ClientErrorKind.Rejected,
                    $"middleware protocol version {accepted.ProtocolVersion}, player protocol version {ProtocolVersion.Current}: " +
                    $"update the {(accepted.ProtocolVersion > ProtocolVersion.Current ? "player" : "server")}");
            }
            return accepted;
        }
        if (greeting is ControlMessage.Reject rejected)
            throw new ClientException(ClientErrorKind.Rejected, $"middleware rejected player ({rejected.Code}): {rejected.Message}")
            {
                Rejection = rejected.Code,
            };
        throw ClientException.Network($"expected Welcome, received {greeting}");
    }

    /// <summary>
    /// The next control message on <paramref name="lane"/>
    /// </summary>
    /// <param name="lane">The lane</param>
    /// <param name="deadline">The <see cref="System.Diagnostics.Stopwatch"/> timestamp the message must come by</param>
    /// <param name="abandon">Gives the wait up</param>
    /// <returns>The message</returns>
    private static ControlMessage Answer(Connection lane, long deadline, CancellationToken abandon)
    {
        while (true)
        {
            if (Shutdown.Stopping)
                throw ClientException.Shutdown();
            if (lane.Next() is { } frame)
                return frame.Control ?? throw ClientException.Network("audio before the session was ready");
            if (abandon.IsCancellationRequested)
                throw ClientException.Network("resume given up");
            if (Client.Passed(deadline))
                throw ClientException.Network("handshake timeout");
            abandon.WaitHandle.WaitOne(s_poll);
        }
    }

    #endregion
}
