// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The audio pool: partial publishes, ordinary exhaustion, cross-pool access and slot
/// release
/// </summary>
public sealed class PoolTests
{
    #region Public methods

    /// <summary>
    /// A partial publish keeps the segment's audio open, and the segment is released once
    /// received
    /// </summary>
    [Fact]
    public void PartialPublishKeepsAudioOpen()
    {
        ValidatedPoolLayout validated = Layout(2, 2, 2, 2);
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(2), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        // The lease capacity is the layout's frames per slot
        for (int index = 0; index < validated.Frames; index++)
        {
            CanonicalPcmFrame[] frame = [new CanonicalPcmFrame(20 + index, 60 - index)];
            Assert.True(lease.TryWriteFrames(new PcmFrames((ulong)index), frame));
        }
        Assert.Null(lease.Publish(new PcmFrames(1)));
        Assert.Null(producer.Acquire(out AudioWriteLease acquired));
        acquired.Dispose();
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        TestSupport.Ingest(validated, receiver);
        Assert.True(PollRelease(ledger));
    }

    /// <summary>
    /// A publish of zero frames or of more than the slot holds fails and leaves the lease
    /// with the producer
    /// </summary>
    [Fact]
    public void InvalidPublishKeepsTheExclusiveLease()
    {
        ValidatedPoolLayout validated = Layout(2, 2, 1, 1);
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(3), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        ulong capacity = (ulong)validated.Frames;
        Assert.Equal(PublishError.InvalidFrameCount, lease.Publish(new PcmFrames(0)));
        Assert.Equal(PublishError.InvalidFrameCount, lease.Publish(new PcmFrames(capacity + 1)));
        lease.Dispose();
        TestSupport.PcmLease(producer).Dispose();

        Assert.Null(producer.Finish(ProductionOutcome.Failed));
        TestSupport.Ingest(validated, receiver);
        Assert.True(PollRelease(ledger));
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Tickets and handles of another pool, and stale handles, are refused without consuming
    /// the current pool's resources
    /// </summary>
    [Fact]
    public void StaleDoubleAndCrossPoolAccessNeverConsumesCurrentResources()
    {
        ValidatedPoolLayout validated = Layout(1, 1, 1, 1);
        PoolParts first = new PoolStorage(validated).Split();
        PoolParts second = new PoolStorage(Layout(1, 1, 1, 1)).Split();
        AdmissionLedger ledgerA = first.Ledger;
        PoolProducer producerA = first.Producer;
        PoolReceiver receiverA = first.Receiver;
        AdmissionLedger ledgerB = second.Ledger;
        Assert.Null(ledgerA.TryAdmit(TestSupport.PcmDescriptor(6), out AdmissionTicket? ticketA));
        SegmentHandle handleA = ticketA.Handle;
        Assert.Null(ledgerB.TryAdmit(TestSupport.PcmDescriptor(7), out AdmissionTicket? ticketB));
        SegmentHandle handleB = ticketB.Handle;
        Assert.Equal(ProducerError.WrongPool, producerA.Begin(ticketB));
        Assert.Equal(AdmissionError.StaleHandle, ledgerA.Cancel(handleB));
        ticketB.Dispose();

        Assert.Null(producerA.Begin(ticketA));
        PcmProducerLease lease = TestSupport.PcmLease(producerA);
        Assert.Null(lease.Publish(new PcmFrames(1)));
        Assert.Null(producerA.Finish(ProductionOutcome.Complete));
        TestSupport.Ingest(validated, receiverA);
        producerA.ReclaimOne();
        Assert.True(PollRelease(ledgerA));
        Assert.Equal(AdmissionError.StaleHandle, ledgerA.Cancel(handleA));
        Assert.True(first.Recover().Complete);
        Assert.True(second.Recover().Complete);
    }

    /// <summary>
    /// Ordinary acquisition with every ordinary slot published fails with
    /// <see cref="ProducerError.NoSlot"/>
    /// </summary>
    [Fact]
    public void OrdinaryExhaustionOfSlotsReportsNoSlot()
    {
        PoolParts parts = new PoolStorage(Layout(2, 1, 1, 3)).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(63), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        for (int index = 0; index < 2; index++)
            Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
        Assert.Equal(ProducerError.NoSlot, producer.Acquire(out _));
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Ordinary acquisition with free slots but no free audio descriptor fails with
    /// <see cref="ProducerError.NoDescriptor"/>
    /// </summary>
    [Fact]
    public void OrdinaryExhaustionOfDescriptorsReportsNoDescriptor()
    {
        PoolParts parts = new PoolStorage(Layout(2, 1, 1, 1)).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(64), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
        Assert.Equal(ProducerError.NoDescriptor, producer.Acquire(out _));
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Every slot comes back to the producer after it finished, and the segment is released
    /// </summary>
    [Fact]
    public void EverySlotReturnsEvenAfterProducerFinishes()
    {
        ValidatedPoolLayout validated = Layout(2, 1, 1, 2);
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(9), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        for (int index = 0; index < 2; index++)
            Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        TestSupport.Ingest(validated, receiver);
        Assert.True(producer.ReclaimOne().Slot);
        Assert.True(producer.ReclaimOne().Slot);
        Assert.True(PollRelease(ledger));
        Assert.True(parts.Recover().Complete);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A validated PCM layout of <paramref name="slots"/> slots, <paramref name="frames"/> frames per
    /// slot, <paramref name="segments"/> segments and <paramref name="descriptors"/> audio descriptors
    /// </summary>
    private static ValidatedPoolLayout Layout(ulong slots, ulong frames, ulong segments, ulong descriptors)
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(slots), new StorageBytes(checked(frames * 8)), new SegmentCount(segments),
            new RecordCount(descriptors), new RecordCount(segments * 2 + descriptors), new FactCount(segments),
            new FactCount(segments));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        return validated;
    }

    /// <summary>
    /// Polls the ledger until it releases a segment, up to 64 polls
    /// </summary>
    private static bool PollRelease(AdmissionLedger ledger)
    {
        for (int index = 0; index < 64; index++)
        {
            if (ledger.PollOne().Released is not null)
                return true;
        }
        return false;
    }

    #endregion
}
