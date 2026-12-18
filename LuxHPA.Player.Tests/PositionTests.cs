// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Position history: content, silence, skips and boundaries mapped to time, playback
/// invalidation and bounded wraparound
/// </summary>
public sealed class PositionTests
{
    #region Public methods

    /// <summary>
    /// Commits, silence, a skip and segment boundaries land in the position history with the boundary time, and
    /// commits, service turns and clock observations allocate nothing
    /// </summary>
    [Fact]
    public void CommittedHistoryMapsContentSilenceSkipAndBoundaryTimeWithoutAllocation()
    {
        ValidatedPoolLayout validated = Layout(5, 4, 5, 16);
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        SegmentHandle handleA = Produce(
            ledger, producer, TestSupport.PcmDescriptor(1), [new CanonicalPcmFrame(10, 11), new CanonicalPcmFrame(20, 21), new CanonicalPcmFrame(30, 31), new CanonicalPcmFrame(40, 41)]);
        SegmentHandle handleB = Produce(
            ledger, producer, TestSupport.PcmDescriptor(2), [new CanonicalPcmFrame(50, 51), new CanonicalPcmFrame(60, 61), new CanonicalPcmFrame(70, 71), new CanonicalPcmFrame(80, 81)]);
        RenderStorage storage = Storage(validated, 4, 8);
        Rig renderer = Attach(storage, receiver);
        Assert.Null(renderer.BindEndpoint(PcmBinding(1)));

        Assert.Null(renderer.PrepareAt(
            PcmRequest(PrepareMode.Content, 4), new MonotonicTime(10_000_000), out PrepareResult first));
        Assert.True(
            first.Outcome == PrepareOutcome.Batch && !first.Batch.IsDsd, $"expected timed A batch, got {first.Outcome}");
        Assert.Equal(handleA.Pcm, first.Batch.Pcm.Plan.Content);
        BatchId firstId = first.Batch.Pcm.Plan.Id;
        Assert.Equal(
            new MonotonicTime(10_000_000),
            renderer.PositionSnapshot().Committed.Boundary!.Value.ObservedAt);

        OutputBinding binding = PcmBinding(1);
        long before = GC.GetAllocatedBytesForCurrentThread();
        CommitError? commitTwo = renderer.Commit(firstId, binding, OutputFrames.Pcm(new PcmFrames(2)), out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(commitTwo);
        Assert.Equal(0, allocated);
        AudioPositionSnapshot beforeZero = renderer.PositionSnapshot();
        before = GC.GetAllocatedBytesForCurrentThread();
        CommitError? commitZero = renderer.Commit(firstId, binding, OutputFrames.Pcm(new PcmFrames(0)), out _);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(commitZero);
        Assert.Equal(0, allocated);
        Assert.Equal(beforeZero, renderer.PositionSnapshot());

        before = GC.GetAllocatedBytesForCurrentThread();
        CommitError? commitRest = renderer.Commit(firstId, binding, OutputFrames.Pcm(new PcmFrames(2)), out _);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(commitRest);
        Assert.Equal(0, allocated);
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(4)), renderer.PositionSnapshot().Coverage!.Value.Upper);
        RenderError?[] serviceErrors = new RenderError?[16];
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < serviceErrors.Length; index++)
            serviceErrors[index] = renderer.Service(out _);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.All(serviceErrors, error => Assert.Null(error));
        Assert.Equal(0, allocated);

        Assert.Null(renderer.Prepare(PcmRequest(PrepareMode.Content, 2), out PrepareResult second));
        Assert.True(
            second.Outcome == PrepareOutcome.Batch && !second.Batch.IsDsd,
            $"expected plain B batch, got {second.Outcome}");
        Assert.Equal(handleB.Pcm, second.Batch.Pcm.Plan.Content);
        BatchId secondId = second.Batch.Pcm.Plan.Id;
        Assert.Equal(
            new MonotonicTime(10_000_000),
            renderer.PositionSnapshot().Committed.Boundary!.Value.ObservedAt);
        Assert.Null(renderer.PrepareAt(
            PcmRequest(PrepareMode.Content, 2), new MonotonicTime(20_000_000), out PrepareResult retry));
        Assert.True(
            retry.Outcome == PrepareOutcome.Batch && !retry.Batch.IsDsd,
            $"expected immutable B retry, got {retry.Outcome}");
        Assert.Equal(secondId, retry.Batch.Pcm.Plan.Id);
        Assert.Equal(
            new MonotonicTime(10_000_000),
            renderer.PositionSnapshot().Committed.Boundary!.Value.ObservedAt);
        Assert.Null(renderer.Commit(secondId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.Equal(handleB.Pcm, CommitContent(renderer, new PcmFrames(1), new PcmFrames(1)));

        Assert.True(FrameControl.TryCreate(PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out FrameControl skip));
        Assert.Null(renderer.SubmitExecution(
            new ExecutionCommand(new PlaybackEpoch(1), new CommandSeq(1), ExecutionAction.Skip(skip))));
        for (int index = 0; index < 32; index++)
        {
            Assert.Null(renderer.Prepare(PcmRequest(PrepareMode.Content, 4), out _));
            if (renderer.ExecutionSnapshot().LastSkip is not null)
                break;
            Assert.Null(renderer.Service(out _));
        }
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(6)), renderer.Snapshot().Position.AcceptedTransport);
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(3)), renderer.Snapshot().Position.Content);
        Assert.Equal(handleB.Pcm, CommitContent(renderer, new PcmFrames(1), new PcmFrames(1)));
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(4)), renderer.Snapshot().Position.Content);
        Assert.Null(renderer.Prepare(PcmRequest(PrepareMode.Silence, 1), out PrepareResult silence));
        Assert.True(
            silence.Outcome == PrepareOutcome.Batch && !silence.Batch.IsDsd,
            $"expected post-skip silence batch, got {silence.Outcome}");
        Assert.Null(silence.Batch.Pcm.Plan.Content);
        BatchId silenceId = silence.Batch.Pcm.Plan.Id;
        Assert.Null(renderer.Commit(silenceId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        ClockObservation clock = Observation(1, 30, Presentation.Measured(OutputFrames.Pcm(new PcmFrames(8))), false);
        before = GC.GetAllocatedBytesForCurrentThread();
        ClockObservationError? observed = renderer.ObserveClock(clock);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(observed);
        Assert.Equal(0, allocated);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A playback invalidation keeps the transport count and clears the content position, the boundary, the history
    /// and the clock
    /// </summary>
    [Fact]
    public void PlaybackInvalidationKeepsTransportAndClearsContentHistoryAndClock()
    {
        ValidatedPoolLayout validated = Layout(4, 2, 3, 12);
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, TestSupport.PcmDescriptor(50), [new CanonicalPcmFrame(1, 1), new CanonicalPcmFrame(2, 2)]);
        RenderStorage storage = Storage(validated, 2, 8);
        Rig renderer = Attach(storage, receiver);
        Assert.Null(renderer.BindEndpoint(PcmBinding(1)));
        Assert.Null(renderer.Prepare(PcmRequest(PrepareMode.Content, 2), out PrepareResult result));
        Assert.True(
            result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd,
            $"expected playback flush batch, got {result.Outcome}");
        BatchId batchId = result.Batch.Pcm.Plan.Id;
        Assert.Null(renderer.Commit(batchId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(2)), out _));
        Assert.Null(renderer.ObserveClock(Observation(1, 1, Presentation.Measured(OutputFrames.Pcm(new PcmFrames(2))), false)));
        Assert.Null(renderer.InvalidatePlayback(new PlaybackEpoch(2)));
        AudioPositionSnapshot flushed = renderer.PositionSnapshot();
        Assert.Equal(new PlaybackEpoch(2), flushed.Committed.Playback);
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(2)), flushed.Committed.AcceptedTransport);
        Assert.Equal(ContentPosition.Unannounced, flushed.Committed.Content);
        Assert.Null(flushed.Committed.Boundary);
        Assert.Null(flushed.Coverage);
        Assert.Null(flushed.Clock);
        Assert.Equal(PositionLookup.Unknown(PositionUnknown.ClockUnavailable), flushed.Presented);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// The bounded history wraps and retires presented intervals, and refused or duplicate clock observations leave
    /// the position untouched
    /// </summary>
    [Fact]
    public void BoundedHistoryWrapsRetiresAndRejectsClockMutationsWithoutNumericReset()
    {
        ValidatedPoolLayout validated = Layout(5, 2, 4, 16);
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        SegmentHandle handleA = Produce(ledger, producer, TestSupport.PcmDescriptor(60), [new CanonicalPcmFrame(1, 1), new CanonicalPcmFrame(2, 2)]);
        SegmentHandle handleB = Produce(ledger, producer, TestSupport.PcmDescriptor(61), [new CanonicalPcmFrame(3, 3), new CanonicalPcmFrame(4, 4)]);
        SegmentHandle handleC = Produce(ledger, producer, TestSupport.PcmDescriptor(62), [new CanonicalPcmFrame(5, 5), new CanonicalPcmFrame(6, 6)]);
        RenderStorage storage = Storage(validated, 2, 2);
        Rig renderer = Attach(storage, receiver);
        Assert.Null(renderer.BindEndpoint(PcmBinding(1)));

        Assert.Equal(handleA.Pcm, CommitContent(renderer, new PcmFrames(2), new PcmFrames(1)));
        Assert.Equal(handleA.Pcm, CommitContent(renderer, new PcmFrames(1), new PcmFrames(1)));
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(0)), renderer.PositionSnapshot().Coverage!.Value.Lower);

        Assert.Equal(handleB.Pcm, CommitContent(renderer, new PcmFrames(2), new PcmFrames(2)));
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(0)), renderer.PositionSnapshot().Coverage!.Value.Lower);
        Assert.Equal(handleC.Pcm, CommitContent(renderer, new PcmFrames(2), new PcmFrames(2)));
        HistoryCoverage wrapped = renderer.PositionSnapshot().Coverage!.Value;
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(2)), wrapped.Lower);
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(6)), wrapped.Upper);

        Assert.Null(renderer.ObserveClock(Observation(1, 1, Presentation.Measured(OutputFrames.Pcm(new PcmFrames(4))), false)));
        AudioPositionSnapshot beforeStrict = renderer.PositionSnapshot();
        for (int index = 0; index < 16; index++)
            Assert.Null(renderer.Service(out _));
        Assert.Equal(beforeStrict.Coverage, renderer.PositionSnapshot().Coverage);
        Assert.Null(renderer.ObserveClock(Observation(1, 2, Presentation.Measured(OutputFrames.Pcm(new PcmFrames(5))), false)));
        for (int index = 0; index < 32; index++)
            Assert.Null(renderer.Service(out _));
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(4)), renderer.PositionSnapshot().Coverage!.Value.Lower);

        ClockObservation unavailable = Observation(1, 3, Presentation.Unavailable, false);
        AudioPositionSnapshot beforeUnavailable = renderer.PositionSnapshot();
        Assert.Null(renderer.ObserveClock(unavailable));
        AudioPositionSnapshot unavailableView = renderer.PositionSnapshot();
        Assert.Equal(beforeUnavailable.Committed, unavailableView.Committed);
        Assert.Equal(beforeUnavailable.Coverage, unavailableView.Coverage);
        Assert.Equal(PositionLookup.Unknown(PositionUnknown.ClockUnavailable), unavailableView.Presented);
        AudioPositionSnapshot beforeBackwardsPresentation = renderer.PositionSnapshot();
        Assert.Equal(
            ClockObservationError.BackwardsPresentation,
            renderer.ObserveClock(Observation(1, 4, Presentation.Measured(OutputFrames.Pcm(new PcmFrames(4))), false)));
        Assert.Equal(beforeBackwardsPresentation, renderer.PositionSnapshot());

        SegmentHandle handleD = Produce(ledger, producer, TestSupport.PcmDescriptor(63), [new CanonicalPcmFrame(7, 7), new CanonicalPcmFrame(8, 8)]);
        Assert.Equal(handleD.Pcm, CommitContent(renderer, new PcmFrames(2), new PcmFrames(2)));
        AudioPositionSnapshot beforeDuplicate = renderer.PositionSnapshot();
        Assert.Null(renderer.ObserveClock(unavailable));
        AudioPositionSnapshot afterDuplicate = renderer.PositionSnapshot();
        Assert.Equal(beforeDuplicate.Committed, afterDuplicate.Committed);
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(8)), afterDuplicate.Coverage!.Value.Upper);
        Assert.Equal(
            beforeUnavailable.Committed.AcceptedTransport, afterDuplicate.Clock!.Value.Committed.AcceptedTransport);
        Assert.Equal(PositionLookup.Unknown(PositionUnknown.ClockUnavailable), afterDuplicate.Presented);

        ClockObservation discontinuity = Observation(1, 5, Presentation.Measured(OutputFrames.Pcm(new PcmFrames(0))), true);
        Assert.Null(renderer.ObserveClock(discontinuity));
        AudioPositionSnapshot reset = renderer.PositionSnapshot();
        Assert.Equal(afterDuplicate.Committed, reset.Committed);
        Assert.Null(reset.Coverage);
        Assert.Equal(PositionLookup.Unknown(PositionUnknown.OutsideCoverage), reset.Presented);
        Assert.Null(renderer.Prepare(PcmRequest(PrepareMode.Silence, 1), out PrepareResult silence));
        Assert.True(
            silence.Outcome == PrepareOutcome.Batch && !silence.Batch.IsDsd,
            $"expected reopened silence batch, got {silence.Outcome}");
        Assert.Null(silence.Batch.Pcm.Plan.Content);
        BatchId silenceId = silence.Batch.Pcm.Plan.Id;
        Assert.Null(renderer.Commit(silenceId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        AudioPositionSnapshot beforeDuplicateDiscontinuity = renderer.PositionSnapshot();
        Assert.NotNull(beforeDuplicateDiscontinuity.Coverage);
        Assert.Null(renderer.ObserveClock(discontinuity));
        Assert.Equal(beforeDuplicateDiscontinuity, renderer.PositionSnapshot());
        AudioPositionSnapshot beforeConflict = renderer.PositionSnapshot();
        Assert.Equal(
            ClockObservationError.ConflictingObservation,
            renderer.ObserveClock(Observation(1, 5, Presentation.Unavailable, false)));
        Assert.Equal(beforeConflict, renderer.PositionSnapshot());
        AudioPositionSnapshot beforeRegression = renderer.PositionSnapshot();
        Assert.Equal(
            ClockObservationError.BackwardsTime,
            renderer.ObserveClock(Observation(1, 4, Presentation.Measured(OutputFrames.Pcm(new PcmFrames(0))), false)));
        Assert.Equal(beforeRegression, renderer.PositionSnapshot());
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A validated pool layout of PCM slots
    /// </summary>
    /// <param name="slots">Slots of the pool</param>
    /// <param name="slotFrames">PCM frames a slot holds</param>
    /// <param name="segments">Segments the pool tracks, and the records and facts sized after them</param>
    /// <param name="forwardRecords">Records of the forward queue to the renderer</param>
    /// <returns>The validated layout</returns>
    private static ValidatedPoolLayout Layout(
        ulong slots, ulong slotFrames, ulong segments, ulong forwardRecords)
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(slots), new StorageBytes(slotFrames * 8), new SegmentCount(segments),
            new RecordCount(segments), new RecordCount(forwardRecords), new FactCount(segments),
            new FactCount(segments));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        return validated;
    }

    /// <summary>
    /// Admits <paramref name="descriptor"/>, publishes <paramref name="frames"/> in one slot and completes the segment
    /// </summary>
    /// <param name="ledger">The admission ledger</param>
    /// <param name="producer">The pool producer</param>
    /// <param name="descriptor">The segment to produce</param>
    /// <param name="frames">The whole content of the segment</param>
    /// <returns>The handle of the segment</returns>
    private static SegmentHandle Produce(
        AdmissionLedger ledger, PoolProducer producer, SegmentDescriptor descriptor, ReadOnlySpan<CanonicalPcmFrame> frames)
    {
        Assert.Null(ledger.TryAdmit(descriptor, out AdmissionTicket? ticket));
        SegmentHandle handle = ticket.Handle;
        Assert.Null(producer.Begin(ticket));
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        Assert.True(lease.TryWriteFrames(new PcmFrames(0), frames));
        Assert.Null(lease.Publish(new PcmFrames((ulong)frames.Length)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        return handle;
    }

    /// <summary>
    /// The PCM binding at 48 kHz of <paramref name="endpoint"/>
    /// </summary>
    /// <param name="endpoint">The endpoint epoch</param>
    /// <returns>The binding</returns>
    private static OutputBinding PcmBinding(ulong endpoint)
    {
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        return OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(endpoint), rate));
    }

    /// <summary>
    /// A prepare of <paramref name="frames"/> PCM frames on the binding of endpoint 1
    /// </summary>
    /// <param name="mode">Content or silence only</param>
    /// <param name="frames">Most frames the batch may hold</param>
    /// <returns>The request</returns>
    private static PrepareRequest PcmRequest(PrepareMode mode, ulong frames) =>
        new PrepareRequest(PcmBinding(1), mode, OutputFrames.Pcm(new PcmFrames(frames)));

    /// <summary>
    /// A clock reading of the PCM binding of <paramref name="endpoint"/>
    /// </summary>
    /// <param name="endpoint">The endpoint epoch</param>
    /// <param name="atMillis">Time of the reading, in milliseconds</param>
    /// <param name="presentation">Frames presented so far</param>
    /// <param name="discontinuity">The output restarted its count</param>
    /// <returns>The observation</returns>
    private static ClockObservation Observation(ulong endpoint, long atMillis, Presentation presentation, bool discontinuity) =>
        new ClockObservation(PcmBinding(endpoint), new MonotonicTime((ulong)atMillis * 1_000_000), presentation, discontinuity);

    /// <summary>
    /// Render storage over <paramref name="layout"/>
    /// </summary>
    /// <param name="layout">The pool layout</param>
    /// <param name="stagingFrames">PCM frames of the staging buffer</param>
    /// <param name="historyIntervals">Intervals the position history retains</param>
    /// <returns>The storage</returns>
    private static RenderStorage Storage(ValidatedPoolLayout layout, ulong stagingFrames, ulong historyIntervals)
    {
        Assert.Null(RenderStorage.Create(
            layout, new RenderLimits(new PcmFrames(stagingFrames), new RecordCount(historyIntervals), new DsdBits(128)),
            out RenderStorage? storage));
        return storage;
    }

    /// <summary>
    /// A held renderer at playback and endpoint epoch 1 with unity gain, wrapped in a rig
    /// </summary>
    /// <param name="storage">The render storage</param>
    /// <param name="receiver">The pool receiver</param>
    /// <returns>The rig</returns>
    private static Rig Attach(RenderStorage storage, PoolReceiver receiver)
    {
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? renderer));
        return Rig.Create(renderer);
    }

    /// <summary>
    /// Prepares content until a batch comes, commits <paramref name="commitFrames"/> of it and returns its segment
    /// </summary>
    /// <param name="renderer">The rig</param>
    /// <param name="requestFrames">Most frames the batch may hold</param>
    /// <param name="commitFrames">Frames to commit</param>
    /// <returns>The segment of the batch; null for silence</returns>
    private static SegmentDescriptor? CommitContent(Rig renderer, PcmFrames requestFrames, PcmFrames commitFrames)
    {
        for (int index = 0; index < 128; index++)
        {
            Assert.Null(renderer.Prepare(
                new PrepareRequest(PcmBinding(1), PrepareMode.Content, OutputFrames.Pcm(requestFrames)), out PrepareResult result));
            if (result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd)
            {
                BatchId id = result.Batch.Pcm.Plan.Id;
                SegmentDescriptor? kind = result.Batch.Pcm.Plan.Content;
                Assert.Null(renderer.Commit(id, PcmBinding(1), OutputFrames.Pcm(commitFrames), out _));
                return kind;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"expected content batch, got {result.Outcome}");
            Assert.Null(renderer.Service(out _));
        }
        throw new InvalidOperationException("bounded content preparation did not progress");
    }

    #endregion
}
