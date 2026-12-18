// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Renderer accounting: the staged PCM remainder of a batch shrinks with each commit
/// until the batch is accepted in full
/// </summary>
public sealed class AccountingTests
{
    #region Public methods

    /// <summary>
    /// The staged remainder follows the partial commits of a PCM batch and is gone once the batch is accepted in full
    /// </summary>
    [Fact]
    public void PcmRendererAccountsStagedRemainderOnlyUntilCommit()
    {
        Assert.Null(new PoolLayout(
            new SlotCount(2), new StorageBytes(4 * 8), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
            new FactCount(2), new FactCount(2)).Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(10), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        Assert.True(
            lease.TryWriteFrames(
                new PcmFrames(0), [new CanonicalPcmFrame(1, -1), new CanonicalPcmFrame(2, -2), new CanonicalPcmFrame(3, -3)]),
            "PCM fixture fits the slot");
        Assert.Null(lease.Publish(new PcmFrames(3)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(2), new RecordCount(4), new DsdBits(32)),
            out RenderStorage? renderStorage));
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        OutputBinding binding = OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(1), rate));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? attached));
        Rig renderer = Rig.Create(attached);
        Assert.Null(renderer.BindEndpoint(binding));
        Assert.Null(renderer.Prepare(
            new PrepareRequest(binding, PrepareMode.Content, binding.Frames(2)), out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.False(result.Batch.IsDsd);
        Assert.Equal(2, result.Batch.Pcm.Samples.Length);
        BatchId batch = result.Batch.Pcm.Plan.Id;
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(2)), renderer.Snapshot().StagedRemaining);
        Assert.Null(renderer.Commit(batch, binding, OutputFrames.Pcm(new PcmFrames(0)), out _));
        Assert.Null(renderer.Commit(batch, binding, OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(1)), renderer.Snapshot().StagedRemaining);
        Assert.Null(renderer.Commit(batch, binding, OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.Null(renderer.Snapshot().StagedRemaining);
        Assert.Equal(new PcmFrames(1), renderer.Snapshot().TimelineFrames);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    #endregion
}
