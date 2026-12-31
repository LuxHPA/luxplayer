// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The PCM renderer: gain tables and volume modes, batch commit and suffixes, silence,
/// binding and epoch checks, boundaries, and allocation-free paths
/// </summary>
public sealed class RenderTests
{
    #region Public methods

    /// <summary>
    /// The gain table applies the user volume in fixed point and stages each sample rounded down and saturated
    /// </summary>
    [Fact]
    public void PcmGainNumericTableAppliesDiscriminatingFixedPointCases()
    {
        GainCase[] cases =
        [
            new GainCase(
                new FixedGain(32767), new FixedGain(32767),
                new CanonicalPcmFrame(9, 9), new PcmGainSnapshot(32767, 32767), new CanonicalPcmFrame(4, 4)),
            new GainCase(
                new FixedGain(0x08000), new FixedGain(0x08000),
                new CanonicalPcmFrame(1, -1), new PcmGainSnapshot(0x08000, 0x08000), new CanonicalPcmFrame(0, -1)),
            new GainCase(
                new FixedGain(0x20000), new FixedGain(0x30000),
                new CanonicalPcmFrame(int.MinValue, int.MaxValue), new PcmGainSnapshot(0x20000, 0x30000),
                new CanonicalPcmFrame(int.MinValue, int.MaxValue)),
            new GainCase(
                new FixedGain(int.MinValue), new FixedGain(int.MinValue),
                new CanonicalPcmFrame(1, -1), new PcmGainSnapshot(int.MinValue, int.MinValue), new CanonicalPcmFrame(-32768, 32768)),
            new GainCase(
                FixedGain.Unity, FixedGain.Unity,
                new CanonicalPcmFrame(int.MinValue, int.MaxValue), PcmGainSnapshot.Unity,
                new CanonicalPcmFrame(int.MinValue, int.MaxValue)),
            new GainCase(
                FixedGain.Zero, FixedGain.Zero,
                new CanonicalPcmFrame(int.MinValue, int.MaxValue), new PcmGainSnapshot(0, 0), new CanonicalPcmFrame(0, 0)),
        ];

        foreach (GainCase gainCase in cases)
        {
            ValidatedPoolLayout validated = Layout();
            PoolParts parts = new PoolStorage(validated).Split();
            AdmissionLedger ledger = parts.Ledger;
            PoolProducer producer = parts.Producer;
            PoolReceiver receiver = parts.Receiver;
            SegmentDescriptor segment = Descriptor(1, 1, 48_000, 20);
            Produce(ledger, producer, segment, [gainCase.Input]);
            Rig renderer = Attach(validated, receiver, 1, 1, 1, VolumeMode.Software);
            renderer.Bind(1);
            renderer.SetPcmControls(new PcmControls(gainCase.UserLeft, gainCase.UserRight));
            OutputBinding binding = TestSupport.PcmBinding();
            Assert.Null(renderer.Prepare(new PrepareRequest(binding, PrepareMode.Content, binding.Frames(1)), out PrepareResult result));
            Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected gain batch, got {result.Outcome}");
            PreparedBatch batch = result.Batch.Pcm;
            BatchId batchId = batch.Plan.Id;
            Assert.Equal(gainCase.ExpectedGain, batch.Plan.PcmGain);
            Assert.Equal(gainCase.ExpectedSample, batch.Samples[0]);
            Assert.Null(renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(1), out _));
            renderer.Dispose();
            Assert.True(parts.Recover().Complete);
        }
    }

    /// <summary>
    /// New PCM controls apply to the next batch only, and endpoint invalidation discards the pending batch
    /// </summary>
    [Fact]
    public void PcmGainControlsUpdateOnlyNewBatchesAndEndpointInvalidationDiscardsPending()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        SegmentDescriptor segmentA = Descriptor(41, 1, 48_000, 20);
        Produce(ledger, producer, segmentA, Samples(10, -10, 20, -20, 30, -30));
        SegmentDescriptor segmentB = Descriptor(42, 1, 48_000, 20);
        Produce(ledger, producer, segmentB, Samples(8, -8));
        Rig renderer = Attach(validated, receiver, 2, 1, 1, VolumeMode.Software);
        renderer.Bind(1);
        PcmControls controlsA = new PcmControls(new FixedGain(0x08000), new FixedGain(0x08000));
        PcmControls controlsB = new PcmControls(new FixedGain(0x02000), FixedGain.Unity);
        renderer.SetPcmControls(controlsA);

        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 2), out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected pending gain batch, got {result.Outcome}");
        BatchId oldBatch = result.Batch.Pcm.Plan.Id;
        PcmGainSnapshot oldGain = result.Batch.Pcm.Plan.PcmGain;
        CanonicalPcmFrame[] firstSamples = result.Batch.Pcm.Samples.Slice(0, 2).ToArray();
        Assert.Equal(new PcmGainSnapshot(0x08000, 0x08000), oldGain);
        Assert.Equal(Samples(5, -5, 10, -10), firstSamples);
        Assert.Null(renderer.Commit(oldBatch, TestSupport.PcmBinding(), Pcm(1), out CommitResult firstCommit));
        Assert.Equal(Pcm(1), firstCommit.Accepted);
        Assert.Equal(Pcm(1), firstCommit.Remaining);

        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 2), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected unchanged pending batch, got {result.Outcome}");
        Assert.Equal(oldBatch, result.Batch.Pcm.Plan.Id);
        PcmGainSnapshot pendingGain = result.Batch.Pcm.Plan.PcmGain;
        CanonicalPcmFrame pendingSample = result.Batch.Pcm.Samples[0];
        Assert.Equal(oldGain, pendingGain);
        Assert.Equal(new CanonicalPcmFrame(10, -10), pendingSample);

        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        renderer.Bind(2);
        renderer.SetPcmControls(controlsB);
        Assert.Equal(CommitError.StaleBatch, renderer.Commit(oldBatch, TestSupport.PcmBinding(2), Pcm(1), out _));
        Assert.Null(renderer.Prepare(Request(2, 48_000, PrepareMode.Content, 2), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected rebuilt gain batch, got {result.Outcome}");
        BatchId newBatch = result.Batch.Pcm.Plan.Id;
        PcmGainSnapshot newGain = result.Batch.Pcm.Plan.PcmGain;
        CanonicalPcmFrame[] newSamples = result.Batch.Pcm.Samples.Slice(0, 2).ToArray();
        ContentPosition contentBase = result.Batch.Pcm.Plan.ContentBase;
        Assert.NotEqual(oldBatch, newBatch);
        Assert.Equal(new PcmGainSnapshot(0x02000, FixedGain.Unity.Raw), newGain);
        Assert.Equal(Samples(2, -20, 3, -30), newSamples);
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(1)), contentBase);
        Assert.Null(renderer.Commit(newBatch, TestSupport.PcmBinding(2), Pcm(2), out _));
        Assert.Null(renderer.Service(out _));

        Assert.Null(renderer.Prepare(Request(2, 48_000, PrepareMode.Content, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected queued B batch, got {result.Outcome}");
        BatchId batchB = result.Batch.Pcm.Plan.Id;
        PcmGainSnapshot gainB = result.Batch.Pcm.Plan.PcmGain;
        CanonicalPcmFrame sampleB = result.Batch.Pcm.Samples[0];
        Assert.NotEqual(newBatch, batchB);
        Assert.Equal(new PcmGainSnapshot(0x02000, FixedGain.Unity.Raw), gainB);
        Assert.Equal(new CanonicalPcmFrame(1, -8), sampleB);
        Assert.Null(renderer.Commit(batchB, TestSupport.PcmBinding(2), Pcm(1), out _));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Only software volume applies the user volume, and no volume mode allocates on the audio path
    /// </summary>
    [Fact]
    public void PcmGainVolumeModesApplyUserVolumeOnlyInSoftwareWithoutRtAllocations()
    {
        VolumeCase[] modes =
        [
            new VolumeCase(VolumeMode.Software, new PcmGainSnapshot(0x04000, 0x20000), new CanonicalPcmFrame(250, -2000)),
            new VolumeCase(VolumeMode.Hardware, PcmGainSnapshot.Unity, new CanonicalPcmFrame(1000, -1000)),
            new VolumeCase(VolumeMode.Fixed, PcmGainSnapshot.Unity, new CanonicalPcmFrame(1000, -1000)),
        ];
        foreach (VolumeCase volumeCase in modes)
        {
            // The first pass warms every path on a fixture of its own; the second is measured
            for (int pass = 0; pass < 2; pass++)
            {
                ValidatedPoolLayout validated = Layout();
                PoolParts parts = new PoolStorage(validated).Split();
                AdmissionLedger ledger = parts.Ledger;
                PoolProducer producer = parts.Producer;
                PoolReceiver receiver = parts.Receiver;
                SegmentDescriptor segment = Descriptor(51, 1, 48_000, 20);
                Produce(ledger, producer, segment, Samples(1000, -1000));
                Rig renderer = Attach(validated, receiver, 1, 1, 1, volumeCase.Mode);
                renderer.Bind(1);
                PcmControls controls = new PcmControls(new FixedGain(0x04000), new FixedGain(0x20000));
                PrepareRequest request = Request(1, 48_000, PrepareMode.Content, 1);
                OutputBinding commitBinding = TestSupport.PcmBinding();
                OutputFrames commitFrames = Pcm(1);
                bool observed = false;
                PcmGainSnapshot gain = default;
                CanonicalPcmFrame sample = default;
                bool committed = false;

                long before = GC.GetAllocatedBytesForCurrentThread();
                renderer.SetPcmControls(controls);
                RenderError? prepareError = renderer.Prepare(request, out PrepareResult result);
                PrepareOutcome outcome = result.Outcome;
                if (prepareError is null && result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd)
                {
                    observed = true;
                    gain = result.Batch.Pcm.Plan.PcmGain;
                    sample = result.Batch.Pcm.Samples[0];
                    committed = renderer.Commit(result.Batch.Pcm.Plan.Id, commitBinding, commitFrames, out _) is null;
                }
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

                Assert.Null(prepareError);
                Assert.True(observed, $"expected volume-mode batch, got {outcome}");
                if (pass == 1)
                    Assert.Equal(0, allocated);
                Assert.True(committed);
                Assert.Equal(volumeCase.ExpectedGain, gain);
                Assert.Equal(volumeCase.ExpectedSample, sample);
                renderer.Dispose();
                Assert.True(parts.Recover().Complete);
            }
        }
    }

    /// <summary>
    /// Prepare and commit pass PCM through in order and never mix two segments in one batch
    /// </summary>
    [Fact]
    public void PrepareCommitBypassesPcmInOrderAndDoesNotCrossSegments()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, Descriptor(1, 1, 48_000, 20), Samples(1, 10, 2, 20));
        Produce(ledger, producer, Descriptor(2, 1, 48_000, 24), Samples(3, 30, 4, 40));
        Rig renderer = Attach(validated, receiver, 4, 1, 1, VolumeMode.Fixed);
        renderer.Bind(1);

        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 4), out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected first content batch, got {result.Outcome}");
        BatchId firstId = result.Batch.Pcm.Plan.Id;
        CanonicalPcmFrame[] firstSamples = result.Batch.Pcm.Samples.Slice(0, 2).ToArray();
        BatchPlan firstPlan = result.Batch.Pcm.Plan;
        Assert.Equal(Samples(1, 10, 2, 20), firstSamples);
        Assert.True(firstPlan.Content is { } content && content.Id == new SegmentId(1));
        Assert.Null(renderer.Commit(firstId, TestSupport.PcmBinding(), Pcm(2), out CommitResult firstCommit));
        Assert.Equal(Pcm(2), firstCommit.Accepted);
        Assert.Equal(Pcm(0), firstCommit.Remaining);
        Assert.True(firstCommit.MaintenancePending);
        Assert.Null(renderer.Service(out _));

        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 4), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected second content batch, got {result.Outcome}");
        BatchId secondId = result.Batch.Pcm.Plan.Id;
        CanonicalPcmFrame[] secondSamples = result.Batch.Pcm.Samples.Slice(0, 2).ToArray();
        OutputFrames secondTransportBase = result.Batch.Pcm.Plan.TransportBase;
        Assert.Equal(Samples(3, 30, 4, 40), secondSamples);
        Assert.Equal(2UL, secondTransportBase.Count);
        Assert.Null(renderer.Commit(secondId, TestSupport.PcmBinding(), Pcm(2), out CommitResult secondCommit));
        Assert.Equal(Pcm(2), secondCommit.Accepted);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A re-prepare returns the exact uncommitted suffix, and commits accumulate while invalid ones change nothing
    /// </summary>
    [Fact]
    public void ActiveBatchReturnsExactSuffixAndCumulativeCommitsRejectInvalidMutation()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, Descriptor(3, 1, 48_000, 20), Samples(11, 1, 12, 2, 13, 3, 14, 4));
        Rig renderer = Attach(validated, receiver, 4, 1, 1, VolumeMode.Fixed);
        renderer.Bind(1);

        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 4), out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected batch, got {result.Outcome}");
        BatchId batchId = result.Batch.Pcm.Plan.Id;
        CanonicalPcmFrame[] suffix = result.Batch.Pcm.Samples.Slice(0, 4).ToArray();
        Assert.Equal(Samples(11, 1, 12, 2, 13, 3, 14, 4), suffix);
        Assert.Null(renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(0), out CommitResult zero));
        Assert.Equal(Pcm(0), zero.Accepted);
        Assert.Equal(Pcm(4), zero.Remaining);

        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Silence, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected same active batch, got {result.Outcome}");
        CanonicalPcmFrame[] same = result.Batch.Pcm.Samples.Slice(0, 4).ToArray();
        Assert.Equal(suffix, same);
        Assert.Null(renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(1), out CommitResult partial));
        Assert.Equal(Pcm(1), partial.Accepted);
        Assert.Equal(Pcm(3), partial.Remaining);
        Assert.Equal(CommitError.ExcessFrames, renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(4), out _));

        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected suffix after rejected commit, got {result.Outcome}");
        CanonicalPcmFrame[] suffixAfterError = result.Batch.Pcm.Samples.Slice(0, 3).ToArray();
        Assert.Equal(Samples(12, 2, 13, 3, 14, 4), suffixAfterError);
        Assert.Null(renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(3), out _));
        Assert.Equal(CommitError.StaleBatch, renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(0), out _));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Silence batches are zero and advance the transport without content
    /// </summary>
    [Fact]
    public void SilenceIsZeroAndAdvancesTransportWithoutContent()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        PoolReceiver receiver = parts.Receiver;
        Rig renderer = Attach(validated, receiver, 3, 1, 1, VolumeMode.Fixed);
        renderer.Bind(1);

        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Silence, 3), out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected silence batch, got {result.Outcome}");
        BatchId batchId = result.Batch.Pcm.Plan.Id;
        CanonicalPcmFrame[] samples = result.Batch.Pcm.Samples.Slice(0, 3).ToArray();
        Assert.Equal(Samples(0, 0, 0, 0, 0, 0), samples);
        Assert.Null(renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(3), out CommitResult committed));
        Assert.Equal(Pcm(3), committed.Accepted);
        RenderSnapshot snapshot = renderer.Snapshot();
        Assert.Equal(ContentPosition.Unannounced, snapshot.Position.Content);
        Assert.Equal(3UL, snapshot.Position.AcceptedTransport.Count);
        Assert.Equal(new PcmFrames(0), snapshot.TimelineFrames);
        Assert.Equal(RenderError.ZeroRequest, renderer.Prepare(Request(1, 48_000, PrepareMode.Silence, 0), out _));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// An unbound renderer and a rate mismatch are reported before any content is committed
    /// </summary>
    [Fact]
    public void UnboundAndRateMismatchAreReportedBeforeContentCommit()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, Descriptor(5, 1, 44_100, 20), Samples(5, 50, 6, 60));
        Rig renderer = Attach(validated, receiver, 2, 1, 1, VolumeMode.Fixed);
        renderer.Bind(1);
        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        Assert.Null(renderer.Prepare(Request(2, 48_000, PrepareMode.Content, 2), out PrepareResult result));
        Assert.Equal(PrepareOutcome.Unbound, result.Outcome);
        Assert.Equal(0, CountReached(ledger));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);

        parts = new PoolStorage(validated).Split();
        ledger = parts.Ledger;
        producer = parts.Producer;
        receiver = parts.Receiver;
        Produce(ledger, producer, Descriptor(6, 1, 44_100, 20), Samples(7, 70, 8, 80));
        renderer = Attach(validated, receiver, 2, 1, 1, VolumeMode.Fixed);
        renderer.Bind(1);
        Assert.Null(SampleRate.Create(44_100, out SampleRate rate44100));
        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 2), out result));
        Assert.True(
            result.Outcome == PrepareOutcome.FormatRequired && result.Required.AsPcm is { } format
            && format.Rate == rate44100,
            $"expected FormatRequired at 44100, got {result.Outcome}");
        Assert.Equal(0, CountReached(ledger));
        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        renderer.Bind(2, 44_100);
        Assert.Null(renderer.Prepare(Request(2, 44_100, PrepareMode.Content, 2), out result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.Equal(1, CountReached(ledger));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A binding stays as bound, and epochs only move forward
    /// </summary>
    [Fact]
    public void BindingsAndEpochsAreImmutableOrMonotonic()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        PoolReceiver receiver = parts.Receiver;
        Rig renderer = Attach(validated, receiver, 2, 2, 2, VolumeMode.Fixed);
        renderer.Bind(2);
        renderer.Bind(2);
        Assert.Equal(
            ControlError.FromRender(RenderError.BindingConflict), renderer.BindEndpoint(TestSupport.PcmBinding(2, 44_100)));
        Assert.Equal(
            ControlError.FromRender(RenderError.BindingEpoch), renderer.BindEndpoint(TestSupport.PcmBinding(3)));
        Assert.Equal(ControlError.Of(ControlErrorKind.Regression), renderer.InvalidateEndpoint(new EndpointEpoch(1)));
        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(3)));
        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(3)));
        renderer.Bind(3, 44_100);
        Assert.Equal(ControlError.Of(ControlErrorKind.Regression), renderer.InvalidatePlayback(new PlaybackEpoch(1)));
        Assert.Null(renderer.InvalidatePlayback(new PlaybackEpoch(3)));
        Assert.Null(renderer.InvalidatePlayback(new PlaybackEpoch(3)));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Prepare and commit on the operational paths allocate nothing
    /// </summary>
    [Fact]
    public void RenderOperationalPathsDoNotAllocate()
    {
        // The first pass warms every path on a fixture of its own; the second is measured
        for (int pass = 0; pass < 2; pass++)
        {
            ValidatedPoolLayout validated = Layout();
            PoolParts parts = new PoolStorage(validated).Split();
            AdmissionLedger ledger = parts.Ledger;
            PoolProducer producer = parts.Producer;
            PoolReceiver receiver = parts.Receiver;
            Produce(ledger, producer, Descriptor(7, 1, 48_000, 20), Samples(7, 70, 8, 80));
            Rig renderer = Attach(validated, receiver, 2, 1, 1, VolumeMode.Fixed);
            renderer.Bind(1);
            PrepareRequest request = Request(1, 48_000, PrepareMode.Content, 2);
            long before = GC.GetAllocatedBytesForCurrentThread();
            bool prepared = renderer.Prepare(request, out PrepareResult measuredResult) is null
                && measuredResult.Outcome == PrepareOutcome.Batch;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (pass == 1)
                Assert.Equal(0, allocated);
            Assert.True(prepared);

            Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 1), out PrepareResult result));
            Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected pending batch, got {result.Outcome}");
            BatchId batchId = result.Batch.Pcm.Plan.Id;
            OutputBinding commitBinding = TestSupport.PcmBinding();
            OutputFrames commitFrames = Pcm(1);
            before = GC.GetAllocatedBytesForCurrentThread();
            bool committed = renderer.Commit(batchId, commitBinding, commitFrames, out _) is null;
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (pass == 1)
                Assert.Equal(0, allocated);
            Assert.True(committed);
            renderer.Dispose();
            Assert.True(parts.Recover().Complete);
        }
    }

    /// <summary>
    /// A segment boundary is reported once, before the first commit, and never again by a re-prepare
    /// </summary>
    [Fact]
    public void PositiveBoundaryIsEmittedOnceBeforeFirstCommitAndNeverByReprepare()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, Descriptor(8, 1, 48_000, 20), Samples(81, 1, 82, 2, 83, 3, 84, 4));
        Rig renderer = Attach(validated, receiver, 4, 1, 1, VolumeMode.Fixed);
        renderer.Bind(1);
        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 4), out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected content batch, got {result.Outcome}");
        BatchId batchId = result.Batch.Pcm.Plan.Id;
        int reached = CountReached(ledger);
        Assert.Equal(1, reached);

        Assert.Null(renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(0), out CommitResult zero));
        Assert.Equal(Pcm(4), zero.Remaining);
        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Silence, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected active batch repeat, got {result.Outcome}");
        Assert.Equal(new PcmFrames(0), result.Batch.Pcm.Accepted);
        Assert.Equal(Samples(81, 1, 82, 2, 83, 3, 84, 4), result.Batch.Pcm.Samples.ToArray());
        Assert.Null(renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(1), out _));
        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected partial active batch repeat, got {result.Outcome}");
        Assert.Equal(new PcmFrames(1), result.Batch.Pcm.Accepted);
        Assert.Equal(Samples(82, 2, 83, 3, 84, 4), result.Batch.Pcm.Samples.ToArray());
        Assert.Null(renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(3), out _));
        Assert.Null(renderer.Service(out _));
        reached += CountReached(ledger);
        Assert.Equal(1, reached);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A partly committed batch keeps its residual, then the next segment starts in a batch of its own
    /// </summary>
    [Fact]
    public void PendingPartialBatchKeepsAResidualThenSwitchesToBWithoutCrossing()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, Descriptor(9, 1, 48_000, 20), Samples(90, 0, 91, 1, 92, 2, 93, 3));
        Rig renderer = Attach(validated, receiver, 2, 1, 1, VolumeMode.Fixed);
        renderer.Bind(1);

        StagedBatch? first = null;
        for (int index = 0; index < 8; index++)
        {
            Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 4), out PrepareResult result));
            if (result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd)
            {
                BatchPlan plan = result.Batch.Pcm.Plan;
                first = new StagedBatch(plan.Id, result.Batch.Pcm.Samples.Slice(0, 2).ToArray(), plan.ContentBase, plan.TransportBase);
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"expected A batch, got {result.Outcome}");
        }
        Assert.True(first is not null, "ingestion should expose A");
        Assert.Equal(new PcmFrames(4), renderer.Snapshot().TimelineFrames);
        Assert.Equal(Pcm(2), renderer.Snapshot().StagedRemaining);

        Produce(ledger, producer, Descriptor(10, 1, 48_000, 20), Samples(100, 10, 101, 11, 102, 12, 103, 13));

        Assert.Null(renderer.Commit(first.Value.Id, TestSupport.PcmBinding(), Pcm(0), out _));
        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Silence, 1), out PrepareResult pending));
        Assert.True(pending.Outcome == PrepareOutcome.Batch && !pending.Batch.IsDsd, $"expected exact pending A batch, got {pending.Outcome}");
        Assert.Equal(Samples(90, 0, 91, 1), pending.Batch.Pcm.Samples.ToArray());
        // The silence turn also ingests B behind A
        Assert.Equal(new PcmFrames(8), renderer.Snapshot().TimelineFrames);
        Assert.Equal(Pcm(2), renderer.Snapshot().StagedRemaining);

        Assert.Null(renderer.Commit(first.Value.Id, TestSupport.PcmBinding(), Pcm(1), out _));
        Assert.Equal(new PcmFrames(7), renderer.Snapshot().TimelineFrames);
        Assert.Equal(Pcm(1), renderer.Snapshot().StagedRemaining);
        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 1), out pending));
        Assert.True(pending.Outcome == PrepareOutcome.Batch && !pending.Batch.IsDsd, $"expected partial A suffix, got {pending.Outcome}");
        Assert.Equal(Samples(91, 1), pending.Batch.Pcm.Samples.ToArray());
        Assert.Equal(new PcmFrames(1), pending.Batch.Pcm.Accepted);
        Assert.Null(renderer.Commit(first.Value.Id, TestSupport.PcmBinding(), Pcm(1), out _));

        StagedBatch? aRest = null;
        for (int index = 0; index < 8; index++)
        {
            Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 4), out PrepareResult result));
            if (result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd)
            {
                BatchPlan plan = result.Batch.Pcm.Plan;
                aRest = new StagedBatch(plan.Id, result.Batch.Pcm.Samples.Slice(0, 2).ToArray(), plan.ContentBase, plan.TransportBase);
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"unexpected A remainder result: {result.Outcome}");
        }
        Assert.True(aRest is not null, "A remainder should remain before B");
        Assert.Equal(Samples(92, 2, 93, 3), aRest.Value.FirstFrames);
        Assert.Null(renderer.Commit(aRest.Value.Id, TestSupport.PcmBinding(), Pcm(2), out _));

        StagedBatch? b = null;
        for (int index = 0; index < 16; index++)
        {
            Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 4), out PrepareResult result));
            if (result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd)
            {
                BatchPlan plan = result.Batch.Pcm.Plan;
                b = new StagedBatch(plan.Id, result.Batch.Pcm.Samples.Slice(0, 2).ToArray(), plan.ContentBase, plan.TransportBase);
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"unexpected B result: {result.Outcome}");
        }
        Assert.True(b is not null, "B should follow consumed A");
        Assert.Equal(Samples(100, 10, 101, 11), b.Value.FirstFrames);
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(0)), b.Value.ContentBase);
        Assert.Equal(4UL, b.Value.TransportBase.Count);
        Assert.Null(renderer.Commit(b.Value.Id, TestSupport.PcmBinding(), Pcm(2), out _));
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(2)), renderer.Snapshot().Position.Content);
        Assert.Equal(6UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Null(renderer.Service(out _));
        producer.ReclaimOne();
        producer.ReclaimOne();
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Endpoint epoch checks keep the pending state, and playback resumes at the committed cursor
    /// </summary>
    [Fact]
    public void EndpointEpochChecksPreservePendingStateAndResumeAtCommittedCursor()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        PoolParts foreignParts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, Descriptor(11, 1, 48_000, 20), Samples(110, 0, 111, 1, 112, 2, 113, 3));
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(8), new DsdBits(32)),
            out RenderStorage? foreignStorage));
        Rig renderer = Attach(validated, receiver, 4, 1, 1, VolumeMode.Fixed);
        renderer.Bind(1);
        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 4), out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected content batch, got {result.Outcome}");
        BatchId batchId = result.Batch.Pcm.Plan.Id;
        Assert.Null(renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(1), out _));
        RenderSnapshot committed = renderer.Snapshot();
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(1)), committed.Position.Content);
        Assert.Equal(1UL, committed.Position.AcceptedTransport.Count);
        Assert.Equal(Pcm(3), committed.StagedRemaining);

        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(1)));
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(1)), renderer.Snapshot().Position.Content);
        Assert.Equal(1UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Equal(Pcm(3), renderer.Snapshot().StagedRemaining);
        Assert.Equal(committed.Bound, renderer.Snapshot().Bound);
        Assert.Equal(
            ControlError.FromRender(RenderError.BindingConflict), renderer.BindEndpoint(TestSupport.PcmBinding(1, 44_100)));
        Assert.Equal(CommitError.Binding, renderer.Commit(batchId, TestSupport.PcmBinding(2), Pcm(1), out _));
        Assert.Equal(committed.Position.Content, renderer.Snapshot().Position.Content);
        Assert.Equal(committed.Position.AcceptedTransport, renderer.Snapshot().Position.AcceptedTransport);
        Assert.Equal(Pcm(3), renderer.Snapshot().StagedRemaining);
        Assert.Equal(
            CommitError.Arithmetic, renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(ulong.MaxValue), out _));
        Assert.Equal(Pcm(3), renderer.Snapshot().StagedRemaining);
        Assert.Equal(CommitError.ExcessFrames, renderer.Commit(batchId, TestSupport.PcmBinding(), Pcm(4), out _));
        Assert.Equal(committed.Position.Content, renderer.Snapshot().Position.Content);
        Assert.Equal(committed.Position.AcceptedTransport, renderer.Snapshot().Position.AcceptedTransport);

        Assert.Null(Renderer.AttachHeld(
            foreignStorage, foreignParts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? foreignAttached));
        Rig foreignRenderer = Rig.Create(foreignAttached);
        foreignRenderer.Bind(1);
        Assert.Null(foreignRenderer.Prepare(Request(1, 48_000, PrepareMode.Silence, 1), out PrepareResult foreignResult));
        Assert.True(
            foreignResult.Outcome == PrepareOutcome.Batch && !foreignResult.Batch.IsDsd,
            $"expected foreign silence batch, got {foreignResult.Outcome}");
        Assert.Equal(
            CommitError.StaleBatch,
            renderer.Commit(foreignResult.Batch.Pcm.Plan.Id, TestSupport.PcmBinding(), Pcm(1), out _));
        Assert.Equal(Pcm(3), renderer.Snapshot().StagedRemaining);

        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        Assert.Null(renderer.Snapshot().Bound);
        Assert.Equal(0UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Null(renderer.Snapshot().StagedRemaining);
        renderer.Bind(2);
        Assert.Equal(CommitError.StaleBatch, renderer.Commit(batchId, TestSupport.PcmBinding(2), Pcm(0), out _));
        Assert.Null(renderer.Prepare(Request(2, 48_000, PrepareMode.Content, 4), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected committed suffix after endpoint reset, got {result.Outcome}");
        BatchId resumedId = result.Batch.Pcm.Plan.Id;
        CanonicalPcmFrame[] resumedSamples = result.Batch.Pcm.Samples.Slice(0, 3).ToArray();
        ContentPosition resumedContentBase = result.Batch.Pcm.Plan.ContentBase;
        OutputFrames resumedTransportBase = result.Batch.Pcm.Plan.TransportBase;
        Assert.Equal(Samples(111, 1, 112, 2, 113, 3), resumedSamples);
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(1)), resumedContentBase);
        Assert.Equal(0UL, resumedTransportBase.Count);
        Assert.Null(renderer.Commit(resumedId, TestSupport.PcmBinding(2), Pcm(3), out _));
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(4)), renderer.Snapshot().Position.Content);
        Assert.Equal(3UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        foreignRenderer.Dispose();
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
        Assert.True(foreignParts.Recover().Complete);
    }

    /// <summary>
    /// Pending batches, commit errors, invalidation and maintenance allocate nothing
    /// </summary>
    [Fact]
    public void RenderPendingCommitErrorInvalidationAndMaintenancePathsDoNotAllocate()
    {
        // The first pass warms every path on fixtures of its own; the second is measured
        for (int pass = 0; pass < 2; pass++)
        {
            ValidatedPoolLayout validated = Layout();
            PoolParts parts = new PoolStorage(validated).Split();
            AdmissionLedger ledger = parts.Ledger;
            PoolProducer producer = parts.Producer;
            PoolReceiver receiver = parts.Receiver;
            Produce(ledger, producer, Descriptor(16, 1, 48_000, 20), Samples(160, 0, 161, 1, 162, 2, 163, 3));
            Rig renderer = Attach(validated, receiver, 4, 1, 1, VolumeMode.Fixed);
            renderer.Bind(1);
            Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 4), out PrepareResult result));
            Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, $"expected allocation-test batch, got {result.Outcome}");
            BatchId batchId = result.Batch.Pcm.Plan.Id;
            PrepareRequest silence = Request(1, 48_000, PrepareMode.Silence, 1);
            OutputBinding commitBinding = TestSupport.PcmBinding();
            OutputFrames zeroFrames = Pcm(0);
            OutputFrames oneFrame = Pcm(1);
            OutputFrames threeFrames = Pcm(3);
            OutputFrames maxFrames = Pcm(ulong.MaxValue);
            OutputBinding conflicting = TestSupport.PcmBinding(1, 44_100);
            EndpointEpoch nextEndpoint = new EndpointEpoch(2);
            long[] allocations = new long[9];

            long before = GC.GetAllocatedBytesForCurrentThread();
            renderer.Prepare(silence, out _);
            allocations[0] = GC.GetAllocatedBytesForCurrentThread() - before;

            before = GC.GetAllocatedBytesForCurrentThread();
            CommitError? commitZero = renderer.Commit(batchId, commitBinding, zeroFrames, out _);
            allocations[1] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Null(commitZero);

            before = GC.GetAllocatedBytesForCurrentThread();
            CommitError? commitOne = renderer.Commit(batchId, commitBinding, oneFrame, out _);
            allocations[2] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Null(commitOne);

            RenderSnapshot snapshotBefore = renderer.Snapshot();
            before = GC.GetAllocatedBytesForCurrentThread();
            CommitError? commitMax = renderer.Commit(batchId, commitBinding, maxFrames, out _);
            allocations[3] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(CommitError.Arithmetic, commitMax);
            Assert.Equal(snapshotBefore.Position.Content, renderer.Snapshot().Position.Content);
            Assert.Equal(snapshotBefore.StagedRemaining, renderer.Snapshot().StagedRemaining);

            before = GC.GetAllocatedBytesForCurrentThread();
            CommitError? commitThree = renderer.Commit(batchId, commitBinding, threeFrames, out _);
            allocations[4] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Null(commitThree);

            before = GC.GetAllocatedBytesForCurrentThread();
            CommitError? commitStale = renderer.Commit(batchId, commitBinding, zeroFrames, out _);
            allocations[5] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(CommitError.StaleBatch, commitStale);

            before = GC.GetAllocatedBytesForCurrentThread();
            RenderError? service = renderer.Service(out _);
            allocations[6] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Null(service);

            before = GC.GetAllocatedBytesForCurrentThread();
            ControlError? conflict = renderer.BindEndpoint(conflicting);
            allocations[7] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(ControlError.FromRender(RenderError.BindingConflict), conflict);

            before = GC.GetAllocatedBytesForCurrentThread();
            ControlError? invalidation = renderer.InvalidateEndpoint(nextEndpoint);
            allocations[8] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Null(invalidation);

            if (pass == 1)
                Assert.Equal(new long[9], allocations);
            renderer.Dispose();
            Assert.True(parts.Recover().Complete);

            parts = new PoolStorage(validated).Split();
            ledger = parts.Ledger;
            producer = parts.Producer;
            receiver = parts.Receiver;
            SegmentHandle handle = Produce(ledger, producer, Descriptor(18, 1, 48_000, 20), Samples(180, 0, 181, 1));
            Assert.Null(ledger.Cancel(handle));
            renderer = Attach(validated, receiver, 2, 1, 1, VolumeMode.Fixed);
            renderer.Bind(1);
            PlaybackEpoch nextPlayback = new PlaybackEpoch(2);
            allocations = new long[2];

            before = GC.GetAllocatedBytesForCurrentThread();
            invalidation = renderer.InvalidatePlayback(nextPlayback);
            allocations[0] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Null(invalidation);

            before = GC.GetAllocatedBytesForCurrentThread();
            service = renderer.Service(out _);
            allocations[1] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Null(service);

            if (pass == 1)
                Assert.Equal(new long[2], allocations);
            renderer.Dispose();
            Assert.True(parts.Recover().Complete);
        }
    }

    /// <summary>
    /// The silence before the content of the next playback epoch is no gap, even when the last one ended starved
    /// </summary>
    [Fact]
    public void ThePlaybackEpochAfterAStarvedOneBeginsWithoutAGap()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        Rig renderer = Attach(validated, parts.Receiver, 1, 1, 1, VolumeMode.Fixed, out RenderStorage storage);

        renderer.Bind(1);
        Produce(parts.Ledger, parts.Producer, Descriptor(1, 1, 48_000, 20), Samples(7, 70), false);
        Play(PrepareMode.Content);
        Assert.Null(renderer.Prepare(Request(1, 48_000, PrepareMode.Content, 1), out PrepareResult starved));
        Assert.Equal(PrepareOutcome.AwaitingInput, starved.Outcome);
        Play(PrepareMode.Silence);

        Assert.Null(renderer.InvalidatePlayback(new PlaybackEpoch(2)));
        Assert.Null(parts.Producer.Finish(ProductionOutcome.Complete));
        Produce(parts.Ledger, parts.Producer, Descriptor(2, 2, 48_000, 20), Samples(8, 80));
        Assert.Null(renderer.SubmitExecution(new ExecutionCommand(new PlaybackEpoch(2), new CommandSeq(10), ExecutionAction.Resume)));
        Play(PrepareMode.Content);
        Assert.Equal(0UL, storage.Underruns.Count);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);

        void Play(PrepareMode mode)
        {
            Assert.Null(renderer.Service(out _));
            Assert.Null(renderer.Prepare(Request(1, 48_000, mode, 1), out PrepareResult result));
            Assert.Equal(PrepareOutcome.Batch, result.Outcome);
            Assert.Null(renderer.Commit(result.Batch.Pcm.Plan.Id, TestSupport.PcmBinding(), Pcm(1), out _));
        }
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A pool of four slots of 32 bytes and four segments
    /// </summary>
    private static ValidatedPoolLayout Layout()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(4), new StorageBytes(4 * 8), new SegmentCount(4), new RecordCount(4), new RecordCount(12),
            new FactCount(4), new FactCount(4));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        return validated;
    }

    /// <summary>
    /// PCM segment <paramref name="id"/> of <paramref name="playback"/> at <paramref name="rate"/> and <paramref name="bits"/> valid bits
    /// </summary>
    private static SegmentDescriptor Descriptor(ulong id, ulong playback, uint rate, byte bits)
    {
        Assert.Null(SampleRate.Create(rate, out SampleRate sampleRate));
        Assert.Null(ValidBits.Create(bits, out ValidBits validBits));
        return new SegmentDescriptor(
            new SegmentId(id), new PlaybackEpoch(playback), new CanonicalPcmFormat(sampleRate, validBits));
    }

    /// <summary>
    /// Admits <paramref name="descriptor"/> and produces <paramref name="frames"/> as one block, which ends the segment
    /// when <paramref name="finish"/>
    /// </summary>
    private static SegmentHandle Produce(
        AdmissionLedger ledger, PoolProducer producer, SegmentDescriptor descriptor, CanonicalPcmFrame[] frames,
        bool finish = true)
    {
        Assert.Null(ledger.TryAdmit(descriptor, out AdmissionTicket? ticket));
        SegmentHandle handle = ticket.Handle;
        Assert.Null(producer.Begin(ticket));
        Assert.Null(producer.Acquire(out AudioWriteLease lease));
        Assert.False(lease.IsDsd, "PCM descriptor acquired DSD lease");
        PcmProducerLease pcm = lease.Pcm;
        Assert.True(pcm.TryWriteFrames(new PcmFrames(0), frames));
        Assert.Null(pcm.Publish(new PcmFrames((ulong)frames.Length)));
        pcm.Dispose();
        if (finish)
            Assert.Null(producer.Finish(ProductionOutcome.Complete));
        return handle;
    }

    /// <summary>
    /// A PCM prepare request of <paramref name="frames"/> frames
    /// </summary>
    private static PrepareRequest Request(ulong endpoint, uint rate, PrepareMode mode, ulong frames) =>
        new PrepareRequest(TestSupport.PcmBinding(endpoint, rate), mode, OutputFrames.Pcm(new PcmFrames(frames)));

    /// <summary>
    /// <paramref name="frames"/> PCM output frames
    /// </summary>
    private static OutputFrames Pcm(ulong frames) => OutputFrames.Pcm(new PcmFrames(frames));

    /// <summary>
    /// Frames from <paramref name="channels"/>, left and right samples in turn
    /// </summary>
    private static CanonicalPcmFrame[] Samples(params int[] channels)
    {
        CanonicalPcmFrame[] samples = new CanonicalPcmFrame[channels.Length / 2];
        for (int index = 0; index < samples.Length; index++)
            samples[index] = new CanonicalPcmFrame(channels[2 * index], channels[2 * index + 1]);
        return samples;
    }

    /// <summary>
    /// A held renderer over <paramref name="receiver"/> with the given staging size and volume mode, wrapped in a
    /// rig
    /// </summary>
    private static Rig Attach(
        ValidatedPoolLayout validated, PoolReceiver receiver, ulong stagingFrames, ulong playback, ulong endpoint,
        VolumeMode mode) =>
        Attach(validated, receiver, stagingFrames, playback, endpoint, mode, out _);

    /// <summary>
    /// As the other <c>Attach</c>, with the storage of the renderer
    /// </summary>
    private static Rig Attach(
        ValidatedPoolLayout validated, PoolReceiver receiver, ulong stagingFrames, ulong playback, ulong endpoint,
        VolumeMode mode, out RenderStorage storage)
    {
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(stagingFrames), new RecordCount(8), new DsdBits(32)),
            out storage));
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(playback), new EndpointEpoch(endpoint), mode, out Renderer? renderer));
        return Rig.Create(renderer);
    }

    /// <summary>
    /// Polls the ledger and counts the boundaries reported reached
    /// </summary>
    private static int CountReached(AdmissionLedger ledger)
    {
        int reached = 0;
        for (int index = 0; index < 16; index++)
        {
            if (ledger.PollOne().Event is { } ledgerEvent && ledgerEvent.Kind == LedgerEventKind.Boundary
                && ledgerEvent.Boundary == BoundaryOutcome.Reached)
                reached++;
        }
        return reached;
    }

    #endregion

    #region Nested types

    /// <summary>
    /// One row of the gain table
    /// </summary>
    /// <param name="UserLeft">User volume of the left channel</param>
    /// <param name="UserRight">User volume of the right channel</param>
    /// <param name="Input">The frame produced</param>
    /// <param name="ExpectedGain">The gain of the batch</param>
    /// <param name="ExpectedSample">The frame staged</param>
    private readonly record struct GainCase(
        FixedGain UserLeft, FixedGain UserRight, CanonicalPcmFrame Input,
        PcmGainSnapshot ExpectedGain, CanonicalPcmFrame ExpectedSample);

    /// <summary>
    /// The gain and the frame staged in one volume mode
    /// </summary>
    /// <param name="Mode">The volume mode</param>
    /// <param name="ExpectedGain">The gain of the batch</param>
    /// <param name="ExpectedSample">The frame staged</param>
    private readonly record struct VolumeCase(VolumeMode Mode, PcmGainSnapshot ExpectedGain, CanonicalPcmFrame ExpectedSample);

    /// <summary>
    /// A batch seen by a prepare: its identity, its first frames and where it starts
    /// </summary>
    /// <param name="Id">The batch</param>
    /// <param name="FirstFrames">Its first frames</param>
    /// <param name="ContentBase">Content position at its start</param>
    /// <param name="TransportBase">Output frames accepted before it</param>
    private readonly record struct StagedBatch(BatchId Id, CanonicalPcmFrame[] FirstFrames, ContentPosition ContentBase, OutputFrames TransportBase);

    #endregion
}
