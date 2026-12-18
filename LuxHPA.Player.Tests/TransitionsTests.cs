// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Rate delay silence across a retried batch, an endpoint invalidation and a format
/// rebind
/// </summary>
public sealed class TransitionsTests
{
    #region Public methods

    /// <summary>
    /// The second segment is published in an ordinary slot after the first one ends, as
    /// the middleware path produces it. A first run warms the commit of a retried batch, which
    /// the second run measures.
    /// </summary>
    [Fact]
    public void RateDelayPreservesSilenceAcrossRetryInvalidationAndFormatRebind()
    {
        RateDelayScenario();
        Assert.Equal(0, RateDelayScenario());
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A PCM segment with 20 valid bits
    /// </summary>
    /// <param name="id">Segment identity</param>
    /// <param name="playback">Playback epoch of the segment</param>
    /// <param name="rate">Sample rate</param>
    /// <returns>The descriptor</returns>
    private static SegmentDescriptor Descriptor(ulong id, ulong playback, uint rate)
    {
        Assert.Null(SampleRate.Create(rate, out SampleRate sampleRate));
        Assert.Null(ValidBits.Create(20, out ValidBits bits));
        return new SegmentDescriptor(
            new SegmentId(id), new PlaybackEpoch(playback), new CanonicalPcmFormat(sampleRate, bits));
    }

    /// <summary>
    /// Admits <paramref name="descriptor"/> and begins its production
    /// </summary>
    /// <param name="ledger">The admission ledger</param>
    /// <param name="producer">The pool producer</param>
    /// <param name="descriptor">The segment to begin</param>
    private static void Begin(AdmissionLedger ledger, PoolProducer producer, SegmentDescriptor descriptor)
    {
        Assert.Null(ledger.TryAdmit(descriptor, out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
    }

    /// <summary>
    /// Publishes four frames of <paramref name="left"/> and <paramref name="right"/> for the active segment
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="left">Left sample of every frame</param>
    /// <param name="right">Right sample of every frame</param>
    private static void Publish(PoolProducer producer, int left, int right)
    {
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        CanonicalPcmFrame[] frames = [.. Enumerable.Repeat(new CanonicalPcmFrame(left, right), 4)];
        Assert.True(lease.TryWriteFrames(new PcmFrames(0), frames));
        Assert.Null(lease.Publish(new PcmFrames(4)));
    }

    /// <summary>
    /// The PCM binding of <paramref name="endpoint"/> at <paramref name="rate"/>
    /// </summary>
    /// <param name="endpoint">The endpoint epoch</param>
    /// <param name="rate">Sample rate</param>
    /// <returns>The binding</returns>
    private static OutputBinding PcmBinding(ulong endpoint, uint rate)
    {
        Assert.Null(SampleRate.Create(rate, out SampleRate sampleRate));
        return OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(endpoint), sampleRate));
    }

    /// <summary>
    /// A content prepare of <paramref name="frames"/> PCM frames on the binding of <paramref name="endpoint"/> at
    /// <paramref name="rate"/>
    /// </summary>
    /// <param name="endpoint">The endpoint epoch</param>
    /// <param name="rate">Sample rate</param>
    /// <param name="frames">Most frames the batch may hold</param>
    /// <returns>The request</returns>
    private static PrepareRequest PcmRequest(ulong endpoint, uint rate, ulong frames) =>
        new PrepareRequest(PcmBinding(endpoint, rate), PrepareMode.Content, OutputFrames.Pcm(new PcmFrames(frames)));

    /// <summary>
    /// Prepares <paramref name="request"/> and asserts it gives a PCM batch
    /// </summary>
    /// <param name="renderer">The rig</param>
    /// <param name="request">The request</param>
    /// <returns>The batch</returns>
    private static PreparedBatch PreparePcm(Rig renderer, PrepareRequest request)
    {
        Assert.Null(renderer.Prepare(request, out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.False(result.Batch.IsDsd);
        return result.Batch.Pcm;
    }

    /// <summary>
    /// Asserts that <paramref name="batch"/> is <paramref name="frames"/> frames of generated silence
    /// </summary>
    /// <param name="batch">The batch</param>
    /// <param name="frames">Frames the batch must hold</param>
    private static void AssertSilence(PreparedBatch batch, int frames)
    {
        Assert.Null(batch.Plan.Content);
        Assert.Equal(frames, batch.Samples.Length);
        foreach (CanonicalPcmFrame frame in batch.Samples)
            Assert.Equal(new CanonicalPcmFrame(0, 0), frame);
    }

    /// <summary>
    /// Asserts that <paramref name="batch"/> is four frames of <paramref name="descriptor"/>, each
    /// <paramref name="left"/> and <paramref name="right"/>
    /// </summary>
    /// <param name="batch">The batch</param>
    /// <param name="descriptor">The segment the batch must play</param>
    /// <param name="left">Left sample of every frame</param>
    /// <param name="right">Right sample of every frame</param>
    private static void AssertContent(PreparedBatch batch, SegmentDescriptor descriptor, int left, int right)
    {
        Assert.Equal(descriptor, batch.Plan.Content);
        Assert.Equal(4, batch.Samples.Length);
        foreach (CanonicalPcmFrame frame in batch.Samples)
            Assert.Equal(new CanonicalPcmFrame(left, right), frame);
    }

    /// <summary>
    /// Plays the scenario once
    /// </summary>
    /// <returns>The bytes the commit of the retried batch allocated</returns>
    private static long RateDelayScenario()
    {
        long allocated;
        Assert.Null(new PoolLayout(
            new SlotCount(6), new StorageBytes(4096 * 8), new SegmentCount(3), new RecordCount(4), new RecordCount(16),
            new FactCount(4), new FactCount(4)).Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        SegmentDescriptor first = Descriptor(20, 1, 44_100);
        Begin(ledger, producer, first);
        Publish(producer, 101, 202);
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        Begin(ledger, producer, Descriptor(21, 1, 48_000));
        Publish(producer, 303, 404);
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(4096), new RecordCount(4), new DsdBits(128)),
            out RenderStorage? storage));
        storage = storage.WithDelays(new DelayPolicy(100, 0));
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? attached));
        Rig renderer = Rig.Create(attached);
        Assert.Null(renderer.BindEndpoint(PcmBinding(1, 44_100)));

        PreparedBatch firstBatch = PreparePcm(renderer, PcmRequest(1, 44_100, 4));
        AssertContent(firstBatch, first, 101, 202);
        Assert.Null(renderer.Commit(firstBatch.Plan.Id, PcmBinding(1, 44_100), OutputFrames.Pcm(new PcmFrames(4)), out _));
        Assert.Equal(4UL, renderer.Snapshot().Position.Content.Count);

        PreparedBatch pre = PreparePcm(renderer, PcmRequest(1, 44_100, 4096));
        AssertSilence(pre, 2205);
        BatchId preId = pre.Plan.Id;
        PreparedBatch retry = PreparePcm(renderer, PcmRequest(1, 44_100, 4096));
        Assert.Equal(preId, retry.Plan.Id);
        Assert.Null(retry.Plan.Content);
        Assert.Equal(2205, retry.Samples.Length);
        BatchId retryId = retry.Plan.Id;
        OutputBinding retryBinding = PcmBinding(1, 44_100);
        OutputFrames retryFrames = OutputFrames.Pcm(new PcmFrames(1000));
        long before = GC.GetAllocatedBytesForCurrentThread();
        CommitError? committed = renderer.Commit(retryId, retryBinding, retryFrames, out _);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(committed);
        Assert.Equal(4UL, renderer.Snapshot().Position.Content.Count);

        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        Assert.Null(renderer.BindEndpoint(PcmBinding(2, 44_100)));
        PreparedBatch preTail = PreparePcm(renderer, PcmRequest(2, 44_100, 4096));
        AssertSilence(preTail, 1205);
        Assert.Null(renderer.Commit(preTail.Plan.Id, PcmBinding(2, 44_100), OutputFrames.Pcm(new PcmFrames(1205)), out _));
        Assert.Equal(4UL, renderer.Snapshot().Position.Content.Count);

        Assert.Null(renderer.Prepare(PcmRequest(2, 44_100, 1), out PrepareResult required));
        Assert.Equal(PrepareOutcome.FormatRequired, required.Outcome);
        Assert.Equal(48_000U, required.Required.AsPcm?.Rate.Value);

        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(3)));
        Assert.Null(renderer.BindEndpoint(PcmBinding(3, 48_000)));
        PreparedBatch post = PreparePcm(renderer, PcmRequest(3, 48_000, 4096));
        AssertSilence(post, 2400);
        BatchId postId = post.Plan.Id;
        Assert.Null(renderer.InvalidatePlayback(new PlaybackEpoch(2)));
        Assert.Equal(
            CommitError.StaleBatch,
            renderer.Commit(postId, PcmBinding(3, 48_000), OutputFrames.Pcm(new PcmFrames(2400)), out _));
        Assert.Null(renderer.SubmitExecution(
            new ExecutionCommand(new PlaybackEpoch(2), new CommandSeq(1), ExecutionAction.Resume)));

        SegmentDescriptor replacement = Descriptor(22, 2, 48_000);
        Begin(ledger, producer, replacement);
        Publish(producer, 505, 606);
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        PreparedBatch second = PreparePcm(renderer, PcmRequest(3, 48_000, 4));
        AssertContent(second, replacement, 505, 606);
        Assert.Null(renderer.Commit(second.Plan.Id, PcmBinding(3, 48_000), OutputFrames.Pcm(new PcmFrames(4)), out _));
        Assert.Equal(new PlaybackEpoch(2), renderer.Snapshot().Position.Playback);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
        return allocated;
    }

    #endregion
}
