// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Execution commands: atomic pause, ordinary commands replacing remaining work, and
/// scheduled start on the monotonic clock
/// </summary>
public sealed class ExecutionTests
{
    #region Public methods

    /// <summary>
    /// Execution commands apply atomically, and the remaining pause changes only when a batch
    /// is committed
    /// </summary>
    [Fact]
    public void ExecutionCommandsAreAtomicAndPauseResidueChangesOnlyOnCommit()
    {
        Assert.Null(OrdinaryLayout().Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Begin(ledger, producer, Descriptor(1, 1));
        Publish(producer, [new CanonicalPcmFrame(10, 10), new CanonicalPcmFrame(11, 11), new CanonicalPcmFrame(12, 12), new CanonicalPcmFrame(13, 13)]);
        Finish(producer, ProductionOutcome.Complete);

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(2), new RecordCount(8), new DsdBits(32)), out RenderStorage? storage));
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? attached));
        Rig renderer = Rig.Create(attached);
        Bind(renderer, 1);

        Assert.Null(renderer.Prepare(Request(1, PrepareMode.Content, 2), out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected pending audio batch");
        PreparedBatch batch = result.Batch.Pcm;
        BatchId audioId = batch.Plan.Id;
        CanonicalPcmFrame[] audioSamples = new[] { batch.Samples[0], batch.Samples[1] };
        PlanExecutionSnapshot audioExecution = batch.Plan.Execution;
        Assert.Equal(new CanonicalPcmFrame[] { new CanonicalPcmFrame(10, 10), new CanonicalPcmFrame(11, 11) }, audioSamples);
        Assert.Equal(ExecutionState.Running, audioExecution.State);
        Assert.Equal(new CommandSeq(0), audioExecution.Sequence);

        Assert.Null(renderer.SubmitExecution(Command(0, ExecutionAction.Hold)));
        Assert.Null(renderer.Prepare(Request(1, PrepareMode.Content, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected frozen audio suffix");
        PreparedBatch pending = result.Batch.Pcm;
        Assert.Equal(audioId, pending.Plan.Id);
        Assert.Equal(audioSamples, pending.Samples.ToArray());
        Assert.Equal(audioExecution, pending.Plan.Execution);
        Assert.Null(renderer.Commit(audioId, Binding(1), OutputFrames.Pcm(new PcmFrames(2)), out _));

        Assert.Null(renderer.Prepare(Request(1, PrepareMode.Content, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected held silence");
        batch = result.Batch.Pcm;
        BatchId holdId = batch.Plan.Id;
        PlanExecutionSnapshot holdState = batch.Plan.Execution;
        CanonicalPcmFrame holdSample = batch.Samples[0];
        Assert.Equal(ExecutionState.Held, holdState.State);
        Assert.Equal(new CommandSeq(1), holdState.Sequence);
        Assert.Equal(new CanonicalPcmFrame(0, 0), holdSample);
        Assert.Null(renderer.Commit(holdId, Binding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));

        Assert.Null(renderer.SubmitExecution(Command(1, ExecutionAction.PauseFor(Control(1, 2)))));
        Assert.Null(renderer.Prepare(Request(1, PrepareMode.Silence, 2), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected paused silence");
        batch = result.Batch.Pcm;
        BatchId pauseId = batch.Plan.Id;
        PlanExecutionSnapshot pauseState = batch.Plan.Execution;
        Assert.Equal(ExecutionState.Paused(new ControlFrames(2), Binding(1)), pauseState.State);
        Assert.Null(renderer.Commit(pauseId, Binding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.Equal(ExecutionState.Paused(new ControlFrames(1), Binding(1)), renderer.ExecutionSnapshot().State);

        Assert.Null(renderer.Prepare(Request(1, PrepareMode.Silence, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected immutable paused suffix");
        PreparedBatch samePause = result.Batch.Pcm;
        Assert.Equal(pauseId, samePause.Plan.Id);
        Assert.Equal(pauseState, samePause.Plan.Execution);
        Assert.Equal(new CanonicalPcmFrame[] { new CanonicalPcmFrame(0, 0) }, samePause.Samples.ToArray());
        Assert.Null(renderer.Commit(pauseId, Binding(1), OutputFrames.Pcm(new PcmFrames(0)), out _));
        Assert.Null(renderer.Prepare(Request(1, PrepareMode.Silence, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected paused zero-commit retry");
        PreparedBatch retryPause = result.Batch.Pcm;
        Assert.Equal(pauseId, retryPause.Plan.Id);
        Assert.Null(renderer.InvalidateEndpoint(new EndpointEpoch(2)));
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(2)), renderer.Snapshot().Position.Content);
        Assert.Equal(0UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Equal(ExecutionState.Paused(new ControlFrames(1), Binding(1)), renderer.ExecutionSnapshot().State);
        Bind(renderer, 2);
        Assert.Null(renderer.Prepare(Request(2, PrepareMode.Silence, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected rebound paused silence");
        batch = result.Batch.Pcm;
        BatchId reboundId = batch.Plan.Id;
        PlanExecutionSnapshot reboundExecution = batch.Plan.Execution;
        CanonicalPcmFrame reboundSamples = batch.Samples[0];
        Assert.NotEqual(pauseId, reboundId);
        Assert.Equal(ExecutionState.Paused(new ControlFrames(1), Binding(1)), reboundExecution.State);
        Assert.Equal(new CanonicalPcmFrame(0, 0), reboundSamples);
        Assert.Null(renderer.Commit(reboundId, Binding(2), OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.Equal(ExecutionState.Running, renderer.ExecutionSnapshot().State);

        Assert.Null(renderer.SubmitExecution(Command(2, ExecutionAction.PauseFor(Control(2, 0)))));
        Assert.Null(renderer.Prepare(Request(2, PrepareMode.Silence, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected zero-pause resume silence");
        batch = result.Batch.Pcm;
        BatchId resumeId = batch.Plan.Id;
        PlanExecutionSnapshot resumeExecution = batch.Plan.Execution;
        Assert.Equal(ExecutionState.Running, resumeExecution.State);
        Assert.Null(renderer.Commit(resumeId, Binding(2), OutputFrames.Pcm(new PcmFrames(1)), out _));
        Assert.Equal(
            ControlError.Of(ControlErrorKind.StaleSequence), renderer.SubmitExecution(Command(0, ExecutionAction.Resume)));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A skip uses one FIFO frontier, and a later ordinary command replaces its remaining work
    /// </summary>
    [Fact]
    public void SkipUsesOneFifoFrontierAndOrdinaryCommandsReplaceRemainingWork()
    {
        Assert.Null(Layout([6, 2, 3, 6, 12, 3, 3]).Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Begin(ledger, producer, Descriptor(10, 1));
        Publish(producer, [new CanonicalPcmFrame(10, 10), new CanonicalPcmFrame(11, 11)]);
        Publish(producer, [new CanonicalPcmFrame(12, 12), new CanonicalPcmFrame(13, 13)]);
        Publish(producer, [new CanonicalPcmFrame(14, 14), new CanonicalPcmFrame(15, 15)]);
        Finish(producer, ProductionOutcome.Complete);

        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(2), new RecordCount(8), new DsdBits(32)), out RenderStorage? storage));
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? attached));
        Rig renderer = Rig.Create(attached);
        Bind(renderer, 1);
        Assert.Null(renderer.SubmitExecution(Command(0, ExecutionAction.Skip(Control(1, 99)))));
        Assert.Null(renderer.Prepare(Request(1, PrepareMode.Content, 8), out PrepareResult result));
        Assert.Equal(PrepareOutcome.Deferred, result.Outcome);
        Assert.Equal(
            ExecutionState.Skipping(new ControlFrames(99), new ControlFrames(2), Binding(1)),
            renderer.ExecutionSnapshot().State);

        Begin(ledger, producer, Descriptor(11, 1));
        Publish(producer, [new CanonicalPcmFrame(200, 200), new CanonicalPcmFrame(201, 201)]);
        Finish(producer, ProductionOutcome.Complete);

        SkipResult? completedSkip = null;
        for (int turn = 0; turn < 128; turn++)
        {
            if (turn % 2 == 0)
                Assert.Null(renderer.Service(out _));
            Assert.Null(renderer.Prepare(Request(1, PrepareMode.Content, 8), out result));
            Assert.Equal(PrepareOutcome.Deferred, result.Outcome);
            if (renderer.ExecutionSnapshot().LastSkip is { } skipResult)
            {
                completedSkip = skipResult;
                break;
            }
        }
        Assert.True(completedSkip.HasValue, "skip must finish at its acquired frontier");
        SkipResult completed = completedSkip.Value;
        Assert.Equal(new ControlFrames(99), completed.Requested);
        Assert.Equal(new ControlFrames(6), completed.Advanced);
        Assert.Equal(Binding(1), completed.Origin);
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(6)), renderer.Snapshot().Position.Content);
        Assert.Equal(0UL, renderer.Snapshot().Position.AcceptedTransport.Count);

        Assert.Null(renderer.SubmitExecution(Command(2, ExecutionAction.Skip(Control(1, 10)))));
        Assert.Null(renderer.SubmitExecution(Command(3, ExecutionAction.Hold)));
        Assert.Null(renderer.Prepare(Request(1, PrepareMode.Silence, 1), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected replacement hold batch");
        BatchId holdId = result.Batch.Pcm.Plan.Id;
        PlanExecutionSnapshot holdExecution = result.Batch.Pcm.Plan.Execution;
        Assert.Equal(ExecutionState.Held, holdExecution.State);
        Assert.Equal(new CommandSeq(3), renderer.ExecutionSnapshot().LastSkip!.Value.Sequence);
        Assert.Equal(new ControlFrames(0), renderer.ExecutionSnapshot().LastSkip!.Value.Advanced);
        Assert.Equal(Binding(1), renderer.ExecutionSnapshot().LastSkip!.Value.Origin);
        Assert.Null(renderer.Commit(holdId, Binding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));

        Assert.Null(renderer.SubmitExecution(Command(4, ExecutionAction.Resume)));
        SegmentDescriptor? kind = null;
        CanonicalPcmFrame[]? samples = null;
        for (int index = 0; index < 64; index++)
        {
            Assert.Null(renderer.Prepare(Request(1, PrepareMode.Content, 2), out result));
            if (result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd)
            {
                PreparedBatch batch = result.Batch.Pcm;
                kind = batch.Plan.Content;
                samples = [batch.Samples[0], batch.Samples[1]];
                break;
            }
            Assert.True(
                result.Outcome == PrepareOutcome.Deferred || result.Outcome == PrepareOutcome.AwaitingInput,
                $"expected ordinary B after skip replacement, got {result.Outcome}");
            Assert.Null(renderer.Service(out _));
        }
        Assert.True(samples is not null, "published after the skip snapshot must remain renderable");
        Assert.True(kind is { } content && content.Id == new SegmentId(11));
        Assert.Equal(new CanonicalPcmFrame[] { new CanonicalPcmFrame(200, 200), new CanonicalPcmFrame(201, 201) }, samples);
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Wire deadlines resolve to the monotonic millisecond they name, across the wrap of the
    /// 32-bit counter, and half a wrap away is ambiguous
    /// </summary>
    [Fact]
    public void WireDeadlinesResolveOnTheMonotonicClock()
    {
        // 123_456_789 ns is 1_234_567 ticks of 100 ns; the 89 ns below one tick leave the
        // millisecond floor, and so every expected value, unchanged
        MonotonicTime now = new MonotonicTime(5_123_456_789);
        WireJiffies wireDeadline = new WireJiffies(unchecked(now.WireJiffies().Value + 3));
        Assert.Null(wireDeadline.ResolveDeadline(now, out MonotonicTime resolved));
        Assert.Equal(new MonotonicTime(5_126_000_000), resolved);
        Assert.Equal(DeadlineError.Ambiguous, new WireJiffies(0x8000_0000).ResolveDeadline(new MonotonicTime(0), out _));
        MonotonicTime wrappedNow = new MonotonicTime(((ulong)uint.MaxValue + 1) * 1_000_000);
        Assert.Null(new WireJiffies(uint.MaxValue).ResolveDeadline(wrappedNow, out resolved));
        Assert.Equal(wrappedNow, resolved);
    }

    /// <summary>
    /// A scheduled start plays silence until the observed time reaches the deadline, keeps the
    /// planned batch immutable, refuses time going back, and survives an invalidation whose
    /// cutoff persists
    /// </summary>
    [Fact]
    public void ScheduledStartUsesObservedMonotonicTimeAndPersistentCutoff()
    {
        MonotonicTime now = new MonotonicTime(5_123_456_789);
        Assert.Null(OrdinaryLayout().Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Begin(ledger, producer, Descriptor(30, 1));
        Publish(producer, [new CanonicalPcmFrame(7, 7), new CanonicalPcmFrame(8, 8)]);
        Finish(producer, ProductionOutcome.Complete);
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(4), new RecordCount(8), new DsdBits(32)), out RenderStorage? storage));
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? attached));
        Rig renderer = Rig.Create(attached);
        Bind(renderer, 1);
        MonotonicTime deadline = now.CheckedAdd(20_834)!.Value;
        Assert.Null(renderer.SubmitExecution(Command(0, ExecutionAction.StartAt(deadline))));
        Assert.Null(renderer.PrepareAt(Request(1, PrepareMode.Content, 4), now, out PrepareResult result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected scheduled silence");
        PreparedBatch batch = result.Batch.Pcm;
        Assert.Null(batch.Plan.Content);
        BatchId silenceId = batch.Plan.Id;
        PlanExecutionSnapshot silenceExecution = batch.Plan.Execution;
        CanonicalPcmFrame silenceSample = batch.Samples[0];
        Assert.Equal(ExecutionState.Scheduled(deadline), silenceExecution.State);
        Assert.Equal(new CommandSeq(1), silenceExecution.Sequence);
        Assert.Equal(new CanonicalPcmFrame(0, 0), silenceSample);

        Assert.Null(renderer.PrepareAt(
            Request(1, PrepareMode.Content, 4), deadline.CheckedAdd(1_000_000)!.Value,
            out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected immutable expired silence");
        PreparedBatch immutable = result.Batch.Pcm;
        Assert.Equal(silenceId, immutable.Plan.Id);
        Assert.Equal(silenceExecution, immutable.Plan.Execution);
        Assert.Equal(new CanonicalPcmFrame[] { new CanonicalPcmFrame(0, 0) }, immutable.Samples.ToArray());
        Assert.Null(renderer.Commit(silenceId, Binding(1), OutputFrames.Pcm(new PcmFrames(1)), out _));
        RenderSnapshot beforeBackwards = renderer.Snapshot();
        Assert.Equal(RenderError.BackwardsTime, renderer.PrepareAt(Request(1, PrepareMode.Content, 1), now, out _));
        Assert.Equal(beforeBackwards.Position.Content, renderer.Snapshot().Position.Content);
        Assert.Equal(beforeBackwards.Position.AcceptedTransport, renderer.Snapshot().Position.AcceptedTransport);
        Assert.Equal(beforeBackwards.Position.Segment, renderer.Snapshot().Position.Segment);
        Assert.Equal(beforeBackwards.StagedRemaining, renderer.Snapshot().StagedRemaining);

        Assert.Null(renderer.QueueExecution(Command(4, ExecutionAction.Hold)));
        Assert.Null(renderer.Invalidate(new PlaybackEpoch(1), new EndpointEpoch(2), new CommandSeq(6)));
        Assert.Equal(ExecutionState.Scheduled(deadline), renderer.ExecutionSnapshot().State);
        Bind(renderer, 2);
        Assert.Equal(
            ControlError.Of(ControlErrorKind.StaleSequence), renderer.SubmitExecution(Command(5, ExecutionAction.Resume)));
        Assert.Null(renderer.PrepareAt(
            Request(2, PrepareMode.Content, 1), deadline.CheckedAdd(1_000_000)!.Value,
            out result));
        Assert.True(
            result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected content after observed deadline");
        PreparedBatch content = result.Batch.Pcm;
        Assert.True(content.Plan.Content is { } value && value.Id == new SegmentId(30));
        Assert.Equal(new CanonicalPcmFrame[] { new CanonicalPcmFrame(7, 7) }, content.Samples.ToArray());
        Assert.Equal(ExecutionState.Running, renderer.ExecutionSnapshot().State);
        Assert.Null(renderer.SubmitExecution(Command(6, ExecutionAction.Resume)));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A PCM skip after an Opus epoch on the same pool cell ends at the audio queued when it applied: the promise of
    /// the Opus producer, which its epoch ended short of, does not carry over to the PCM segment reusing the cell
    /// </summary>
    [Fact]
    public void PcmSkipAfterAnOpusEpochOnTheSameCellEndsAtTheQueuedAudio()
    {
        Assert.Null(OrdinaryLayout().Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        PrepareResult result;
        bool released = false;
        SkipResult? completedSkip = null;

        // The Opus epoch promises the units its blocks declare and ends after two of them
        Assert.Null(ledger.TryAdmit(Descriptor(1, 1), out AdmissionTicket? opus));
        SegmentHandle opusHandle = opus.Handle;
        Assert.Null(producer.Begin(opus));
        Assert.Null(producer.Promise(960));
        Publish(producer, [new CanonicalPcmFrame(1, 1), new CanonicalPcmFrame(2, 2)]);
        Finish(producer, ProductionOutcome.Complete);
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(2), new RecordCount(8), new DsdBits(32)), out RenderStorage? storage));
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? attached));
        Rig renderer = Rig.Create(attached);
        Bind(renderer, 1);
        Assert.Null(renderer.Prepare(Request(1, PrepareMode.Content, 2), out result));
        Assert.True(result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd, "expected the Opus audio");
        Assert.Null(renderer.Commit(result.Batch.Pcm.Plan.Id, Binding(1), OutputFrames.Pcm(new PcmFrames(2)), out _));
        Assert.Null(renderer.InvalidatePlayback(new PlaybackEpoch(2)));
        for (int turn = 0; turn < 64 && !released; turn++)
        {
            Assert.Null(renderer.Service(out _));
            released = ledger.PollOne().Released == opusHandle;
        }
        Assert.True(released, "the Opus segment must be released");

        // The PCM epoch takes the same cell, and a skip past its queued audio applies
        Assert.Null(ledger.TryAdmit(Descriptor(2, 2), out AdmissionTicket? pcm));
        Assert.Equal(opusHandle.Index, pcm.Handle.Index);
        Assert.Null(producer.Begin(pcm));
        Publish(producer, [new CanonicalPcmFrame(3, 3), new CanonicalPcmFrame(4, 4)]);
        Assert.Null(renderer.SubmitExecution(new ExecutionCommand(new PlaybackEpoch(2), new CommandSeq(10), ExecutionAction.Resume)));
        Assert.Null(renderer.SubmitExecution(
            new ExecutionCommand(new PlaybackEpoch(2), new CommandSeq(11), ExecutionAction.Skip(Control(1, 99)))));
        for (int turn = 0; turn < 128 && completedSkip is null; turn++)
        {
            Assert.Null(renderer.Service(out _));
            Assert.Null(renderer.Prepare(Request(1, PrepareMode.Content, 2), out result));
            completedSkip = renderer.ExecutionSnapshot().LastSkip;
        }
        Assert.True(completedSkip.HasValue, "the skip must end at the audio queued when it applied");
        Assert.Equal(new ControlFrames(2), completedSkip.Value.Advanced);

        // Audio that arrives after the skip ended plays
        Publish(producer, [new CanonicalPcmFrame(5, 5), new CanonicalPcmFrame(6, 6)]);
        Finish(producer, ProductionOutcome.Complete);
        CanonicalPcmFrame[]? samples = null;
        for (int turn = 0; turn < 64 && samples is null; turn++)
        {
            Assert.Null(renderer.Service(out _));
            Assert.Null(renderer.Prepare(Request(1, PrepareMode.Content, 2), out result));
            if (result.Outcome == PrepareOutcome.Batch && !result.Batch.IsDsd && result.Batch.Pcm.Plan.Content is not null)
                samples = result.Batch.Pcm.Samples.ToArray();
        }
        Assert.Equal(new CanonicalPcmFrame[] { new CanonicalPcmFrame(5, 5), new CanonicalPcmFrame(6, 6) }, samples);
        renderer.Dispose();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A PCM layout from its seven counts, in constructor order, with slot sizes in frames
    /// </summary>
    private static PoolLayout Layout(ulong[] values) => new PoolLayout(
        new SlotCount(values[0]), new StorageBytes(values[1] * 8), new SegmentCount(values[2]),
        new RecordCount(values[3]),
        new RecordCount(values[4]), new FactCount(values[5]), new FactCount(values[6]));

    /// <summary>
    /// A layout of four slots and four segments
    /// </summary>
    private static PoolLayout OrdinaryLayout() => Layout([4, 4, 4, 4, 12, 4, 4]);

    /// <summary>
    /// A 48 kHz, 20-bit PCM segment of <paramref name="playback"/>
    /// </summary>
    private static SegmentDescriptor Descriptor(ulong id, ulong playback)
    {
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        Assert.Null(ValidBits.Create(20, out ValidBits bits));
        return new SegmentDescriptor(
            new SegmentId(id), new PlaybackEpoch(playback), new CanonicalPcmFormat(rate, bits));
    }

    /// <summary>
    /// Admits <paramref name="descriptor"/> and begins its production
    /// </summary>
    private static void Begin(AdmissionLedger ledger, PoolProducer producer, SegmentDescriptor descriptor)
    {
        Assert.Null(ledger.TryAdmit(descriptor, out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
    }

    /// <summary>
    /// Publishes <paramref name="frames"/> as one block
    /// </summary>
    private static void Publish(PoolProducer producer, ReadOnlySpan<CanonicalPcmFrame> frames)
    {
        Assert.Null(producer.Acquire(out AudioWriteLease lease));
        Assert.False(lease.IsDsd, "PCM descriptor acquired DSD lease");
        PcmProducerLease pcm = lease.Pcm;
        Assert.True(pcm.TryWriteFrames(new PcmFrames(0), frames));
        Assert.Null(pcm.Publish(new PcmFrames((ulong)frames.Length)));
    }

    /// <summary>
    /// Ends production with <paramref name="outcome"/>
    /// </summary>
    private static void Finish(PoolProducer producer, ProductionOutcome outcome) => Assert.Null(producer.Finish(outcome));

    /// <summary>
    /// Binds the renderer to <paramref name="endpoint"/>
    /// </summary>
    private static void Bind(Rig renderer, ulong endpoint) => Assert.Null(renderer.BindEndpoint(Binding(endpoint)));

    /// <summary>
    /// A 48 kHz PCM binding of <paramref name="endpoint"/>
    /// </summary>
    private static OutputBinding Binding(ulong endpoint)
    {
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        return OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(endpoint), rate));
    }

    /// <summary>
    /// A request for <paramref name="frames"/> PCM frames on <paramref name="endpoint"/>
    /// </summary>
    private static PrepareRequest Request(ulong endpoint, PrepareMode mode, ulong frames) =>
        new PrepareRequest(Binding(endpoint), mode, OutputFrames.Pcm(new PcmFrames(frames)));

    /// <summary>
    /// A count of <paramref name="frames"/> PCM frames on <paramref name="endpoint"/>
    /// </summary>
    private static FrameControl Control(ulong endpoint, ulong frames)
    {
        Assert.True(FrameControl.TryCreate(Binding(endpoint), OutputFrames.Pcm(new PcmFrames(frames)), out FrameControl control));
        return control;
    }

    /// <summary>
    /// Command <paramref name="sequence"/> of playback epoch 1, numbered after the Resume that
    /// releases the attached renderer
    /// </summary>
    private static ExecutionCommand Command(ulong sequence, ExecutionAction action) =>
        new ExecutionCommand(new PlaybackEpoch(1), new CommandSeq(sequence + 1), action);

    #endregion
}
