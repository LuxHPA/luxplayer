// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The audio pool with mixed PCM and DSD segments: typed slot reuse, slot release, and
/// recovery of every stopped slot exactly once
/// </summary>
public sealed class BitstreamPoolTests
{
    #region Public methods

    /// <summary>
    /// PCM and DSD segments reuse typed slots with their own payload and incarnations; invalid
    /// publishes keep the lease
    /// </summary>
    [Fact]
    public void TypedPcmDsdReusePreservesPayloadAuthorityAndIncarnations()
    {
        ValidatedPoolLayout validated = Layout(1, 2, 8);
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;

        Assert.Null(ledger.TryAdmitDsd(DsdDescriptor(1), out AdmissionTicket? abandoned));
        abandoned.Dispose();
        Assert.True(PollRelease(ledger));

        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(3), out AdmissionTicket? pcmTicket));
        Assert.Null(producer.Begin(pcmTicket));
        PcmProducerLease pcm = TestSupport.PcmLease(producer);
        CanonicalPcmFrame[] pcmFrames = [new CanonicalPcmFrame(int.MinValue, 7), new CanonicalPcmFrame(int.MaxValue, -13)];
        Assert.True(pcm.TryWriteFrames(new PcmFrames(0), pcmFrames));
        Assert.Null(pcm.Publish(new PcmFrames(2)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        TestSupport.Ingest(validated, receiver);
        Assert.True(producer.ReclaimOne().Slot);
        Assert.True(PollRelease(ledger));

        Assert.Null(ledger.TryAdmitDsd(DsdDescriptor(4), out AdmissionTicket? dsdTicket));
        Assert.Null(producer.Begin(dsdTicket));
        DsdProducerLease dsd = TestSupport.DsdLease(producer);
        // 64 bits per channel: eight byte pairs
        Assert.Equal(16, dsd.Pairs.Length);
        ReadOnlySpan<byte> original =
        [
            0x01, 0xfe, 0xa5, 0x5a, 0x10, 0xef, 0x7f, 0x80, 0x23, 0xdc, 0x42, 0xbd, 0x99, 0x66, 0xff, 0x00,
        ];
        original.CopyTo(dsd.Pairs);
        Assert.Equal(PublishError.InvalidBitCount, dsd.Publish(new DsdBits(0)));
        Assert.Equal(PublishError.InvalidBitCount, dsd.Publish(new DsdBits(65)));
        Assert.Null(dsd.Publish(new DsdBits(13)));
        Assert.Equal(ProducerError.NoSlot, producer.Acquire(out _));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        TestSupport.Ingest(validated, receiver);
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool reclaimed = producer.ReclaimOne().Slot;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(reclaimed);
        Assert.Equal(0, allocated);
        Assert.True(PollRelease(ledger));

        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(5), out AdmissionTicket? droppedTicket));
        Assert.Null(producer.Begin(droppedTicket));
        TestSupport.PcmLease(producer).Dispose();
        Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Failed));
        TestSupport.Ingest(validated, receiver);
        Assert.True(producer.ReclaimOne().Slot);
        Assert.True(PollRelease(ledger));

        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(6), out AdmissionTicket? finalTicket));
        Assert.Null(producer.Begin(finalTicket));
        PcmProducerLease finalLease = TestSupport.PcmLease(producer);
        CanonicalPcmFrame[] finalFrames = [new CanonicalPcmFrame(123, -321)];
        Assert.True(finalLease.TryWriteFrames(new PcmFrames(0), finalFrames));
        Assert.Null(finalLease.Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        TestSupport.Ingest(validated, receiver);
        Assert.True(producer.ReclaimOne().Slot);
        Assert.True(PollRelease(ledger));
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// PCM, empty and non-empty DSD, cancelled and failed segments release every slot
    /// </summary>
    [Fact]
    public void MixedStreamsReleaseEverySlot()
    {
        ValidatedPoolLayout validated = Layout(4, 1, 12);
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(100), out AdmissionTicket? pcmA));
        Assert.Null(producer.Begin(pcmA));
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        CanonicalPcmFrame[] frameA = [new CanonicalPcmFrame(10, -10)];
        Assert.True(lease.TryWriteFrames(new PcmFrames(0), frameA));
        Assert.Null(lease.Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(ledger.TryAdmitDsd(DsdDescriptor(101), out AdmissionTicket? dsdEmpty));
        Assert.Null(producer.Begin(dsdEmpty));
        DsdProducerLease dsdLease = TestSupport.DsdLease(producer);
        // 32 bits per channel: four byte pairs
        Assert.Equal(8, dsdLease.Pairs.Length);
        dsdLease.Dispose();
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(ledger.TryAdmitDsd(DsdDescriptor(102), out AdmissionTicket? dsdNonEmpty));
        Assert.Null(producer.Begin(dsdNonEmpty));
        dsdLease = TestSupport.DsdLease(producer);
        ReadOnlySpan<byte> pairs = [0x12, 0xed, 0x34, 0xcb];
        pairs.CopyTo(dsdLease.Pairs);
        Assert.Null(dsdLease.Publish(new DsdBits(9)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(103), out AdmissionTicket? pcmB));
        Assert.Null(producer.Begin(pcmB));
        Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        TestSupport.Ingest(validated, receiver);

        int released = 0;
        for (int index = 0; index < 64; index++)
        {
            if (ledger.PollOne().Released is not null)
                released++;
        }
        Assert.Equal(4, released);
        Assert.True(producer.ReclaimOne().Slot);
        Assert.True(producer.ReclaimOne().Slot);
        Assert.True(producer.ReclaimOne().Slot);

        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(200), out AdmissionTicket? published));
        Assert.Null(producer.Begin(published));
        lease = TestSupport.PcmLease(producer);
        CanonicalPcmFrame[] frame200 = [new CanonicalPcmFrame(200, -200)];
        Assert.True(lease.TryWriteFrames(new PcmFrames(0), frame200));
        Assert.Null(lease.Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(201), out AdmissionTicket? cancelled));
        SegmentHandle cancelledHandle = cancelled.Handle;
        Assert.Null(producer.Begin(cancelled));
        Assert.Null(ledger.Cancel(cancelledHandle));
        Assert.Equal(ProducerError.Cancelled, producer.Acquire(out _));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(202), out AdmissionTicket? failed));
        Assert.Null(producer.Begin(failed));
        Assert.Null(producer.Finish(ProductionOutcome.Failed));
        TestSupport.Ingest(validated, receiver);
        Assert.True(producer.ReclaimOne().Slot);
        Assert.True(PollRelease(ledger));
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Recovery takes back every slot still held after production stopped, each exactly once
    /// </summary>
    [Fact]
    public void RecoveryTakesBackEveryStoppedSlotOnce()
    {
        ValidatedPoolLayout validated = Layout(3, 1, 6);
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        for (ulong id = 300UL; id < 303; id++)
        {
            Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(id), out AdmissionTicket? ticket));
            Assert.Null(producer.Begin(ticket));
            Assert.Null(TestSupport.PcmLease(producer).Publish(new PcmFrames(1)));
            Assert.Null(producer.Finish(ProductionOutcome.Complete));
            TestSupport.Ingest(validated, receiver);
        }
        RecoveryReport report = parts.Recover();
        Assert.Equal(3UL, report.Recovered.Value);
        Assert.True(report.Complete);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A validated layout of <paramref name="slots"/> slots, <paramref name="slotFrames"/> PCM frames
    /// per slot and <paramref name="segments"/> segments
    /// </summary>
    private static ValidatedPoolLayout Layout(ulong slots, ulong slotFrames, ulong segments)
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(slots), new StorageBytes(slotFrames * 8), new SegmentCount(segments),
            new RecordCount(segments), new RecordCount(segments * 3), new FactCount(segments), new FactCount(segments));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        return validated;
    }

    /// <summary>
    /// A DSD64 segment of playback epoch 1
    /// </summary>
    private static DsdSegmentDescriptor DsdDescriptor(ulong id)
    {
        Assert.Null(DsdBitRate.Create(2_822_400, out DsdBitRate rate));
        return new DsdSegmentDescriptor(new SegmentId(id), new PlaybackEpoch(1), new CanonicalDsdFormat(rate));
    }

    /// <summary>
    /// Polls the ledger 64 times; true when any poll released a segment
    /// </summary>
    private static bool PollRelease(AdmissionLedger ledger)
    {
        bool released = false;
        for (int index = 0; index < 64; index++)
            released |= ledger.PollOne().Released is not null;
        return released;
    }

    #endregion
}
