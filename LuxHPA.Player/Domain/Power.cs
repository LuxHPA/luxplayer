// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace LuxHPA.Player.Domain;

/// <summary>
/// Power state of the output at startup
/// </summary>
internal enum InitialPower
{
    /// <summary>
    /// The output is closed until playback is wanted
    /// </summary>
    Off,
    /// <summary>
    /// The output is logically on and held
    /// </summary>
    Stopped,
}

/// <summary>
/// Output power setup: the initial state, the time the player counts as stopped from, and the idle timeout
/// </summary>
/// <param name="Initial">Power state at startup</param>
/// <param name="StopTime">Time the player counts as stopped from; the idle timeout runs from here</param>
/// <param name="IdleTimeout">How long a stopped, held output stays open, in nanoseconds: it closes once the time
/// since the stop strictly exceeds this duration. Zero keeps it open.</param>
internal readonly record struct PowerConfig(InitialPower Initial, MonotonicTime StopTime, ulong IdleTimeout);

/// <summary>
/// What a power request asks of the endpoint owner
/// </summary>
internal enum EndpointPowerAction
{
    /// <summary>
    /// Open the output selected in the configuration
    /// </summary>
    OpenSelected,
    /// <summary>
    /// Close the open output
    /// </summary>
    Close,
}

/// <summary>
/// Power request to the endpoint owner, together with the invalidation that moves the renderer to the new endpoint
/// epoch
/// </summary>
/// <param name="Target">Invalidation moving the renderer to the new endpoint epoch</param>
/// <param name="Action">Whether to open or close the output</param>
internal readonly record struct EndpointPowerRequest(InvalidationRequest Target, EndpointPowerAction Action);

/// <summary>
/// Hands power requests to the endpoint owner
/// </summary>
internal interface IEndpointPowerPort
{
    /// <summary>
    /// Sends a power request
    /// </summary>
    /// <param name="request">The request to send</param>
    /// <returns>False while an earlier request is still pending</returns>
    bool TrySend(EndpointPowerRequest request);
}

/// <summary>
/// What became of a hold received while the output was off: sent to the renderer with <paramref name="Sequence"/>
/// once the output opened, or, when the sequence is null, dropped without effect
/// </summary>
/// <param name="Sequence">Sequence the hold was sent with; null when it was dropped</param>
internal readonly record struct OffHoldAdmission(CommandSeq? Sequence);

/// <summary>
/// Why the controller refused or could not progress an output power step
/// </summary>
internal enum PowerErrorKind
{
    /// <summary>
    /// Power control was never configured
    /// </summary>
    Disabled,
    /// <summary>
    /// An open or close is in flight, or admission is closed by a barrier; it is transient
    /// </summary>
    Busy,
    /// <summary>
    /// The step does not fit the current state, such as an acknowledgement that does not match the dispatched
    /// request
    /// </summary>
    Phase,
    /// <summary>
    /// The token, receipt or owner belongs to another pool or renderer
    /// </summary>
    WrongPool,
    /// <summary>
    /// The given time is earlier than the stop time or than a time already seen
    /// </summary>
    Clock,
    /// <summary>
    /// The endpoint epoch has no next value
    /// </summary>
    EpochExhausted,
    /// <summary>
    /// The control owner refused the step, or its context does not match
    /// </summary>
    Control,
}

/// <summary>
/// Why the controller refused or could not progress an output power step, with the control owner's reason for
/// <see cref="PowerErrorKind.Control"/>
/// </summary>
/// <param name="Kind">Why the step was refused</param>
/// <param name="Control">The control owner's reason, for <see cref="PowerErrorKind.Control"/></param>
internal readonly record struct PowerError(PowerErrorKind Kind, ControlError Control)
{
    /// <summary>
    /// An error without a reason of the control owner
    /// </summary>
    /// <param name="kind">Why the step was refused</param>
    /// <returns>The error</returns>
    public static PowerError Of(PowerErrorKind kind) => new PowerError(kind, default);

    /// <summary>
    /// The control owner refused the step
    /// </summary>
    /// <param name="error">The control owner's reason</param>
    /// <returns>The error</returns>
    public static PowerError FromControl(ControlError error) => new PowerError(PowerErrorKind.Control, error);
}

/// <summary>
/// Result of one attempt to send a pending command
/// </summary>
internal enum IngressDispatch
{
    /// <summary>
    /// No command was pending
    /// </summary>
    Idle,
    /// <summary>
    /// The receiver was full; the command stays pending
    /// </summary>
    Full,
    /// <summary>
    /// The command was sent
    /// </summary>
    Accepted,
    /// <summary>
    /// The command stopped applying and was dropped
    /// </summary>
    Withdrawn,
}

/// <summary>
/// Why the controller refused an ingress value or could not be built. It is transient: the same value can be offered
/// again later.
/// </summary>
internal enum IngressError
{
    /// <summary>
    /// A slot is taken, a step is in progress, or admission is closed by a barrier
    /// </summary>
    Busy,
    /// <summary>
    /// The controller was built on a ledger that already admitted a ticket
    /// </summary>
    LedgerUsed,
    /// <summary>
    /// The value does not fit the current state of the controller
    /// </summary>
    Phase,
}

/// <summary>
/// How a receipt was taken: newly accepted, or recognised as one already accepted, which changes nothing
/// </summary>
internal enum IngressDisposition
{
    /// <summary>
    /// Taken for the first time
    /// </summary>
    Accepted,
    /// <summary>
    /// Identical to one already taken; nothing changed
    /// </summary>
    Duplicate,
}
