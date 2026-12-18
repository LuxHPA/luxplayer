// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Session;

/// <summary>
/// Kind of <see cref="SessionError"/>
/// </summary>
internal enum SessionErrorKind
{
    /// <summary>
    /// Invalidation sequence numbers or another identity range are used up
    /// </summary>
    IdentityExhausted,

    /// <summary>
    /// The controller refused an output command or configuration change
    /// </summary>
    Output,

    /// <summary>
    /// A barrier could not be requested, progressed or taken
    /// </summary>
    Barrier,

    /// <summary>
    /// The controller refused or could not progress an output power step
    /// </summary>
    Power,
}

/// <summary>
/// Why a playback model call was refused or failed, with the controller's own reason
/// </summary>
internal readonly record struct SessionError
{
    #region Constructor

    /// <summary>
    /// An error of <paramref name="kind"/>, with the reason that belongs to that kind
    /// </summary>
    /// <param name="kind">What failed</param>
    /// <param name="output">The controller's reason, for <see cref="SessionErrorKind.Output"/></param>
    /// <param name="barrier">The barrier's reason, for <see cref="SessionErrorKind.Barrier"/></param>
    /// <param name="power">The power step's reason, for <see cref="SessionErrorKind.Power"/></param>
    private SessionError(SessionErrorKind kind, OutputError output, BarrierError barrier, PowerError power)
    {
        this.Kind = kind;
        this.Output = output;
        this.Barrier = barrier;
        this.Power = power;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// The controller refused an output command or configuration change
    /// </summary>
    /// <param name="error">The controller's reason</param>
    /// <returns>The error of kind <see cref="SessionErrorKind.Output"/></returns>
    public static SessionError FromOutput(OutputError error) =>
        new SessionError(SessionErrorKind.Output, error, default, default);

    /// <summary>
    /// A barrier could not be requested, progressed or taken
    /// </summary>
    /// <param name="error">The barrier's reason</param>
    /// <returns>The error of kind <see cref="SessionErrorKind.Barrier"/></returns>
    public static SessionError FromBarrier(BarrierError error) =>
        new SessionError(SessionErrorKind.Barrier, default, error, default);

    /// <summary>
    /// The controller refused or could not progress an output power step
    /// </summary>
    /// <param name="error">The power step's reason</param>
    /// <returns>The error of kind <see cref="SessionErrorKind.Power"/></returns>
    public static SessionError FromPower(PowerError error) =>
        new SessionError(SessionErrorKind.Power, default, default, error);

    #endregion

    #region Properties

    /// <summary>
    /// Invalidation sequence numbers are used up
    /// </summary>
    public static SessionError IdentityExhausted =>
        new SessionError(SessionErrorKind.IdentityExhausted, default, default, default);

    /// <summary>
    /// What failed
    /// </summary>
    public SessionErrorKind Kind { get; }

    /// <summary>
    /// The controller's reason, for <see cref="SessionErrorKind.Output"/>
    /// </summary>
    public OutputError Output { get; }

    /// <summary>
    /// The barrier's reason, for <see cref="SessionErrorKind.Barrier"/>
    /// </summary>
    public BarrierError Barrier { get; }

    /// <summary>
    /// The power step's reason, for <see cref="SessionErrorKind.Power"/>
    /// </summary>
    public PowerError Power { get; }

    #endregion
}
