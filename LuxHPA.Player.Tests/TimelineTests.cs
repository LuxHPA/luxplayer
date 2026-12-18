// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The renderer timeline: empty segments, cancelled PCM, explicit supersession, a cancel
/// racing a complete finish, endpoint and playback invalidation, and recovery before
/// reattach
/// </summary>
public sealed class TimelineTests
{
    #region Constants

    /// <summary>
    /// Full blocks of the streamed segment
    /// </summary>
    private const int FullBlocks = 129;

    /// <summary>
    /// PCM frames of the streamed segment: four per full block and two in the last one
    /// </summary>
    private const int TotalFrames = FullBlocks * 4 + 2;

    /// <summary>
    /// Bound of every wait loop of the streaming test
    /// </summary>
    private const int Spins = 1_000_000;

    #endregion

    #region Public methods

    /// <summary>
    /// An empty segment drains only after its End, with its boundary resolved as unused
    /// </summary>
    [Fact]
    public void EmptySegmentReachesDrainedOnlyAfterEndAndUnusedBoundary()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, TestSupport.PcmDescriptor(2), []);
        RenderStorage renderStorage = Storage(validated, 2);
        Rig renderer = Attach(renderStorage, receiver);
        Bind(renderer, 1);
        Assert.Null(renderer.Prepare(PcmRequest(1, PrepareMode.Content, 1), out PrepareResult result));
        Assert.Equal(PrepareOutcome.Drained, result.Outcome);
        bool unused = false;
        bool retired = false;
        for (int index = 0; index < 16; index++)
        {
            LedgerPoll poll = ledger.PollOne();
            if (poll.Event is not { } ledgerEvent)
                continue;
            if (ledgerEvent.Kind == LedgerEventKind.Boundary && ledgerEvent.Boundary == BoundaryOutcome.Unused)
                unused = true;
            else if (ledgerEvent.Kind == LedgerEventKind.Retired)
                retired = true;
        }
        Assert.True(unused);
        Assert.True(retired);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Published PCM of a cancelled segment is discarded and never prepared
    /// </summary>
    [Fact]
    public void CancelledPublishedPcmIsDiscardedAndNeverPrepared()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        SegmentHandle handle = Produce(ledger, producer, TestSupport.PcmDescriptor(7), [new CanonicalPcmFrame(71, 1), new CanonicalPcmFrame(72, 2)]);
        Assert.Null(ledger.Cancel(handle));
        RenderStorage renderStorage = Storage(validated, 2);
        Rig renderer = Attach(renderStorage, receiver);
        Bind(renderer, 1);
        Assert.Null(renderer.Prepare(PcmRequest(1, PrepareMode.Content, 2), out PrepareResult result));
        Assert.NotEqual(PrepareOutcome.Batch, result.Outcome);
        Assert.Equal(new PcmFrames(0), renderer.Snapshot().TimelineFrames);
        Assert.Equal(ContentPosition.Unannounced, renderer.Snapshot().Position.Content);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A finish as superseded is terminal and is not reported as complete
    /// </summary>
    [Fact]
    public void ExplicitFinishSupersededIsTerminalAndNotComplete()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(13), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        Assert.Null(producer.Finish(ProductionOutcome.Superseded));
        TestSupport.Ingest(validated, receiver);
        int productionSuperseded = 0;
        int productionComplete = 0;
        bool released = false;
        for (int index = 0; index < 24; index++)
        {
            LedgerPoll poll = ledger.PollOne();
            released |= poll.Released is not null;
            if (poll.Event is not { } production || production.Kind != LedgerEventKind.Production)
                continue;
            if (production.Production == ProductionOutcome.Superseded)
                productionSuperseded++;
            else if (production.Production == ProductionOutcome.Complete)
                productionComplete++;
        }
        Assert.Equal(1, productionSuperseded);
        Assert.Equal(0, productionComplete);
        Assert.True(released);
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A cancel racing a complete finish reports only a complete or cancelled production fact
    /// </summary>
    [Fact]
    public void ConcurrentCancelAndFinishCompleteHaveOnlyCompleteOrCancelledTerminalFacts()
    {
        for (ulong iteration = 0UL; iteration < 32; iteration++)
        {
            ValidatedPoolLayout validated = Layout();
            PoolParts parts = new PoolStorage(validated).Split();
            AdmissionLedger ledger = parts.Ledger;
            PoolProducer producer = parts.Producer;
            PoolReceiver receiver = parts.Receiver;
            Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(30 + iteration), out AdmissionTicket? ticket));
            SegmentHandle handle = ticket.Handle;
            using Barrier barrier = new Barrier(2);
            using ManualResetEventSlim begun = new ManualResetEventSlim();
            ProducerError? beginError = null;
            ProducerError? finishError = null;
            Thread thread = new Thread(() =>
            {
                beginError = producer.Begin(ticket);
                begun.Set();
                barrier.SignalAndWait();
                finishError = producer.Finish(ProductionOutcome.Complete);
            }) { IsBackground = true };
            thread.Start();
            Assert.True(begun.Wait(TimeSpan.FromSeconds(2)));
            Assert.Null(beginError);
            barrier.SignalAndWait();
            Assert.Null(ledger.Cancel(handle));
            Assert.True(thread.Join(TimeSpan.FromSeconds(2)));
            Assert.Null(finishError);
            TestSupport.Ingest(validated, receiver);
            int phantomSuperseded = 0;
            bool released = false;
            for (int index = 0; index < 32; index++)
            {
                LedgerPoll poll = ledger.PollOne();
                released |= poll.Released is not null;
                if (poll.Event is { } production && production.Kind == LedgerEventKind.Production
                    && production.Production == ProductionOutcome.Superseded)
                    phantomSuperseded++;
            }
            Assert.Equal(0, phantomSuperseded);
            Assert.True(released);
            Assert.True(parts.Recover().Complete);
        }
    }

    /// <summary>
    /// A producer thread and a renderer thread stream more than 128 blocks through three slots,
    /// with partial commits, and the ledger sees one reached boundary and one complete production
    /// </summary>
    [Fact]
    public void ScopedProducerRendererLedgerStreamsOver128ChunksWithBoundedSinkCommits()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(3), new StorageBytes(4 * 8), new SegmentCount(1), new RecordCount(3), new RecordCount(5),
            new FactCount(1), new FactCount(1));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        RenderStorage renderStorage = Storage(validated, 4);
        using ManualResetEventSlim ticketSent = new ManualResetEventSlim();
        using ManualResetEventSlim rendered = new ManualResetEventSlim();
        using ManualResetEventSlim producerDone = new ManualResetEventSlim();
        AdmissionLedger ledger = parts.Ledger;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(200), out AdmissionTicket? ticket));
        StreamRun run = new StreamRun(
            parts.Producer, parts.Receiver, renderStorage, ticket, ticketSent, rendered, producerDone);
        Thread producerThread = new Thread(run.Produce) { IsBackground = true };
        Thread rendererThread = new Thread(run.Render) { IsBackground = true };

        producerThread.Start();
        rendererThread.Start();
        ticketSent.Set();
        bool released = false;
        int reached = 0;
        int productionComplete = 0;
        for (int spin = 0; spin < Spins; spin++)
        {
            LedgerPoll poll = ledger.PollOne();
            released |= poll.Released is not null;
            if (poll.Event is { } ledgerEvent)
            {
                if (ledgerEvent.Kind == LedgerEventKind.Boundary && ledgerEvent.Boundary == BoundaryOutcome.Reached)
                    reached++;
                else if (ledgerEvent.Kind == LedgerEventKind.Production && ledgerEvent.Production == ProductionOutcome.Complete)
                    productionComplete++;
            }
            if (released && reached == 1 && productionComplete == 1)
                break;
            Thread.Yield();
        }
        Assert.True(rendered.Wait(TimeSpan.FromSeconds(5)));
        Assert.Null(run.RendererFailure);
        Assert.Equal(TotalFrames, run.OutputLength);
        for (int index = 0; index < TotalFrames; index++)
            Assert.Equal(new CanonicalPcmFrame(index, -index), run.Output[index]);
        Assert.True(released);
        Assert.Equal(1, reached);
        Assert.Equal(1, productionComplete);
        Assert.True(producerDone.Wait(TimeSpan.FromSeconds(2)), run.ProducerFailure?.ToString());
        producerThread.Join();
        rendererThread.Join();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// An endpoint invalidation clears the binding and the transport, and keeps the content not
    /// accepted yet
    /// </summary>
    [Fact]
    public void EndpointInvalidationClearsBindingAndTransportButRetainsUnacceptedContent()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, TestSupport.PcmDescriptor(4), [new CanonicalPcmFrame(41, 1), new CanonicalPcmFrame(42, 2)]);
        RenderStorage renderStorage = Storage(validated, 2);
        Rig renderer = Attach(renderStorage, receiver);
        Bind(renderer, 1);
        Assert.Null(renderer.Prepare(PcmRequest(1, PrepareMode.Content, 2), out PrepareResult old));
        Assert.True(
            old.Outcome == PrepareOutcome.Batch && !old.Batch.IsDsd, $"expected content batch, got {old.Outcome}");
        BatchId oldId = old.Batch.Pcm.Plan.Id;
        CanonicalPcmFrame[] oldSamples = [old.Batch.Pcm.Samples[0], old.Batch.Pcm.Samples[1]];
        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        Assert.Equal(0UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Null(renderer.Snapshot().Bound);
        Assert.Equal(new PcmFrames(2), renderer.Snapshot().TimelineFrames);
        Assert.Equal(
            CommitError.Binding, renderer.Commit(oldId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        Bind(renderer, 2);
        Assert.Null(renderer.Prepare(PcmRequest(2, PrepareMode.Content, 2), out PrepareResult retained));
        Assert.True(
            retained.Outcome == PrepareOutcome.Batch && !retained.Batch.IsDsd,
            $"expected retained content after endpoint reset, got {retained.Outcome}");
        Assert.Equal(oldSamples, retained.Batch.Pcm.Samples.ToArray());
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A playback invalidation discards the rows of the old epoch without exposing their PCM
    /// </summary>
    [Fact]
    public void PlaybackInvalidationDiscardsOldRowsWithoutExposingOldPcm()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, TestSupport.PcmDescriptor(5), [new CanonicalPcmFrame(51, 1), new CanonicalPcmFrame(52, 2)]);
        RenderStorage renderStorage = Storage(validated, 2);
        Rig renderer = Attach(renderStorage, receiver);
        Bind(renderer, 1);
        Assert.Null(renderer.InvalidatePlayback(new PlaybackEpoch(2)));
        Assert.Null(renderer.SubmitExecution(
            new ExecutionCommand(new PlaybackEpoch(2), new CommandSeq(1), ExecutionAction.Resume)));
        for (int index = 0; index < 8; index++)
        {
            Assert.Null(renderer.Service(out WorkProgress progress));
            if (!progress.Deferred)
                break;
        }
        Assert.Equal(new PcmFrames(0), renderer.Snapshot().TimelineFrames);
        Assert.Equal(ContentPosition.Unannounced, renderer.Snapshot().Position.Content);
        Assert.Null(renderer.Prepare(PcmRequest(1, PrepareMode.Content, 2), out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.AwaitingInput || result.Outcome == PrepareOutcome.Deferred);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Records of a future playback epoch wait behind the current content until the epoch
    /// advances
    /// </summary>
    [Fact]
    public void FuturePlaybackRecordsDoNotPreemptCurrentContent()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, TestSupport.PcmDescriptor(8), [new CanonicalPcmFrame(81, 1), new CanonicalPcmFrame(82, 2)]);
        Produce(
            ledger, producer, TestSupport.PcmDescriptor(9) with { PlaybackEpoch = new PlaybackEpoch(2) },
            [new CanonicalPcmFrame(93, 3)]);
        RenderStorage renderStorage = Storage(validated, 2);
        Rig renderer = Attach(renderStorage, receiver);
        Bind(renderer, 1);
        Assert.Null(renderer.Prepare(PcmRequest(1, PrepareMode.Content, 2), out PrepareResult first));
        Assert.True(
            first.Outcome == PrepareOutcome.Batch && !first.Batch.IsDsd,
            $"expected epoch-1 batch before future input, got {first.Outcome}");
        Assert.Equal([new CanonicalPcmFrame(81, 1), new CanonicalPcmFrame(82, 2)], first.Batch.Pcm.Samples.ToArray());
        BatchId batchA = first.Batch.Pcm.Plan.Id;
        Assert.Null(renderer.Commit(batchA, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(2)), out _));
        Assert.Equal(RenderError.FuturePlaybackEpoch, renderer.Prepare(PcmRequest(1, PrepareMode.Content, 1), out _));
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(2)), renderer.Snapshot().Position.Content);

        Assert.Null(renderer.InvalidatePlayback(new PlaybackEpoch(2)));
        Assert.Equal(ContentPosition.Unannounced, renderer.Snapshot().Position.Content);
        Assert.Equal(2UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Null(renderer.SubmitExecution(
            new ExecutionCommand(new PlaybackEpoch(2), new CommandSeq(1), ExecutionAction.Resume)));
        BatchId batchB;
        CanonicalPcmFrame sampleB;
        while (true)
        {
            Assert.Null(renderer.Prepare(PcmRequest(1, PrepareMode.Content, 1), out PrepareResult result));
            if (result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd)
            {
                batchB = result.Batch.Pcm.Plan.Id;
                sampleB = result.Batch.Pcm.Samples[0];
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"expected epoch-2 batch after invalidation, got {result.Outcome}");
        }
        Assert.Equal(new CanonicalPcmFrame(93, 3), sampleB);
        Assert.Null(renderer.Commit(batchB, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A sequence of empty segments is fully released by End processing, every boundary unused
    /// </summary>
    [Fact]
    public void EmptySequenceRowsAreAllReleasedByEndProcessing()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        for (ulong id = 20UL; id < 23; id++)
            Produce(ledger, producer, TestSupport.PcmDescriptor(id), []);
        RenderStorage renderStorage = Storage(validated, 1);
        Rig renderer = Attach(renderStorage, receiver);
        Bind(renderer, 1);

        BoundaryTally tally = new BoundaryTally();
        bool drained = false;
        for (int spin = 0; spin < 64; spin++)
        {
            Assert.Null(renderer.Prepare(PcmRequest(1, PrepareMode.Content, 1), out PrepareResult result));
            if (result.Outcome == PrepareOutcome.Drained)
            {
                drained = true;
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"unexpected empty-sequence result: {result.Outcome}");
            tally.Poll(ledger, 4);
        }
        tally.Poll(ledger, 16);
        Assert.True(drained);
        Assert.Equal(3, tally.Unused);
        Assert.Equal(0, tally.Reached);
        Assert.Equal(3, tally.Released);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Non-RT timeline recovery returns the retained PCM before a renderer is attached again
    /// </summary>
    [Fact]
    public void NonRtTimelineRecoveryReturnsRetainedPcmBeforeReattach()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(6), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        Assert.True(lease.TryWriteFrames(new PcmFrames(0), [new CanonicalPcmFrame(61, 1), new CanonicalPcmFrame(62, 2)]));
        Assert.Null(lease.Publish(new PcmFrames(2)));
        RenderStorage renderStorage = Storage(validated, 2);
        Rig renderer = Attach(renderStorage, receiver);
        Bind(renderer, 1);
        Assert.Null(renderer.Prepare(PcmRequest(1, PrepareMode.Content, 2), out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd);
        renderer.Dispose();
        RenderStorage rejectedStorage = Storage(validated, 2);
        Assert.Equal(
            RenderError.ReceiverBusy,
            Renderer.AttachHeld(
                rejectedStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Software, out _));
        Assert.Null(renderStorage.RecoverTimelineNonRt(receiver));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        Assert.True(parts.Recover().Complete);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A PCM layout of four slots of two frames and four segments
    /// </summary>
    private static ValidatedPoolLayout Layout()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(4), new StorageBytes(2 * 8), new SegmentCount(4), new RecordCount(4), new RecordCount(12),
            new FactCount(4), new FactCount(4));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        return validated;
    }

    /// <summary>
    /// Admits <paramref name="descriptor"/>, publishes <paramref name="frames"/> as one block
    /// unless empty, and finishes the segment as complete
    /// </summary>
    private static SegmentHandle Produce(
        AdmissionLedger ledger, PoolProducer producer, SegmentDescriptor descriptor, ReadOnlySpan<CanonicalPcmFrame> frames)
    {
        Assert.Null(ledger.TryAdmit(descriptor, out AdmissionTicket? ticket));
        SegmentHandle handle = ticket.Handle;
        Assert.Null(producer.Begin(ticket));
        if (!frames.IsEmpty)
        {
            PcmProducerLease lease = TestSupport.PcmLease(producer);
            Assert.True(lease.TryWriteFrames(new PcmFrames(0), frames));
            Assert.Null(lease.Publish(new PcmFrames((ulong)frames.Length)));
        }
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        return handle;
    }

    /// <summary>
    /// Render storage for <paramref name="layout"/> staging <paramref name="stagingFrames"/>
    /// frames
    /// </summary>
    private static RenderStorage Storage(ValidatedPoolLayout layout, ulong stagingFrames)
    {
        Assert.Null(RenderStorage.Create(
            layout, new RenderLimits(new PcmFrames(stagingFrames), new RecordCount(8), new DsdBits(128)),
            out RenderStorage? storage));
        return storage;
    }

    /// <summary>
    /// A held renderer at playback and endpoint epoch 1 with unity gain, wrapped in a rig
    /// </summary>
    private static Rig Attach(RenderStorage storage, PoolReceiver receiver)
    {
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? renderer));
        return Rig.Create(renderer);
    }

    /// <summary>
    /// Binds the renderer to <paramref name="endpoint"/>
    /// </summary>
    private static void Bind(Rig renderer, ulong endpoint) => Assert.Null(renderer.BindEndpoint(PcmBinding(endpoint)));

    /// <summary>
    /// A 48 kHz PCM binding of <paramref name="endpoint"/>
    /// </summary>
    private static OutputBinding PcmBinding(ulong endpoint)
    {
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        return OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(endpoint), rate));
    }

    /// <summary>
    /// A request for <paramref name="frames"/> PCM frames on <paramref name="endpoint"/>
    /// </summary>
    private static PrepareRequest PcmRequest(ulong endpoint, PrepareMode mode, ulong frames) =>
        new PrepareRequest(PcmBinding(endpoint), mode, OutputFrames.Pcm(new PcmFrames(frames)));

    #endregion

    #region Nested types

    /// <summary>
    /// Boundary and release receipts counted over ledger polls
    /// </summary>
    private sealed class BoundaryTally
    {
        #region Public methods

        /// <summary>
        /// Polls <paramref name="ledger"/> <paramref name="polls"/> times, counting releases and
        /// unused and reached boundaries
        /// </summary>
        public void Poll(AdmissionLedger ledger, int polls)
        {
            for (int index = 0; index < polls; index++)
            {
                LedgerPoll poll = ledger.PollOne();
                this.Released += poll.Released is not null ? 1 : 0;
                if (poll.Event is not { } boundary || boundary.Kind != LedgerEventKind.Boundary)
                    continue;
                if (boundary.Boundary == BoundaryOutcome.Unused)
                    this.Unused++;
                else if (boundary.Boundary == BoundaryOutcome.Reached)
                    this.Reached++;
            }
        }

        #endregion

        #region Properties

        /// <summary>
        /// Segments released
        /// </summary>
        public int Released { get; private set; }

        /// <summary>
        /// Boundaries resolved as unused
        /// </summary>
        public int Unused { get; private set; }

        /// <summary>
        /// Boundaries reached
        /// </summary>
        public int Reached { get; private set; }

        #endregion
    }

    /// <summary>
    /// A producer thread and a renderer thread streaming one segment of
    /// <see cref="FullBlocks"/> full blocks and a partial one. The renderer copies every frame
    /// it prepares into <see cref="Output"/> and commits each batch in pieces of one and two
    /// frames before the rest.
    /// </summary>
    private sealed class StreamRun
    {
        #region Fields

        /// <summary>
        /// The pool's producer, driven by <see cref="Produce"/>
        /// </summary>
        private readonly PoolProducer _producer;

        /// <summary>
        /// The pool's receiver, attached by <see cref="Render"/>
        /// </summary>
        private readonly PoolReceiver _receiver;

        /// <summary>
        /// Storage of the renderer
        /// </summary>
        private readonly RenderStorage _renderStorage;

        /// <summary>
        /// Ticket of the streamed segment
        /// </summary>
        private readonly AdmissionTicket _ticket;

        /// <summary>
        /// Set once the producer may begin
        /// </summary>
        private readonly ManualResetEventSlim _ticketSent;

        /// <summary>
        /// Set when the renderer drained the segment or failed
        /// </summary>
        private readonly ManualResetEventSlim _rendered;

        /// <summary>
        /// Set when the producer finished without failing
        /// </summary>
        private readonly ManualResetEventSlim _producerDone;

        #endregion

        #region Constructor

        /// <summary>
        /// A run over a pool split's producer and receiver, streaming the segment of
        /// <paramref name="ticket"/>
        /// </summary>
        public StreamRun(
            PoolProducer producer, PoolReceiver receiver, RenderStorage renderStorage, AdmissionTicket ticket,
            ManualResetEventSlim ticketSent, ManualResetEventSlim rendered, ManualResetEventSlim producerDone)
        {
            this._producer = producer;
            this._receiver = receiver;
            this._renderStorage = renderStorage;
            this._ticket = ticket;
            this._ticketSent = ticketSent;
            this._rendered = rendered;
            this._producerDone = producerDone;
            this.Output = new CanonicalPcmFrame[TotalFrames];
        }

        #endregion

        #region Public methods

        /// <summary>
        /// Producer thread: begins the segment, publishes every block and finishes it, keeping
        /// any failure in <see cref="ProducerFailure"/>
        /// </summary>
        public void Produce()
        {
            try
            {
                this._ticketSent.Wait();
                Assert.Null(this._producer.Begin(this._ticket));
                CanonicalPcmFrame[] samples = new CanonicalPcmFrame[4];
                for (int block = 0; block < FullBlocks; block++)
                    this.PublishFullBlock(block, samples);
                this.PublishPartialBlock();
                this.FinishProduction();
            }
            catch (Exception exception)
            {
                this.ProducerFailure = exception;
                return;
            }
            this._producerDone.Set();
        }

        /// <summary>
        /// Renderer thread: attaches a renderer and prepares and commits until the segment is
        /// drained, keeping any failure in <see cref="RendererFailure"/>
        /// </summary>
        public void Render()
        {
            try
            {
                Rig renderer = Attach(this._renderStorage, this._receiver);
                Bind(renderer, 1);
                bool finished = false;
                for (int spin = 0; spin < Spins; spin++)
                {
                    Assert.Null(renderer.Prepare(PcmRequest(1, PrepareMode.Content, 4), out PrepareResult result));
                    if (result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd)
                    {
                        this.CommitBatch(renderer, result.Batch.Pcm);
                    }
                    else if (result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput)
                    {
                        Assert.Null(renderer.Service(out _));
                    }
                    else if (result.Outcome == PrepareOutcome.Drained)
                    {
                        if (this.OutputLength == TotalFrames)
                        {
                            finished = true;
                            break;
                        }
                    }
                    else
                    {
                        Assert.Fail($"unexpected stream result: {result.Outcome}");
                    }
                }
                Assert.True(finished, "renderer did not drain within bounded spins");
                this._rendered.Set();
                renderer.Dispose();
            }
            catch (Exception exception)
            {
                this.RendererFailure = exception;
                this._rendered.Set();
            }
        }

        #endregion

        #region Private methods

        /// <summary>
        /// Publishes the four frames of <paramref name="block"/>, retrying while the pool is
        /// full and reclaiming after every attempt
        /// </summary>
        private void PublishFullBlock(int block, CanonicalPcmFrame[] samples)
        {
            bool published = false;
            for (int spin = 0; spin < Spins; spin++)
            {
                ProducerError? error = this._producer.Acquire(out AudioWriteLease lease);
                if (error is null)
                {
                    Assert.False(lease.IsDsd, "expected PCM lease");
                    PcmProducerLease pcm = lease.Pcm;
                    for (int offset = 0; offset < samples.Length; offset++)
                    {
                        int value = block * 4 + offset;
                        samples[offset] = new CanonicalPcmFrame(value, -value);
                    }
                    Assert.True(pcm.TryWriteFrames(new PcmFrames(0), samples));
                    PublishError? publish = pcm.Publish(new PcmFrames(4));
                    if (publish is null)
                    {
                        published = true;
                    }
                    else
                    {
                        Assert.Equal(PublishError.QueueFull, publish);
                        pcm.Dispose();
                    }
                }
                else
                {
                    Assert.True(
                        error == ProducerError.NoSlot || error == ProducerError.NoDescriptor,
                        $"unexpected producer acquire error: {error}");
                }
                this._producer.ReclaimOne();
                if (published)
                    break;
                Thread.Yield();
            }
            Assert.True(published, $"producer did not publish block {block}");
        }

        /// <summary>
        /// Publishes the last two frames as a partial block, reclaiming before every attempt
        /// </summary>
        private void PublishPartialBlock()
        {
            bool partialPublished = false;
            for (int spin = 0; spin < Spins; spin++)
            {
                this._producer.ReclaimOne();
                ProducerError? error = this._producer.Acquire(out AudioWriteLease lease);
                if (error is null)
                {
                    Assert.False(lease.IsDsd, "expected PCM lease");
                    PcmProducerLease pcm = lease.Pcm;
                    Assert.True(pcm.TryWriteFrames(
                        new PcmFrames(0),
                        [
                            new CanonicalPcmFrame(FullBlocks * 4, -(FullBlocks * 4)),
                            new CanonicalPcmFrame(FullBlocks * 4 + 1, -(FullBlocks * 4 + 1)),
                        ]));
                    Assert.Null(pcm.Publish(new PcmFrames(2)));
                    partialPublished = true;
                    break;
                }
                Assert.True(
                    error == ProducerError.NoSlot || error == ProducerError.NoDescriptor,
                    $"unexpected final acquire error: {error}");
                Thread.Yield();
            }
            Assert.True(partialPublished, "producer did not publish final partial block");
        }

        /// <summary>
        /// Finishes the segment as complete, retrying while the forward queue is full
        /// </summary>
        private void FinishProduction()
        {
            bool finished = false;
            for (int spin = 0; spin < Spins; spin++)
            {
                ProducerError? error = this._producer.Finish(ProductionOutcome.Complete);
                if (error is null)
                {
                    finished = true;
                    break;
                }
                Assert.True(error == ProducerError.QueueFull, $"unexpected finish error: {error}");
                this._producer.ReclaimOne();
                Thread.Yield();
            }
            Assert.True(finished, "producer did not publish terminal record");
        }

        /// <summary>
        /// Copies <paramref name="batch"/> into <see cref="Output"/>, checking every frame, then
        /// commits zero frames, one and two frames of the suffix, and the rest of the batch
        /// </summary>
        private void CommitBatch(Rig renderer, PreparedBatch batch)
        {
            BatchId id = batch.Plan.Id;
            int frames = batch.Samples.Length;
            int expected = this.OutputLength;
            for (int offset = 0; offset < batch.Samples.Length; offset++)
            {
                Assert.Equal(new CanonicalPcmFrame(expected + offset, -(expected + offset)), batch.Samples[offset]);
                this.Output[expected + offset] = batch.Samples[offset];
            }
            this.OutputLength += frames;
            Assert.Null(renderer.Commit(id, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(0)), out _));
            ulong accepted = 0UL;
            for (ulong desired = 1UL; desired <= 2; desired++)
            {
                if (accepted == (ulong)frames)
                    break;
                PreparedBatch suffix = PrepareSuffix(renderer, id, PrepareMode.Silence, 1, "unexpected active-batch result");
                Assert.Equal(
                    new CanonicalPcmFrame(expected + (int)accepted, -(expected + (int)accepted)), suffix.Samples[0]);
                ulong delta = Math.Min(desired, (ulong)suffix.Samples.Length);
                Assert.Null(renderer.Commit(id, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(delta)), out _));
                accepted += delta;
            }
            if (accepted < (ulong)frames)
            {
                PreparedBatch rest = PrepareSuffix(renderer, id, PrepareMode.Content, 4, "unexpected final suffix result");
                Assert.Null(renderer.Commit(
                    id, PcmBinding(1), OutputFrames.Pcm(new PcmFrames((ulong)rest.Samples.Length)), out _));
            }
        }

        /// <summary>
        /// Prepares until the renderer offers the suffix of batch <paramref name="id"/>,
        /// servicing it while the request is deferred or awaits input
        /// </summary>
        /// <param name="renderer">The renderer</param>
        /// <param name="id">The active batch</param>
        /// <param name="mode">The mode of the request</param>
        /// <param name="frames">Frames requested</param>
        /// <param name="unexpected">Failure message for any other outcome</param>
        /// <returns>The suffix</returns>
        private static PreparedBatch PrepareSuffix(Rig renderer, BatchId id, PrepareMode mode, ulong frames, string unexpected)
        {
            while (true)
            {
                Assert.Null(renderer.Prepare(PcmRequest(1, mode, frames), out PrepareResult pending));
                if (pending.Outcome == PrepareOutcome.Batch && !pending.Batch.IsDsd)
                {
                    Assert.Equal(id, pending.Batch.Pcm.Plan.Id);
                    return pending.Batch.Pcm;
                }
                Assert.True(
                    pending.Outcome == PrepareOutcome.Deferred || pending.Outcome == PrepareOutcome.AwaitingInput,
                    $"{unexpected}: {pending.Outcome}");
                Assert.Null(renderer.Service(out _));
            }
        }

        #endregion

        #region Properties

        /// <summary>
        /// Frames the renderer prepared, in order
        /// </summary>
        public CanonicalPcmFrame[] Output { get; }

        /// <summary>
        /// Frames of <see cref="Output"/> filled
        /// </summary>
        public int OutputLength { get; private set; }

        /// <summary>
        /// The producer thread's failure
        /// </summary>
        public Exception? ProducerFailure { get; private set; }

        /// <summary>
        /// The renderer thread's failure
        /// </summary>
        public Exception? RendererFailure { get; private set; }

        #endregion
    }

    #endregion
}
