// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Configuration;

namespace LuxHPA.Player.Domain;

/// <summary>
/// State shared by every endpoint of one pool: the cancellation revision
/// </summary>
internal sealed class PoolIdentity
{
    #region Fields

    /// <summary>
    /// Cancellation revision: the two low bits count cancellations in progress, each cancellation adds four, and bit
    /// 63 is the sticky poison flag the first overflow sets
    /// </summary>
    public ulong CancelRevision;

    #endregion

    #region Public methods

    /// <summary>
    /// The current cancellation stamp
    /// </summary>
    /// <returns>The stamp</returns>
    public CancellationStamp CancellationStamp() => new CancellationStamp(Interlocked.Read(ref this.CancelRevision));

    /// <summary>
    /// The three cancellation rights of the pool, one per owning endpoint. Called while the pool is built or split,
    /// with exclusive access.
    /// </summary>
    /// <returns>The writers of the ledger, the producer and the receiver</returns>
    public CancelWriterSet CancelWriters() => new CancelWriterSet(new CancelWriter(this), new CancelWriter(this), new CancelWriter(this));

    #endregion
}

/// <summary>
/// The three cancellation rights of one pool
/// </summary>
/// <param name="Ledger">The admission ledger's writer</param>
/// <param name="Producer">The producer's writer</param>
/// <param name="Receiver">The receiver's writer, which recovery reuses</param>
internal readonly record struct CancelWriterSet(CancelWriter Ledger, CancelWriter Producer, CancelWriter Receiver);

/// <summary>
/// Snapshot of the pool's cancellation counter, compared only for equality. The two low bits count cancellations in
/// progress; bit 63 is a sticky poison flag set when the revision overflows.
/// </summary>
/// <param name="Value">The raw revision</param>
internal readonly record struct CancellationStamp(ulong Value)
{
    /// <summary>
    /// No cancellation is in progress and the pool is not poisoned
    /// </summary>
    public bool Quiet => (this.Value & ((1UL << 63) | 3)) == 0;

    /// <summary>
    /// The revision overflowed
    /// </summary>
    public bool Poisoned => (this.Value & (1UL << 63)) != 0;
}

/// <summary>
/// Right to cancel segments of one pool. Exactly three exist, one per owning endpoint, each calling from one thread
/// at a time; recovery reuses the receiver's.
/// </summary>
/// <param name="pool">The pool whose segments this writer cancels</param>
internal readonly struct CancelWriter(PoolIdentity pool)
{
    /// <summary>
    /// The pool whose segments this writer cancels
    /// </summary>
    public PoolIdentity Pool { get; } = pool;

    /// <summary>
    /// Cancels the segment of <paramref name="handle"/>, a handle of this pool. Unless the pool is poisoned, the
    /// cancellation is marked in progress around the state change and bumps the revision.
    /// </summary>
    /// <param name="handle">Handle of the segment to cancel</param>
    /// <returns>The production state of the segment, which is then <see cref="ProductionState.Cancelled"/></returns>
    public ProductionState Cancel(SegmentHandle handle)
    {
        if (!ReferenceEquals(this.Pool, handle.Pool))
            throw new InvalidOperationException("validated cancellation owner");
        if (handle.ProductionState == ProductionState.Cancelled)
            return ProductionState.Cancelled;
        if (handle.Pool.CancellationStamp().Poisoned)
            return handle.Cell.PromoteProductionState(ProductionState.Cancelled);

        // +1 marks a cancellation in progress (low two bits), +4 bumps the revision. With at most three
        // non-reentrant owners the low bits never carry. The first revision overflow sets bit 63; at most two more
        // begins, already past the poison check, can follow, so the flag never wraps away. The begin that sets
        // poison is counted too and released here.
        Interlocked.Add(ref handle.Pool.CancelRevision, 5);
        try
        {
            return handle.Cell.PromoteProductionState(ProductionState.Cancelled);
        }
        finally
        {
            Interlocked.Decrement(ref handle.Pool.CancelRevision);
        }
    }
}

/// <summary>
/// Production state of a segment. States only move up in numeric order, so <see cref="Cancelled"/> overrides
/// <see cref="Superseded"/>.
/// </summary>
internal enum ProductionState
{
    /// <summary>
    /// The segment is being produced
    /// </summary>
    Active = 0,
    /// <summary>
    /// Further production was revoked
    /// </summary>
    Superseded = 1,
    /// <summary>
    /// The segment was cancelled
    /// </summary>
    Cancelled = 2,
}

/// <summary>
/// The producer error a production state stands for
/// </summary>
internal static class ProductionStates
{
    extension(ProductionState state)
    {
        /// <summary>
        /// Null while active; otherwise the error a producer reports
        /// </summary>
        public ProducerError? ProducerError => state switch
        {
            ProductionState.Active => null,
            ProductionState.Superseded => Domain.ProducerError.Superseded,
            _ => Domain.ProducerError.Cancelled,
        };
    }
}

/// <summary>
/// Shared state of one pool segment row: its production state, the published and retired totals, the wire layout,
/// and the liveness of its ticket
/// </summary>
internal sealed class SegmentCell
{
    #region Fields

    /// <summary>
    /// The <see cref="ProductionState"/> as an int, for atomic updates
    /// </summary>
    private int _productionState;

    /// <summary>
    /// Total the producer published, in the segment's native unit
    /// </summary>
    public ulong Published;

    /// <summary>
    /// Total the receiver retired, in the segment's native unit
    /// </summary>
    public ulong Retired;

    /// <summary>
    /// Total the producer is to publish, in the segment's native unit: what it published and the audio it holds still
    /// to publish. Zero for a producer that holds nothing past what it published.
    /// </summary>
    public ulong Promised;

    /// <summary>
    /// The packed <see cref="Domain.WireLayout"/>; zero until it is qualified
    /// </summary>
    public ulong WireLayout;

    /// <summary>
    /// The admission ticket of the segment is live
    /// </summary>
    public bool TicketLive;

    /// <summary>
    /// The ticket was dropped before it was submitted
    /// </summary>
    public bool Abandoned;

    #endregion

    #region Public methods

    /// <summary>
    /// Raises the state to at least <paramref name="requested"/>. A concurrent lower promotion leaves cancellation in
    /// place.
    /// </summary>
    /// <param name="requested">The lowest state to reach</param>
    /// <returns>The state produced by this atomic update</returns>
    public ProductionState PromoteProductionState(ProductionState requested)
    {
        int previous = Volatile.Read(ref this._productionState);
        while (previous < (int)requested)
        {
            int seen = Interlocked.CompareExchange(ref this._productionState, (int)requested, previous);
            if (seen == previous)
                break;
            previous = seen;
        }
        return (ProductionState)Math.Max(previous, (int)requested);
    }

    /// <summary>
    /// Raises the state to at least <see cref="ProductionState.Superseded"/>
    /// </summary>
    /// <returns>The state produced by this atomic update</returns>
    public ProductionState Supersede() => this.PromoteProductionState(ProductionState.Superseded);

    /// <summary>
    /// Resets the cell for reuse. Called only on validated admission reuse, or when the pool is split again after
    /// every earlier endpoint and handle ended.
    /// </summary>
    public void ResetProductionStateQuiescent()
    {
        Volatile.Write(ref this.Published, 0);
        Volatile.Write(ref this.Retired, 0);
        Volatile.Write(ref this.Promised, 0);
        Volatile.Write(ref this.WireLayout, 0);
        Volatile.Write(ref this._productionState, (int)ProductionState.Active);
    }

    #endregion

    #region Properties

    /// <summary>
    /// The production state
    /// </summary>
    public ProductionState ProductionState => (ProductionState)Volatile.Read(ref this._productionState);

    #endregion
}

/// <summary>
/// Identifies one incarnation of a pool segment cell. Equality compares pool (by reference), index and generation,
/// so a handle to a recycled cell differs from the new one.
/// </summary>
/// <param name="pool">The pool the cell belongs to</param>
/// <param name="cell">The cell of the segment</param>
/// <param name="index">Index of the cell in the pool</param>
/// <param name="generation">Incarnation of the cell</param>
/// <param name="descriptor">Descriptor of the segment</param>
internal readonly struct SegmentHandle(
    PoolIdentity pool, SegmentCell cell, int index, ulong generation, StreamSegmentDescriptor descriptor)
    : IEquatable<SegmentHandle>
{
    #region Public methods

    /// <inheritdoc/>
    public bool Equals(SegmentHandle other) =>
        ReferenceEquals(this.Pool, other.Pool) && this.Index == other.Index && this.Generation == other.Generation;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is SegmentHandle other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.Pool, this.Index, this.Generation);

    /// <summary>
    /// Same pool, index and generation
    /// </summary>
    /// <param name="left">The first handle</param>
    /// <param name="right">The second handle</param>
    /// <returns>True when both identify the same incarnation</returns>
    public static bool operator ==(SegmentHandle left, SegmentHandle right) => left.Equals(right);

    /// <summary>
    /// Another pool, index or generation
    /// </summary>
    /// <param name="left">The first handle</param>
    /// <param name="right">The second handle</param>
    /// <returns>True when they identify different incarnations</returns>
    public static bool operator !=(SegmentHandle left, SegmentHandle right) => !left.Equals(right);

    #endregion

    #region Properties

    /// <summary>
    /// The pool the cell belongs to
    /// </summary>
    public PoolIdentity Pool { get; } = pool;

    /// <summary>
    /// The cell of the segment
    /// </summary>
    public SegmentCell Cell { get; } = cell;

    /// <summary>
    /// Index of the cell in the pool
    /// </summary>
    public int Index { get; } = index;

    /// <summary>
    /// Incarnation of the cell
    /// </summary>
    public ulong Generation { get; } = generation;

    /// <summary>
    /// Descriptor of the segment
    /// </summary>
    public StreamSegmentDescriptor Descriptor { get; } = descriptor;

    /// <summary>
    /// The PCM descriptor of a segment the caller validated as PCM
    /// </summary>
    public SegmentDescriptor Pcm => this.Descriptor.AsPcm!.Value;

    /// <summary>
    /// The segment was cancelled
    /// </summary>
    public bool Cancelled => this.ProductionState == ProductionState.Cancelled;

    /// <summary>
    /// The production state of the segment
    /// </summary>
    public ProductionState ProductionState => this.Cell.ProductionState;

    #endregion
}

/// <summary>
/// Layout of a segment's frames, chosen by output selection from a real offer: PCM frames, or DSD carried as native
/// DSD or DoP at a bit rate that is a multiple of the mode's quantum. It describes wire accounting, separately from
/// the endpoint binding and from whether a device is open.
/// </summary>
internal readonly record struct WireLayout
{
    #region Constructor

    /// <summary>
    /// Holds the layout values
    /// </summary>
    /// <param name="isDsd">The layout carries DSD</param>
    /// <param name="mode">How the DSD bits are carried</param>
    /// <param name="bitrate">DSD bit rate per channel</param>
    private WireLayout(bool isDsd, BitstreamMode mode, DsdBitRate bitrate)
    {
        this.IsDsd = isDsd;
        this.Mode = mode;
        this.Bitrate = bitrate;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// DSD carried in <paramref name="mode"/> at <paramref name="bitrate"/> per channel
    /// </summary>
    /// <param name="mode">How the DSD bits are carried</param>
    /// <param name="bitrate">DSD bit rate per channel</param>
    /// <returns>The layout</returns>
    public static WireLayout Dsd(BitstreamMode mode, DsdBitRate bitrate) => new WireLayout(true, mode, bitrate);

    /// <summary>
    /// Fails when a DSD bit rate is not a multiple of the mode's quantum
    /// </summary>
    /// <returns>Null when the layout is valid, otherwise the error</returns>
    public QualificationError? Validate() =>
        this.IsDsd && this.Bitrate.Value % this.Quantum != 0 ? QualificationError.Format : null;

    /// <summary>
    /// The layout packed into a nonzero word: 1 for PCM, the bit rate shifted by 8 with the mode in the low byte for
    /// DSD
    /// </summary>
    /// <returns>The packed layout</returns>
    public ulong Packed()
    {
        ulong mode;

        if (!this.IsDsd)
            return 1;
        mode = this.Mode switch
        {
            BitstreamMode.Native8 => 2UL,
            BitstreamMode.Native16 => 3UL,
            BitstreamMode.Native32 => 4UL,
            _ => 5UL,
        };
        return ((ulong)this.Bitrate.Value << 8) | mode;
    }

    #endregion

    #region Properties

    /// <summary>
    /// PCM frames
    /// </summary>
    public static WireLayout Pcm => default;

    /// <summary>
    /// The layout carries DSD
    /// </summary>
    public bool IsDsd { get; }

    /// <summary>
    /// How the DSD bits are carried
    /// </summary>
    public BitstreamMode Mode { get; }

    /// <summary>
    /// DSD bit rate per channel
    /// </summary>
    public DsdBitRate Bitrate { get; }

    /// <summary>
    /// DSD bits per channel in one virtual frame; 1 for PCM
    /// </summary>
    public ulong Quantum => this.IsDsd ? this.Mode.Quantum : 1;

    #endregion
}

/// <summary>
/// Why a wire layout was refused
/// </summary>
internal enum QualificationError
{
    /// <summary>
    /// The layout does not fit the segment's format or bit rate
    /// </summary>
    Format,
    /// <summary>
    /// A different layout is already recorded for the segment
    /// </summary>
    Conflict,
    /// <summary>
    /// The ticket was already submitted to the producer
    /// </summary>
    StaleTicket,
}

/// <summary>
/// Admission of one segment into the pool, with its reservations for two markers and two facts. Disposing it before
/// it is submitted abandons the admission; the ledger reclaims the reservation on its next poll. The ticket is
/// linear: whoever holds it last disposes it.
/// </summary>
internal sealed class AdmissionTicket : IDisposable
{
    #region Constructor

    /// <summary>
    /// Ticket for the segment of <paramref name="handle"/>
    /// </summary>
    /// <param name="handle">Handle of the admitted segment</param>
    public AdmissionTicket(SegmentHandle handle)
    {
        this.Handle = handle;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Records the wire layout chosen by output selection. The layout is written once: a different later layout is a
    /// conflict, and a failed begin returns the ticket with it intact.
    /// </summary>
    /// <param name="layout">The chosen layout</param>
    /// <returns>Null when the layout is recorded, otherwise why it was refused</returns>
    public QualificationError? QualifyWire(WireLayout layout)
    {
        QualificationError? invalid;
        DsdSegmentDescriptor? dsd;
        bool fits;
        ulong old;

        invalid = layout.Validate();
        if (invalid.HasValue)
            return invalid;
        if (this.Submitted)
            return QualificationError.StaleTicket;

        dsd = this.Handle.Descriptor.AsDsd;
        fits = dsd.HasValue ? layout.IsDsd && dsd.Value.Format.Rate == layout.Bitrate : !layout.IsDsd;
        if (!fits)
            return QualificationError.Format;

        old = Volatile.Read(ref this.Handle.Cell.WireLayout);
        if (old != 0 && old != layout.Packed())
            return QualificationError.Conflict;
        Volatile.Write(ref this.Handle.Cell.WireLayout, layout.Packed());
        return null;
    }

    /// <summary>
    /// Marks the ticket dead, and the admission abandoned unless it was submitted
    /// </summary>
    public void Dispose()
    {
        if (!this.Submitted)
            Volatile.Write(ref this.Handle.Cell.Abandoned, true);
        Volatile.Write(ref this.Handle.Cell.TicketLive, false);
    }

    #endregion

    #region Properties

    /// <summary>
    /// Handle of the admitted segment
    /// </summary>
    public SegmentHandle Handle { get; }

    /// <summary>
    /// The producer took the ticket to begin the segment
    /// </summary>
    public bool Submitted { get; set; }

    #endregion
}

/// <summary>
/// How a segment's production ended. A cancellation or a supersession recorded on the segment overrides what the
/// producer reports.
/// </summary>
internal enum ProductionOutcome
{
    /// <summary>
    /// The producer published the whole segment
    /// </summary>
    Complete,
    /// <summary>
    /// The producer stopped on an error
    /// </summary>
    Failed,
    /// <summary>
    /// The segment was cancelled
    /// </summary>
    Cancelled,
    /// <summary>
    /// The segment was superseded
    /// </summary>
    Superseded,
}

/// <summary>
/// Why the audio producer refused an operation. <see cref="NoSlot"/>, <see cref="NoDescriptor"/> and
/// <see cref="QueueFull"/> are transient.
/// </summary>
internal enum ProducerError
{
    /// <summary>
    /// The ticket belongs to another pool
    /// </summary>
    WrongPool,
    /// <summary>
    /// Another segment is active
    /// </summary>
    Busy,
    /// <summary>
    /// No segment is active
    /// </summary>
    NoSegment,
    /// <summary>
    /// The segment was cancelled
    /// </summary>
    Cancelled,
    /// <summary>
    /// The segment was superseded
    /// </summary>
    Superseded,
    /// <summary>
    /// No free slot of the requested class
    /// </summary>
    NoSlot,
    /// <summary>
    /// No audio descriptor left for the requested class
    /// </summary>
    NoDescriptor,
    /// <summary>
    /// The slot's incarnation counter has no next value
    /// </summary>
    IncarnationExhausted,
    /// <summary>
    /// A queue to the pool's consumer is full
    /// </summary>
    QueueFull,
}

/// <summary>
/// What one reclaim step of the audio producer took back
/// </summary>
/// <param name="Slot">A slot came back</param>
/// <param name="Descriptor">An audio descriptor came back</param>
internal readonly record struct ReclaimProgress(bool Slot, bool Descriptor);
