// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// DoP repacking: the payload is repacked with the packer's own continuous marker phase
/// </summary>
public sealed class MediaCompatibilityTests
{
    #region Public methods

    /// <summary>
    /// Two DoP batches of one segment carry the packer's alternating markers, whatever the payload held
    /// </summary>
    [Fact]
    public void DopPayloadIsRepackedWithContinuousOwnedPhase()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(3), new StorageBytes(16), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
            new FactCount(2), new FactCount(2));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        const uint rate = 48_000;
        Assert.Null(DsdBitRate.Create(rate * 16, out DsdBitRate bitrate));
        Assert.True(BitstreamBinding.TryCreate(new EndpointEpoch(1), BitstreamMode.Dop, bitrate, rate, out BitstreamBinding binding));
        DsdSegmentDescriptor descriptor = new DsdSegmentDescriptor(
            new SegmentId(1), new PlaybackEpoch(1), new CanonicalDsdFormat(bitrate));
        Assert.Null(ledger.TryAdmitDsd(descriptor, out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        byte[] pairs = [0x11, 0x21, 0x12, 0x22, 0x31, 0x41, 0x32, 0x42];
        DsdProducerLease lease = TestSupport.DsdLease(producer);
        pairs.CopyTo(lease.Pairs);
        Assert.Null(lease.Publish(new DsdBits(32)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(4), new DsdBits(32)), out RenderStorage? storage));
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? attached));
        Rig renderer = Rig.Create(attached);
        OutputBinding output = OutputBinding.Bitstream(binding);
        Assert.Null(renderer.BindEndpoint(output));

        ExpectedBatch[] batches =
        [
            new ExpectedBatch(0x05, [0x12, 0x11, 0x05, 0x22, 0x21, 0x05]),
            new ExpectedBatch(0xfa, [0x32, 0x31, 0xfa, 0x42, 0x41, 0xfa]),
        ];
        foreach (ExpectedBatch expected in batches)
        {
            while (true)
            {
                Assert.Null(renderer.Prepare(new PrepareRequest(output, PrepareMode.Content, binding.Frames(1)), out PrepareResult result));
                if (result.Outcome != PrepareOutcome.Batch)
                {
                    Assert.True(result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput);
                    continue;
                }
                Assert.True(result.Batch.IsDsd);
                PreparedDsdBatch batch = result.Batch.Dsd;
                Assert.Equal(descriptor, batch.Plan.Content);
                Assert.Equal(expected.Marker, batch.Plan.Phase.Marker);
                byte[] bytes = Enumerable.Repeat((byte)0xa5, 6).ToArray();
                Assert.Null(DsdPacker.Pack(
                    batch,
                    new DsdDestination(binding, DsdFormat.DopPacked24Le, PcmOutputLayout.Interleaved(bytes, new PackedBytes(6))),
                    binding.Frames(0), binding.Frames(1)));
                Assert.Equal(expected.Bytes, bytes);
                Assert.Null(renderer.Commit(batch.Plan.Id, output, binding.Frames(1), out _));
                break;
            }
        }
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    #endregion

    #region Nested types

    /// <summary>
    /// A DoP batch the packer writes
    /// </summary>
    /// <param name="Marker">The DoP marker of the batch</param>
    /// <param name="Bytes">The packed bytes</param>
    private readonly record struct ExpectedBatch(byte Marker, byte[] Bytes);

    #endregion
}
