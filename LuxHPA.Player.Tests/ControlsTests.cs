// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The control mailbox between session and renderer: FIFO order and bound, coalesced
/// invalidations, DoP phase across hand-offs and rebinds, and finite control counts
/// </summary>
public sealed class ControlsTests
{
    #region Public methods

    /// <summary>
    /// The control mailbox applies commands in FIFO order within its bound, without allocating,
    /// across parked and running hand-offs
    /// </summary>
    [Fact]
    public void ControlMailboxIsFifoBoundedAndSurvivesOwnerParkedRunningHandoff()
    {
        Assert.Null(PcmLayout().Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(validated, RenderLimits(), out RenderStorage? renderStorage));
        Assert.Null(ControlStorage.Create(
            new ControlLimits(new RecordCount(2), new RecordCount(1)), out ControlStorage? controlStorage));

        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(PcmDescriptor(1), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        Assert.Null(producer.Acquire(out AudioWriteLease acquired));
        Assert.False(acquired.IsDsd, "expected PCM lease");
        PcmProducerLease lease = acquired.Pcm;
        Assert.True(lease.TryWriteFrames(
            new PcmFrames(0),
            [new CanonicalPcmFrame(10, 10), new CanonicalPcmFrame(20, 20), new CanonicalPcmFrame(30, 30), new CanonicalPcmFrame(40, 40), new CanonicalPcmFrame(50, 50), new CanonicalPcmFrame(60, 60)]));
        Assert.Null(lease.Publish(new PcmFrames(6)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Software,
            out Renderer? renderer));
        Assert.Null(renderer.BindEndpoint(PcmBinding(1)));

        ControlParts controlParts = controlStorage.Split();
        Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        TestSupport.Release(owner, parked);
        PcmControls pcm = PcmControls.Unity;

        // Release already ran TrySend and Pump, so both paths are warm before measuring
        ControlError? sent;
        long before = GC.GetAllocatedBytesForCurrentThread();
        sent = owner.TrySend(Command(0, OrderedAction.FromPcm(pcm)));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(sent);
        Assert.Equal(0L, allocated);
        Assert.Null(owner.TrySend(Command(1, OrderedAction.FromExecution(ExecutionAction.Hold))));
        OrderedControl rejected = Command(2, OrderedAction.FromExecution(ExecutionAction.Resume));
        Assert.Equal(ControlError.Of(ControlErrorKind.Full), owner.TrySend(rejected));

        // A pump first acquires a FIFO record and only a later pump applies it
        Assert.Null(parked.Pump(out PumpProgress first));
        Assert.True(first.Pending);
        ControlError? pumped;
        PumpProgress applied;
        before = GC.GetAllocatedBytesForCurrentThread();
        pumped = parked.Pump(out applied);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(pumped);
        Assert.Equal(0L, allocated);
        Assert.True(applied.Pending);
        Assert.Equal(ExecutionState.Running, parked.ExecutionSnapshot().State);
        for (int index = 0; index < 4; index++)
            Assert.Null(parked.Pump(out _));
        Assert.Equal(ExecutionState.Held, parked.ExecutionSnapshot().State);
        Assert.Equal(new CommandSeq(2), parked.ExecutionSnapshot().LastOrderedApplied);

        Assert.Null(owner.TrySend(rejected));
        bool idle = false;
        for (int index = 0; index < 16 && !idle; index++)
        {
            Assert.Null(parked.Pump(out PumpProgress rejectedProgress));
            idle = !rejectedProgress.Pending;
        }
        Assert.True(idle, "control executor did not become idle");
        Assert.Equal(ExecutionState.Running, parked.ExecutionSnapshot().State);
        Assert.Equal(new CommandSeq(3), parked.ExecutionSnapshot().LastOrderedApplied);

        Assert.Null(parked.Start(owner, out Running running));
        Assert.Null(running.PrepareAt(PcmRequest(PrepareMode.Content, 2), TestSupport.Start, out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected pending PCM batch");
        PreparedBatch batch = result.Batch.Pcm;
        Assert.Equal(new CanonicalPcmFrame[] { new CanonicalPcmFrame(10, 10), new CanonicalPcmFrame(20, 20) }, batch.Samples.ToArray());
        BatchId batchId = batch.Plan.Id;
        CanonicalPcmFrame firstSample = batch.Samples[0];
        Assert.Equal(new CanonicalPcmFrame(10, 10), firstSample);
        Assert.Null(running.Commit(batchId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.Null(running.PrepareAt(PcmRequest(PrepareMode.Content, 1), TestSupport.Start, out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected identical PCM suffix");
        batch = result.Batch.Pcm;
        Assert.Equal(batchId, batch.Plan.Id);
        Assert.Equal(new CanonicalPcmFrame(20, 20), batch.Samples[0]);
        Assert.Equal(ExecutionState.Running, batch.Plan.Execution.State);
        Assert.Equal(new CommandSeq(3), batch.Plan.Execution.Sequence);
        Assert.Equal(new CommandSeq(3), running.ExecutionSnapshot().LastApplied);

        Assert.Null(owner.TrySend(Command(3, OrderedAction.FromExecution(ExecutionAction.Hold))));
        Assert.Null(owner.TrySend(Command(
            4, OrderedAction.FromPcm(new PcmControls(new FixedGain(0x08000), new FixedGain(0x08000))))));
        Assert.Null(running.Pump(out PumpProgress holdPop));
        Assert.Equal(new RecordCount(1), holdPop.Work);
        Assert.True(holdPop.Pending);
        Assert.Equal(new CommandSeq(3), running.ExecutionSnapshot().LastApplied);

        Assert.Null(running.Pump(out PumpProgress holdBlocked));
        Assert.Equal(new RecordCount(0), holdBlocked.Work);
        Assert.True(holdBlocked.Pending);
        Assert.Equal(new CommandSeq(3), running.ExecutionSnapshot().LastApplied);

        Assert.Null(running.PrepareAt(PcmRequest(PrepareMode.Content, 1), TestSupport.Start, out result));
        Assert.True(
            result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd,
            "expected unchanged PCM suffix after blocked pump");
        batch = result.Batch.Pcm;
        Assert.Equal(batchId, batch.Plan.Id);
        Assert.Equal(new CanonicalPcmFrame(20, 20), batch.Samples[0]);
        Assert.Equal(ExecutionState.Running, batch.Plan.Execution.State);
        Assert.Equal(new CommandSeq(3), batch.Plan.Execution.Sequence);
        BatchId suffixId = batch.Plan.Id;

        Assert.Null(running.Commit(suffixId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.Null(running.Pump(out PumpProgress holdApply));
        Assert.Equal(new RecordCount(1), holdApply.Work);
        Assert.Equal(new CommandSeq(4), running.ExecutionSnapshot().LastApplied);
        Assert.Equal(ExecutionState.Held, running.ExecutionSnapshot().State);
        Assert.Null(running.Pump(out PumpProgress setterPop));
        Assert.Equal(new RecordCount(1), setterPop.Work);
        Assert.True(setterPop.Pending);
        Assert.Equal(new CommandSeq(4), running.ExecutionSnapshot().LastApplied);
        Assert.Null(running.Pump(out PumpProgress setterPopBoundary));
        Assert.Equal(new RecordCount(1), setterPopBoundary.Work);
        Assert.Equal(new CommandSeq(4), running.ExecutionSnapshot().LastApplied);
        Assert.Equal(ExecutionState.Held, running.ExecutionSnapshot().State);
        Assert.Null(running.PrepareAt(PcmRequest(PrepareMode.Silence, 1), TestSupport.Start, out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected ordered held silence");
        batch = result.Batch.Pcm;
        Assert.Equal(FixedGain.Unity.Raw, batch.Plan.PcmGain.Left);
        BatchId heldId = batch.Plan.Id;
        Assert.Null(running.Commit(heldId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.Null(owner.TrySend(Command(5, OrderedAction.FromExecution(ExecutionAction.Resume))));
        Assert.Null(running.Pump(out PumpProgress progress));
        Assert.Equal(new RecordCount(1), progress.Work);
        Assert.Null(running.Pump(out progress));
        Assert.Equal(new RecordCount(1), progress.Work);
        Assert.Equal(new CommandSeq(6), running.ExecutionSnapshot().LastApplied);
        Assert.Null(running.PrepareAt(PcmRequest(PrepareMode.Content, 1), TestSupport.Start, out result));
        Assert.True(
            result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd,
            "expected gain-controlled content after resume");
        batch = result.Batch.Pcm;
        Assert.Equal(new CanonicalPcmFrame(15, 15), batch.Samples[0]);
        Assert.Equal(0x08000, batch.Plan.PcmGain.Left);
        BatchId resumedId = batch.Plan.Id;
        Assert.Null(running.Commit(resumedId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.True(FrameControl.TryCreate(PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out FrameControl skip));
        Assert.Null(owner.TrySend(Command(6, OrderedAction.FromExecution(ExecutionAction.Skip(skip)))));
        for (int index = 0; index < 2; index++)
            Assert.Null(running.Pump(out _));
        Assert.Equal(new CommandSeq(7), running.ExecutionSnapshot().LastApplied);
        Assert.Null(running.ExecutionSnapshot().LastSkip);
        Assert.Equal(ExecutionStateKind.Skipping, running.ExecutionSnapshot().State.Kind);
        Assert.Null(owner.TrySend(Command(
            7, OrderedAction.FromPcm(PcmControls.Unity))));
        Assert.Null(running.Pump(out progress));
        Assert.Equal(new RecordCount(1), progress.Work);
        Assert.Null(running.Pump(out progress));
        Assert.Equal(new RecordCount(1), progress.Work);
        Assert.Equal(ExecutionStateKind.Skipping, running.ExecutionSnapshot().State.Kind);
        Assert.Null(running.ExecutionSnapshot().LastSkip);
        Assert.Equal(new CommandSeq(7), running.ExecutionSnapshot().LastApplied);
        Assert.Null(running.PrepareAt(PcmRequest(PrepareMode.Content, 1), TestSupport.Start, out result));
        Assert.Equal(PrepareOutcome.Deferred, result.Outcome);
        BatchId nextId;
        CanonicalPcmFrame nextSample;
        PcmGainSnapshot nextGain;
        while (true)
        {
            Assert.Null(running.PrepareAt(PcmRequest(PrepareMode.Content, 1), TestSupport.Start, out result));
            if (result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd)
            {
                batch = result.Batch.Pcm;
                nextId = batch.Plan.Id;
                nextSample = batch.Samples[0];
                nextGain = batch.Plan.PcmGain;
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"expected post-skip PCM batch, got {result.Outcome}");
            Assert.Null(running.Service(out _));
        }
        Assert.Equal(new CommandSeq(7), running.ExecutionSnapshot().LastSkip!.Value.Sequence);
        Assert.Equal(new CanonicalPcmFrame(50, 50), nextSample);
        Assert.Equal(FixedGain.Unity.Raw, nextGain.Left);
        Assert.Null(running.Commit(nextId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.Null(running.PrepareAt(PcmRequest(PrepareMode.Content, 1), TestSupport.Start, out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected post-seq7 PCM batch");
        batch = result.Batch.Pcm;
        Assert.Equal(new CanonicalPcmFrame(60, 60), batch.Samples[0]);
        Assert.Equal(FixedGain.Unity.Raw, batch.Plan.PcmGain.Left);
        BatchId finalId = batch.Plan.Id;
        Assert.Null(running.Commit(finalId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        parked = running.Park();
        Assert.Equal(ExecutionState.Running, parked.ExecutionSnapshot().State);
        Assert.Null(parked.Start(owner, out running));
        running.Dispose();

        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A parked executor refuses to start for the owner of another split and keeps its own
    /// owner and binding
    /// </summary>
    [Fact]
    public void ParkedExecutorRefusesTheOwnerOfAnotherSplit()
    {
        Assert.Null(PcmLayout().Validate(out ValidatedPoolLayout validated));
        Assert.Null(ControlStorage.Create(
            new ControlLimits(new RecordCount(2), new RecordCount(1)), out ControlStorage? controlStorage));
        PoolParts otherParts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(validated, RenderLimits(), out RenderStorage? otherRenderStorage));
        PoolParts identityParts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(validated, RenderLimits(), out RenderStorage? identityRenderStorage));
        Assert.Null(ControlStorage.Create(
            new ControlLimits(new RecordCount(2), new RecordCount(1)), out ControlStorage? otherControlStorage));
        Assert.Null(Renderer.AttachHeld(
            identityRenderStorage, identityParts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1),
            VolumeMode.Fixed, out Renderer? renderer));
        Assert.Null(renderer.BindEndpoint(PcmBinding(1)));
        ControlParts controlParts = controlStorage.Split();
        Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        TestSupport.Release(owner, parked);

        Assert.Null(Renderer.AttachHeld(
            otherRenderStorage, otherParts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1),
            VolumeMode.Fixed, out Renderer? otherRenderer));
        Assert.Null(otherRenderer.BindEndpoint(PcmBinding(1)));
        ControlParts otherControlParts = otherControlStorage.Split();
        Assert.Null(otherControlParts.Wrap(otherRenderer, out ControlOwner? otherOwner, out Parked otherParked));
        Assert.Equal(ControlError.Of(ControlErrorKind.WrongOwner), parked.Start(otherOwner, out _));
        Assert.Equal(PcmBinding(1), owner.Context.Binding);
        Assert.Equal(PcmBinding(1), parked.Snapshot().Bound);
        Assert.Null(parked.Start(owner, out Running running));
        running.Dispose();
        otherParked.Dispose();
        Assert.True(otherParts.Recover().Complete);
        Assert.True(identityParts.Recover().Complete);
    }

    /// <summary>
    /// Invalidations are monotone, coalesce into one pending request and are acknowledged only
    /// after the renderer applied them
    /// </summary>
    [Fact]
    public void InvalidationsAreMonotoneCoalescedAndAcknowledgedAfterApplication()
    {
        Assert.Null(PcmLayout().Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(validated, RenderLimits(), out RenderStorage? renderStorage));
        Assert.Null(ControlStorage.Create(
            new ControlLimits(new RecordCount(4), new RecordCount(1)), out ControlStorage? controlStorage));

        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(ledger.TryAdmit(PcmDescriptor(2), out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        Assert.Null(producer.Acquire(out AudioWriteLease acquired));
        Assert.False(acquired.IsDsd, "expected PCM lease");
        PcmProducerLease lease = acquired.Pcm;
        Assert.True(lease.TryWriteFrames(new PcmFrames(0), [new CanonicalPcmFrame(100, 100), new CanonicalPcmFrame(200, 200)]));
        Assert.Null(lease.Publish(new PcmFrames(2)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? renderer));
        Assert.Null(renderer.BindEndpoint(PcmBinding(1)));

        ControlParts controlParts = controlStorage.Split();
        Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        TestSupport.Release(owner, parked);
        Assert.Null(parked.Start(owner, out Running running));
        Assert.Null(running.PrepareAt(PcmRequest(PrepareMode.Content, 2), TestSupport.Start, out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected active PCM batch");
        PreparedBatch batch = result.Batch.Pcm;
        Assert.Equal(new CanonicalPcmFrame[] { new CanonicalPcmFrame(100, 100), new CanonicalPcmFrame(200, 200) }, batch.Samples.ToArray());
        BatchId batchId = batch.Plan.Id;
        Assert.Null(owner.TrySend(Command(0, OrderedAction.FromExecution(ExecutionAction.Hold))));
        Assert.Null(running.Pump(out PumpProgress extracted));
        Assert.Equal(new RecordCount(1), extracted.Work);
        Assert.True(extracted.Pending);
        Assert.Equal(
            new ExecutionSnapshot(ExecutionState.Running, new CommandSeq(0), new CommandSeq(0), null, null, false),
            running.ExecutionSnapshot());
        Assert.Null(owner.TrySend(Command(1, OrderedAction.FromPcm(PcmControls.Unity))));
        Assert.Null(owner.TrySend(Command(2, OrderedAction.FromExecution(ExecutionAction.Resume))));
        Assert.Null(owner.TrySend(Command(3, OrderedAction.FromPcm(PcmControls.Unity))));
        Assert.Null(owner.TrySend(Command(4, OrderedAction.FromPcm(PcmControls.Unity))));
        Assert.Equal(
            ControlError.Of(ControlErrorKind.Full), owner.TrySend(Command(5, OrderedAction.FromPcm(PcmControls.Unity))));
        InvalidationRequest first = Request(1, 1, 2, 4);
        InvalidationRequest second = Request(2, 2, 3, 5);
        InvalidationRequest third = Request(3, 3, 4, 6);
        Assert.Null(owner.Invalidate(first, out InvalidationAdmission admission));
        Assert.Equal(InvalidationAdmission.Published, admission);
        Assert.Null(owner.Invalidate(second, out admission));
        Assert.Equal(InvalidationAdmission.Pending, admission);
        Assert.Null(owner.Invalidate(third, out admission));
        Assert.Equal(InvalidationAdmission.Pending, admission);
        Assert.Equal(first, owner.InFlight);
        Assert.Equal(third, owner.Pending);
        Assert.Null(owner.Invalidate(third, out admission));
        Assert.Equal(InvalidationAdmission.Duplicate, admission);
        Assert.Equal(
            ControlError.Of(ControlErrorKind.ConflictingRequest), owner.Invalidate(Request(3, 3, 5, 6), out _));
        Assert.Equal(ControlError.Of(ControlErrorKind.Regression), owner.Invalidate(Request(3, 4, 3, 6), out _));
        InvalidationRequest? requested = owner.Requested;
        CommandSeq? cutoff = owner.Cutoff;
        InvalidationRequest? pending = owner.Pending;
        Assert.Equal(third, requested);
        Assert.Equal(new CommandSeq(7), cutoff);
        Assert.Equal(third, pending);
        Assert.Equal(
            ControlError.Of(ControlErrorKind.Closed),
            owner.TrySend(CommandFor(3, 5, OrderedAction.FromPcm(PcmControls.Unity))));
        Assert.Equal(
            RenderError.Unit,
            running.PrepareAt(
                new PrepareRequest(PcmBinding(1), PrepareMode.Content, OutputFrames.Dop(new CarrierFrames(1))),
                TestSupport.Start, out _));
        Assert.Equal(
            RenderError.NeedsPump, running.PrepareAt(PcmRequest(PrepareMode.Content, 1), TestSupport.Start, out _));
        Assert.Null(running.Commit(batchId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));

        Assert.Null(owner.PollAck(out InvalidationAck? ack));
        Assert.Null(ack);
        Assert.Null(running.Pump(out _));
        Assert.Null(owner.PollAck(out ack));
        Assert.Null(ack);
        Assert.Null(running.Pump(out _));
        Assert.Null(owner.PollAck(out ack));
        Assert.Null(ack);
        Assert.Null(running.Pump(out _));
        Assert.Null(owner.PollAck(out ack));
        Assert.Equal(first, ack!.Value.Request);
        Assert.Equal(third, owner.InFlight);
        Assert.Null(owner.Pending);
        Assert.Equal(new PlaybackEpoch(1), owner.Context.Playback);
        Assert.Equal(new EndpointEpoch(2), owner.Context.Endpoint);
        Assert.Null(owner.Context.Binding);
        Assert.Equal(
            CommitError.Binding, running.Commit(batchId, PcmBinding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));

        for (int index = 0; index < 3; index++)
        {
            Assert.Null(running.Pump(out PumpProgress progress));
            Assert.Equal(new RecordCount(1), progress.Work);
        }
        Assert.Null(owner.PollAck(out ack));
        Assert.Equal(third, ack!.Value.Request);
        Assert.Equal(new PlaybackEpoch(3), owner.Context.Playback);
        Assert.Equal(new EndpointEpoch(4), owner.Context.Endpoint);
        Assert.Null(owner.Context.Binding);
        Assert.Null(owner.InFlight);
        Assert.Null(owner.Pending);
        Assert.False(owner.AdmissionOpen);
        Assert.Equal(new CommandSeq(7), owner.Cutoff);
        for (int index = 0; index < 9; index++)
        {
            Assert.Null(running.Pump(out PumpProgress progress));
            Assert.Equal(new RecordCount(1), progress.Work);
        }
        Assert.Equal(ExecutionState.Held, running.ExecutionSnapshot().State);
        Assert.Equal(new CommandSeq(0), running.ExecutionSnapshot().LastApplied);
        parked = running.Park();
        OutputBinding endpointFour = PcmBinding(4);
        Assert.Null(parked.Bind(owner, endpointFour));
        Assert.Equal(endpointFour, parked.Snapshot().Bound);
        Assert.Null(parked.Start(owner, out running));
        Assert.Equal(
            ControlError.Of(ControlErrorKind.StaleSequence),
            owner.TrySend(CommandFor(3, 6, OrderedAction.FromPcm(PcmControls.Unity))));
        Assert.Null(owner.TrySend(CommandFor(3, 7, OrderedAction.FromExecution(ExecutionAction.Hold))));
        bool postBarrierApplied = false;
        for (int index = 0; index < 3; index++)
        {
            Assert.Null(running.Pump(out PumpProgress progress));
            if (running.ExecutionSnapshot().LastApplied == new CommandSeq(8))
            {
                Assert.Equal(new RecordCount(1), progress.Work);
                postBarrierApplied = true;
                break;
            }
            Assert.True(progress.Pending);
        }
        Assert.True(postBarrierApplied);
        Assert.Equal(new CommandSeq(8), running.ExecutionSnapshot().LastApplied);
        Assert.Equal(ExecutionState.Held, running.ExecutionSnapshot().State);
        Assert.True(owner.AdmissionOpen);
        InvalidationRequest fifth = Request(3, 4, 5, 7);
        Assert.Null(owner.Invalidate(fifth, out admission));
        Assert.Equal(InvalidationAdmission.Published, admission);
        parked = running.Park();
        Assert.Null(owner.PollAck(out ack));
        Assert.Null(ack);
        for (int index = 0; index < 3; index++)
            Assert.Null(parked.Pump(out _));
        Assert.Null(owner.PollAck(out ack));
        Assert.Equal(fifth, ack!.Value.Request);
        Assert.Equal(new PlaybackEpoch(3), owner.Context.Playback);
        Assert.Equal(new EndpointEpoch(5), owner.Context.Endpoint);
        Assert.Null(owner.Context.Binding);
        Assert.Null(parked.Snapshot().Bound);
        Assert.Equal(new PlaybackEpoch(3), parked.Snapshot().Position.Playback);
        Assert.Equal(new EndpointEpoch(5), parked.Snapshot().Position.Endpoint);
        parked.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// The DoP marker phase and the render state survive a control hand-off and an endpoint rebind
    /// </summary>
    [Fact]
    public void DopPhaseAndRenderStateSurviveControlHandoffAndEndpointRebind()
    {
        Assert.Null(new PoolLayout(
            new SlotCount(2), new StorageBytes(32), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
            new FactCount(2), new FactCount(2)).Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(validated, RenderLimits(), out RenderStorage? renderStorage));
        Assert.Null(ControlStorage.Create(
            new ControlLimits(new RecordCount(2), new RecordCount(3)), out ControlStorage? controlStorage));

        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        BitstreamBinding binding = BitstreamBinding(1);
        DsdSegmentDescriptor descriptor = new DsdSegmentDescriptor(
            new SegmentId(10), new PlaybackEpoch(1), new CanonicalDsdFormat(binding.Bitrate));
        Assert.Null(ledger.TryAdmitDsd(descriptor, out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        Assert.Null(producer.Acquire(out AudioWriteLease acquired));
        Assert.True(acquired.IsDsd, "expected DSD lease");
        DsdProducerLease lease = acquired.Dsd;
        for (int pair = 0; pair < 4; pair++)
        {
            lease.Pairs[2 * pair] = 0xaa;
            lease.Pairs[2 * pair + 1] = 0x55;
        }
        Assert.Null(lease.Publish(new DsdBits(32)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? renderer));
        Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(binding)));

        ControlParts controlParts = controlStorage.Split();
        Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        TestSupport.Release(owner, parked);
        Assert.Null(parked.Start(owner, out Running running));
        Assert.Null(running.PrepareAt(
            new PrepareRequest(OutputBinding.Bitstream(binding), PrepareMode.Content, binding.Frames(1)),
            TestSupport.Start, out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && result.Batch.IsDsd, "expected DoP content batch");
        DsdBatchPlan plan = result.Batch.Dsd.Plan;
        Assert.Equal(descriptor, plan.Content);
        Assert.Equal((byte)0x05, plan.Phase.Marker);
        Assert.Equal(0UL, plan.ContentBase.Count);
        BatchId contentId = plan.Id;
        Assert.Null(running.Commit(contentId, OutputBinding.Bitstream(binding), binding.Frames(1), out _));
        RenderSnapshot before = running.Snapshot();
        Assert.Equal(16UL, before.Position.Content.Count);
        Assert.Equal(new DsdBits(16), before.TimelineDsdBits);

        BitstreamBinding endpointTwo = BitstreamBinding(2);
        InvalidationRequest invalidation = Request(1, 1, 2, null);
        Assert.Null(owner.Invalidate(invalidation, out InvalidationAdmission admission));
        Assert.Equal(InvalidationAdmission.Published, admission);
        for (int index = 0; index < 3; index++)
            Assert.Null(running.Pump(out _));
        Assert.Null(owner.PollAck(out InvalidationAck? ack));
        Assert.Equal(invalidation, ack!.Value.Request);
        Assert.Null(owner.Context.Binding);

        parked = running.Park();
        Assert.Equal(new EndpointEpoch(2), parked.Snapshot().Position.Endpoint);
        Assert.Equal(16UL, parked.Snapshot().Position.Content.Count);
        Assert.Equal(new DsdBits(16), parked.Snapshot().TimelineDsdBits);
        Assert.Null(parked.Bind(owner, OutputBinding.Bitstream(endpointTwo)));
        Assert.Null(parked.Start(owner, out running));
        Assert.True(FrameControl.TryCreate(
            OutputBinding.Bitstream(endpointTwo), endpointTwo.Frames(2), out FrameControl pause));
        Assert.Null(owner.TrySend(Command(0, OrderedAction.FromExecution(ExecutionAction.PauseFor(pause)))));
        Assert.Null(running.Pump(out _));
        Assert.Null(running.PrepareAt(
            new PrepareRequest(OutputBinding.Bitstream(endpointTwo), PrepareMode.Silence, endpointTwo.Frames(1)),
            TestSupport.Start, out result));
        Assert.True(
            result.Outcome == PrepareOutcome.Batch && result.Batch.IsDsd, "expected rebound DoP silence batch");
        plan = result.Batch.Dsd.Plan;
        Assert.Null(plan.Content);
        Assert.Equal((byte)0xfa, plan.Phase.Marker);
        Assert.Equal(16UL, plan.ContentBase.Count);
        BatchId silenceId = plan.Id;
        parked = running.Park();
        Assert.Null(parked.Start(owner, out running));
        Assert.Equal(
            ExecutionState.Paused(new ControlFrames(2), OutputBinding.Bitstream(endpointTwo)),
            running.ExecutionSnapshot().State);
        Assert.Null(running.Commit(
            silenceId, OutputBinding.Bitstream(endpointTwo), endpointTwo.Frames(1), out _));
        ExecutionState paused = running.ExecutionSnapshot().State;
        Assert.True(paused.Kind == ExecutionStateKind.Paused && paused.Remaining == new ControlFrames(1));
        Assert.Null(running.PrepareAt(
            new PrepareRequest(OutputBinding.Bitstream(endpointTwo), PrepareMode.Silence, endpointTwo.Frames(1)),
            TestSupport.Start, out result));
        Assert.True(
            result.Outcome == PrepareOutcome.Batch && result.Batch.IsDsd,
            "expected final paused DoP silence batch");
        plan = result.Batch.Dsd.Plan;
        Assert.Equal((byte)0x05, plan.Phase.Marker);
        BatchId finalSilenceId = plan.Id;
        Assert.Null(running.Commit(
            finalSilenceId, OutputBinding.Bitstream(endpointTwo), endpointTwo.Frames(1), out _));
        Assert.Equal(ExecutionState.Running, running.ExecutionSnapshot().State);
        Assert.Equal(16UL, running.Snapshot().Position.Content.Count);
        Assert.Equal(new EndpointEpoch(2), running.Snapshot().Position.Endpoint);
        running.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Finite control counts keep PCM and DSD units as given
    /// </summary>
    [Fact]
    public void FiniteControlCountsPreservePcmAndDsdUnitsWithoutRescaling()
    {
        Assert.True(FrameControl.TryCreate(PcmBinding(1), OutputFrames.Pcm(new PcmFrames(7)), out FrameControl pcm));
        Assert.Equal(7UL, pcm.Count.Value);

        BitstreamBinding dsdBinding = BitstreamBinding(1);
        Assert.True(FrameControl.TryCreate(OutputBinding.Bitstream(dsdBinding), dsdBinding.Frames(3), out FrameControl dsd));
        Assert.Equal(3UL, dsd.Count.Value);
        Assert.Equal(OutputBinding.Bitstream(dsdBinding), dsd.Origin);
        Assert.False(FrameControl.TryCreate(PcmBinding(1), dsdBinding.Frames(1), out _));
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A PCM pool of two slots and one segment
    /// </summary>
    private static PoolLayout PcmLayout() => new PoolLayout(
        new SlotCount(2), new StorageBytes(64), new SegmentCount(1), new RecordCount(1), new RecordCount(4),
        new FactCount(1), new FactCount(1));

    /// <summary>
    /// A 48 kHz PCM binding of <paramref name="endpoint"/>
    /// </summary>
    private static OutputBinding PcmBinding(ulong endpoint)
    {
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        return OutputBinding.Pcm(new LuxHPA.Player.Domain.PcmBinding(new EndpointEpoch(endpoint), rate));
    }

    /// <summary>
    /// A 48 kHz, 20-bit PCM segment of playback epoch 1
    /// </summary>
    private static SegmentDescriptor PcmDescriptor(ulong id)
    {
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        Assert.Null(ValidBits.Create(20, out ValidBits bits));
        return new SegmentDescriptor(
            new SegmentId(id), new PlaybackEpoch(1), new CanonicalPcmFormat(rate, bits));
    }

    /// <summary>
    /// A DoP binding of <paramref name="endpoint"/> at the lowest DSD rate
    /// </summary>
    private static BitstreamBinding BitstreamBinding(ulong endpoint)
    {
        Assert.Null(DsdBitRate.Create(16_000, out DsdBitRate bitrate));
        Assert.True(LuxHPA.Player.Domain.BitstreamBinding.TryCreate(
            new EndpointEpoch(endpoint), BitstreamMode.Dop, bitrate, 1_000, out BitstreamBinding binding));
        return binding;
    }

    /// <summary>
    /// Render limits of the tests
    /// </summary>
    private static RenderLimits RenderLimits() => new RenderLimits(new PcmFrames(2), new RecordCount(4), new DsdBits(128));

    /// <summary>
    /// Command <paramref name="sequence"/> of playback epoch 1
    /// </summary>
    private static OrderedControl Command(ulong sequence, OrderedAction action) => CommandFor(1, sequence, action);

    /// <summary>
    /// Command <paramref name="sequence"/> of <paramref name="playback"/>, numbered after the Resume
    /// that releases the attached renderer
    /// </summary>
    private static OrderedControl CommandFor(ulong playback, ulong sequence, OrderedAction action) =>
        new OrderedControl(new PlaybackEpoch(playback), new CommandSeq(sequence + 1), action);

    /// <summary>
    /// Invalidation <paramref name="id"/>; a null <paramref name="cutoff"/> covers only the releasing
    /// Resume
    /// </summary>
    private static InvalidationRequest Request(ulong playback, ulong id, ulong endpoint, ulong? cutoff) =>
        new InvalidationRequest(new InvalidationSeq(id), new PlaybackEpoch(playback), new EndpointEpoch(endpoint),
            new CommandSeq(cutoff is { } sequence ? sequence + 1 : 0));

    /// <summary>
    /// A request for <paramref name="frames"/> PCM frames on endpoint 1
    /// </summary>
    private static PrepareRequest PcmRequest(PrepareMode mode, ulong frames) =>
        new PrepareRequest(PcmBinding(1), mode, OutputFrames.Pcm(new PcmFrames(frames)));

    #endregion
}
