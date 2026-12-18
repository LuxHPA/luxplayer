// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// The validated limits of the control queues. Allocation waits for
/// <see cref="Split"/>, so the split parts stay outside execution scopes.
/// </summary>
internal sealed class ControlStorage
{
    #region Fields

    /// <summary>
    /// The limits the queues are allocated with
    /// </summary>
    private readonly ValidatedControlLimits _limits;

    #endregion

    #region Constructor

    /// <summary>
    /// Storage for queues of the validated <paramref name="limits"/>
    /// </summary>
    private ControlStorage(ValidatedControlLimits limits) => this._limits = limits;

    #endregion

    #region Public methods

    /// <summary>
    /// Validates the limits; fails as <see cref="ControlLimits.Validate"/>
    /// </summary>
    public static LayoutError? Create(ControlLimits limits, out ControlStorage storage)
    {
        storage = null!;
        if (limits.Validate(out ValidatedControlLimits validated) is { } error)
            return error;
        storage = new ControlStorage(validated);
        return null;
    }

    /// <summary>
    /// Allocates the control queues (non-RT). The parts own both ends of all four, as
    /// <see cref="PoolParts"/> owns the pool endpoints.
    /// </summary>
    public ControlParts Split() => new ControlParts(this._limits);

    #endregion
}

/// <summary>
/// Both ends of the control queues. They stay here while <see cref="Wrap"/> lends them
/// to a <see cref="ControlOwner"/> and an executor, so no queue is released on the real-time
/// path. A split can be wrapped once. The parts are also the identity that ties a control owner,
/// its executor and their receipts together.
/// </summary>
internal sealed class ControlParts
{
    #region Fields

    /// <summary>
    /// The parts were wrapped
    /// </summary>
    private bool _used;

    #endregion

    #region Constructor

    /// <summary>
    /// Allocates the four control queues of <paramref name="limits"/>
    /// </summary>
    internal ControlParts(ValidatedControlLimits limits)
    {
        this.Work = limits.Work;
        this.Normal = new SpscQueue<OrderedControl>(limits.Capacity);
        this.Requests = new SpscQueue<InvalidationRequest>(1);
        this.Acks = new SpscQueue<InvalidationAck>(1);
        this.Observations = new SpscQueue<OutputObservation>(1);
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Pairs the renderer with a <see cref="ControlOwner"/> for the control thread and
    /// returns it <see cref="Parked"/>. The parts are wrapped once: a second call is refused
    /// and leaves the renderer with the caller, unchanged.
    /// </summary>
    public ControlError? Wrap(Renderer renderer, out ControlOwner owner, out Parked parked)
    {
        owner = null!;
        parked = default;
        if (this._used)
            return ControlError.Of(ControlErrorKind.AlreadyWrapped);
        renderer.WrapContext(out ControlContext context, out CommandSeq? admitted, out CommandSeq? cutoff);
        this._used = true;
        owner = new ControlOwner(this, renderer.PoolIdentity, context, admitted, cutoff);
        parked = new Parked(new Executor(this, renderer));
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// Most records one pump processes
    /// </summary>
    internal ulong Work { get; }

    /// <summary>
    /// Ordinary commands, from the owner to the executor
    /// </summary>
    internal SpscQueue<OrderedControl> Normal { get; }

    /// <summary>
    /// Invalidation requests, from the owner to the executor
    /// </summary>
    internal SpscQueue<InvalidationRequest> Requests { get; }

    /// <summary>
    /// Invalidation acknowledgements, from the executor to the owner
    /// </summary>
    internal SpscQueue<InvalidationAck> Acks { get; }

    /// <summary>
    /// Observations, from the executor to the owner
    /// </summary>
    internal SpscQueue<OutputObservation> Observations { get; }

    #endregion
}

/// <summary>
/// The executor and the pool that issued a receipt
/// </summary>
/// <param name="Identity">The control parts of the issuing executor</param>
/// <param name="Pool">The pool of the issuing renderer</param>
internal readonly record struct ReceiptOrigin(ControlParts Identity, PoolIdentity Pool)
{
    /// <summary>
    /// The receipt was issued by the executor and pool of <paramref name="owner"/>
    /// </summary>
    public bool Matches(ControlOwner owner) =>
        ReferenceEquals(this.Identity, owner.Identity) && owner.BelongsTo(this.Pool);
}

/// <summary>
/// Receipt that power state was initialized. Receipts like this one record what the
/// software state machine did; native quiescence is up to the backend. Only a
/// <see cref="Parked"/> issues them.
/// </summary>
/// <param name="Origin">The executor and pool that issued the receipt</param>
/// <param name="Context">The owner's context when the receipt was issued</param>
/// <param name="Config">The power configuration applied</param>
internal readonly record struct PowerInitialized(ReceiptOrigin Origin, ControlContext Context, PowerConfig Config);

/// <summary>
/// Receipt that a power request (close, or open of the selected endpoint) was
/// applied
/// </summary>
/// <param name="Origin">The executor and pool that issued the receipt</param>
/// <param name="Context">The owner's context when the receipt was issued</param>
/// <param name="Request">The power request applied</param>
internal readonly record struct EndpointPowerAck(ReceiptOrigin Origin, ControlContext Context, EndpointPowerRequest Request);

/// <summary>
/// Receipt that opening the selected endpoint failed, usable once. The native owner first
/// finishes cleanup and stops all native accesses, then takes back <see cref="Parked"/>; the
/// receipt records software state only.
/// </summary>
/// <param name="Origin">The executor and pool that issued the receipt</param>
/// <param name="Context">The owner's context when the receipt was issued</param>
/// <param name="Request">The open request that failed</param>
internal readonly record struct EndpointOpenFailed(ReceiptOrigin Origin, ControlContext Context, EndpointPowerRequest Request);

/// <summary>
/// Receipt that a reconfigured endpoint was bound for an endpoint change
/// </summary>
/// <param name="Origin">The executor and pool that issued the receipt</param>
/// <param name="Context">The owner's context when the receipt was issued</param>
/// <param name="Change">The endpoint change the binding answers</param>
internal readonly record struct EndpointChangeAck(ReceiptOrigin Origin, ControlContext Context, EndpointChange Change);

/// <summary>
/// Control-thread side of a wrapped renderer and the only producer of its control queues:
/// the endpoint owner's channel for ordered controls and invalidations. Only plain values cross
/// it; callbacks and native handles stay on the endpoint side. <see cref="Context"/> is the copy
/// agreed through the protocol; the renderer is never read concurrently.
/// </summary>
internal sealed class ControlOwner
{
    #region Fields

    /// <summary>
    /// The pool of the wrapped renderer
    /// </summary>
    private readonly PoolIdentity _pool;

    /// <summary>
    /// Backing field of <see cref="Context"/>
    /// </summary>
    private ControlContext _context;

    #endregion

    #region Constructor

    /// <summary>
    /// The owner of <paramref name="identity"/>, starting from the renderer's context, admitted
    /// sequence and cutoff
    /// </summary>
    internal ControlOwner(
        ControlParts identity, PoolIdentity pool, ControlContext context, CommandSeq? admitted, CommandSeq? cutoff)
    {
        this.Identity = identity;
        this._pool = pool;
        this._context = context;
        this.AdmittedSequence = admitted;
        this.Cutoff = cutoff;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// The owner's renderer reads <paramref name="other"/>
    /// </summary>
    public bool BelongsTo(PoolIdentity other) => ReferenceEquals(this._pool, other);

    /// <summary>
    /// Pops the next observation published by the executor, leaving the owner's context as
    /// it is. A valid front availability turns unknown if a cancellation ran since it was
    /// captured.
    /// </summary>
    public OutputObservation? PollObservation()
    {
        CancellationStamp before = this._pool.CancellationStamp();
        if (!this.Identity.Observations.TryPop(out OutputObservation observation))
            return null;
        CancellationStamp after = this._pool.CancellationStamp();
        if (observation.Availability.AsValid is { } front
            && (!before.Quiet || before != after || front.Cancellation != before))
        {
            observation = observation with
            {
                Availability = FrontAvailability.Unknown(
                    before.Poisoned || after.Poisoned ? FrontUnknown.Poisoned : FrontUnknown.Cancellation),
            };
        }
        return observation;
    }

    /// <summary>
    /// Queues an ordered control; a refused control stays with the caller and the error
    /// says why
    /// </summary>
    public ControlError? TrySend(OrderedControl command)
    {
        if (!this.AdmissionOpen)
            return ControlError.Of(ControlErrorKind.Closed);
        if (command.Playback != this._context.Playback)
            return ControlError.Of(ControlErrorKind.PlaybackEpoch);
        if ((this.AdmittedSequence is { } admitted && command.Sequence.Value <= admitted.Value)
            || (this.Cutoff is { } cutoff && command.Sequence.Value <= cutoff.Value))
            return ControlError.Of(ControlErrorKind.StaleSequence);
        if (command.Action.Kind == OrderedActionKind.Execution
            && (command.Action.Execution.Kind == ExecutionActionKind.PauseFor || command.Action.Execution.Kind == ExecutionActionKind.Skip)
            && command.Action.Execution.Frames.Origin != this._context.Binding)
            return ControlError.Of(ControlErrorKind.Binding);
        if (!this.Identity.Normal.TryPush(command))
            return ControlError.Of(ControlErrorKind.Full);
        this.AdmittedSequence = command.Sequence;
        return null;
    }

    /// <summary>
    /// Requests an invalidation. While one request is in flight, a newer one waits,
    /// replacing any request waiting before it. Requests must not go backwards in identity,
    /// epochs or cutoff.
    /// </summary>
    public ControlError? Invalidate(InvalidationRequest request, out InvalidationAdmission admission)
    {
        admission = default;
        if (this.Requested is { } last)
        {
            if (request.Id == last.Id)
            {
                if (request != last)
                    return ControlError.Of(ControlErrorKind.ConflictingRequest);
                admission = InvalidationAdmission.Duplicate;
                return null;
            }
            if (request.Id.Value < last.Id.Value
                || request.Playback.Value < last.Playback.Value
                || request.Endpoint.Value < last.Endpoint.Value
                || request.Cutoff.CompareOptional(last.Cutoff) < 0)
                return ControlError.Of(ControlErrorKind.Regression);
        }
        if (request.Playback.Value < this._context.Playback.Value
            || request.Endpoint.Value < this._context.Endpoint.Value
            || request.Cutoff.CompareOptional(this.Cutoff) < 0
            || request.Cutoff.CompareOptional(this.AdmittedSequence) < 0)
            return ControlError.Of(ControlErrorKind.Regression);
        // All checks run before anything changes. With one request in flight at most, the
        // one-slot request queue is free again after its ACK; a newer request waits in
        // `Pending`, replacing any older one.
        if (this.InFlight is null)
        {
            if (!this.Identity.Requests.TryPush(request))
                return ControlError.Of(ControlErrorKind.Protocol);
            this.InFlight = request;
        }
        else
        {
            this.Pending = request;
        }
        this.Requested = request;
        this.Cutoff = request.Cutoff;
        admission = this.Pending is not null ? InvalidationAdmission.Pending : InvalidationAdmission.Published;
        return null;
    }

    /// <summary>
    /// Publishes the waiting invalidation request once none is in flight
    /// </summary>
    public ControlError? Progress()
    {
        if (this.InFlight is null && this.Pending is { } request)
        {
            if (!this.Identity.Requests.TryPush(request))
                return ControlError.Of(ControlErrorKind.Protocol);
            this.Pending = null;
            this.InFlight = request;
        }
        return null;
    }

    /// <summary>
    /// Takes the renderer's acknowledgement of the request in flight, if any, adopts its
    /// epochs and publishes the next waiting request
    /// </summary>
    public ControlError? PollAck(out InvalidationAck? taken)
    {
        taken = null;
        if (!this.Identity.Acks.TryPeek(out InvalidationAck ack))
            return null;
        if (this.InFlight != ack.Request || (this.LastAck is { } last && ack.Request.Id.Value <= last.Request.Id.Value))
            return ControlError.Of(ControlErrorKind.Protocol);
        if (!this.Identity.Acks.TryPop(out _))
            throw new InvalidOperationException("peeked ACK");
        if (ack.Request.Endpoint != this._context.Endpoint)
            this._context = this._context with { Binding = null };
        this._context = this._context with { Playback = ack.Request.Playback, Endpoint = ack.Request.Endpoint };
        this.LastAck = ack;
        this.InFlight = null;
        if (this.Progress() is { } error)
            return error;
        taken = ack;
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The control parts this owner was wrapped from
    /// </summary>
    internal ControlParts Identity { get; }

    /// <summary>
    /// Context (playback epoch, endpoint epoch, binding) confirmed by the last
    /// acknowledgement or binding. Acknowledging a move to another endpoint epoch clears the
    /// binding.
    /// </summary>
    public ControlContext Context
    {
        get => this._context;
        internal set => this._context = value;
    }

    /// <summary>
    /// Sequence of the last ordinary command pushed to the executor
    /// </summary>
    public CommandSeq? AdmittedSequence { get; private set; }

    /// <summary>
    /// Cutoff of the latest invalidation requested: commands at or below it are refused at
    /// admission, and the executor discards those still queued
    /// </summary>
    public CommandSeq? Cutoff { get; private set; }

    /// <summary>
    /// Latest invalidation acknowledgement taken from the executor
    /// </summary>
    public InvalidationAck? LastAck { get; private set; }

    /// <summary>
    /// Latest invalidation requested, whether published, in flight or pending
    /// </summary>
    public InvalidationRequest? Requested { get; private set; }

    /// <summary>
    /// Invalidation published to the executor and not yet acknowledged; at most one at a
    /// time
    /// </summary>
    public InvalidationRequest? InFlight { get; private set; }

    /// <summary>
    /// Newest invalidation waiting for the one in flight to be acknowledged; a later
    /// request replaces it
    /// </summary>
    public InvalidationRequest? Pending { get; private set; }

    /// <summary>
    /// True when ordinary commands are admitted: the endpoint is bound and no
    /// invalidation is in flight or pending
    /// </summary>
    public bool AdmissionOpen => this.InFlight is null && this.Pending is null && this._context.Binding is not null;

    #endregion
}
