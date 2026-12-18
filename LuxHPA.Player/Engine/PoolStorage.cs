// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// Sample memory and segment cells of one pool
/// </summary>
internal sealed class PoolStorage
{
    #region Fields

    /// <summary>
    /// Sample storage of every slot
    /// </summary>
    private readonly byte[] _samples;

    /// <summary>
    /// Shared state of each segment, by segment index
    /// </summary>
    private readonly SegmentCell[] _cells;

    /// <summary>
    /// The identity shared by the pool's endpoints
    /// </summary>
    private readonly PoolIdentity _identity = new PoolIdentity();

    /// <summary>
    /// The pool's layout
    /// </summary>
    private readonly ValidatedPoolLayout _layout;

    #endregion

    #region Constructor

    /// <summary>
    /// Allocates the pool. Allocation happens only here and in <see cref="Split"/>,
    /// outside RT.
    /// </summary>
    public PoolStorage(ValidatedPoolLayout layout)
    {
        this._samples = new byte[layout.SampleBytes];
        this._cells = new SegmentCell[layout.Segments];
        for (int index = 0; index < this._cells.Length; index++)
            this._cells[index] = new SegmentCell();
        this._layout = layout;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Resets the shared state and builds the ledger, producer and receiver over this
    /// storage. It is split again only after every endpoint, ticket and handle of the
    /// previous split has ended.
    /// </summary>
    public PoolParts Split()
    {
        CancelWriterSet writers = this._identity.CancelWriters();
        PoolIdentity pool = writers.Ledger.Pool;
        foreach (SegmentCell cell in this._cells)
        {
            cell.ResetProductionStateQuiescent();
            Volatile.Write(ref cell.TicketLive, false);
            Volatile.Write(ref cell.Abandoned, false);
        }
        Stack<Slot> free = new Stack<Slot>(this._layout.Slots);
        for (int index = 0; index < this._layout.Slots; index++)
            free.Push(new Slot(index, 0));
        SpscQueue<Record> forward = new SpscQueue<Record>(this._layout.Forward);
        SpscQueue<Slot> returned = new SpscQueue<Slot>(this._layout.Slots);
        SpscQueue<Slot> descriptorReturns = new SpscQueue<Slot>(this._layout.Descriptors);
        SpscQueue<LedgerEvent> receiverEvents = new SpscQueue<LedgerEvent>(this._layout.Receipts);
        SpscQueue<LedgerEvent> producerEvents = new SpscQueue<LedgerEvent>(this._layout.Production);
        AdmissionLedger ledger = new AdmissionLedger(pool, this._cells, this._layout, receiverEvents, producerEvents, writers.Ledger);
        PoolProducer producer = new PoolProducer(
            pool, this._samples, this._layout.SlotBytes, free, forward, returned, descriptorReturns, producerEvents,
            writers.Producer, this._layout.Descriptors);
        PoolReceiver receiver = new PoolReceiver(
            pool, this._samples, forward, returned, descriptorReturns, receiverEvents, writers.Receiver, this._layout);
        return new PoolParts(ledger, producer, receiver, this._layout.Slots);
    }

    #endregion

    #region Properties

    /// <summary>
    /// The identity shared by the pool's endpoints, for tests that set its cancellation
    /// revision
    /// </summary>
    internal PoolIdentity Identity => this._identity;

    #endregion
}

/// <summary>
/// The three endpoints of a split pool. The owner stays outside every execution scope
/// and is released outside the real-time path; threads and callbacks get its
/// endpoints.
/// </summary>
internal sealed class PoolParts
{
    #region Fields

    /// <summary>
    /// Slots of the pool
    /// </summary>
    private readonly int _slots;

    #endregion

    #region Constructor

    /// <summary>
    /// The endpoints of a pool of <paramref name="slots"/> slots
    /// </summary>
    public PoolParts(AdmissionLedger ledger, PoolProducer producer, PoolReceiver receiver, int slots)
    {
        this.Ledger = ledger;
        this.Producer = producer;
        this.Receiver = receiver;
        this._slots = slots;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Takes every slot back and reports whether each came back exactly once. Called
    /// once, after every endpoint use and executor has ended, as the parts' last call.
    /// Non-RT: it scans all storage.
    /// </summary>
    public RecoveryReport Recover()
    {
        SlotTally tally = new SlotTally(this._slots);
        // Every execution use has ended, so nothing publishes meanwhile. Retire queued and
        // retained content and the edge, then collect slots.
        this.Receiver.RecoverSlotsNonRt(tally.Observe);
        this.Producer.RecoverSlotsNonRt(tally.Observe);
        return new RecoveryReport(new SlotCount(tally.Count), tally.Count == (ulong)this._slots && !tally.Duplicates);
    }

    #endregion

    #region Properties

    /// <summary>
    /// The ledger, driven by the control thread
    /// </summary>
    public AdmissionLedger Ledger { get; }

    /// <summary>
    /// The producer, driven by the media executor
    /// </summary>
    public PoolProducer Producer { get; }

    /// <summary>
    /// The receiver, driven by the renderer
    /// </summary>
    public PoolReceiver Receiver { get; }

    #endregion

    #region Nested types

    /// <summary>
    /// Counts the slots taken back by <see cref="Recover"/> and notes any that came back twice
    /// </summary>
    private sealed class SlotTally
    {
        #region Fields

        /// <summary>
        /// Slots taken back, by slot index
        /// </summary>
        private readonly bool[] _seen;

        #endregion

        #region Constructor

        /// <summary>
        /// A tally of <paramref name="slots"/> slots, none taken back
        /// </summary>
        public SlotTally(int slots)
        {
            this._seen = new bool[slots];
        }

        #endregion

        #region Public methods

        /// <summary>
        /// Records <paramref name="slot"/> as taken back
        /// </summary>
        public void Observe(Slot slot)
        {
            if (this._seen[slot.Index])
            {
                this.Duplicates = true;
            }
            else
            {
                this._seen[slot.Index] = true;
                this.Count++;
            }
        }

        #endregion

        #region Properties

        /// <summary>
        /// Distinct slots taken back
        /// </summary>
        public ulong Count { get; private set; }

        /// <summary>
        /// A slot came back more than once
        /// </summary>
        public bool Duplicates { get; private set; }

        #endregion
    }

    #endregion
}

/// <summary>
/// Result of <see cref="PoolParts.Recover"/>: <paramref name="Complete"/> when every
/// slot came back exactly once
/// </summary>
/// <param name="Recovered">Distinct slots taken back</param>
/// <param name="Complete">True when every slot came back exactly once</param>
internal readonly record struct RecoveryReport(SlotCount Recovered, bool Complete);
