// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Outputs;

/// <summary>
/// Latest invalidation seen by the client. A request carries the stamp taken when it was
/// sent; the owner answers with <see cref="OutputStatus.Volume"/> to a request whose stamp no
/// longer matches, so a revoked request never reaches the hardware.
/// </summary>
internal sealed class VolumeRevocation
{
    #region Fields

    /// <summary>
    /// The latest invalidation recorded
    /// </summary>
    private ulong _id;

    /// <summary>
    /// Whether any invalidation was recorded
    /// </summary>
    private bool _initialized;

    #endregion

    #region Public methods

    /// <summary>
    /// Records <paramref name="invalidation"/> as the latest one
    /// </summary>
    /// <param name="invalidation">The invalidation</param>
    public void Revoke(InvalidationSeq invalidation)
    {
        Volatile.Write(ref this._id, invalidation.Value);
        Volatile.Write(ref this._initialized, true);
    }

    #endregion

    #region Properties

    /// <summary>
    /// Whether any invalidation was recorded, and the latest one
    /// </summary>
    public VolumeStamp Stamp => new VolumeStamp(Volatile.Read(ref this._initialized), Volatile.Read(ref this._id));

    #endregion
}

/// <summary>
/// The invalidation stamp a request was sent under
/// </summary>
/// <param name="Initialized">Some invalidation was recorded</param>
/// <param name="Invalidation">The latest invalidation recorded</param>
internal readonly record struct VolumeStamp(bool Initialized, ulong Invalidation);

/// <summary>
/// A hardware-volume request with the stamp it was sent under
/// </summary>
/// <param name="Request">The request</param>
/// <param name="Stamp">The invalidation stamp it was sent under</param>
internal readonly record struct StampedVolumeRequest(HardwareVolumeRequest Request, VolumeStamp Stamp);

/// <summary>
/// Reactor side of the hardware-volume exchange with a native output owner, handed to
/// the engine as its <see cref="IHardwareVolumePort"/>: one request and one result in flight,
/// over single-slot rings. <see cref="Exchange"/> sends a request when none is outstanding and
/// returns the result once the owner has applied it
/// </summary>
internal sealed class VolumeClient : IHardwareVolumePort
{
    #region Fields

    /// <summary>
    /// The requests to the owner
    /// </summary>
    private readonly SpscQueue<StampedVolumeRequest> _requests;

    /// <summary>
    /// The latest invalidation, which stamps each request
    /// </summary>
    private readonly VolumeRevocation _revocation;

    /// <summary>
    /// The results of the owner
    /// </summary>
    private readonly SpscQueue<HardwareVolumeResult> _results;

    /// <summary>
    /// The request sent and not yet answered
    /// </summary>
    private HardwareVolumeRequest? _outstanding;

    /// <summary>
    /// The result of the last request answered
    /// </summary>
    private HardwareVolumeResult? _completed;

    #endregion

    #region Constructor

    /// <summary>
    /// The client of <paramref name="requests"/> and <paramref name="results"/>, stamped by
    /// <paramref name="revocation"/>
    /// </summary>
    /// <param name="requests">The requests to the owner</param>
    /// <param name="revocation">The latest invalidation</param>
    /// <param name="results">The results of the owner</param>
    private VolumeClient(
        SpscQueue<StampedVolumeRequest> requests, VolumeRevocation revocation, SpscQueue<HardwareVolumeResult> results)
    {
        this._requests = requests;
        this._revocation = revocation;
        this._results = results;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// A connected client and server with no invalidation recorded
    /// </summary>
    /// <param name="server">The connected server</param>
    /// <returns>The connected client</returns>
    public static VolumeClient Connect(out VolumeServer server)
    {
        SpscQueue<StampedVolumeRequest> requests = new SpscQueue<StampedVolumeRequest>(1);
        SpscQueue<HardwareVolumeResult> results = new SpscQueue<HardwareVolumeResult>(1);
        VolumeRevocation revocation = new VolumeRevocation();
        server = new VolumeServer(requests, results, revocation);
        return new VolumeClient(requests, revocation, results);
    }

    /// <inheritdoc/>
    public void Revoke(InvalidationSeq invalidation) => this._revocation.Revoke(invalidation);

    /// <inheritdoc/>
    public HardwareVolumeResult? Exchange(HardwareVolumeRequest request)
    {
        if (this._completed is { } done && done.Request == request)
            return done;
        if (this._results.TryPop(out HardwareVolumeResult result) && this._outstanding == result.Request)
        {
            this._outstanding = null;
            this._completed = result;
        }
        if (this._completed is { } now && now.Request == request)
            return now;
        if (this._outstanding is null && this._requests.TryPush(new StampedVolumeRequest(request, this._revocation.Stamp)))
            this._outstanding = request;
        return null;
    }

    #endregion
}

/// <summary>
/// Owner side of the hardware-volume exchange
/// </summary>
internal sealed class VolumeServer
{
    #region Fields

    /// <summary>
    /// The requests of the client
    /// </summary>
    private readonly SpscQueue<StampedVolumeRequest> _requests;

    /// <summary>
    /// The results to the client
    /// </summary>
    private readonly SpscQueue<HardwareVolumeResult> _results;

    /// <summary>
    /// The latest invalidation, which a request's stamp must match
    /// </summary>
    private readonly VolumeRevocation _revocation;

    #endregion

    #region Constructor

    /// <summary>
    /// The owner side of <paramref name="requests"/> and <paramref name="results"/>, stamped by
    /// <paramref name="revocation"/>
    /// </summary>
    /// <param name="requests">The requests of the client</param>
    /// <param name="results">The results to the client</param>
    /// <param name="revocation">The latest invalidation</param>
    public VolumeServer(
        SpscQueue<StampedVolumeRequest> requests, SpscQueue<HardwareVolumeResult> results, VolumeRevocation revocation)
    {
        this._requests = requests;
        this._results = results;
        this._revocation = revocation;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Applies at most one pending request with <paramref name="apply"/> and publishes
    /// its result; returns whether a request was served. A request whose stamp differs from the latest invalidation
    /// is answered with <see cref="OutputStatus.Volume"/> without <paramref name="apply"/>. Runs
    /// on the native owner thread.
    /// </summary>
    /// <param name="apply">Applies a request to the hardware</param>
    /// <returns>Whether a request was served</returns>
    public bool Service(Func<HardwareVolumeRequest, HardwareVolumeResult> apply)
    {
        if (this._results.FreeSlots == 0 || !this._requests.TryPop(out StampedVolumeRequest pending))
            return false;
        HardwareVolumeResult result;
        if (pending.Stamp == this._revocation.Stamp)
        {
            result = apply(pending.Request);
            // Without the open stream it was sent for, nothing of it plays
            if (result.Error == OutputStatus.Volume)
                Log.Write(LogComponent.Output, LogLevel.Debug, $"hardware volume not applied: no stream open for it");
            else if (result.Error is { } error)
                Log.Write(LogComponent.Output, LogLevel.Warn, $"hardware volume not applied: {error}; playback continues");
        }
        else
        {
            result = new HardwareVolumeResult(pending.Request, null, OutputStatus.Volume);
        }
        // Capacity was checked and this is the sole producer
        if (!this._results.TryPush(result))
            throw new InvalidOperationException("volume result lane");
        return true;
    }

    #endregion
}
