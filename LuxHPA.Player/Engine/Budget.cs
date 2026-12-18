// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// Capacities of the preallocated pool and its queues, checked by
/// <see cref="Validate"/>
/// </summary>
/// <param name="Slots">Slots in the pool</param>
/// <param name="SlotBytes">Bytes per slot; a multiple of 8, one stereo frame</param>
/// <param name="Segments">Segment entries in the admission ledger: how many segments can be
/// admitted at once.</param>
/// <param name="AudioDescriptors">Audio blocks the producer may have in flight; one is taken per
/// leased slot and returned when the receiver takes the block.</param>
/// <param name="ForwardRecords">Capacity of the producer-to-receiver record queue (Begin, Audio
/// and End records).</param>
/// <param name="BoundaryFacts">Boundary facts available to admissions; each admitted segment
/// holds one until its boundary is resolved.</param>
/// <param name="ProductionFacts">Production facts available to admissions, also the capacity of
/// the producer's receipt queue; each admitted segment holds one until its production
/// ends.</param>
internal readonly record struct PoolLayout(
    SlotCount Slots, StorageBytes SlotBytes, SegmentCount Segments, RecordCount AudioDescriptors, RecordCount ForwardRecords, FactCount BoundaryFacts, FactCount ProductionFacts)
{
    /// <summary>
    /// Checks the capacities against each other and against allocation limits, without
    /// allocating. Fails when a required capacity is zero, the slot size is not a whole number of
    /// stereo frames, forward records are too few, or a capacity or a derived allocation exceeds
    /// what an array or a queue can index.
    /// </summary>
    public LayoutError? Validate(out ValidatedPoolLayout validated)
    {
        validated = default;
        if (this.Slots.Value > int.MaxValue)
            return LayoutError.Overflow;
        int slots = (int)this.Slots.Value;
        ulong bytes = this.SlotBytes.Value;
        if (bytes % 8 != 0)
            return LayoutError.InvalidSlotBytes;
        if (bytes / 2 > int.MaxValue)
            return LayoutError.Overflow;
        int frames = (int)(bytes / 8);
        int pairs = (int)(bytes / 2);
        if (this.Segments.Value > int.MaxValue || this.AudioDescriptors.Value > int.MaxValue
            || this.ForwardRecords.Value > int.MaxValue || this.BoundaryFacts.Value > int.MaxValue
            || this.ProductionFacts.Value > int.MaxValue)
            return LayoutError.Overflow;
        int segments = (int)this.Segments.Value;
        int descriptors = (int)this.AudioDescriptors.Value;
        int forward = (int)this.ForwardRecords.Value;
        int boundary = (int)this.BoundaryFacts.Value;
        int production = (int)this.ProductionFacts.Value;
        if (slots == 0 || frames == 0 || segments == 0 || descriptors == 0 || forward == 0 || boundary == 0
            || production == 0)
            return LayoutError.ZeroCapacity;
        if (forward < segments * 2L + descriptors)
            return LayoutError.InsufficientRecords;
        long sampleBytes = (long)slots * pairs * 2;
        if (sampleBytes > Array.MaxLength)
            return LayoutError.Overflow;
        long receipts = segments * 4L;
        if (receipts > int.MaxValue)
            return LayoutError.Overflow;
        // A queue indexes positions up to twice its capacity
        if (slots > int.MaxValue / 2 || descriptors > int.MaxValue / 2 || forward > int.MaxValue / 2
            || receipts > int.MaxValue / 2 || production > int.MaxValue / 2)
            return LayoutError.Overflow;
        validated = new ValidatedPoolLayout(
            this, slots, frames, pairs, segments, descriptors, forward, boundary, production,
            (int)sampleBytes, (int)receipts);
        return null;
    }
}

/// <summary>
/// Reason <see cref="PoolLayout.Validate"/> or <see cref="ControlLimits.Validate"/>
/// rejected a set of capacities
/// </summary>
internal enum LayoutError
{
    /// <summary>
    /// A required capacity is zero
    /// </summary>
    ZeroCapacity,
    /// <summary>
    /// Slot size is not a multiple of one 8-byte stereo frame
    /// </summary>
    InvalidSlotBytes,
    /// <summary>
    /// Fewer forward records than two per segment plus one per audio
    /// descriptor
    /// </summary>
    InsufficientRecords,
    /// <summary>
    /// A capacity does not fit in <see cref="int"/>, or a derived array or queue would
    /// exceed what it can index
    /// </summary>
    Overflow,
}

/// <summary>
/// A <see cref="PoolLayout"/> that passed validation, with its capacities converted
/// to <see cref="int"/>
/// </summary>
/// <param name="Raw">The layout as given</param>
/// <param name="Slots">Slots in the pool</param>
/// <param name="Frames">Stereo frames per slot</param>
/// <param name="Pairs">Two-byte units per slot</param>
/// <param name="Segments">Segment entries</param>
/// <param name="Descriptors">Audio descriptors</param>
/// <param name="Forward">Capacity of the forward record queue</param>
/// <param name="Boundary">Boundary facts</param>
/// <param name="Production">Production facts, also the capacity of the producer's receipt
/// queue.</param>
/// <param name="SampleBytes">Bytes of sample storage over every slot</param>
/// <param name="Receipts">Capacity of the receiver's receipt queue, four per segment</param>
internal readonly record struct ValidatedPoolLayout(
    PoolLayout Raw, int Slots, int Frames, int Pairs, int Segments, int Descriptors, int Forward,
    int Boundary, int Production, int SampleBytes, int Receipts)
{
    /// <summary>
    /// Bytes per slot
    /// </summary>
    public int SlotBytes => this.Pairs * 2;
}

/// <summary>
/// Size of the ordered control queue and how many records one pump may process. Sized
/// separately from the audio pool; validated and allocated outside the real-time path.
/// </summary>
/// <param name="Capacity">Capacity of the ordered control queue, in records</param>
/// <param name="WorkPerPump">Most records one control pump processes before returning</param>
internal readonly record struct ControlLimits(RecordCount Capacity, RecordCount WorkPerPump)
{
    /// <summary>
    /// Rejects a zero capacity or work per pump, and a capacity a queue cannot
    /// index
    /// </summary>
    public LayoutError? Validate(out ValidatedControlLimits validated)
    {
        validated = default;
        if (this.Capacity.Value == 0 || this.WorkPerPump.Value == 0)
            return LayoutError.ZeroCapacity;
        if (this.Capacity.Value > int.MaxValue / 2)
            return LayoutError.Overflow;
        validated = new ValidatedControlLimits((int)this.Capacity.Value, this.WorkPerPump.Value);
        return null;
    }
}

/// <summary>
/// A <see cref="ControlLimits"/> that passed <see cref="ControlLimits.Validate"/>
/// </summary>
/// <param name="Capacity">Capacity of the ordered control queue</param>
/// <param name="Work">Most records one pump processes</param>
internal readonly record struct ValidatedControlLimits(int Capacity, ulong Work);

/// <summary>
/// Reason the <see cref="AdmissionLedger"/> refused an admission or a handle
/// operation
/// </summary>
internal enum AdmissionError
{
    /// <summary>
    /// Every segment entry is occupied
    /// </summary>
    SegmentCapacity,
    /// <summary>
    /// No boundary fact is free
    /// </summary>
    BoundaryCapacity,
    /// <summary>
    /// No production fact is free
    /// </summary>
    ProductionCapacity,
    /// <summary>
    /// A segment with the same id is already admitted
    /// </summary>
    DuplicateSegment,
    /// <summary>
    /// The entry's generation counter would overflow, so the cell cannot be
    /// reused
    /// </summary>
    IncarnationExhausted,
    /// <summary>
    /// The handle does not match a live ledger entry: the segment was released or the
    /// cell holds a later incarnation
    /// </summary>
    StaleHandle,
}

/// <summary>
/// How a segment's boundary was resolved: playback reached it, or the segment ended
/// empty, was cancelled or was discarded before it played
/// </summary>
internal enum BoundaryOutcome
{
    /// <summary>
    /// Playback reached the boundary
    /// </summary>
    Reached,
    /// <summary>
    /// The boundary was resolved without playing: the segment ended empty or was
    /// discarded
    /// </summary>
    Unused,
}

/// <summary>
/// What a <see cref="LedgerEvent"/> reports
/// </summary>
internal enum LedgerEventKind
{
    /// <summary>
    /// The receiver took the segment's Begin record
    /// </summary>
    BeginAcquired,
    /// <summary>
    /// The receiver took the segment's End record
    /// </summary>
    EndAcquired,
    /// <summary>
    /// The receiver resolved the segment's boundary
    /// </summary>
    Boundary,
    /// <summary>
    /// The receiver let go of the segment: End taken, every block returned, boundary
    /// resolved and the timeline's sequence pin released
    /// </summary>
    Retired,
    /// <summary>
    /// The producer closed the segment
    /// </summary>
    Production,
}

/// <summary>
/// Receipt sent to the ledger by the receiver or the producer thread for one
/// segment
/// </summary>
internal readonly record struct LedgerEvent
{
    /// <summary>
    /// A receipt of <paramref name="kind"/> for <paramref name="handle"/>
    /// </summary>
    private LedgerEvent(LedgerEventKind kind, SegmentHandle handle, BoundaryOutcome boundary, ProductionOutcome production)
    {
        this.Kind = kind;
        this.Handle = handle;
        this.Boundary = boundary;
        this.Production = production;
    }

    /// <summary>
    /// The receiver took the segment's Begin record
    /// </summary>
    public static LedgerEvent BeginAcquired(SegmentHandle handle) => new LedgerEvent(LedgerEventKind.BeginAcquired, handle, default, default);

    /// <summary>
    /// The receiver took the segment's End record
    /// </summary>
    public static LedgerEvent EndAcquired(SegmentHandle handle) => new LedgerEvent(LedgerEventKind.EndAcquired, handle, default, default);

    /// <summary>
    /// The receiver resolved the segment's boundary with <paramref name="outcome"/>
    /// </summary>
    public static LedgerEvent BoundaryResolved(SegmentHandle handle, BoundaryOutcome outcome) =>
        new LedgerEvent(LedgerEventKind.Boundary, handle, outcome, default);

    /// <summary>
    /// The receiver let go of the segment
    /// </summary>
    public static LedgerEvent Retired(SegmentHandle handle) => new LedgerEvent(LedgerEventKind.Retired, handle, default, default);

    /// <summary>
    /// The producer closed the segment with <paramref name="outcome"/>
    /// </summary>
    public static LedgerEvent ProductionEnded(SegmentHandle handle, ProductionOutcome outcome) =>
        new LedgerEvent(LedgerEventKind.Production, handle, default, outcome);

    /// <summary>
    /// What the receipt reports
    /// </summary>
    public LedgerEventKind Kind { get; }

    /// <summary>
    /// The segment the receipt is for
    /// </summary>
    public SegmentHandle Handle { get; }

    /// <summary>
    /// How the boundary was resolved, for <see cref="LedgerEventKind.Boundary"/>
    /// </summary>
    public BoundaryOutcome Boundary { get; }

    /// <summary>
    /// How production ended, for <see cref="LedgerEventKind.Production"/>
    /// </summary>
    public ProductionOutcome Production { get; }
}

/// <summary>
/// Result of one <see cref="AdmissionLedger.PollOne"/>: the event it applied, if any,
/// and the segment it closed as abandoned or released
/// </summary>
/// <param name="Event">Receipt applied by this poll, if either queue had one</param>
/// <param name="Abandoned">Segment whose ticket died before its Begin was handed over; this poll
/// closed all of its obligations.</param>
/// <param name="Released">Segment whose entry this poll freed, once every receipt had arrived
/// and no ticket was left.</param>
internal readonly record struct LedgerPoll(LedgerEvent? Event, SegmentHandle? Abandoned, SegmentHandle? Released);

/// <summary>
/// Control-thread table of admitted segments. Each admission takes a segment entry plus
/// one boundary and one production fact; <see cref="PollOne"/> collects the receipts and frees
/// the entry when all of them have arrived.
/// </summary>
internal sealed class AdmissionLedger
{
    #region Fields

    /// <summary>
    /// Shared state of each segment entry, by entry index
    /// </summary>
    private readonly SegmentCell[] _cells;

    /// <summary>
    /// Admitted segments, by entry index
    /// </summary>
    private readonly Entry[] _entries;

    /// <summary>
    /// Incarnations of each entry, by entry index
    /// </summary>
    private readonly ulong[] _generations;

    /// <summary>
    /// Receipts of the receiver
    /// </summary>
    private readonly SpscQueue<LedgerEvent> _receiverEvents;

    /// <summary>
    /// Receipts of the producer
    /// </summary>
    private readonly SpscQueue<LedgerEvent> _producerEvents;

    /// <summary>
    /// The ledger's writer of cancellations
    /// </summary>
    private readonly CancelWriter _cancelWriter;

    /// <summary>
    /// Boundary facts free for admissions
    /// </summary>
    private int _boundaryFree;

    /// <summary>
    /// Production facts free for admissions
    /// </summary>
    private int _productionFree;

    /// <summary>
    /// Entry where the next poll starts looking for an occupied one
    /// </summary>
    private int _cursor;

    /// <summary>
    /// The last poll looked at the producer's queue first
    /// </summary>
    private bool _producerTurn;

    #endregion

    #region Constructor

    /// <summary>
    /// A ledger over <paramref name="cells"/>, one entry per segment of
    /// <paramref name="layout"/>, reading the receipts of the receiver and the producer
    /// </summary>
    public AdmissionLedger(
        PoolIdentity pool, SegmentCell[] cells, ValidatedPoolLayout layout, SpscQueue<LedgerEvent> receiverEvents,
        SpscQueue<LedgerEvent> producerEvents, CancelWriter cancelWriter)
    {
        this.Pool = pool;
        this._cells = cells;
        this._entries = new Entry[layout.Segments];
        this._generations = new ulong[layout.Segments];
        this._boundaryFree = layout.Boundary;
        this._productionFree = layout.Production;
        this._receiverEvents = receiverEvents;
        this._producerEvents = producerEvents;
        this._cancelWriter = cancelWriter;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Admits a PCM segment, reserving one entry plus one boundary and one production
    /// fact until all its receipts are back. Fails without side effects if the segment id is
    /// already admitted or a capacity is exhausted.
    /// </summary>
    public AdmissionError? TryAdmit(SegmentDescriptor descriptor, out AdmissionTicket ticket) =>
        this.TryAdmitStream(StreamSegmentDescriptor.Pcm(descriptor), out ticket);

    /// <summary>
    /// Admits a DSD segment, with the same reservations and capacity failures as
    /// <see cref="TryAdmit"/>
    /// </summary>
    public AdmissionError? TryAdmitDsd(DsdSegmentDescriptor descriptor, out AdmissionTicket ticket) =>
        this.TryAdmitStream(StreamSegmentDescriptor.Dsd(descriptor), out ticket);

    /// <summary>
    /// Cancels the segment: production stops and its published payload is not played.
    /// Repeating it is harmless; the entry is released once every receipt has arrived.
    /// </summary>
    public AdmissionError? Cancel(SegmentHandle handle)
    {
        if ((uint)handle.Index >= (uint)this._entries.Length || !this._entries[handle.Index].Live
            || this._entries[handle.Index].Handle != handle)
            return AdmissionError.StaleHandle;
        this._cancelWriter.Cancel(handle);
        return null;
    }

    /// <summary>
    /// Applies at most one event, alternating between the producer and receiver queues,
    /// then examines the next occupied segment after the cursor (empty cells are skipped). The
    /// work per call is bounded: the control thread keeps polling to drain receipts.
    /// </summary>
    public LedgerPoll PollOne()
    {
        LedgerEvent? polled = this.ApplyNextEvent();
        SegmentHandle? released = this.ExamineNextEntry(out SegmentHandle? abandoned);
        return new LedgerPoll(polled, abandoned, released);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Pops one receipt, from the producer's queue first on alternate calls, and records it
    /// on its entry when the entry is still the receipt's incarnation
    /// </summary>
    /// <returns>The receipt popped; null when both queues are empty</returns>
    private LedgerEvent? ApplyNextEvent()
    {
        SpscQueue<LedgerEvent> first;
        SpscQueue<LedgerEvent> second;

        this._producerTurn = !this._producerTurn;
        if (this._producerTurn)
        {
            first = this._producerEvents;
            second = this._receiverEvents;
        }
        else
        {
            first = this._receiverEvents;
            second = this._producerEvents;
        }
        LedgerEvent? polled = null;
        if (first.TryPop(out LedgerEvent popped) || second.TryPop(out popped))
        {
            polled = popped;
            SegmentHandle handle = popped.Handle;
            if ((uint)handle.Index < (uint)this._entries.Length && this._entries[handle.Index].Live
                && this._entries[handle.Index].Handle == handle)
            {
                ref Entry target = ref this._entries[handle.Index];
                switch (popped.Kind)
                {
                    case LedgerEventKind.BeginAcquired:
                        target.Begin = true;
                        break;
                    case LedgerEventKind.EndAcquired:
                        target.End = true;
                        break;
                    case LedgerEventKind.Retired:
                        target.Retired = true;
                        break;
                    case LedgerEventKind.Boundary when !target.Boundary:
                        target.Boundary = true;
                        this._boundaryFree++;
                        break;
                    case LedgerEventKind.Production when !target.Production:
                        target.Production = true;
                        this._productionFree++;
                        break;
                }
            }
        }
        return polled;
    }

    /// <summary>
    /// Examines the next occupied entry after the cursor: closes every obligation of a
    /// segment whose ticket died before its Begin was handed over, and frees the entry once
    /// every receipt has arrived and no ticket is left
    /// </summary>
    /// <param name="abandoned">The segment closed as abandoned, if any</param>
    /// <returns>The segment whose entry was freed, if any</returns>
    private SegmentHandle? ExamineNextEntry(out SegmentHandle? abandoned)
    {
        int length = this._entries.Length;
        int index = this._cursor;
        for (int step = 0; step < length; step++)
        {
            int candidate = (this._cursor + step) % length;
            if (this._entries[candidate].Live)
            {
                index = candidate;
                break;
            }
        }
        this._cursor = (index + 1) % length;
        abandoned = null;
        SegmentHandle? released = null;
        ref Entry entry = ref this._entries[index];
        if (entry.Live)
        {
            SegmentCell cell = entry.Handle.Cell;
            if (Volatile.Read(ref cell.Abandoned) && !Volatile.Read(ref cell.TicketLive) && !entry.Production)
            {
                // The ticket died before Begin was handed over, so no marker, boundary or
                // production fact will arrive: close every obligation here
                entry.Begin = true;
                entry.End = true;
                entry.Retired = true;
                if (!entry.Boundary)
                {
                    this._boundaryFree++;
                    entry.Boundary = true;
                }
                this._productionFree++;
                entry.Production = true;
                abandoned = entry.Handle;
            }
            if (entry.Begin && entry.End && entry.Boundary && entry.Production && entry.Retired
                && !Volatile.Read(ref cell.TicketLive))
            {
                if (Volatile.Read(ref cell.Published) != Volatile.Read(ref cell.Retired))
                    throw new InvalidOperationException("released incarnation must have no unretired raw payload");
                released = entry.Handle;
                entry = default;
            }
        }
        return released;
    }

    /// <summary>
    /// Admits <paramref name="descriptor"/> into the first free entry, after every
    /// capacity and identity check
    /// </summary>
    private AdmissionError? TryAdmitStream(StreamSegmentDescriptor descriptor, out AdmissionTicket ticket)
    {
        ticket = null!;
        int index = -1;
        for (int i = 0; i < this._entries.Length; i++)
        {
            if (!this._entries[i].Live)
            {
                if (index < 0)
                    index = i;
            }
            else if (this._entries[i].Handle.Descriptor.Id == descriptor.Id)
            {
                return AdmissionError.DuplicateSegment;
            }
        }
        if (index < 0)
            return AdmissionError.SegmentCapacity;
        if (this._boundaryFree == 0)
            return AdmissionError.BoundaryCapacity;
        if (this._productionFree == 0)
            return AdmissionError.ProductionCapacity;
        if (this._generations[index] == ulong.MaxValue)
            return AdmissionError.IncarnationExhausted;
        ulong generation = this._generations[index] + 1;
        SegmentCell cell = this._cells[index];
        SegmentHandle handle = new SegmentHandle(this.Pool, cell, index, generation, descriptor);
        // All checks run before any mutation. For its whole lifetime an entry reserves two
        // structural records and one boundary and one production fact.
        cell.ResetProductionStateQuiescent();
        Volatile.Write(ref cell.Abandoned, false);
        Volatile.Write(ref cell.TicketLive, true);
        this._generations[index] = generation;
        this._boundaryFree--;
        this._productionFree--;
        this._entries[index] = new Entry { Live = true, Handle = handle };
        ticket = new AdmissionTicket(handle);
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The pool whose segments the ledger admits
    /// </summary>
    public PoolIdentity Pool { get; }

    /// <summary>
    /// True if no segment was ever admitted; a ledger whose entries were all released is
    /// still used. Called only during non-RT construction.
    /// </summary>
    public bool IsFresh
    {
        get
        {
            foreach (ulong generation in this._generations)
            {
                if (generation != 0)
                    return false;
            }
            return true;
        }
    }

    #endregion

    #region Nested types

    /// <summary>
    /// One admitted segment and the receipts already received for it
    /// </summary>
    private struct Entry
    {
        /// <summary>
        /// The entry holds a segment
        /// </summary>
        public bool Live;

        /// <summary>
        /// The admitted segment
        /// </summary>
        public SegmentHandle Handle;

        /// <summary>
        /// The receiver took the Begin record
        /// </summary>
        public bool Begin;

        /// <summary>
        /// The receiver took the End record
        /// </summary>
        public bool End;

        /// <summary>
        /// The boundary was resolved and its fact is free again
        /// </summary>
        public bool Boundary;

        /// <summary>
        /// Production ended and its fact is free again
        /// </summary>
        public bool Production;

        /// <summary>
        /// The receiver let go of the segment
        /// </summary>
        public bool Retired;
    }

    #endregion
}
