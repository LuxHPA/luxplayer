// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The front projection of buffered audio: compatible prefixes, unknown epochs and DSD
/// padding
/// </summary>
public sealed class FrontAvailabilityTests
{
    #region Public methods

    /// <summary>
    /// The projection stops at a segment of another rate, stays valid while held, turns unknown on a cancellation or
    /// an epoch change, and restarts with a re-admitted row
    /// </summary>
    [Fact]
    public void FrontProjectionKeepsCompatiblePrefixAndUnknownEpochs()
    {
        Assert.Null(new PoolLayout(
            new SlotCount(4), new StorageBytes(64), new SegmentCount(3), new RecordCount(3), new RecordCount(9),
            new FactCount(3), new FactCount(3)).Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        SegmentDescriptor[] descriptors = [PcmDescriptor(1, 48_000), PcmDescriptor(2, 48_000), PcmDescriptor(3, 96_000)];
        ulong[] lengths = [2, 3, 1];
        List<SegmentHandle> handles = new List<SegmentHandle>();
        Span<CanonicalPcmFrame> frames = stackalloc CanonicalPcmFrame[8];
        frames.Fill(new CanonicalPcmFrame(10, 10));
        for (int index = 0; index < descriptors.Length; index++)
        {
            ulong length = lengths[index];
            Assert.Null(ledger.TryAdmit(descriptors[index], out AdmissionTicket? ticket));
            handles.Add(ticket.Handle);
            Assert.Null(producer.Begin(ticket));
            Assert.Null(producer.Acquire(out AudioWriteLease acquired));
            Assert.False(acquired.IsDsd, "expected PCM lease");
            PcmProducerLease lease = acquired.Pcm;
            Assert.True(lease.TryWriteFrames(new PcmFrames(0), frames.Slice(0, (int)length)));
            Assert.Null(lease.Publish(new PcmFrames(length)));
            Assert.Null(producer.Finish(ProductionOutcome.Complete));
        }

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(128)),
            out RenderStorage? renderStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Software,
            out Renderer? renderer));
        Assert.Null(ControlStorage.Create(
            new ControlLimits(new RecordCount(1), new RecordCount(1)), out ControlStorage? controlStorage));
        ControlParts controlParts = controlStorage.Split();
        Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        LedgerTally tally = new LedgerTally();

        for (int index = 0; index < 48; index++)
        {
            Assert.Null(parked.Service(out _));
            LedgerPoll poll = ledger.PollOne();
            if (poll.Event is { } ledgerEvent)
                tally.Count(ledgerEvent);
        }
        ValidFrontAvailability? unbound = parked.FrontAvailability().AsValid;
        Assert.True(unbound.HasValue, "expected valid unbound front");
        Assert.Equal(FrontCoverage.StoppedAtIncompatible, unbound.Value.Coverage);
        Assert.Equal(FrontContent.Pcm(new PcmFrames(5)), unbound.Value.Content);
        Assert.Null(unbound.Value.Projected);

        Assert.Null(SampleRate.Create(48_000, out SampleRate bindingRate));
        Assert.Null(parked.Bind(owner, OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(1), bindingRate))));
        while (owner.PollObservation() is not null)
        {
        }
        for (int index = 0; index < 16; index++)
        {
            Assert.Null(parked.Service(out _));
            LedgerPoll poll = ledger.PollOne();
            if (poll.Event is { } ledgerEvent)
                tally.Count(ledgerEvent);
        }
        while (owner.PollObservation() is not null)
        {
        }
        ValidFrontAvailability? projected = parked.FrontAvailability().AsValid;
        Assert.True(projected.HasValue, "expected compatible projected front");
        Assert.Equal(FrontCoverage.StoppedAtIncompatible, projected.Value.Coverage);
        Assert.Equal(FrontContent.Pcm(new PcmFrames(5)), projected.Value.Content);
        Assert.Equal(
            new FrontProjection(OutputFrames.Pcm(new PcmFrames(5)), OutputFrames.Pcm(new PcmFrames(0))),
            projected.Value.Projected);

        RenderSnapshot beforeHeldService = parked.Snapshot();

        for (int index = 0; index < 96; index++)
        {
            Assert.Null(parked.Service(out _));
            LedgerPoll poll = ledger.PollOne();
            if (poll.Event is { } ledgerEvent)
                tally.Count(ledgerEvent);
            producer.ReclaimOne();
            if (tally.Begins == 3 && tally.Ends == 3 && tally.Productions == 3)
                break;
        }
        for (int index = 0; index < 32; index++)
        {
            LedgerPoll poll = ledger.PollOne();
            if (poll.Event is { } ledgerEvent)
            {
                tally.Events++;
                if (ledgerEvent.Kind == LedgerEventKind.Boundary && ledgerEvent.Boundary == BoundaryOutcome.Reached)
                    Assert.Fail("Held poll reached a playback boundary");
            }
        }
        Assert.True(
            tally.Events >= 9,
            $"event_count={tally.Events}, begin={tally.Begins}, end={tally.Ends}, production={tally.Productions}");
        Assert.Equal(0UL, tally.UnusedBoundaries);
        Assert.Equal(0UL, tally.Retired);
        Assert.Equal(3UL, tally.Begins);
        Assert.Equal(3UL, tally.Ends);
        Assert.Equal(3UL, tally.Productions);
        RenderSnapshot afterHeldService = parked.Snapshot();
        Assert.Equal(ContentPosition.Unannounced, afterHeldService.Position.Content);
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(0)), afterHeldService.Position.AcceptedTransport);
        Assert.Equal(beforeHeldService.Position, afterHeldService.Position);

        while (owner.PollObservation() is not null)
        {
        }
        Assert.Null(parked.Service(out _));
        Assert.True(owner.PollObservation().HasValue, "a service turn publishes into the empty queue");
        OutputObservation? firstCapture = parked.Observe();
        Assert.True(firstCapture.HasValue, "first capture must enter ring");
        OutputObservation? secondCapture = parked.Observe();
        Assert.True(secondCapture.HasValue, "full ring must retain a capture");
        OutputObservation? thirdCapture = parked.Observe();
        Assert.True(thirdCapture.HasValue, "full ring must coalesce latest");
        Assert.True(firstCapture.Value.Capture.Value < secondCapture.Value.Capture.Value);
        Assert.True(secondCapture.Value.Capture.Value < thirdCapture.Value.Capture.Value);
        OutputObservation? queued = owner.PollObservation();
        Assert.True(queued.HasValue, "first capture must dequeue");
        Assert.Equal(firstCapture.Value.Capture, queued.Value.Capture);
        OutputObservation? retryCapture = parked.Observe();
        Assert.True(retryCapture.HasValue, "retry must produce a capture");
        OutputObservation? latest = owner.PollObservation();
        Assert.True(latest.HasValue, "retry capture must become observable");
        Assert.Equal(retryCapture.Value.Capture, latest.Value.Capture);
        Assert.True(latest.Value.Capture.Value > thirdCapture.Value.Capture.Value);

        ControlContext contextBeforeCancel = owner.Context;
        OutputObservation? validCapture = parked.Observe();
        Assert.True(validCapture.HasValue, "valid capture must be queued");
        Assert.True(validCapture.Value.Availability.IsValid);
        OutputObservation? queuedValid = owner.PollObservation();
        Assert.True(queuedValid.HasValue);
        validCapture = parked.Observe();
        Assert.True(validCapture.HasValue, "second valid capture must be queued");
        Assert.True(validCapture.Value.Availability.IsValid);
        Assert.Null(ledger.Cancel(handles[0]));
        OutputObservation? invalidated = owner.PollObservation();
        Assert.True(invalidated.HasValue, "cancelled capture must remain observable");
        Assert.Equal(FrontAvailability.Unknown(FrontUnknown.Cancellation), invalidated.Value.Availability);
        Assert.Equal(contextBeforeCancel, owner.Context);

        Assert.Null(ledger.Cancel(handles[1]));
        Assert.Null(ledger.Cancel(handles[2]));
        bool[] released = new bool[3];
        for (int index = 0; index < 128; index++)
        {
            Assert.Null(parked.Service(out _));
            LedgerPoll poll = ledger.PollOne();
            if (poll.Event is { } ledgerEvent && ledgerEvent.Kind == LedgerEventKind.Boundary
                && ledgerEvent.Boundary == BoundaryOutcome.Reached)
                Assert.Fail("cancelled Held segment reached a playback boundary");
            if (poll.Released is { } handle)
            {
                for (int old = 0; old < handles.Count; old++)
                {
                    if (handle == handles[old])
                        released[old] = true;
                }
            }
            producer.ReclaimOne();
            if (Array.TrueForAll(released, value => value))
                break;
        }
        Assert.Equal(new[] { true, true, true }, released);

        Assert.Null(ledger.TryAdmit(PcmDescriptor(4, 48_000), out AdmissionTicket? newTicket));
        SegmentHandle newHandle = newTicket.Handle;
        Assert.NotEqual(handles[0], newHandle);
        Assert.Null(producer.Begin(newTicket));
        Assert.Null(producer.Acquire(out AudioWriteLease readmitted));
        Assert.False(readmitted.IsDsd, "expected re-admitted PCM lease");
        PcmProducerLease newLease = readmitted.Pcm;
        Assert.True(newLease.TryWriteFrames(new PcmFrames(0), [new CanonicalPcmFrame(44, 44)]));
        Assert.Null(newLease.Publish(new PcmFrames(1)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        bool freshFront = false;
        for (int index = 0; index < 96; index++)
        {
            Assert.Null(parked.Service(out _));
            LedgerPoll poll = ledger.PollOne();
            if (poll.Event is { } ledgerEvent && ledgerEvent.Kind == LedgerEventKind.Boundary
                && ledgerEvent.Boundary == BoundaryOutcome.Reached)
                Assert.Fail("re-admitted Held segment reached a playback boundary");
            producer.ReclaimOne();
            if (parked.FrontAvailability().AsValid is { } front
                && front.Front is { } segment && segment.Descriptor.Id == new SegmentId(4)
                && front.Content == FrontContent.Pcm(new PcmFrames(1)))
            {
                Assert.Equal(
                    new FrontProjection(OutputFrames.Pcm(new PcmFrames(1)), OutputFrames.Pcm(new PcmFrames(0))),
                    front.Projected);
                freshFront = true;
                break;
            }
        }
        Assert.True(freshFront, "re-admitted row never became the fresh front");

        while (owner.PollObservation() is not null)
        {
        }
        OutputObservation? oldCapture = parked.Observe();
        Assert.True(oldCapture.HasValue, "old valid capture must be queued");
        Assert.True(oldCapture.Value.Availability.IsValid);
        Assert.Equal(new PlaybackEpoch(1), oldCapture.Value.Context.Playback);
        InvalidationRequest finalInvalidation = new InvalidationRequest(
            new InvalidationSeq(1), new PlaybackEpoch(2), new EndpointEpoch(1), null);
        Assert.Null(owner.Invalidate(finalInvalidation, out InvalidationAdmission admission));
        Assert.Equal(InvalidationAdmission.Published, admission);
        Assert.Null(parked.Pump(out _));
        Assert.Null(parked.Pump(out _));
        Assert.Equal(FrontAvailability.Unknown(FrontUnknown.Rebuilding), parked.FrontAvailability());
        Assert.Null(parked.Pump(out _));
        Assert.Null(owner.PollAck(out InvalidationAck? ack));
        Assert.Equal(finalInvalidation, ack!.Value.Request);
        Assert.Equal(new PlaybackEpoch(2), owner.Context.Playback);
        OutputObservation? oldSnapshot = owner.PollObservation();
        Assert.True(oldSnapshot.HasValue, "queued old snapshot must remain observable");
        Assert.Equal(oldCapture.Value.Capture, oldSnapshot.Value.Capture);
        Assert.Equal(oldCapture.Value.Context, oldSnapshot.Value.Context);
        Assert.Equal(new PlaybackEpoch(1), oldSnapshot.Value.Context.Playback);
        Assert.Equal(new PlaybackEpoch(2), owner.Context.Playback);
        parked.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A DSD edge taken on a native 16-bit binding is replayed from its start after a rebind to native 8-bit, and a
    /// cancelled segment behind it is released only by recovery
    /// </summary>
    [Fact]
    public void DsdEdgeRebindRecovery()
    {
        Assert.Null(new PoolLayout(
            new SlotCount(3), new StorageBytes(32), new SegmentCount(3), new RecordCount(3), new RecordCount(9),
            new FactCount(3), new FactCount(3)).Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        BitstreamBinding native16 = Native(1, BitstreamMode.Native16, 1_000);
        BitstreamBinding native8 = Native(2, BitstreamMode.Native8, 2_000);
        ProduceDsd(ledger, producer, DsdDescriptor(101, native16.Bitrate), 0xa1, 0x11, ProductionOutcome.Complete);
        ProduceDsd(ledger, producer, DsdDescriptor(102, native16.Bitrate), 0xb2, 0x22, ProductionOutcome.Complete);
        SegmentHandle handleC = ProduceDsd(
            ledger, producer, DsdDescriptor(103, native16.Bitrate), 0xc3, 0x33, ProductionOutcome.Cancelled);
        Assert.Null(ledger.Cancel(handleC));

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(128)),
            out RenderStorage? renderStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? attached));
        Rig renderer = Rig.Create(attached);
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(native16)));
        bool cReleased = false;
        for (int index = 0; index < 192; index++)
        {
            Assert.Null(renderer.Service(out _));
            LedgerPoll poll = ledger.PollOne();
            if (poll.Event is { } ledgerEvent)
                Assert.False(ledgerEvent.Kind == LedgerEventKind.Boundary && ledgerEvent.Boundary == BoundaryOutcome.Reached);
            if (poll.Released == handleC)
                cReleased = true;
            producer.ReclaimOne();
            if (renderer.Snapshot().TimelineDsdBits == new DsdBits(39))
                break;
        }
        Assert.False(cReleased, "C was released before beyond-successor recovery");
        Assert.Equal(new DsdBits(39), renderer.Snapshot().TimelineDsdBits);
        bool edgeTransferred = false;
        for (int index = 0; index < 32; index++)
        {
            Assert.Null(renderer.Prepare(
                new PrepareRequest(OutputBinding.Bitstream(native16), PrepareMode.Content, native16.Frames(1)),
                out PrepareResult result));
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.Batch,
                $"expected native16 edge preparation, got {result.Outcome}");
            if (producer.ReclaimOne().Slot)
            {
                edgeTransferred = true;
                break;
            }
        }
        Assert.True(edgeTransferred);
        Assert.Equal(ContentPosition.Dsd(new DsdBits(0)), renderer.Snapshot().Position.Content);
        Assert.Equal(0UL, renderer.Snapshot().Position.AcceptedTransport.Count);

        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(native8)));
        BatchId? rebound = null;
        for (int index = 0; index < 32; index++)
        {
            Assert.Null(renderer.Prepare(
                new PrepareRequest(OutputBinding.Bitstream(native8), PrepareMode.Content, native8.Frames(1)),
                out PrepareResult result));
            if (result.Outcome == PrepareOutcome.Batch && result.Batch.IsDsd)
            {
                PreparedDsdBatch batch = result.Batch.Dsd;
                Assert.Equal(DsdDescriptor(101, native16.Bitrate), batch.Plan.Content);
                Assert.Equal(new DsdBits(8), batch.Plan.ValidBits);
                Assert.Equal(1, batch.SpanCount);
                Assert.Equal(new DsdBits(0), batch.First.BitOffset);
                Assert.Equal(new DsdBits(8), batch.First.ValidBits);
                rebound = batch.Plan.Id;
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"expected bounded rebound DSD batch, got {result.Outcome}");
            Assert.Null(renderer.Service(out _));
        }
        Assert.True(rebound.HasValue, "edge rebind did not reach a commit-ready batch");
        Assert.Equal(ContentPosition.Dsd(new DsdBits(0)), renderer.Snapshot().Position.Content);
        Assert.Equal(0UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Null(renderer.Commit(rebound.Value, OutputBinding.Bitstream(native8), native8.Frames(1), out _));
        Assert.Equal(ContentPosition.Dsd(new DsdBits(8)), renderer.Snapshot().Position.Content);
        Assert.Equal(native8.Frames(1), renderer.Snapshot().Position.AcceptedTransport);

        renderer.Dispose();
        Assert.Null(renderStorage.RecoverTimelineNonRt(receiver));
        for (int index = 0; index < 128; index++)
        {
            LedgerPoll poll = ledger.PollOne();
            if (poll.Released == handleC)
                cReleased = true;
            producer.ReclaimOne();
        }
        Assert.True(cReleased, "recovery did not call the receiver discard path for C");
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// The DSD projection sums whole frames per segment and counts the terminal padding apart, on native 16-bit and
    /// native 8-bit bindings and after edge commits
    /// </summary>
    [Fact]
    public void DsdFrontUsesSumOfFloorsAndTerminalPadding()
    {
        Assert.Null(new PoolLayout(
            new SlotCount(3), new StorageBytes(32), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
            new FactCount(2), new FactCount(2)).Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        BitstreamBinding binding16 = Native(1, BitstreamMode.Native16, 1_000);
        foreach (ulong id in new ulong[] { 20, 21 })
            ProduceDsd(ledger, producer, DsdDescriptor(id, binding16.Bitrate), (byte)id, 0x55, ProductionOutcome.Complete);

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(128)),
            out RenderStorage? renderStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? attached));
        Rig renderer = Rig.Create(attached);
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(binding16)));
        for (int index = 0; index < 48; index++)
        {
            Assert.Null(renderer.Service(out _));
            ledger.PollOne();
        }
        ValidFrontAvailability? native16Front = renderer.FrontAvailability().AsValid;
        Assert.True(native16Front.HasValue, "expected Native16 DSD front");
        Assert.Equal(FrontContent.Dsd(new DsdBits(26)), native16Front.Value.Content);
        Assert.Equal(
            new FrontProjection(
                OutputFrames.Native(new NativeDsdFrames(0)), OutputFrames.Native(new NativeDsdFrames(2))),
            native16Front.Value.Projected);
        Assert.Equal(0UL, native16Front.Value.Projected!.Value.ContentUnits.Count);
        Assert.Equal(FrontCoverage.ThroughAcquiredTail, native16Front.Value.Coverage);

        BitstreamBinding binding8 = Native(2, BitstreamMode.Native8, 2_000);
        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(binding8)));
        for (int index = 0; index < 16; index++)
        {
            Assert.Null(renderer.Service(out _));
            ledger.PollOne();
        }
        ValidFrontAvailability? native8Front = renderer.FrontAvailability().AsValid;
        Assert.True(native8Front.HasValue, "expected Native8 DSD front");
        Assert.Equal(FrontContent.Dsd(new DsdBits(26)), native8Front.Value.Content);
        Assert.Equal(
            new FrontProjection(
                OutputFrames.Native(new NativeDsdFrames(2)), OutputFrames.Native(new NativeDsdFrames(2))),
            native8Front.Value.Projected);
        Assert.Equal(FrontCoverage.ThroughAcquiredTail, native8Front.Value.Coverage);

        PrepareRequest request = new PrepareRequest(OutputBinding.Bitstream(binding8), PrepareMode.Content, binding8.Frames(1));
        int committed = 0;
        for (int index = 0; index < 64; index++)
        {
            Assert.Null(renderer.Prepare(request, out PrepareResult result));
            if (result.Outcome == PrepareOutcome.Batch && result.Batch.IsDsd)
            {
                DsdBatchPlan plan = result.Batch.Dsd.Plan;
                Assert.Equal(DsdDescriptor(20, binding16.Bitrate), plan.Content);
                Assert.Null(renderer.Commit(plan.Id, OutputBinding.Bitstream(binding8), binding8.Frames(1), out _));
                committed++;
                if (committed == 2)
                    break;
                continue;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"expected bounded DSD edge progress, got {result.Outcome}");
            Assert.Null(renderer.Service(out _));
            ledger.PollOne();
        }
        Assert.Equal(2, committed);
        ValidFrontAvailability? edgeFront = renderer.FrontAvailability().AsValid;
        Assert.True(edgeFront.HasValue, "expected DSD front after edge commits");
        Assert.Equal(FrontContent.Dsd(new DsdBits(13)), edgeFront.Value.Content);
        Assert.Equal(
            new FrontProjection(
                OutputFrames.Native(new NativeDsdFrames(1)), OutputFrames.Native(new NativeDsdFrames(1))),
            edgeFront.Value.Projected);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A PCM segment of playback epoch 1 with 20 valid bits
    /// </summary>
    /// <param name="id">Segment identity</param>
    /// <param name="rate">Sample rate</param>
    /// <returns>The descriptor</returns>
    private static SegmentDescriptor PcmDescriptor(ulong id, uint rate)
    {
        Assert.Null(SampleRate.Create(rate, out SampleRate sampleRate));
        Assert.Null(ValidBits.Create(20, out ValidBits bits));
        return new SegmentDescriptor(
            new SegmentId(id), new PlaybackEpoch(1), new CanonicalPcmFormat(sampleRate, bits));
    }

    /// <summary>
    /// A DSD segment of playback epoch 1
    /// </summary>
    /// <param name="id">Segment identity</param>
    /// <param name="bitrate">DSD bit rate per channel</param>
    /// <returns>The descriptor</returns>
    private static DsdSegmentDescriptor DsdDescriptor(ulong id, DsdBitRate bitrate) =>
        new DsdSegmentDescriptor(new SegmentId(id), new PlaybackEpoch(1), new CanonicalDsdFormat(bitrate));

    /// <summary>
    /// A native DSD binding at 16 kbit/s per channel
    /// </summary>
    /// <param name="endpoint">The endpoint epoch</param>
    /// <param name="mode">Bitstream mode of the output frames</param>
    /// <param name="clientRate">Output frames per second</param>
    /// <returns>The binding</returns>
    private static BitstreamBinding Native(ulong endpoint, BitstreamMode mode, uint clientRate)
    {
        Assert.Null(DsdBitRate.Create(16_000, out DsdBitRate bitrate));
        Assert.True(BitstreamBinding.TryCreate(new EndpointEpoch(endpoint), mode, bitrate, clientRate, out BitstreamBinding binding));
        return binding;
    }

    /// <summary>
    /// Admits <paramref name="descriptor"/>, publishes 13 bits per channel from one byte pair and ends the production
    /// with <paramref name="outcome"/>
    /// </summary>
    /// <param name="ledger">The admission ledger</param>
    /// <param name="producer">The pool producer</param>
    /// <param name="descriptor">The segment to produce</param>
    /// <param name="left">The left byte of the pair</param>
    /// <param name="right">The right byte of the pair</param>
    /// <param name="outcome">How the production ends</param>
    /// <returns>The handle of the segment</returns>
    private static SegmentHandle ProduceDsd(
        AdmissionLedger ledger, PoolProducer producer, DsdSegmentDescriptor descriptor, byte left, byte right,
        ProductionOutcome outcome)
    {
        Assert.Null(ledger.TryAdmitDsd(descriptor, out AdmissionTicket? ticket));
        SegmentHandle handle = ticket.Handle;
        Assert.Null(producer.Begin(ticket));
        Assert.Null(producer.Acquire(out AudioWriteLease acquired));
        Assert.True(acquired.IsDsd, "expected DSD lease");
        DsdProducerLease lease = acquired.Dsd;
        lease.Pairs[0] = left;
        lease.Pairs[1] = right;
        Assert.Null(lease.Publish(new DsdBits(13)));
        Assert.Null(producer.Finish(outcome));
        return handle;
    }

    #endregion

    #region Nested types

    /// <summary>
    /// Counts the ledger events of a held renderer by kind; a reached boundary fails the test
    /// </summary>
    private sealed class LedgerTally
    {
        #region Public methods

        /// <summary>
        /// Counts <paramref name="ledgerEvent"/>
        /// </summary>
        /// <param name="ledgerEvent">The event polled from the ledger</param>
        public void Count(LedgerEvent ledgerEvent)
        {
            this.Events++;
            switch (ledgerEvent.Kind)
            {
                case LedgerEventKind.BeginAcquired:
                    this.Begins++;
                    break;
                case LedgerEventKind.EndAcquired:
                    this.Ends++;
                    break;
                case LedgerEventKind.Boundary:
                    if (ledgerEvent.Boundary == BoundaryOutcome.Reached)
                        Assert.Fail("Held service reached a playback boundary");
                    this.UnusedBoundaries++;
                    break;
                case LedgerEventKind.Retired:
                    this.Retired++;
                    break;
                case LedgerEventKind.Production:
                    this.Productions++;
                    break;
            }
        }

        #endregion

        #region Properties

        /// <summary>
        /// Events polled
        /// </summary>
        public ulong Events { get; set; }

        /// <summary>
        /// Begins acquired
        /// </summary>
        public ulong Begins { get; private set; }

        /// <summary>
        /// Ends acquired
        /// </summary>
        public ulong Ends { get; private set; }

        /// <summary>
        /// Boundaries resolved as unused
        /// </summary>
        public ulong UnusedBoundaries { get; private set; }

        /// <summary>
        /// Segments retired
        /// </summary>
        public ulong Retired { get; private set; }

        /// <summary>
        /// Production ends
        /// </summary>
        public ulong Productions { get; private set; }

        #endregion
    }

    #endregion
}
