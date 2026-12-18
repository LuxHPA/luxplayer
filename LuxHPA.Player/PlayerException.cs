// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player;

/// <summary>
/// A failure that stops the command: its message is what the user reads after <c>luxplayer: </c>
/// </summary>
public sealed class PlayerException : Exception
{
    #region Constructor

    /// <summary>
    /// A failure with the message the user reads
    /// </summary>
    /// <param name="message">The message, without the <c>luxplayer: </c> prefix</param>
    public PlayerException(string message)
        : base(message)
    {
    }

    #endregion

    #region Properties

    /// <summary>
    /// Why the server refused the player, when its refusal ended the player
    /// </summary>
    public RejectCode? Rejection { get; init; }

    /// <summary>
    /// The server answered the WebSocket upgrade with 401 or 403: the session it requires is missing or no longer
    /// valid, so the <c>Cookie</c> of <see cref="Configuration.AppConfig.Cookie"/> needs a new session before the
    /// player starts again
    /// </summary>
    public bool SessionRefused { get; init; }

    #endregion
}
