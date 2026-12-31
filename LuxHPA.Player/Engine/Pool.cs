// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;
using System.Diagnostics;

namespace LuxHPA.Player.Engine;

/// <summary>
/// One preallocated storage slot: its index in the pool's sample storage and its incarnation.
/// The incarnation grows at every lease, so a stale block id cannot match a reused slot.
/// </summary>
/// <param name="Index">Index of the slot; its bytes start at <c>Index</c> times the slot
/// size.</param>
/// <param name="Incarnation">Lease count of the slot</param>
internal readonly record struct Slot(int Index, ulong Incarnation);

/// <summary>
/// What a forward or received record carries
/// </summary>
internal enum RecordKind
{
    /// <summary>
    /// The start of a segment
    /// </summary>
    Begin,
    /// <summary>
    /// One audio block of a segment
    /// </summary>
    Audio,
    /// <summary>
    /// The end of a segment's production
    /// </summary>
    End,
}

/// <summary>
/// Valid content of a block: PCM frames, or DSD bits per channel
/// </summary>
internal readonly record struct AudioLength
{
    /// <summary>
    /// A length of <paramref name="value"/> PCM frames, or DSD bits when <paramref name="isDsd"/>
    /// </summary>
    private AudioLength(bool isDsd, ulong value)
    {
        this.IsDsd = isDsd;
        this.Value = value;
    }

    /// <summary>
    /// PCM frames
    /// </summary>
    public static AudioLength Pcm(PcmFrames frames) => new AudioLength(false, frames.Value);

    /// <summary>
    /// DSD bits per channel
    /// </summary>
    public static AudioLength Dsd(DsdBits bits) => new AudioLength(true, bits.Value);

    /// <summary>
    /// The length counts DSD bits
    /// </summary>
    public bool IsDsd { get; }

    /// <summary>
    /// The count, in frames for PCM and bits per channel for DSD
    /// </summary>
    public ulong Value { get; }
}

/// <summary>
/// What the producer sends to the receiver: a segment's Begin, its audio blocks, its
/// End
/// </summary>
internal readonly record struct Record
{
    /// <summary>
    /// A record of <paramref name="kind"/> for <paramref name="segment"/>
    /// </summary>
    private Record(RecordKind kind, SegmentHandle segment, Slot slot, AudioLength used, ProductionOutcome outcome)
    {
        this.Kind = kind;
        this.Segment = segment;
        this.Slot = slot;
        this.Used = used;
        this.Outcome = outcome;
    }

    /// <summary>
    /// The start of <paramref name="segment"/>
    /// </summary>
    public static Record Begin(SegmentHandle segment) => new Record(RecordKind.Begin, segment, default, default, default);

    /// <summary>
    /// A block of <paramref name="segment"/> held in <paramref name="slot"/>
    /// </summary>
    public static Record Audio(SegmentHandle segment, Slot slot, AudioLength used) =>
        new Record(RecordKind.Audio, segment, slot, used, default);

    /// <summary>
    /// The end of <paramref name="segment"/>'s production
    /// </summary>
    public static Record End(SegmentHandle segment, ProductionOutcome outcome) =>
        new Record(RecordKind.End, segment, default, default, outcome);

    /// <summary>
    /// What the record carries
    /// </summary>
    public RecordKind Kind { get; }

    /// <summary>
    /// The segment the record belongs to
    /// </summary>
    public SegmentHandle Segment { get; }

    /// <summary>
    /// The slot of an audio block
    /// </summary>
    public Slot Slot { get; }

    /// <summary>
    /// Valid content of an audio block
    /// </summary>
    public AudioLength Used { get; }

    /// <summary>
    /// How the segment's production ended, for an End record
    /// </summary>
    public ProductionOutcome Outcome { get; }
}

/// <summary>
/// Producer end of the pool: leases free slots, publishes filled blocks and closes the
/// active segment. Owned by <see cref="PoolParts"/> and lent to the media executor; at most one
/// lease is live at a time.
/// </summary>
internal sealed class PoolProducer
{
    #region Fields

    /// <summary>
    /// The pool the producer writes into
    /// </summary>
    private readonly PoolIdentity _pool;

    /// <summary>
    /// Sample storage of every slot
    /// </summary>
    private readonly byte[] _samples;

    /// <summary>
    /// Bytes per slot
    /// </summary>
    private readonly int _slotBytes;

    /// <summary>
    /// Free slots
    /// </summary>
    private readonly Stack<Slot> _free;

    /// <summary>
    /// Records to the receiver
    /// </summary>
    private readonly SpscQueue<Record> _forward;

    /// <summary>
    /// Slots the receiver gave back
    /// </summary>
    private readonly SpscQueue<Slot> _returned;

    /// <summary>
    /// Audio descriptors the receiver gave back, each as the slot of the block that took it
    /// </summary>
    private readonly SpscQueue<Slot> _descriptorReturns;

    /// <summary>
    /// Production receipts to the ledger
    /// </summary>
    private readonly SpscQueue<LedgerEvent> _facts;

    /// <summary>
    /// The producer's writer of cancellations
    /// </summary>
    private readonly CancelWriter _cancelWriter;

    /// <summary>
    /// Audio descriptors free
    /// </summary>
    private int _descriptors;

    /// <summary>
    /// Ticket of the segment being produced
    /// </summary>
    private AdmissionTicket? _active;

    /// <summary>
    /// The slot of the live lease
    /// </summary>
    private Slot? _leased;

    #endregion

    #region Constructor

    /// <summary>
    /// A producer over <paramref name="samples"/>, with its free slots, its queues and its audio
    /// descriptors
    /// </summary>
    public PoolProducer(
        PoolIdentity pool, byte[] samples, int slotBytes, Stack<Slot> free, SpscQueue<Record> forward,
        SpscQueue<Slot> returned, SpscQueue<Slot> descriptorReturns, SpscQueue<LedgerEvent> facts,
        CancelWriter cancelWriter, int descriptors)
    {
        this._pool = pool;
        this._samples = samples;
        this._slotBytes = slotBytes;
        this._free = free;
        this._forward = forward;
        this._returned = returned;
        this._descriptorReturns = descriptorReturns;
        this._facts = facts;
        this._cancelWriter = cancelWriter;
        this._descriptors = descriptors;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Reclaims at most one returned slot and one audio descriptor, whatever the
    /// receiver is doing. Keep calling it while cancelling, before reporting
    /// quiescence.
    /// </summary>
    public ReclaimProgress ReclaimOne()
    {
        bool slot = this._returned.TryPop(out Slot free);
        if (slot)
            this._free.Push(free);
        bool descriptor = this._descriptorReturns.TryPop(out _);
        if (descriptor)
            this._descriptors++;
        return new ReclaimProgress(slot, descriptor);
    }

    /// <summary>
    /// Starts producing the admitted segment. The ticket stays with the caller when
    /// another segment is active, the ticket belongs to another pool, its segment was cancelled
    /// or superseded, or the queue is full; otherwise the producer holds it until
    /// <see cref="Finish"/>.
    /// </summary>
    public ProducerError? Begin(AdmissionTicket ticket)
    {
        if (!ReferenceEquals(this._pool, ticket.Handle.Pool))
            return ProducerError.WrongPool;
        if (this._active is not null)
            return ProducerError.Busy;
        if (ticket.Handle.ProductionState.ProducerError is { } error)
            return error;
        if (!this._forward.TryPush(Record.Begin(ticket.Handle)))
            return ProducerError.QueueFull;
        ticket.Submitted = true;
        this._active = ticket;
        return null;
    }

    /// <summary>
    /// Records that the active segment is to publish <paramref name="total"/> units in all: a skip applied while the
    /// producer holds audio not yet published reaches into it
    /// </summary>
    /// <param name="total">The units the segment is to publish, those published included</param>
    /// <returns>The error, null when the total was recorded</returns>
    public ProducerError? Promise(ulong total)
    {
        if (this._active is null)
            return ProducerError.NoSegment;
        Volatile.Write(ref this._active.Handle.Cell.Promised, total);
        return null;
    }

    /// <summary>
    /// Leases a free slot for the active segment, after the production-state check
    /// </summary>
    public ProducerError? Acquire(out AudioWriteLease lease)
    {
        lease = default;
        if (this._leased is not null)
            throw new InvalidOperationException("a lease of this producer is live");
        if (this._active is null)
            return ProducerError.NoSegment;
        bool pcm = !this._active.Handle.Descriptor.IsDsd;
        if (this._active.Handle.ProductionState.ProducerError is { } error)
            return error;
        if (this._descriptors == 0)
            return ProducerError.NoDescriptor;
        if (!this._free.TryPop(out Slot slot))
            return ProducerError.NoSlot;
        if (slot.Incarnation == ulong.MaxValue)
        {
            this._free.Push(slot);
            return ProducerError.IncarnationExhausted;
        }
        slot = slot with { Incarnation = slot.Incarnation + 1 };
        this._descriptors--;
        this._leased = slot;
        lease = new AudioWriteLease(this, slot, !pcm);
        return null;
    }

    /// <summary>
    /// Ends the active segment with <paramref name="outcome"/>, which a cancellation or
    /// supersession of the segment overrides, and disposes its ticket
    /// </summary>
    public ProducerError? Finish(ProductionOutcome outcome)
    {
        if (this._active is null)
            return ProducerError.NoSegment;
        SegmentHandle handle = this._active.Handle;
        // Check both queues before publishing End. This thread is their only writer, so free
        // space can only grow meanwhile; admission reserved room for both records.
        if (this._forward.IsFull || this._facts.IsFull)
            return ProducerError.QueueFull;
        // Classify the outcome from a single observation: one load, or the read-modify-write
        // that applies a requested cancel or supersede. That write publishes the cancellation
        // before End, and taking the maximum state keeps a concurrent cancellation from being
        // downgraded to superseded.
        ProductionState state;
        switch (outcome)
        {
            case ProductionOutcome.Cancelled:
                state = this._cancelWriter.Cancel(handle);
                break;
            case ProductionOutcome.Superseded:
                state = handle.Cell.Supersede();
                break;
            default:
                state = handle.ProductionState;
                break;
        }
        ProductionOutcome final = state switch
        {
            ProductionState.Active => outcome,
            ProductionState.Superseded => ProductionOutcome.Superseded,
            _ => ProductionOutcome.Cancelled,
        };
        if (!this._forward.TryPush(Record.End(handle, final)))
            return ProducerError.QueueFull;
        // Space was checked above and this thread is the only writer
        bool pushed = this._facts.TryPush(LedgerEvent.ProductionEnded(handle, final));
        Debug.Assert(pushed);
        this._active.Dispose();
        this._active = null;
        return null;
    }

    #endregion

    #region Internal methods

    /// <summary>
    /// The bytes of the live lease's slot
    /// </summary>
    internal Span<byte> LeasedBytes(Slot slot)
    {
        if (this._leased != slot)
            throw new InvalidOperationException("live lease");
        return this._samples.AsSpan(slot.Index * this._slotBytes, this._slotBytes);
    }

    /// <summary>
    /// Queues the first <paramref name="used"/> units of the leased slot for the
    /// receiver; on failure the lease stays live
    /// </summary>
    internal PublishError? Publish(Slot slot, AudioLength used)
    {
        if (this._leased != slot)
            throw new InvalidOperationException("live lease");
        ulong capacity = used.IsDsd ? (ulong)this._slotBytes * 4 : (ulong)this._slotBytes / 8;
        if (used.Value == 0 || used.Value > capacity)
            return used.IsDsd ? PublishError.InvalidBitCount : PublishError.InvalidFrameCount;
        SegmentHandle handle = (this._active ?? throw new InvalidOperationException("lease pins segment")).Handle;
        ProductionState production = handle.ProductionState;
        if (production == ProductionState.Superseded)
            return PublishError.Superseded;
        if (production != ProductionState.Active)
            return PublishError.Cancelled;
        ulong published = Volatile.Read(ref handle.Cell.Published);
        if (published > ulong.MaxValue - used.Value)
            return PublishError.Arithmetic;
        if (this._forward.IsFull)
            return PublishError.QueueFull;
        // Point of no return: every fallible check is above, and as the only writer of the
        // queue this thread keeps the free entry it checked. `Published` is stored before the
        // push, so the receiver cannot retire content it has not seen counted
        this._leased = null;
        Volatile.Write(ref handle.Cell.Published, published + used.Value);
        if (!this._forward.TryPush(Record.Audio(handle, slot, used)))
            throw new InvalidOperationException("reserved SPSC forward slot");
        return null;
    }

    /// <summary>
    /// Puts the slot of an unpublished lease and its descriptor back in the free
    /// lists; nothing happens once the lease was published
    /// </summary>
    internal void ReleaseLease(Slot slot)
    {
        if (this._leased != slot)
            return;
        this._leased = null;
        this._free.Push(slot);
        this._descriptors++;
    }

    /// <summary>
    /// Hands every free and returned slot to <paramref name="recover"/>, then disposes
    /// the ticket of the active segment. Non-RT teardown, called by
    /// <see cref="PoolParts.Recover"/>.
    /// </summary>
    internal void RecoverSlotsNonRt(Action<Slot> recover)
    {
        while (this._free.TryPop(out Slot slot))
            recover(slot);
        while (this._returned.TryPop(out Slot slot))
            recover(slot);
        this._active?.Dispose();
        this._active = null;
    }

    #endregion
}

/// <summary>
/// Write lease of a PCM or a DSD slot, matching the format of the segment being
/// produced. Disposing it, or the lease it holds, before publishing gives the slot back to the
/// producer.
/// </summary>
internal readonly ref struct AudioWriteLease
{
    #region Fields

    /// <summary>
    /// The producer that leased the slot
    /// </summary>
    private readonly PoolProducer _producer;

    /// <summary>
    /// The leased slot
    /// </summary>
    private readonly Slot _slot;

    #endregion

    #region Constructor

    /// <summary>
    /// The lease of <paramref name="slot"/> from <paramref name="producer"/>, for a DSD
    /// segment when <paramref name="isDsd"/>
    /// </summary>
    internal AudioWriteLease(PoolProducer producer, Slot slot, bool isDsd)
    {
        this._producer = producer;
        this._slot = slot;
        this.IsDsd = isDsd;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Gives the slot back unless it was published
    /// </summary>
    public void Dispose() => this._producer.ReleaseLease(this._slot);

    #endregion

    #region Properties

    /// <summary>
    /// The lease is for a DSD segment
    /// </summary>
    public bool IsDsd { get; }

    /// <summary>
    /// The PCM lease, when <see cref="IsDsd"/> is false
    /// </summary>
    public PcmProducerLease Pcm => new PcmProducerLease(this._producer, this._slot);

    /// <summary>
    /// The DSD lease, when <see cref="IsDsd"/> is true
    /// </summary>
    public DsdProducerLease Dsd => new DsdProducerLease(this._producer, this._slot);

    #endregion
}

/// <summary>
/// Write access to one leased pool slot of a PCM segment. Publishing hands the slot to
/// the receiver; disposing the lease unpublished returns the slot and its descriptor to the
/// producer's free lists.
/// </summary>
internal readonly ref struct PcmProducerLease(PoolProducer producer, Slot slot)
{
    /// <summary>
    /// The slot's storage in the canonical layout: per frame the left then the right
    /// sample, each a little-endian 32-bit word
    /// </summary>
    public Span<byte> Samples => producer.LeasedBytes(slot);

    /// <summary>
    /// Queues the first <paramref name="used"/> frames for the renderer. Fails, the lease
    /// staying live, when <paramref name="used"/> is zero or above capacity, when the segment was
    /// cancelled or superseded, when the published total would overflow, or when the forward
    /// queue is full.
    /// </summary>
    public PublishError? Publish(PcmFrames used) => producer.Publish(slot, AudioLength.Pcm(used));

    /// <summary>
    /// Gives the slot back unless it was published
    /// </summary>
    public void Dispose() => producer.ReleaseLease(slot);
}

/// <summary>
/// Write access to one leased pool slot of a DSD segment, with the same publish and
/// dispose rules as <see cref="PcmProducerLease"/>
/// </summary>
internal readonly ref struct DsdProducerLease(PoolProducer producer, Slot slot)
{
    /// <summary>
    /// The slot's storage in the canonical layout: stereo byte pairs, left byte first,
    /// earliest bit in bit 7
    /// </summary>
    public Span<byte> Pairs => producer.LeasedBytes(slot);

    /// <summary>
    /// Queues the first <paramref name="valid"/> bits per channel for the renderer.
    /// Fails, the lease staying live, when <paramref name="valid"/> is zero or above capacity,
    /// when the segment was cancelled or superseded, when the published total would overflow,
    /// or when the forward queue is full.
    /// </summary>
    public PublishError? Publish(DsdBits valid) => producer.Publish(slot, AudioLength.Dsd(valid));

    /// <summary>
    /// Gives the slot back unless it was published
    /// </summary>
    public void Dispose() => producer.ReleaseLease(slot);
}

/// <summary>
/// Identifies a block held by the receiver. It is a plain id: copying it leaves the slot
/// where it is. Equality compares pool (by reference), index and incarnation.
/// </summary>
internal readonly struct RetainedBlockId(PoolIdentity pool, int index, ulong incarnation) : IEquatable<RetainedBlockId>
{
    /// <summary>
    /// The pool holding the block
    /// </summary>
    public PoolIdentity Pool { get; } = pool;

    /// <summary>
    /// Index of the block's slot
    /// </summary>
    public int Index { get; } = index;

    /// <summary>
    /// Incarnation of the slot when the block was published
    /// </summary>
    public ulong Incarnation { get; } = incarnation;

    /// <inheritdoc/>
    public bool Equals(RetainedBlockId other) =>
        ReferenceEquals(this.Pool, other.Pool) && this.Index == other.Index && this.Incarnation == other.Incarnation;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is RetainedBlockId other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.Pool, this.Index, this.Incarnation);

    /// <summary>
    /// Same pool, index and incarnation
    /// </summary>
    public static bool operator ==(RetainedBlockId left, RetainedBlockId right) => left.Equals(right);

    /// <summary>
    /// Another pool, index or incarnation
    /// </summary>
    public static bool operator !=(RetainedBlockId left, RetainedBlockId right) => !left.Equals(right);
}

/// <summary>
/// Read access to a received DSD block; <see cref="Pairs"/> covers
/// <see cref="ValidBits"/>
/// </summary>
internal readonly ref struct DsdBlockView(DsdSegmentDescriptor segment, ReadOnlySpan<byte> pairs, DsdBits validBits)
{
    /// <summary>
    /// Descriptor of the block's segment
    /// </summary>
    public DsdSegmentDescriptor Segment { get; } = segment;

    /// <summary>
    /// Stereo byte pairs holding the bits, left byte first
    /// </summary>
    public ReadOnlySpan<byte> Pairs { get; } = pairs;

    /// <summary>
    /// Bits per channel of content
    /// </summary>
    public DsdBits ValidBits { get; } = validBits;
}

/// <summary>
/// A record taken by the receiver: a segment's Begin, one of its retained blocks, or its
/// End
/// </summary>
internal readonly record struct ReceivedRecord
{
    /// <summary>
    /// A record of <paramref name="kind"/> for <paramref name="segment"/>
    /// </summary>
    private ReceivedRecord(
        RecordKind kind, SegmentHandle segment, RetainedBlockId block, AudioLength length, ProductionOutcome outcome)
    {
        this.Kind = kind;
        this.Segment = segment;
        this.Block = block;
        this.Length = length;
        this.Outcome = outcome;
    }

    /// <summary>
    /// The start of <paramref name="segment"/>
    /// </summary>
    public static ReceivedRecord Begin(SegmentHandle segment) => new ReceivedRecord(RecordKind.Begin, segment, default, default, default);

    /// <summary>
    /// A block of <paramref name="segment"/>, now retained by the receiver
    /// </summary>
    public static ReceivedRecord Audio(SegmentHandle segment, RetainedBlockId block, AudioLength length) =>
        new ReceivedRecord(RecordKind.Audio, segment, block, length, default);

    /// <summary>
    /// The end of <paramref name="segment"/>'s production
    /// </summary>
    public static ReceivedRecord End(SegmentHandle segment, ProductionOutcome outcome) =>
        new ReceivedRecord(RecordKind.End, segment, default, default, outcome);

    /// <summary>
    /// What the record carries
    /// </summary>
    public RecordKind Kind { get; }

    /// <summary>
    /// The segment the record belongs to
    /// </summary>
    public SegmentHandle Segment { get; }

    /// <summary>
    /// The retained block, for an audio record
    /// </summary>
    public RetainedBlockId Block { get; }

    /// <summary>
    /// Valid content of the block, for an audio record
    /// </summary>
    public AudioLength Length { get; }

    /// <summary>
    /// How production ended, for an End record
    /// </summary>
    public ProductionOutcome Outcome { get; }
}

/// <summary>
/// Why the receiver took no record
/// </summary>
internal enum ReceiveError
{
    /// <summary>
    /// No record is queued
    /// </summary>
    Empty,
    /// <summary>
    /// The ledger receipt queue has no room for the receipts this record would
    /// emit
    /// </summary>
    ReceiptBackpressure,
}

/// <summary>
/// Reason a receiver operation on a segment handle or a retained block failed
/// </summary>
internal enum HandleError
{
    /// <summary>
    /// The amount would retire more than was published, or a prefix moved
    /// backwards
    /// </summary>
    Accounting,
    /// <summary>
    /// The block was viewed as the wrong format (PCM as DSD or the reverse), or its DSD
    /// length is invalid
    /// </summary>
    FormatMismatch,
    /// <summary>
    /// The handle or block belongs to another pool, or its segment or slot moved on to a
    /// later incarnation
    /// </summary>
    Stale,
    /// <summary>
    /// The segment's boundary was already resolved
    /// </summary>
    AlreadyResolved,
    /// <summary>
    /// The segment has no audio or was cancelled, so no boundary can be
    /// reached
    /// </summary>
    BoundaryUnavailable,
    /// <summary>
    /// The ledger receipt queue has no room for the receipts this operation would
    /// emit
    /// </summary>
    ReceiptBackpressure,
    /// <summary>
    /// The slot return queue is full
    /// </summary>
    ReturnBackpressure,
    /// <summary>
    /// The timeline state forbids the operation: a timeline is attached or its cleanup
    /// is pending, the geometry differs, or the segment has not ended or still holds
    /// blocks
    /// </summary>
    TimelineBusy,
}

/// <summary>
/// Receiver end of the pool: takes published records in order, holds their slots,
/// records consumption and returns the slots. Playback position lives in the timeline built on
/// top of it. Each operation touches one record, slot or segment; <see cref="UnreceivedPromise"/>
/// reads every segment.
/// </summary>
internal sealed class PoolReceiver
{
    #region Fields

    /// <summary>
    /// Sample storage of every slot
    /// </summary>
    private readonly byte[] _samples;

    /// <summary>
    /// Bytes per slot
    /// </summary>
    private readonly int _slotBytes;

    /// <summary>
    /// Records from the producer
    /// </summary>
    private readonly SpscQueue<Record> _forward;

    /// <summary>
    /// Slots given back to the producer
    /// </summary>
    private readonly SpscQueue<Slot> _returned;

    /// <summary>
    /// Audio descriptors given back to the producer, each as the slot of the block that took it
    /// </summary>
    private readonly SpscQueue<Slot> _descriptorReturns;

    /// <summary>
    /// Receipts to the ledger
    /// </summary>
    private readonly SpscQueue<LedgerEvent> _events;

    /// <summary>
    /// Blocks held, by slot index
    /// </summary>
    private readonly Retained?[] _retained;

    /// <summary>
    /// Segments between Begin and Retired, by segment index
    /// </summary>
    private readonly ReceivingSegment?[] _segments;

    /// <summary>
    /// The pool's layout, which an attached timeline must match
    /// </summary>
    private readonly ValidatedPoolLayout _layout;

    /// <summary>
    /// The receiver's writer of cancellations
    /// </summary>
    private readonly CancelWriter _cancelWriter;

    /// <summary>
    /// A detached timeline left state that <see cref="RecoverTimelineNonRt"/> has not
    /// cleaned up yet
    /// </summary>
    private bool _timelineDirty;

    /// <summary>
    /// The unconsumed DSD tail of a returned block
    /// </summary>
    private EdgeCredit? _edgeCredit;

    #endregion

    #region Constructor

    /// <summary>
    /// A receiver over <paramref name="samples"/> with its queues, sized by
    /// <paramref name="layout"/>
    /// </summary>
    public PoolReceiver(
        PoolIdentity pool, byte[] samples, SpscQueue<Record> forward, SpscQueue<Slot> returned,
        SpscQueue<Slot> descriptorReturns, SpscQueue<LedgerEvent> events, CancelWriter cancelWriter,
        ValidatedPoolLayout layout)
    {
        this.Pool = pool;
        this._samples = samples;
        this._slotBytes = layout.SlotBytes;
        this._forward = forward;
        this._returned = returned;
        this._descriptorReturns = descriptorReturns;
        this._events = events;
        this._cancelWriter = cancelWriter;
        this._layout = layout;
        this._retained = new Retained?[layout.Slots];
        this._segments = new ReceivingSegment?[layout.Segments];
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Takes the next record, keeping its segment pinned for the timeline. Fails when no
    /// record is queued or the receipts it would emit find no room.
    /// </summary>
    public ReceiveError? ReceivePinned(out ReceivedRecord received)
    {
        received = default;
        if (!this._forward.TryPeek(out Record record))
            return ReceiveError.Empty;
        // Read cancellation once, since control may cancel concurrently: the same answer sizes
        // the receipt check and decides what is emitted below
        bool endUnused = false;
        int needed = 0;
        if (record.Kind == RecordKind.Begin)
        {
            needed = 1;
        }
        else if (record.Kind == RecordKind.End)
        {
            ReceivingSegment state = this._segments[record.Segment.Index] ?? throw new InvalidOperationException("ordered Begin");
            endUnused = !state.Boundary && (!state.AudioSeen || record.Segment.Cancelled);
            needed = 1 + (endUnused ? 1 : 0)
                + (!state.SequencePin && state.RetainedBlocks == 0 && (state.Boundary || endUnused) ? 1 : 0);
        }
        if (this._events.FreeSlots < needed || (record.Kind == RecordKind.Audio && this._descriptorReturns.IsFull))
            return ReceiveError.ReceiptBackpressure;
        // This receiver is the only consumer, so the peeked record is still there
        if (!this._forward.TryPop(out record))
            throw new InvalidOperationException("peeked record");
        SegmentHandle handle = record.Segment;
        switch (record.Kind)
        {
            case RecordKind.Begin:
                Debug.Assert(this._segments[handle.Index] is null);
                this._segments[handle.Index] = new ReceivingSegment(handle, 0, false, false, false, true, 0);
                this.Emit(LedgerEvent.BeginAcquired(handle));
                received = ReceivedRecord.Begin(handle);
                break;
            case RecordKind.Audio:
            {
                Slot slot = record.Slot;
                Debug.Assert(this._retained[slot.Index] is null);
                ReceivingSegment state = this._segments[handle.Index] ?? throw new InvalidOperationException("ordered Begin");
                this._segments[handle.Index] = state with
                {
                    RetainedBlocks = state.RetainedBlocks + 1, AudioSeen = true, Received = state.Received + record.Used.Value,
                };
                this._retained[slot.Index] = new Retained(slot, handle, record.Used, 0);
                bool pushed = this._descriptorReturns.TryPush(slot);
                Debug.Assert(pushed);
                received = ReceivedRecord.Audio(handle, new RetainedBlockId(this.Pool, slot.Index, slot.Incarnation), record.Used);
                break;
            }
            default:
            {
                ReceivingSegment state = this._segments[handle.Index] ?? throw new InvalidOperationException("ordered Begin");
                this._segments[handle.Index] = state with { End = true, Boundary = state.Boundary || endUnused };
                this.Emit(LedgerEvent.EndAcquired(handle));
                if (endUnused)
                    this.Emit(LedgerEvent.BoundaryResolved(handle, BoundaryOutcome.Unused));
                this.RetireIfReady(handle);
                received = ReceivedRecord.End(handle, record.Outcome);
                break;
            }
        }
        return null;
    }

    /// <summary>
    /// Reads a retained PCM block. The view covers the block's frames; the block must
    /// stay retained while the view is used.
    /// </summary>
    public HandleError? View(RetainedBlockId block, out PcmFrameView view)
    {
        view = default;
        if (this.Block(block, out Retained held) is { } error)
            return error;
        if (held.Segment.Descriptor.IsDsd || held.Used.IsDsd)
            return HandleError.FormatMismatch;
        view = new PcmFrameView(this._samples.AsSpan(held.Slot.Index * this._slotBytes, (int)held.Used.Value * 8));
        return null;
    }

    /// <summary>
    /// Reads a retained DSD block; the pairs cover its valid bits. The block must stay
    /// retained while the view is used.
    /// </summary>
    public HandleError? ViewDsd(RetainedBlockId block, out DsdBlockView view)
    {
        view = default;
        if (this.Block(block, out Retained held) is { } error)
            return error;
        if (held.Segment.Descriptor.AsDsd is not { } segment || !held.Used.IsDsd)
            return HandleError.FormatMismatch;
        DsdBits validBits = new DsdBits(held.Used.Value);
        int pairs = (int)validBits.CoveredPairs().Value;
        view = new DsdBlockView(segment, this._samples.AsSpan(held.Slot.Index * this._slotBytes, pairs * 2), validBits);
        return null;
    }

    /// <summary>
    /// The segment's retired total after retiring <paramref name="amount"/> more; fails
    /// when it would pass the published total
    /// </summary>
    public HandleError? CheckRetirement(SegmentHandle handle, ulong amount, out ulong next)
    {
        next = 0;
        if (this.State(handle, out _) is { } error)
            return error;
        ulong retired = Volatile.Read(ref handle.Cell.Retired);
        if (retired > ulong.MaxValue - amount || retired + amount > Volatile.Read(ref handle.Cell.Published))
            return HandleError.Accounting;
        next = retired + amount;
        return null;
    }

    /// <summary>
    /// The segment's retired total once the first <paramref name="prefix"/> units of the
    /// block are consumed; fails when the prefix moves backwards or past the block
    /// </summary>
    public HandleError? CheckConsumed(RetainedBlockId block, ulong prefix, out ulong next)
    {
        next = 0;
        if (this.Block(block, out Retained held) is { } error)
            return error;
        if (prefix < held.ReleasedPrefix || prefix > held.Used.Value)
            return HandleError.Accounting;
        return this.CheckRetirement(held.Segment, prefix - held.ReleasedPrefix, out next);
    }

    /// <summary>
    /// Marks the first <paramref name="prefix"/> units of the block (frames or DSD bits)
    /// as consumed and advances the segment's retired counter by the difference. Repeating a
    /// prefix is a no-op. The caller names a position in the block; the receiver derives the
    /// delta.
    /// </summary>
    public HandleError? AckConsumed(RetainedBlockId block, ulong prefix)
    {
        if (this.CheckConsumed(block, prefix, out ulong next) is { } error)
            return error;
        Retained held = this._retained[block.Index]!.Value;
        this._retained[block.Index] = held with { ReleasedPrefix = prefix };
        Volatile.Write(ref held.Segment.Cell.Retired, next);
        return null;
    }

    /// <summary>
    /// The segment's retired total once the first <paramref name="prefix"/> bits of the
    /// edge credit of <paramref name="generation"/> are consumed
    /// </summary>
    public HandleError? CheckEdgeConsumed(SegmentHandle handle, ulong generation, ulong prefix, out ulong next)
    {
        next = 0;
        if (this._edgeCredit is not { } edge || edge.Handle != handle || edge.Generation != generation)
            return HandleError.Stale;
        if (prefix < edge.Retired || prefix > edge.Valid)
            return HandleError.Accounting;
        return this.CheckRetirement(handle, prefix - edge.Retired, out next);
    }

    /// <summary>
    /// Marks the first <paramref name="prefix"/> bits of the edge credit as consumed;
    /// the credit closes once all its bits are
    /// </summary>
    public HandleError? AckEdgeConsumed(SegmentHandle handle, ulong generation, ulong prefix)
    {
        if (this.CheckEdgeConsumed(handle, generation, prefix, out ulong next) is { } error)
            return error;
        EdgeCredit edge = this._edgeCredit!.Value;
        Volatile.Write(ref handle.Cell.Retired, next);
        this._edgeCredit = prefix == edge.Valid ? null : edge with { Retired = prefix };
        return null;
    }

    /// <summary>
    /// Retires the rest of the edge credit of <paramref name="generation"/> and closes
    /// it
    /// </summary>
    public HandleError? DiscardEdge(SegmentHandle handle, ulong generation)
    {
        if (this._edgeCredit is not { } edge || edge.Handle != handle || edge.Generation != generation)
            return HandleError.Stale;
        return this.AckEdgeConsumed(handle, generation, edge.Valid);
    }

    /// <summary>
    /// Moves the block's unconsumed DSD tail into the receiver's single edge credit and
    /// returns the slot. Return capacity is checked first, so on backpressure nothing moves and
    /// the retired counter is unchanged.
    /// </summary>
    public HandleError? ReturnBlockToEdge(RetainedBlockId block, ulong generation)
    {
        if (this.CheckReturn(block, out _) is { } error)
            return error;
        Retained held = this._retained[block.Index]!.Value;
        ulong valid = held.Used.Value - held.ReleasedPrefix;
        if (this._edgeCredit is not null || !held.Used.IsDsd || valid == 0 || valid >= 32)
            return HandleError.Accounting;
        this._edgeCredit = new EdgeCredit(held.Segment, generation, valid, 0);
        this._retained[block.Index] = held with { ReleasedPrefix = held.Used.Value };
        if (this.ReturnBlock(block) is not null)
            throw new InvalidOperationException("prevalidated edge transfer return");
        return null;
    }

    /// <summary>
    /// Returns the slot to the producer, retiring whatever part of the block was not yet
    /// acknowledged. The retired counter is stored before the slot can be reused.
    /// </summary>
    public HandleError? ReturnBlock(RetainedBlockId block)
    {
        if (this.CheckReturn(block, out ulong next) is { } error)
            return error;
        Retained held = this._retained[block.Index]!.Value;
        SegmentHandle handle = held.Segment;
        this._retained[block.Index] = null;
        Volatile.Write(ref handle.Cell.Retired, next);
        if (!this._returned.TryPush(held.Slot))
            throw new InvalidOperationException("reserved SPSC return slot");
        ReceivingSegment state = this._segments[handle.Index] ?? throw new InvalidOperationException("retained segment");
        this._segments[handle.Index] = state with { RetainedBlocks = state.RetainedBlocks - 1 };
        this.RetireIfReady(handle);
        return null;
    }

    /// <summary>
    /// The units the producer promised for <paramref name="handle"/> and this receiver has not received yet; zero once
    /// its End was received
    /// </summary>
    /// <param name="handle">The segment</param>
    /// <returns>The units still to receive</returns>
    public ulong Unreceived(SegmentHandle handle)
    {
        if (this._segments[handle.Index] is not { End: false } state || state.Handle != handle)
            return 0;
        ulong promised = Volatile.Read(ref handle.Cell.Promised);
        return promised > state.Received ? promised - state.Received : 0;
    }

    /// <summary>
    /// Reports that playback reached the segment's boundary, as seen by software. An
    /// empty or cancelled segment fails with <see cref="HandleError.BoundaryUnavailable"/>: its
    /// boundary is resolved as unused at End or by discarding it.
    /// </summary>
    public HandleError? ReachBoundary(SegmentHandle handle) => this.ResolveBoundary(handle, BoundaryOutcome.Reached);

    /// <summary>
    /// Attaches a timeline built for <paramref name="timelineLayout"/>. Fails, leaving the
    /// attachment and recovery state as they were, when the pool geometry differs, a timeline is attached or its cleanup is pending, or a block or segment is still
    /// held.
    /// </summary>
    public HandleError? AttachTimeline(ValidatedPoolLayout timelineLayout)
    {
        if (this._layout.Slots != timelineLayout.Slots || this._layout.Segments != timelineLayout.Segments
            || this._layout.Frames != timelineLayout.Frames || this.TimelineAttached || this._timelineDirty
            || this._retained.Length != timelineLayout.Slots || this._segments.Length != timelineLayout.Segments)
            return HandleError.TimelineBusy;
        foreach (Retained? held in this._retained)
        {
            if (held is not null)
                return HandleError.TimelineBusy;
        }
        foreach (ReceivingSegment? state in this._segments)
        {
            if (state is not null)
                return HandleError.TimelineBusy;
        }
        this.TimelineAttached = true;
        return null;
    }

    /// <summary>
    /// Detaches the timeline; <see cref="RecoverTimelineNonRt"/> then cleans up what it
    /// left
    /// </summary>
    public void DetachTimeline()
    {
        this.TimelineAttached = false;
        this._timelineDirty = true;
    }

    /// <summary>
    /// The next record as <see cref="ReceivePinned"/> would take it, without taking
    /// it
    /// </summary>
    public ReceiveError? PeekReceived(out ReceivedRecord received)
    {
        received = default;
        if (!this._forward.TryPeek(out Record record))
            return ReceiveError.Empty;
        received = record.Kind switch
        {
            RecordKind.Begin => ReceivedRecord.Begin(record.Segment),
            RecordKind.End => ReceivedRecord.End(record.Segment, record.Outcome),
            _ => ReceivedRecord.Audio(
                record.Segment, new RetainedBlockId(this.Pool, record.Slot.Index, record.Slot.Incarnation), record.Used),
        };
        return null;
    }

    /// <summary>
    /// Cancels the segment for playback and resolves its boundary as unused, where the
    /// ledger's cancellation stops production. Blocks and the timeline's sequence pin stay with
    /// their owners.
    /// </summary>
    public HandleError? DiscardSegment(SegmentHandle handle)
    {
        if (this.State(handle, out ReceivingSegment state) is { } error)
            return error;
        int needed = state.Boundary
            ? 0
            : 1 + (!state.SequencePin && state.End && state.RetainedBlocks == 0 ? 1 : 0);
        if (this._events.FreeSlots < needed)
            return HandleError.ReceiptBackpressure;
        this._cancelWriter.Cancel(handle);
        return state.Boundary ? null : this.ResolveBoundary(handle, BoundaryOutcome.Unused);
    }

    /// <summary>
    /// Releases the timeline's sequence pin of an ended segment that holds no block and
    /// no edge credit
    /// </summary>
    public HandleError? ReleaseSequence(SegmentHandle handle)
    {
        if (this.State(handle, out ReceivingSegment state) is { } error)
            return error;
        if (!state.End || state.RetainedBlocks != 0 || (this._edgeCredit is { } edge && edge.Handle == handle))
            return HandleError.TimelineBusy;
        return this.Unpin(handle);
    }

    /// <summary>
    /// Non-RT cleanup after the renderer was dropped: discards what the timeline left
    /// pinned and returns its blocks. Scans the tables, so it runs outside the renderer. After
    /// receipt backpressure, call it again to finish. Queued records stay queued: the producer
    /// still sends End and the caller still receives it.
    /// </summary>
    public HandleError? RecoverTimelineNonRt()
    {
        if (this.TimelineAttached)
            return HandleError.TimelineBusy;
        if (!this._timelineDirty)
            return null;
        if (this._edgeCredit is { } edge && this.DiscardEdge(edge.Handle, edge.Generation) is { } edgeError)
            return edgeError;
        for (int index = 0; index < this._segments.Length; index++)
        {
            if (this._segments[index] is { } state && state.SequencePin && this.DiscardSegment(state.Handle) is { } error)
                return error;
        }
        for (int index = 0; index < this._retained.Length; index++)
        {
            if (this._retained[index] is { } held
                && this.ReturnBlock(new RetainedBlockId(this.Pool, index, held.Slot.Incarnation)) is { } error)
                return error;
        }
        for (int index = 0; index < this._segments.Length; index++)
        {
            if (this._segments[index] is { } state && state.SequencePin && this.Unpin(state.Handle) is { } error)
                return error;
        }
        this._timelineDirty = false;
        return null;
    }

    #endregion

    #region Internal methods

    /// <summary>
    /// Final non-RT teardown, called by <see cref="PoolParts.Recover"/> after every
    /// executor and endpoint use has ended. Hands every queued and retained slot to
    /// <paramref name="recover"/> and retires its content; it emits no End or Retired
    /// receipts. It is the receiver's last call.
    /// </summary>
    internal void RecoverSlotsNonRt(Action<Slot> recover)
    {
        if (this._edgeCredit is { } edge && this.DiscardEdge(edge.Handle, edge.Generation) is not null)
            throw new InvalidOperationException("owned edge debt");
        // Begin may still be queued too. A queued Audio record owns its whole content and keeps
        // its slot incarnation from being reused.
        while (this._forward.TryPop(out Record record))
        {
            if (record.Kind != RecordKind.Audio)
                continue;
            this.RetireRecoveredRaw(record.Segment, record.Used.Value);
            recover(record.Slot);
        }
        for (int index = 0; index < this._retained.Length; index++)
        {
            if (this._retained[index] is not { } held)
                continue;
            this._retained[index] = null;
            this.RetireRecoveredRaw(held.Segment, held.Used.Value - held.ReleasedPrefix);
            recover(held.Slot);
        }
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The block <paramref name="block"/> names; fails when it belongs to another pool or
    /// its slot holds another incarnation
    /// </summary>
    private HandleError? Block(RetainedBlockId block, out Retained held)
    {
        held = default;
        if (!ReferenceEquals(this.Pool, block.Pool)
            || (uint)block.Index >= (uint)this._retained.Length || this._retained[block.Index] is not { } found
            || found.Slot.Incarnation != block.Incarnation)
            return HandleError.Stale;
        held = found;
        return null;
    }

    /// <summary>
    /// The segment's retired total once the block is returned; fails when the return or
    /// receipt queue has no room for what the return emits
    /// </summary>
    private HandleError? CheckReturn(RetainedBlockId block, out ulong next)
    {
        next = 0;
        if (this.Block(block, out Retained held) is { } error)
            return error;
        SegmentHandle handle = held.Segment;
        if (this._returned.IsFull)
            return HandleError.ReturnBackpressure;
        ReceivingSegment state = this._segments[handle.Index] ?? throw new InvalidOperationException("retained segment");
        if (!state.SequencePin && state.End && state.RetainedBlocks == 1 && state.Boundary && this._events.IsFull)
            return HandleError.ReceiptBackpressure;
        return this.CheckRetirement(handle, held.Used.Value - held.ReleasedPrefix, out next);
    }

    /// <summary>
    /// The receiver state of the segment <paramref name="handle"/> names; fails when it
    /// belongs to another pool or to a retired incarnation
    /// </summary>
    private HandleError? State(SegmentHandle handle, out ReceivingSegment state)
    {
        state = default;
        if (!ReferenceEquals(this.Pool, handle.Pool)
            || (uint)handle.Index >= (uint)this._segments.Length || this._segments[handle.Index] is not { } found
            || found.Handle != handle)
            return HandleError.Stale;
        state = found;
        return null;
    }

    /// <summary>
    /// Resolves the segment's boundary with <paramref name="outcome"/> and retires the
    /// segment if nothing else holds it
    /// </summary>
    private HandleError? ResolveBoundary(SegmentHandle handle, BoundaryOutcome outcome)
    {
        if (this.State(handle, out ReceivingSegment state) is { } error)
            return error;
        if (state.Boundary)
            return HandleError.AlreadyResolved;
        if (outcome == BoundaryOutcome.Reached && (!state.AudioSeen || handle.Cancelled))
            return HandleError.BoundaryUnavailable;
        int needed = 1 + (!state.SequencePin && state.End && state.RetainedBlocks == 0 ? 1 : 0);
        if (this._events.FreeSlots < needed)
            return HandleError.ReceiptBackpressure;
        this._segments[handle.Index] = state with { Boundary = true };
        this.Emit(LedgerEvent.BoundaryResolved(handle, outcome));
        this.RetireIfReady(handle);
        return null;
    }

    /// <summary>
    /// Emits Retired and frees the segment's state once it ended, holds no block, has its
    /// boundary resolved and no sequence pin
    /// </summary>
    private void RetireIfReady(SegmentHandle handle)
    {
        ReceivingSegment state = this._segments[handle.Index] ?? throw new InvalidOperationException("live segment");
        if (state.SequencePin || !state.End || state.RetainedBlocks != 0 || !state.Boundary)
            return;
        if (this._edgeCredit is { } edge && edge.Handle == handle)
            throw new InvalidOperationException("edge ownership must close before Retired");
        if (Volatile.Read(ref handle.Cell.Published) != Volatile.Read(ref handle.Cell.Retired))
            throw new InvalidOperationException("all raw content must retire before metadata reuse");
        this.Emit(LedgerEvent.Retired(handle));
        this._segments[handle.Index] = null;
    }

    /// <summary>
    /// Pushes a receipt whose room admission reserved
    /// </summary>
    private void Emit(LedgerEvent ledgerEvent)
    {
        bool pushed = this._events.TryPush(ledgerEvent);
        Debug.Assert(pushed, "receipt capacity reserved by admission");
    }

    /// <summary>
    /// Releases the timeline's sequence pin of the segment and retires it if nothing else
    /// holds it
    /// </summary>
    private HandleError? Unpin(SegmentHandle handle)
    {
        if (this.State(handle, out ReceivingSegment state) is { } error)
            return error;
        if (state.End && state.RetainedBlocks == 0 && state.Boundary && this._events.IsFull)
            return HandleError.ReceiptBackpressure;
        this._segments[handle.Index] = state with { SequencePin = false };
        this.RetireIfReady(handle);
        return null;
    }

    /// <summary>
    /// Adds <paramref name="amount"/> recovered units to the segment's retired counter
    /// </summary>
    private void RetireRecoveredRaw(SegmentHandle handle, ulong amount)
    {
        if (!ReferenceEquals(this.Pool, handle.Pool))
            throw new InvalidOperationException("recovered segment of this pool");
        // Add only the content this call owns: returned slots and edge tails were already
        // retired, so jumping `Retired` straight to `Published` would be wrong
        ulong retired = Volatile.Read(ref handle.Cell.Retired);
        if (retired > ulong.MaxValue - amount || retired + amount > Volatile.Read(ref handle.Cell.Published))
            throw new InvalidOperationException("owned recovery debt within published raw quantity");
        Volatile.Write(ref handle.Cell.Retired, retired + amount);
    }

    #endregion

    #region Properties

    /// <summary>
    /// The pool the receiver reads
    /// </summary>
    public PoolIdentity Pool { get; }

    /// <summary>
    /// A timeline is attached
    /// </summary>
    public bool TimelineAttached { get; private set; }

    /// <summary>
    /// The units the producers promised and this receiver has not received yet, over every segment begun and not ended
    /// </summary>
    public ulong UnreceivedPromise
    {
        get
        {
            ulong total = 0;

            foreach (ReceivingSegment? state in this._segments)
            {
                if (state is { End: false } open)
                    total += this.Unreceived(open.Handle);
            }
            return total;
        }
    }

    /// <summary>
    /// Records queued right now, from one acquire load of the queue tail. The owner uses
    /// it as a read frontier and pops nothing between taking the count and installing
    /// it.
    /// </summary>
    public RecordCount QueuedRecords => new RecordCount((ulong)this._forward.Count);

    #endregion

    #region Nested types

    /// <summary>
    /// A received block held until it is returned; <see cref="ReleasedPrefix"/> is the
    /// part already acknowledged as consumed
    /// </summary>
    /// <param name="Slot">The slot holding the block</param>
    /// <param name="Segment">The block's segment</param>
    /// <param name="Used">Valid content of the block</param>
    /// <param name="ReleasedPrefix">Content already acknowledged as consumed</param>
    private readonly record struct Retained(Slot Slot, SegmentHandle Segment, AudioLength Used, ulong ReleasedPrefix);

    /// <summary>
    /// The unconsumed DSD tail (under 32 bits) of a returned block, kept by the receiver
    /// so it can be played together with the next block
    /// </summary>
    /// <param name="Handle">The tail's segment</param>
    /// <param name="Generation">The renderer's edge generation the credit belongs to</param>
    /// <param name="Valid">Bits per channel of the tail</param>
    /// <param name="Retired">Bits per channel already consumed</param>
    private readonly record struct EdgeCredit(SegmentHandle Handle, ulong Generation, ulong Valid, ulong Retired);

    /// <summary>
    /// Receiver-side state of one segment between its Begin and its Retired receipt.
    /// <see cref="SequencePin"/> is set while a timeline still holds the segment
    /// </summary>
    /// <param name="Handle">The segment</param>
    /// <param name="RetainedBlocks">Blocks of the segment held</param>
    /// <param name="AudioSeen">An audio record of the segment was received</param>
    /// <param name="End">The End record was received</param>
    /// <param name="Boundary">The boundary was resolved</param>
    /// <param name="SequencePin">A timeline still holds the segment</param>
    /// <param name="Received">The units of the audio records received</param>
    private readonly record struct ReceivingSegment(
        SegmentHandle Handle, int RetainedBlocks, bool AudioSeen, bool End, bool Boundary, bool SequencePin, ulong Received);

    #endregion
}
