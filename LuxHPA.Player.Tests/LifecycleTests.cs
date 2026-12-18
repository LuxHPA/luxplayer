// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Pool lifecycle: layout validation, credits, ticket and lease cancellation, retained
/// payload and recovery; a poisoned cancellation revision leaves the DSD edge
/// progressing
/// </summary>
public sealed class LifecycleTests
{
    #region Public methods

    /// <summary>
    /// Layout validation checks every budget relationship, with overflow reported
    /// </summary>
    [Fact]
    public void LayoutValidationRequiresExplicitCheckedBudgetRelationships()
    {
        Assert.Null(Layout(4, 2, 2, 2).Validate(out _));
        Assert.Null(Layout(1, 2, 1, 1).Validate(out _));
        Assert.Equal(LayoutError.ZeroCapacity, RawLayout(0, 2, 1, 1, 3, 1, 1).Validate(out _));
        Assert.Equal(LayoutError.InsufficientRecords, RawLayout(4, 2, 2, 2, 5, 2, 2).Validate(out _));
        Assert.Equal(LayoutError.Overflow, RawLayout(4, 2, 1, 1, ulong.MaxValue, 1, 1).Validate(out _));
        Assert.Equal(LayoutError.Overflow, RawLayout(ulong.MaxValue, 2, 1, 1, 3, 1, 1).Validate(out _));
    }

    /// <summary>
    /// Admission fails when every segment entry is taken, and succeeds again once the first
    /// segment is abandoned
    /// </summary>
    [Fact]
    public void SegmentCapacityFailsWithoutPartialReservation()
    {
        PoolParts parts = new PoolStorage(Validated(Layout(3, 1, 1, 1))).Split();
        AdmissionLedger ledger = parts.Ledger;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(1), out AdmissionTicket? first));
        Assert.Equal(AdmissionError.SegmentCapacity, ledger.TryAdmit(TestSupport.PcmDescriptor(2), out _));
        first.Dispose();
        Assert.NotNull(ledger.PollOne().Abandoned);
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(3), out AdmissionTicket? third));
        third.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// With segments free, admission fails on whichever of the boundary and production credits
    /// runs out, without reserving the other, and succeeds again once the first segment is
    /// abandoned
    /// </summary>
    [Fact]
    public void BoundaryAndProductionCreditsFailIndependentlyWithoutPartialReservation()
    {
        CreditCase[] cases =
        [
            new CreditCase(1, 2, AdmissionError.BoundaryCapacity),
            new CreditCase(2, 1, AdmissionError.ProductionCapacity),
        ];
        foreach (CreditCase credit in cases)
        {
            ulong boundary = credit.Boundary;
            AdmissionError expected = credit.Expected;
            PoolParts parts = new PoolStorage(Validated(RawLayout(3, 1, 2, 2, 6, boundary, credit.Production))).Split();
            AdmissionLedger ledger = parts.Ledger;
            Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(10 + boundary), out AdmissionTicket? first));
            Assert.Equal(expected, ledger.TryAdmit(TestSupport.PcmDescriptor(20 + boundary), out _));
            first.Dispose();
            Assert.NotNull(ledger.PollOne().Abandoned);
            Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(30 + boundary), out AdmissionTicket? next));
            next.Dispose();
            Assert.True(parts.Recover().Complete);
        }
    }

    /// <summary>
    /// Dropping a ticket before Begin releases every obligation at the next poll
    /// </summary>
    [Fact]
    public void DroppingTicketBeforeBeginReleasesAllObligationsAfterPoll()
    {
        PoolParts parts = new PoolStorage(Validated(Layout(2, 1, 1, 1))).Split();
        AdmissionLedger ledger = parts.Ledger;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(30), out AdmissionTicket? ticket));
        ticket.Dispose();
        LedgerPoll abandoned = ledger.PollOne();
        Assert.NotNull(abandoned.Abandoned);
        Assert.NotNull(abandoned.Released);
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(31), out AdmissionTicket? next));
        next.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Cancelling a segment before Begin releases every obligation at the next poll, after the
    /// ticket is dropped
    /// </summary>
    [Fact]
    public void CancellingBeforeBeginReleasesAllObligationsAfterPoll()
    {
        PoolParts parts = new PoolStorage(Validated(Layout(2, 1, 1, 1))).Split();
        AdmissionLedger ledger = parts.Ledger;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(32), out AdmissionTicket? ticket));
        SegmentHandle handle = ticket.Handle;
        Assert.Null(ledger.Cancel(handle));
        ticket.Dispose();
        LedgerPoll poll = ledger.PollOne();
        Assert.NotNull(poll.Abandoned);
        Assert.NotNull(poll.Released);
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(33), out AdmissionTicket? next));
        next.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A cancelled segment resolves its boundary once, as unused, and playback never reaches it
    /// </summary>
    [Fact]
    public void CancellationProducesUniqueUnusedBoundaryAndNeverReachesItImplicitly()
    {
        ValidatedPoolLayout validated = Validated(Layout(2, 1, 1, 1));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(40), out AdmissionTicket? ticket));
        SegmentHandle handle = ticket.Handle;
        Assert.Null(producer.Begin(ticket));
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        Assert.Equal(PublishError.InvalidFrameCount, lease.Publish(new PcmFrames(0)));
        lease.Dispose();
        Assert.Null(ledger.Cancel(handle));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        TestSupport.PlayPcm(validated, receiver, PcmBinding());
        AssertOneUnusedBoundaryAndRelease(ledger, 16);
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A cancellation during a live lease refuses its publish, and the slot and descriptor serve
    /// the next segment
    /// </summary>
    [Fact]
    public void CancellationDuringLiveLeaseReturnsLeaseAndRestoresSlotAndDescriptor()
    {
        ValidatedPoolLayout validated = Validated(Layout(2, 1, 1, 1));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(42), out AdmissionTicket? ticket));
        SegmentHandle handle = ticket.Handle;
        Assert.Null(producer.Begin(ticket));
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        Assert.Null(ledger.Cancel(handle));
        Assert.Equal(PublishError.Cancelled, lease.Publish(new PcmFrames(1)));
        lease.Dispose();
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        TestSupport.Ingest(validated, receiver);
        int unused = 0;
        bool released = false;
        for (int index = 0; index < 16; index++)
        {
            LedgerPoll poll = ledger.PollOne();
            if (poll.Event is { } boundary && boundary.Kind == LedgerEventKind.Boundary && boundary.Boundary == BoundaryOutcome.Unused)
                unused++;
            released |= poll.Released is not null;
        }
        Assert.Equal(1, unused);
        Assert.True(released);

        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(420), out AdmissionTicket? next));
        Assert.Null(producer.Begin(next));
        TestSupport.PcmLease(producer).Dispose();
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        TestSupport.Ingest(validated, receiver);
        bool nextReleased = false;
        for (int index = 0; index < 16; index++)
            nextReleased |= ledger.PollOne().Released is not null;
        Assert.True(nextReleased);
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A cancellation after End resolves the retained payload as unused and retires the segment
    /// </summary>
    [Fact]
    public void CancellationAfterEndResolvesRetainedPayloadAsUnusedAndRetires()
    {
        ValidatedPoolLayout validated = Validated(Layout(1, 1, 1, 1));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(43), out AdmissionTicket? ticket));
        SegmentHandle handle = ticket.Handle;
        Assert.Null(producer.Begin(ticket));
        Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        Assert.Null(ledger.Cancel(handle));
        TestSupport.PlayPcm(validated, receiver, PcmBinding());
        Assert.True(producer.ReclaimOne().Slot);
        AssertOneUnusedBoundaryAndRelease(ledger, 24);
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A cancellation takes effect while the forward queue is full
    /// </summary>
    [Fact]
    public void CancellationFlagProgressesWhenForwardCapacityIsFull()
    {
        PoolParts parts = new PoolStorage(Validated(RawLayout(3, 1, 2, 3, 7, 2, 2))).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(47), out AdmissionTicket? first));
        Assert.Null(producer.Begin(first));
        Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(48), out AdmissionTicket? second));
        SegmentHandle secondHandle = second.Handle;
        Assert.Null(producer.Begin(second));
        for (int index = 0; index < 2; index++)
            Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        Assert.Null(ledger.Cancel(secondHandle));
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A production finished as cancelled, without a ledger cancellation, resolves its boundary
    /// as unused
    /// </summary>
    [Fact]
    public void CancelledFinishWithoutLedgerCancelDoesNotInventBoundaryReached()
    {
        ValidatedPoolLayout validated = Validated(Layout(2, 1, 1, 1));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(41), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Cancelled));
        TestSupport.PlayPcm(validated, receiver, PcmBinding());
        AssertOneUnusedBoundaryAndRelease(ledger, 32);
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Recovery counts free, published, retained and returned slots
    /// </summary>
    [Fact]
    public void RecoveryCountsFreePublishedRetainedAndReturnedSlots()
    {
        for (ulong mode = 0; mode < 4; mode++)
        {
            ValidatedPoolLayout validated = Validated(Layout(2, 1, 1, 1));
            PoolParts parts = new PoolStorage(validated).Split();
            AdmissionLedger ledger = parts.Ledger;
            PoolProducer producer = parts.Producer;
            PoolReceiver receiver = parts.Receiver;
            if (mode != 0)
            {
                Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(50 + mode), out AdmissionTicket? ticket));
                Assert.Null(producer.Begin(ticket));
                Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
                Assert.Null(producer.Finish(ProductionOutcome.Complete));
                if (mode == 2)
                {
                    Assert.Null(RenderStorage.Create(
                        validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(32)),
                        out RenderStorage? renderStorage));
                    Assert.Null(Renderer.AttachHeld(
                        renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Software,
                        out Renderer? renderer));
                    for (int index = 0; index < 8; index++)
                        Assert.Null(renderer.Service(out _));
                    renderer.Dispose();
                }
                if (mode == 3)
                    TestSupport.Ingest(validated, receiver);
            }
            RecoveryReport report = parts.Recover();
            Assert.True(report.Recovered.Value == 2, $"recovery mode {mode}");
            Assert.True(report.Complete, $"recovery mode {mode}");
        }
    }

    /// <summary>
    /// With a poisoned cancellation revision the front stays unknown, and the DSD edge still
    /// plays and commits
    /// </summary>
    [Fact]
    public void PoisonedPrefixDsdEdgeMustStillProgress()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(2), new StorageBytes(32), new SegmentCount(1), new RecordCount(1), new RecordCount(3),
            new FactCount(1), new FactCount(1));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        PoolStorage storage = new PoolStorage(validated);
        Interlocked.Exchange(ref storage.Identity.CancelRevision, 1UL << 63);
        PoolParts parts = storage.Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(DsdBitRate.Create(16_000, out DsdBitRate bitrate));
        Assert.True(BitstreamBinding.TryCreate(
            new EndpointEpoch(1), BitstreamMode.Native16, bitrate, 1_000, out BitstreamBinding binding));
        DsdSegmentDescriptor descriptor = new DsdSegmentDescriptor(
            new SegmentId(1), new PlaybackEpoch(1), new CanonicalDsdFormat(binding.Bitrate));
        Assert.Null(ledger.TryAdmitDsd(descriptor, out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        DsdProducerLease lease = TestSupport.DsdLease(producer);
        lease.Pairs[0] = 0x12;
        lease.Pairs[1] = 0x34;
        Assert.Null(lease.Publish(new DsdBits(13)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(128)),
            out RenderStorage? renderStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Software,
            out Renderer? renderer));
        OutputBinding output = OutputBinding.Bitstream(binding);
        Assert.Null(renderer.BindEndpoint(output));
        Assert.Null(renderer.ApplyOrderedAt(
            new OrderedControl(
                new PlaybackEpoch(1), new CommandSeq(0), OrderedAction.FromExecution(ExecutionAction.Resume)),
            null));
        Assert.Equal(FrontAvailability.Unknown(FrontUnknown.Poisoned), renderer.FrontAvailability());

        for (int index = 0; index < 16; index++)
        {
            Assert.Null(renderer.Service(out _));
            ledger.PollOne();
        }

        bool committed = false;
        for (int index = 0; index < 16; index++)
        {
            Assert.Null(renderer.PrepareControlled(
                new PrepareRequest(output, PrepareMode.Content, binding.Frames(1)), default, out PrepareResult result));
            if (result.Outcome == PrepareOutcome.Batch && result.Batch.IsDsd)
            {
                DsdBatchPlan plan = result.Batch.Dsd.Plan;
                Assert.Equal(descriptor, plan.Content);
                Assert.Equal(new DsdBits(13), plan.ValidBits);
                Assert.Null(renderer.Commit(plan.Id, output, binding.Frames(1), out CommitResult commit));
                Assert.Equal(binding.Frames(1), commit.Accepted);
                Assert.Equal(binding.Frames(0), commit.Remaining);
                Assert.Equal(ContentPosition.Dsd(new DsdBits(13)), renderer.Snapshot().Position.Content);
                Assert.Equal(FrontAvailability.Unknown(FrontUnknown.Poisoned), renderer.FrontAvailability());
                committed = true;
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"expected DSD content or bounded deferral, got {result.Outcome}");
            ledger.PollOne();
        }

        for (int index = 0; index < 16; index++)
        {
            Assert.Null(renderer.Service(out _));
            ledger.PollOne();
        }
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
        Assert.True(committed, "poisoned prefix starved terminal DSD edge progress");
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A layout from every count, with slot sizes in PCM frames
    /// </summary>
    private static PoolLayout RawLayout(
        ulong slots, ulong slotFrames, ulong segments, ulong descriptors, ulong forward, ulong boundary, ulong production) =>
        new PoolLayout(
            new SlotCount(slots), new StorageBytes(checked(slotFrames * 8)), new SegmentCount(segments),
            new RecordCount(descriptors), new RecordCount(forward), new FactCount(boundary), new FactCount(production));

    /// <summary>
    /// A layout whose record and fact budgets follow from the slots, segments and descriptors
    /// </summary>
    private static PoolLayout Layout(ulong slots, ulong frames, ulong segments, ulong descriptors) =>
        RawLayout(slots, frames, segments, descriptors, segments * 2 + descriptors, segments, segments);

    /// <summary>
    /// <paramref name="layout"/> validated
    /// </summary>
    private static ValidatedPoolLayout Validated(PoolLayout layout)
    {
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        return validated;
    }

    /// <summary>
    /// A 48 kHz PCM binding of endpoint 1
    /// </summary>
    private static OutputBinding PcmBinding()
    {
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        return OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(1), rate));
    }

    /// <summary>
    /// Polls the ledger <paramref name="polls"/> times and asserts that it saw one unused
    /// boundary, no reached one, and a release
    /// </summary>
    private static void AssertOneUnusedBoundaryAndRelease(AdmissionLedger ledger, int polls)
    {
        int unused = 0;
        int reached = 0;
        bool released = false;
        for (int index = 0; index < polls; index++)
        {
            LedgerPoll poll = ledger.PollOne();
            if (poll.Event is { } boundary && boundary.Kind == LedgerEventKind.Boundary)
            {
                if (boundary.Boundary == BoundaryOutcome.Unused)
                    unused++;
                else
                    reached++;
            }
            released |= poll.Released is not null;
        }
        Assert.Equal(1, unused);
        Assert.Equal(0, reached);
        Assert.True(released);
    }

    #endregion

    #region Nested types

    /// <summary>
    /// Boundary and production credits of a pool and the admission error they cause
    /// </summary>
    /// <param name="Boundary">Boundary facts</param>
    /// <param name="Production">Production facts</param>
    /// <param name="Expected">The error of the second admission</param>
    private readonly record struct CreditCase(ulong Boundary, ulong Production, AdmissionError Expected);

    #endregion
}
