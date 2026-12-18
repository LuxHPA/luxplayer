// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// DSD rendering: edges, terminal padding and recovery, DoP phase across controls and
/// history, and DSD delay through retries and back to PCM
/// </summary>
public sealed class BitstreamRenderTests
{
    #region Public methods

    /// <summary>
    /// The DSD edge bridges a tail into the next block, pads the terminal frame and recovers, without mixing units
    /// </summary>
    [Fact]
    public void DsdEdgeBridgesTerminalPaddingAndRecoveryWithoutUnitMutation()
    {
        ValidatedPoolLayout validated = EdgeLayout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        BitstreamBinding native8 = NewBitstreamBinding(1, BitstreamMode.Native8, 1_000);
        BitstreamBinding native32 = NewBitstreamBinding(2, BitstreamMode.Native32, 250);
        DsdSegmentDescriptor descriptor = DsdDescriptor(1, native8.Bitrate);
        Assert.Null(ledger.TryAdmitDsd(descriptor, out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));

        byte[] first = new byte[32];
        for (int index = 0; index < 16; index++)
        {
            first[index * 2] = (byte)(0x10 + index);
            first[index * 2 + 1] = (byte)(0x80 + index);
        }
        PublishDsd(producer, first, 128);

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(4), new DsdBits(128)),
            out RenderStorage? renderStorage));
        Rig renderer = Attach(renderStorage, receiver, 1, 1);
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(native8)));

        RenderSnapshot beforeWrongPrepare = renderer.Snapshot();
        Assert.Equal(
            RenderError.Unit,
            renderer.Prepare(
                new PrepareRequest(
                    OutputBinding.Bitstream(native8), PrepareMode.Content, OutputFrames.Dop(new CarrierFrames(1))),
                out _));
        RenderSnapshot afterWrongPrepare = renderer.Snapshot();
        Assert.Equal(beforeWrongPrepare.Position, afterWrongPrepare.Position);
        Assert.Equal(beforeWrongPrepare.TimelineFrames, afterWrongPrepare.TimelineFrames);
        Assert.Equal(beforeWrongPrepare.StagedRemaining, afterWrongPrepare.StagedRemaining);
        Assert.Equal(beforeWrongPrepare.TimelineDsdBits, afterWrongPrepare.TimelineDsdBits);
        Assert.Equal(beforeWrongPrepare.Bound, afterWrongPrepare.Bound);

        PreparedDsdBatch batch = PrepareDsd(renderer, native8, 13);
        Assert.Equal(descriptor, batch.Plan.Content);
        Assert.Equal(new DsdBits(104), batch.Plan.ValidBits);
        Assert.Equal(native8.Frames(0), batch.Accepted);
        Assert.Equal(1, batch.SpanCount);
        Assert.Equal(new DsdBits(0), batch.First.BitOffset);
        Assert.Equal(new DsdBits(104), batch.First.ValidBits);
        BatchId firstId = batch.Plan.Id;
        Assert.Equal(
            CommitError.Unit,
            renderer.Commit(
                firstId, OutputBinding.Bitstream(native8), OutputFrames.Dop(new CarrierFrames(1)), out _));
        Assert.Equal(0UL, renderer.Snapshot().Position.Content.Count);
        Assert.Null(renderer.Commit(firstId, OutputBinding.Bitstream(native8), native8.Frames(13), out CommitResult committed));
        Assert.Equal(native8.Frames(13), committed.Accepted);
        Assert.Equal(native8.Frames(0), committed.Remaining);
        Assert.Equal(104UL, renderer.Snapshot().Position.Content.Count);
        Assert.Equal(13UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Equal(new DsdBits(24), renderer.Snapshot().TimelineDsdBits);

        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(native32)));

        bool awaiting = false;
        for (int index = 0; index < 16; index++)
        {
            Assert.Null(renderer.Prepare(
                new PrepareRequest(OutputBinding.Bitstream(native32), PrepareMode.Content, native32.Frames(4)),
                out PrepareResult result));
            if (result.Outcome == PrepareOutcome.AwaitingInput)
            {
                awaiting = true;
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred,
                $"expected edge to await bridge payload, got {result.Outcome}");
        }
        Assert.True(awaiting);
        Assert.Equal(new DsdBits(24), renderer.Snapshot().TimelineDsdBits);
        ReclaimProgress reclaimed = producer.ReclaimOne();
        Assert.True(reclaimed.Slot && reclaimed.Descriptor);

        byte[] second = new byte[32];
        for (int index = 0; index < 16; index++)
        {
            second[index * 2] = (byte)(0xa0 + index);
            second[index * 2 + 1] = (byte)(0x40 + index);
        }
        PublishDsd(producer, second, 128);
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        PreparedDsdBatch bridge = PrepareDsd(renderer, native32, 4);
        Assert.Equal(new DsdBits(32), bridge.Plan.ValidBits);
        Assert.Equal(native32.Frames(0), bridge.Accepted);
        Assert.Equal(2, bridge.SpanCount);
        Assert.Equal(new DsdBits(0), bridge.First.BitOffset);
        Assert.Equal(new DsdBits(24), bridge.First.ValidBits);
        Assert.Equal(new DsdBits(0), bridge.Second.BitOffset);
        Assert.Equal(new DsdBits(8), bridge.Second.ValidBits);
        byte[] bridgeBytes = Enumerable.Repeat((byte)0xa5, 8).ToArray();
        Assert.Null(DsdPacker.Pack(
            bridge,
            new DsdDestination(native32, DsdFormat.U32Le, PcmOutputLayout.Interleaved(bridgeBytes, new PackedBytes(8))),
            native32.Frames(0), native32.Frames(1)));
        Assert.Equal(
            [second[0], first[30], first[28], first[26], second[1], first[31], first[29], first[27]],
            bridgeBytes);
        Assert.Null(renderer.Commit(bridge.Plan.Id, OutputBinding.Bitstream(native32), native32.Frames(1), out _));
        Assert.Equal(136UL, renderer.Snapshot().Position.Content.Count);
        Assert.Equal(1UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Equal(new DsdBits(120), renderer.Snapshot().TimelineDsdBits);

        PreparedDsdBatch middle = PrepareDsd(renderer, native32, 4);
        Assert.Equal(new DsdBits(96), middle.Plan.ValidBits);
        Assert.Equal(native32.Frames(3), middle.Plan.Frames);
        Assert.True(middle.SpanCount >= 1);
        Assert.Equal(new DsdBits(8), middle.First.BitOffset);
        Assert.Equal(new DsdBits(96), middle.First.ValidBits);
        Assert.Null(renderer.Commit(middle.Plan.Id, OutputBinding.Bitstream(native32), native32.Frames(3), out _));
        Assert.Equal(new DsdBits(24), renderer.Snapshot().TimelineDsdBits);

        PreparedDsdBatch terminal = PrepareDsd(renderer, native32, 4);
        Assert.Equal(new DsdBits(24), terminal.Plan.ValidBits);
        Assert.Equal(native32.Frames(1), terminal.Plan.Frames);
        Assert.True(terminal.SpanCount >= 1);
        Assert.Equal(new DsdBits(24), terminal.First.ValidBits);
        byte[] terminalBytes = Enumerable.Repeat((byte)0xa5, 8).ToArray();
        Assert.Null(DsdPacker.Pack(
            terminal,
            new DsdDestination(native32, DsdFormat.U32Le, PcmOutputLayout.Interleaved(terminalBytes, new PackedBytes(8))),
            native32.Frames(0), native32.Frames(1)));
        Assert.Equal(
            [0x69, second[30], second[28], second[26], 0x69, second[31], second[29], second[27]],
            terminalBytes);
        Assert.Null(renderer.Commit(terminal.Plan.Id, OutputBinding.Bitstream(native32), native32.Frames(1), out _));
        Assert.Equal(new DsdBits(0), renderer.Snapshot().TimelineDsdBits);
        Assert.Equal(256UL, renderer.Snapshot().Position.Content.Count);
        Assert.Equal(5UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Null(renderer.Service(out _));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);

        PoolParts cancelledParts = new PoolStorage(validated).Split();
        AdmissionLedger cancelledLedger = cancelledParts.Ledger;
        PoolProducer cancelledProducer = cancelledParts.Producer;
        PoolReceiver cancelledReceiver = cancelledParts.Receiver;
        BitstreamBinding binding = NewBitstreamBinding(1, BitstreamMode.Native8, 1_000);
        Assert.Null(cancelledLedger.TryAdmitDsd(DsdDescriptor(2, binding.Bitrate), out AdmissionTicket? cancelledTicket));
        Assert.Null(cancelledProducer.Begin(cancelledTicket));
        PublishDsd(cancelledProducer, RepeatPair(0x55, 0xaa, 16), 128);
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(128)), out RenderStorage? storage));
        Rig cancelledRenderer = Attach(storage, cancelledReceiver, 1, 1);
        Assert.Null(cancelledRenderer.BindEndpoint(OutputBinding.Bitstream(binding)));
        BatchId id = PrepareDsd(cancelledRenderer, binding, 13).Plan.Id;
        Assert.Null(cancelledRenderer.Commit(id, OutputBinding.Bitstream(binding), binding.Frames(13), out _));
        BitstreamBinding next = NewBitstreamBinding(2, BitstreamMode.Native32, 250);
        Assert.Null(cancelledRenderer.InvalidateEndpoint(new EndpointEpoch(2)));
        Assert.Null(cancelledRenderer.BindEndpoint(OutputBinding.Bitstream(next)));
        bool edgeSeen = false;
        for (int index = 0; index < 16; index++)
        {
            Assert.Null(cancelledRenderer.Prepare(
                new PrepareRequest(OutputBinding.Bitstream(next), PrepareMode.Content, next.Frames(1)),
                out PrepareResult result));
            if (result.Outcome == PrepareOutcome.AwaitingInput)
            {
                edgeSeen = true;
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred, $"expected cancelled edge setup, got {result.Outcome}");
        }
        Assert.True(edgeSeen);
        Assert.Equal(new DsdBits(24), cancelledRenderer.Snapshot().TimelineDsdBits);
        Assert.Null(cancelledRenderer.InvalidatePlayback(new PlaybackEpoch(2)));
        Assert.Equal(new DsdBits(0), cancelledRenderer.Snapshot().TimelineDsdBits);
        Assert.Equal(0UL, cancelledRenderer.Snapshot().Position.Content.Count);
        cancelledRenderer.Dispose();
        Assert.True(cancelledParts.Recover().Complete);
    }

    /// <summary>
    /// The DoP phase follows controls and history while transport stays in output frames
    /// </summary>
    [Fact]
    public void DopPhaseControlsAndHistoryKeepTypedTransportSeparate()
    {
        ValidatedPoolLayout validated = EdgeLayout();
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(1), new DsdBits(128)), out RenderStorage? storage));
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        BitstreamBinding binding = NewBitstreamBinding(1, BitstreamMode.Dop, 1_000);
        DsdSegmentDescriptor descriptor = DsdDescriptor(10, binding.Bitrate);
        Assert.Null(ledger.TryAdmitDsd(descriptor, out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        PublishDsd(producer, RepeatPair(0b1010_1010, 0b0101_0101, 2), 13);
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Rig renderer = Attach(storage, receiver, 1, 1);
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(binding)));

        Assert.Null(renderer.Prepare(
            new PrepareRequest(OutputBinding.Bitstream(binding), PrepareMode.Content, binding.Frames(1)),
            out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.True(result.Batch.IsDsd);
        PreparedDsdBatch content = result.Batch.Dsd;
        Assert.Equal(0x05, content.Plan.Phase.Marker);
        Assert.Equal(new DsdBits(13), content.Plan.ValidBits);
        Assert.Equal(0UL, content.Plan.ContentBase.Count);
        BatchId contentId = content.Plan.Id;
        Assert.Null(renderer.Commit(contentId, OutputBinding.Bitstream(binding), binding.Frames(1), out _));
        Assert.Equal(binding.Frames(1), renderer.Snapshot().Position.AcceptedTransport);
        Assert.Equal(13UL, renderer.Snapshot().Position.Content.Count);
        Assert.NotNull(renderer.PositionSnapshot().Coverage);

        PreparedDsdBatch firstSilence = PrepareSilence(renderer, binding, 1);
        AssertDopSilence(firstSilence, binding, 0xfa);
        Assert.Null(renderer.Commit(firstSilence.Plan.Id, OutputBinding.Bitstream(binding), binding.Frames(1), out _));
        Assert.Equal(binding.Frames(2), renderer.Snapshot().Position.AcceptedTransport);
        Assert.Equal(13UL, renderer.Snapshot().Position.Content.Count);

        PreparedDsdBatch preRebindSilence = PrepareSilence(renderer, binding, 1);
        AssertDopSilence(preRebindSilence, binding, 0x05);
        Assert.Null(renderer.Commit(
            preRebindSilence.Plan.Id, OutputBinding.Bitstream(binding), binding.Frames(1), out _));

        AudioPositionSnapshot wrongClock = renderer.PositionSnapshot();
        Assert.Equal(
            ClockObservationError.Unit,
            renderer.ObserveClock(new ClockObservation(
                OutputBinding.Bitstream(binding), new MonotonicTime(1_000_000_000),
                Presentation.Measured(OutputFrames.Native(new NativeDsdFrames(1))), false)));
        Assert.Equal(wrongClock, renderer.PositionSnapshot());

        BitstreamBinding endpointTwo = NewBitstreamBinding(2, BitstreamMode.Dop, 1_000);
        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(endpointTwo)));
        PreparedDsdBatch endpointSilence = PrepareSilence(renderer, endpointTwo, 1);
        AssertDopSilence(endpointSilence, endpointTwo, 0xfa);
        Assert.Null(renderer.Commit(
            endpointSilence.Plan.Id, OutputBinding.Bitstream(endpointTwo), endpointTwo.Frames(1), out _));

        Assert.True(FrameControl.TryCreate(
            OutputBinding.Bitstream(binding), OutputFrames.Dop(new CarrierFrames(2)), out FrameControl wrongOrigin));
        ExecutionSnapshot executionBefore = renderer.ExecutionSnapshot();
        Assert.Equal(
            ControlError.Of(ControlErrorKind.Binding),
            renderer.SubmitExecution(new ExecutionCommand(
                new PlaybackEpoch(1), new CommandSeq(10), ExecutionAction.PauseFor(wrongOrigin))));
        Assert.Equal(executionBefore, renderer.ExecutionSnapshot());
        Assert.False(FrameControl.TryCreate(
            OutputBinding.Bitstream(endpointTwo), OutputFrames.Native(new NativeDsdFrames(2)), out _));
        Assert.True(FrameControl.TryCreate(
            OutputBinding.Bitstream(endpointTwo), OutputFrames.Dop(new CarrierFrames(2)), out FrameControl pause));
        Assert.Equal(new ControlFrames(2), pause.Count);
        Assert.Equal(OutputBinding.Bitstream(endpointTwo), pause.Origin);
        Assert.Null(renderer.SubmitExecution(new ExecutionCommand(
            new PlaybackEpoch(1), new CommandSeq(10), ExecutionAction.PauseFor(pause))));
        PreparedDsdBatch paused = PrepareSilence(renderer, endpointTwo, 3);
        Assert.Equal(0x05, paused.Plan.Phase.Marker);
        Assert.Equal(ExecutionStateKind.Paused, paused.Plan.Execution.State.Kind);
        Assert.Equal(new ControlFrames(2), paused.Plan.Execution.State.Remaining);
        BatchId pausedId = paused.Plan.Id;
        Assert.Null(renderer.Commit(pausedId, OutputBinding.Bitstream(endpointTwo), endpointTwo.Frames(1), out _));
        Assert.Equal(ExecutionStateKind.Paused, renderer.ExecutionSnapshot().State.Kind);
        Assert.Equal(new ControlFrames(1), renderer.ExecutionSnapshot().State.Remaining);
        Assert.Null(renderer.Commit(pausedId, OutputBinding.Bitstream(endpointTwo), endpointTwo.Frames(1), out _));
        Assert.Equal(ExecutionState.Running, renderer.ExecutionSnapshot().State);

        PreparedDsdBatch prePlaybackSilence = PrepareSilence(renderer, endpointTwo, 1);
        AssertDopSilence(prePlaybackSilence, endpointTwo, 0x05);
        Assert.Null(renderer.Commit(
            prePlaybackSilence.Plan.Id, OutputBinding.Bitstream(endpointTwo), endpointTwo.Frames(1), out _));

        Assert.Null(renderer.InvalidatePlayback(new PlaybackEpoch(2)));
        PreparedDsdBatch playbackSilence = PrepareSilence(renderer, endpointTwo, 1);
        AssertDopSilence(playbackSilence, endpointTwo, 0xfa);
        Assert.Null(renderer.Commit(
            playbackSilence.Plan.Id, OutputBinding.Bitstream(endpointTwo), endpointTwo.Frames(1), out _));
        Assert.Null(renderer.Service(out _));

        PreparedDsdBatch preRecoverySilence = PrepareSilence(renderer, endpointTwo, 1);
        AssertDopSilence(preRecoverySilence, endpointTwo, 0x05);
        Assert.Null(renderer.Commit(
            preRecoverySilence.Plan.Id, OutputBinding.Bitstream(endpointTwo), endpointTwo.Frames(1), out _));
        renderer.Dispose();
        Assert.Null(storage.RecoverTimelineNonRt(parts.Receiver));
        BitstreamBinding endpointThree = NewBitstreamBinding(3, BitstreamMode.Dop, 1_000);
        using (Rig recovered = Attach(storage, parts.Receiver, 2, 3))
        {
            Assert.Null(recovered.BindEndpoint(OutputBinding.Bitstream(endpointThree)));
            PreparedDsdBatch afterRecovery = PrepareSilence(recovered, endpointThree, 1);
            AssertDopSilence(afterRecovery, endpointThree, 0xfa);
            Assert.Null(recovered.Commit(
                afterRecovery.Plan.Id, OutputBinding.Bitstream(endpointThree), endpointThree.Frames(1), out _));
        }
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A skip over DSD content advances the content position without output frames, then the next batch starts
    /// where the skip ended
    /// </summary>
    [Fact]
    public void DsdSkipAdvancesContentWithoutTransport()
    {
        ValidatedPoolLayout validated = EdgeLayout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        BitstreamBinding binding = NewBitstreamBinding(1, BitstreamMode.Native8, 1_000);
        Assert.Null(ledger.TryAdmitDsd(DsdDescriptor(40, binding.Bitrate), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        byte[] pairs = new byte[32];
        for (int index = 0; index < pairs.Length; index++)
            pairs[index] = (byte)index;
        PublishDsd(producer, pairs, 128);
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(4), new DsdBits(128)), out RenderStorage? storage));
        Rig renderer = Attach(storage, receiver, 1, 1);
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(binding)));

        Assert.True(FrameControl.TryCreate(OutputBinding.Bitstream(binding), binding.Frames(5), out FrameControl skip));
        Assert.Null(renderer.SubmitExecution(new ExecutionCommand(
            new PlaybackEpoch(1), new CommandSeq(10), ExecutionAction.Skip(skip))));
        for (int index = 0; index < 32; index++)
        {
            Assert.Null(renderer.Prepare(
                new PrepareRequest(OutputBinding.Bitstream(binding), PrepareMode.Content, binding.Frames(4)),
                out PrepareResult result));
            Assert.Equal(PrepareOutcome.Deferred, result.Outcome);
            if (renderer.ExecutionSnapshot().LastSkip is not null)
                break;
        }
        Assert.NotNull(renderer.ExecutionSnapshot().LastSkip);
        Assert.Equal(new ControlFrames(5), renderer.ExecutionSnapshot().LastSkip!.Value.Advanced);
        Assert.Equal(40UL, renderer.Snapshot().Position.Content.Count);
        Assert.Equal(0UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Equal(new DsdBits(88), renderer.Snapshot().TimelineDsdBits);

        PreparedDsdBatch next = PrepareDsd(renderer, binding, 4);
        Assert.Equal(ContentPosition.Dsd(new DsdBits(40)), next.Plan.ContentBase);
        Assert.Equal(new DsdBits(40), next.First.BitOffset);
        Assert.Equal(new DsdBits(32), next.Plan.ValidBits);
        Assert.Null(renderer.Commit(next.Plan.Id, OutputBinding.Bitstream(binding), binding.Frames(4), out _));
        Assert.Equal(72UL, renderer.Snapshot().Position.Content.Count);
        Assert.Equal(4UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// The DSD delay counts at the client rate, survives a retry, then switches back to PCM
    /// </summary>
    [Fact]
    public void DsdDelayUsesClientRateAndSurvivesRetryThenReversesToPcm()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(6), new StorageBytes(32 * 8), new SegmentCount(4), new RecordCount(4), new RecordCount(16),
            new FactCount(4), new FactCount(4));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        BitstreamBinding first = NewBitstreamBinding(1, BitstreamMode.Dop, 44_100);
        DsdSegmentDescriptor firstDescriptor = DsdDescriptor(30, first.Bitrate);
        Assert.Null(ledger.TryAdmitDsd(firstDescriptor, out AdmissionTicket? firstTicket));
        Assert.Null(producer.Begin(firstTicket));
        PublishDsd(producer, RepeatPair(0x11, 0x22, 16), 256);
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        BitstreamBinding second = NewBitstreamBinding(2, BitstreamMode.Dop, 88_200);
        DsdSegmentDescriptor secondDescriptor = DsdDescriptor(31, second.Bitrate);

        Assert.Null(SampleRate.Create(44_100, out SampleRate pcmRate));
        Assert.Null(ValidBits.Create(20, out ValidBits pcmBits));
        OutputBinding pcm = OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(4), pcmRate));
        SegmentDescriptor pcmDescriptor = new SegmentDescriptor(
            new SegmentId(32), new PlaybackEpoch(1), new CanonicalPcmFormat(pcmRate, pcmBits));

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(4096), new RecordCount(4), new DsdBits(131_072)),
            out RenderStorage? storage));
        Rig renderer = Attach(storage.WithDelays(new DelayPolicy(100, 0)), receiver, 1, 1);
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(first)));

        PreparedDsdBatch firstBatch = PrepareDsd(renderer, first, 16);
        Assert.Equal(firstDescriptor, firstBatch.Plan.Content);
        Assert.Equal(new DsdBits(256), firstBatch.Plan.ValidBits);
        Assert.Null(renderer.Commit(firstBatch.Plan.Id, OutputBinding.Bitstream(first), first.Frames(16), out _));

        Assert.Null(ledger.TryAdmitDsd(secondDescriptor, out AdmissionTicket? secondTicket));
        Assert.Null(producer.Begin(secondTicket));
        PublishDsd(producer, RepeatPair(0x33, 0x44, 16), 256);
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        PreparedDsdBatch pre = PrepareDsd(renderer, first, 4096);
        Assert.Null(pre.Plan.Content);
        Assert.Equal(first.Frames(2205), pre.Plan.Frames);
        Assert.Equal(new DsdBits(0), pre.Plan.ValidBits);
        Assert.Equal(0, pre.SpanCount);
        AssertDopSilence(pre, first, 0x05);
        BatchId preId = pre.Plan.Id;
        PreparedDsdBatch retry = PrepareDsd(renderer, first, 4096);
        Assert.Equal(preId, retry.Plan.Id);
        Assert.Equal(first.Frames(2205), retry.Plan.Frames);
        AssertDopSilence(retry, first, 0x05);
        Assert.Equal(preId, retry.Plan.Id);
        long before = GC.GetAllocatedBytesForCurrentThread();
        CommitError? commitError = renderer.Commit(preId, OutputBinding.Bitstream(first), first.Frames(1000), out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(commitError);
        Assert.Equal(0, allocated);
        Assert.Equal(256UL, renderer.Snapshot().Position.Content.Count);

        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        BitstreamBinding firstRebound = NewBitstreamBinding(2, BitstreamMode.Dop, 44_100);
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(firstRebound)));
        PreparedDsdBatch preTail = PrepareDsd(renderer, firstRebound, 4096);
        Assert.Null(preTail.Plan.Content);
        Assert.Equal(firstRebound.Frames(1205), preTail.Plan.Frames);
        AssertDopSilence(preTail, firstRebound, 0x05);
        Assert.Null(renderer.Commit(
            preTail.Plan.Id, OutputBinding.Bitstream(firstRebound), firstRebound.Frames(1205), out _));

        Assert.Null(renderer.Prepare(
            new PrepareRequest(OutputBinding.Bitstream(firstRebound), PrepareMode.Content, firstRebound.Frames(1)),
            out PrepareResult needSecond));
        Assert.Equal(PrepareOutcome.FormatRequired, needSecond.Outcome);
        Assert.Equal(second.Bitrate, needSecond.Required.AsDsd?.Rate);

        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(3)));
        BitstreamBinding secondRebound = NewBitstreamBinding(3, BitstreamMode.Dop, 88_200);
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(secondRebound)));
        PreparedDsdBatch post = PrepareDsd(renderer, secondRebound, 8192);
        Assert.Null(post.Plan.Content);
        Assert.Equal(secondRebound.Frames(4410), post.Plan.Frames);
        AssertDopSilence(post, secondRebound, 0xfa);
        BatchId postId = post.Plan.Id;
        before = GC.GetAllocatedBytesForCurrentThread();
        commitError = renderer.Commit(postId, OutputBinding.Bitstream(secondRebound), secondRebound.Frames(4410), out _);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(commitError);
        Assert.Equal(0, allocated);

        PreparedDsdBatch secondBatch = PrepareDsd(renderer, secondRebound, 16);
        Assert.Equal(secondDescriptor, secondBatch.Plan.Content);
        Assert.Equal(new DsdBits(256), secondBatch.Plan.ValidBits);
        Assert.Null(renderer.Commit(
            secondBatch.Plan.Id, OutputBinding.Bitstream(secondRebound), secondRebound.Frames(16), out _));
        Assert.Null(renderer.Service(out _));
        for (int index = 0; index < 8; index++)
        {
            ledger.PollOne();
            producer.ReclaimOne();
        }

        Assert.Null(ledger.TryAdmit(pcmDescriptor, out AdmissionTicket? pcmTicket));
        Assert.Null(producer.Begin(pcmTicket));
        PcmProducerLease pcmLease = TestSupport.PcmLease(producer);
        CanonicalPcmFrame[] pcmFrames = [new CanonicalPcmFrame(0x55, 0x66), new CanonicalPcmFrame(0x55, 0x66), new CanonicalPcmFrame(0x55, 0x66), new CanonicalPcmFrame(0x55, 0x66)];
        Assert.True(pcmLease.TryWriteFrames(new PcmFrames(0), pcmFrames));
        Assert.Null(pcmLease.Publish(new PcmFrames((ulong)pcmFrames.Length)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(renderer.Prepare(
            new PrepareRequest(OutputBinding.Bitstream(secondRebound), PrepareMode.Content, secondRebound.Frames(1)),
            out PrepareResult needPcm));
        Assert.Equal(PrepareOutcome.FormatRequired, needPcm.Outcome);
        Assert.Equal(44_100U, needPcm.Required.AsPcm?.Rate.Value);

        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(4)));
        Assert.Null(renderer.BindEndpoint(pcm));
        Assert.Null(renderer.Prepare(
            new PrepareRequest(pcm, PrepareMode.Content, OutputFrames.Pcm(new PcmFrames(4096))), out PrepareResult pcmResult));
        Assert.Equal(PrepareOutcome.Batch, pcmResult.Outcome);
        Assert.False(pcmResult.Batch.IsDsd);
        PreparedBatch pcmBatch = pcmResult.Batch.Pcm;
        Assert.Equal(pcmDescriptor, pcmBatch.Plan.Content);
        Assert.Equal(pcmFrames, pcmBatch.Samples.ToArray());
        Assert.Null(renderer.Commit(pcmBatch.Plan.Id, pcm, OutputFrames.Pcm(new PcmFrames(4)), out _));

        BitstreamBinding pcmToDop = NewBitstreamBinding(5, BitstreamMode.Dop, 176_400);
        DsdSegmentDescriptor pcmToDopDescriptor = DsdDescriptor(33, pcmToDop.Bitrate);
        Assert.Null(ledger.TryAdmitDsd(pcmToDopDescriptor, out AdmissionTicket? pcmToDopTicket));
        Assert.Null(producer.Begin(pcmToDopTicket));
        PublishDsd(producer, RepeatPair(0x77, 0x88, 16), 256);
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(renderer.Prepare(
            new PrepareRequest(pcm, PrepareMode.Content, OutputFrames.Pcm(new PcmFrames(1))), out PrepareResult needDop));
        Assert.Equal(PrepareOutcome.FormatRequired, needDop.Outcome);
        Assert.Equal(pcmToDop.Bitrate, needDop.Required.AsDsd?.Rate);
        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(5)));
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(pcmToDop)));
        PreparedDsdBatch pcmToDopBatch = PrepareDsd(renderer, pcmToDop, 16);
        Assert.Equal(pcmToDopDescriptor, pcmToDopBatch.Plan.Content);
        Assert.Equal(pcmToDop.Frames(16), pcmToDopBatch.Plan.Frames);
        Assert.Equal(new DsdBits(256), pcmToDopBatch.Plan.ValidBits);
        Assert.Equal(ContentPosition.Dsd(new DsdBits(0)), pcmToDopBatch.Plan.ContentBase);
        BatchId pcmToDopId = pcmToDopBatch.Plan.Id;
        BoundaryStamp? boundary = renderer.Snapshot().Position.Boundary;
        Assert.True(boundary is not null, "PCM-to-DoP zero-post boundary must be recorded");
        BoundaryStamp boundaryAfterFirstPrepare = boundary.Value;
        Assert.Equal(new EndpointEpoch(5), boundaryAfterFirstPrepare.Endpoint);
        Assert.Equal(new SegmentId(33), boundaryAfterFirstPrepare.Segment);
        PreparedDsdBatch pcmToDopRetry = PrepareDsd(renderer, pcmToDop, 16);
        Assert.Equal(pcmToDopId, pcmToDopRetry.Plan.Id);
        Assert.Equal(pcmToDopDescriptor, pcmToDopRetry.Plan.Content);
        Assert.Equal(ContentPosition.Dsd(new DsdBits(0)), pcmToDopRetry.Plan.ContentBase);
        Assert.Equal(pcmToDopId, pcmToDopRetry.Plan.Id);
        Assert.Equal(boundaryAfterFirstPrepare, renderer.Snapshot().Position.Boundary);
        Assert.Null(renderer.Commit(pcmToDopId, OutputBinding.Bitstream(pcmToDop), pcmToDop.Frames(16), out _));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A pool of two slots of 32 bytes, one head slot and two segments
    /// </summary>
    private static ValidatedPoolLayout EdgeLayout()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(2), new StorageBytes(4 * 8), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
            new FactCount(2), new FactCount(2));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        return validated;
    }

    /// <summary>
    /// A DSD segment of playback 1 at <paramref name="bitrate"/>
    /// </summary>
    private static DsdSegmentDescriptor DsdDescriptor(ulong id, DsdBitRate bitrate) =>
        new DsdSegmentDescriptor(new SegmentId(id), new PlaybackEpoch(1), new CanonicalDsdFormat(bitrate));

    /// <summary>
    /// A bitstream binding of <paramref name="endpoint"/> in <paramref name="mode"/> at <paramref name="clientRate"/>
    /// </summary>
    private static BitstreamBinding NewBitstreamBinding(ulong endpoint, BitstreamMode mode, uint clientRate)
    {
        Assert.Null(DsdBitRate.Create((uint)(clientRate * mode.Quantum), out DsdBitRate bitrate));
        Assert.True(BitstreamBinding.TryCreate(new EndpointEpoch(endpoint), mode, bitrate, clientRate, out BitstreamBinding binding));
        return binding;
    }

    /// <summary>
    /// Publishes <paramref name="validBits"/> bits of <paramref name="pairs"/> as one block
    /// </summary>
    private static void PublishDsd(PoolProducer producer, byte[] pairs, ulong validBits)
    {
        DsdProducerLease lease = TestSupport.DsdLease(producer);
        pairs.CopyTo(lease.Pairs);
        Assert.Null(lease.Publish(new DsdBits(validBits)));
    }

    /// <summary>
    /// <paramref name="pairs"/> pairs of <paramref name="left"/> and <paramref name="right"/>
    /// </summary>
    private static byte[] RepeatPair(byte left, byte right, int pairs)
    {
        byte[] bytes = new byte[pairs * 2];
        for (int index = 0; index < pairs; index++)
        {
            bytes[index * 2] = left;
            bytes[index * 2 + 1] = right;
        }
        return bytes;
    }

    /// <summary>
    /// A held rig on <paramref name="receiver"/> at the given playback and endpoint
    /// </summary>
    private static Rig Attach(RenderStorage storage, PoolReceiver receiver, ulong playback, ulong endpoint)
    {
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(playback), new EndpointEpoch(endpoint), VolumeMode.Fixed,
            out Renderer? renderer));
        return Rig.Create(renderer);
    }

    /// <summary>
    /// Prepares content until the renderer gives a DSD batch, past deferrals and waits
    /// for input
    /// </summary>
    private static PreparedDsdBatch PrepareDsd(Rig renderer, BitstreamBinding binding, ulong frames)
    {
        while (true)
        {
            Assert.Null(renderer.Prepare(
                new PrepareRequest(OutputBinding.Bitstream(binding), PrepareMode.Content, binding.Frames(frames)),
                out PrepareResult result));
            if (result.Outcome == PrepareOutcome.Batch)
            {
                Assert.True(result.Batch.IsDsd, "expected DSD content batch, got PCM");
                return result.Batch.Dsd;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"expected DSD content batch, got {result.Outcome}");
        }
    }

    /// <summary>
    /// Asserts that <paramref name="batch"/> is DoP silence with <paramref name="expectedMarker"/>
    /// </summary>
    private static void AssertDopSilence(PreparedDsdBatch batch, BitstreamBinding binding, byte expectedMarker)
    {
        Assert.Null(batch.Plan.Content);
        Assert.Equal(expectedMarker, batch.Plan.Phase.Marker);
        byte[] bytes = Enumerable.Repeat((byte)0xa5, 6).ToArray();
        Assert.Null(DsdPacker.Pack(
            batch,
            new DsdDestination(binding, DsdFormat.DopPacked24Le, PcmOutputLayout.Interleaved(bytes, new PackedBytes(6))),
            binding.Frames(0), binding.Frames(1)));
        Assert.Equal([0x69, 0x69, expectedMarker, 0x69, 0x69, expectedMarker], bytes);
    }

    /// <summary>
    /// Prepares a DSD silence batch of <paramref name="frames"/>
    /// </summary>
    private static PreparedDsdBatch PrepareSilence(Rig renderer, BitstreamBinding binding, ulong frames)
    {
        Assert.Null(renderer.Prepare(
            new PrepareRequest(OutputBinding.Bitstream(binding), PrepareMode.Silence, binding.Frames(frames)),
            out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.True(result.Batch.IsDsd);
        return result.Batch.Dsd;
    }

    #endregion
}
