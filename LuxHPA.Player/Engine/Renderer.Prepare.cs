// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

internal sealed partial class Renderer
{
    #region Public methods

    /// <summary>
    /// Checks a prepare request against the binding, the time and its frame count
    /// </summary>
    public RenderError? PreflightPrepare(PrepareRequest request, MonotonicTime now)
    {
        if (!request.Binding.Validate(request.Frames))
            return RenderError.Unit;
        if (request.Binding.Endpoint != this._position.Snapshot.Endpoint)
            return RenderError.BindingEpoch;
        if (this._binding is { } bound && bound != request.Binding)
            return RenderError.BindingConflict;
        // Reject a time earlier than the last one before touching diagnostics or applying a queued command: all
        // times come from one control clock
        if (this._lastNow is { } last && now < last)
            return RenderError.BackwardsTime;
        if (request.Frames.Count == 0)
            return RenderError.ZeroRequest;
        return null;
    }

    /// <summary>
    /// Prepares a batch for <paramref name="request"/> at <paramref name="now"/>. Every successful prepare is
    /// accounted in the storage's underruns; a refused one leaves the storage as it was.
    /// </summary>
    public RenderError? PrepareControlled(PrepareRequest request, MonotonicTime now, out PrepareResult result)
    {
        RenderError? error = this.PrepareBatch(request, now, out result);
        if (error is null)
            this._storage.Underruns.Record(request, result);
        return error;
    }

    /// <summary>
    /// Commits <paramref name="count"/> output frames of the active batch, which must be <paramref name="batch"/> on
    /// <paramref name="target"/>
    /// </summary>
    public CommitError? Commit(BatchId batch, OutputBinding target, OutputFrames count, out CommitResult result)
    {
        result = default;
        if (!target.Validate(count))
            return CommitError.Unit;
        if (this._binding != target)
            return CommitError.Binding;
        if (target.AsBitstream is { } bitstream)
            return this.CommitDsd(batch, bitstream, count.Count, out result);
        return this.CommitPcm(batch, target, count, out result);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Prepares a batch: applies the execution state and a deferred boundary, drives housekeeping, returns the active
    /// batch when there is one, steps the format delay, then builds a DSD or PCM batch of content or silence
    /// </summary>
    private RenderError? PrepareBatch(PrepareRequest request, MonotonicTime now, out PrepareResult result)
    {
        result = default;
        if (this.PreflightPrepare(request, now) is { } refused)
            return refused;
        if (this._binding is not { } bound)
        {
            result = PrepareResult.Of(PrepareOutcome.Unbound);
            return null;
        }
        WorkProgress work = default(WorkProgress);
        this._skipAdvanced = false;
        this._lastNow = now;
        bool content = request.Mode == PrepareMode.Content;
        if (content && !this.AnyActive && this.ReleaseContent(bound, now, out content) is { } startError)
            return startError;
        bool skipping = content && this._execution.Kind == ExecutionStateKind.Skipping;
        // Retry a boundary deferred by the previous call before ingesting, so ingestion cannot keep taking its record
        // credit. Service publishes no boundaries.
        if (content && !this.AnyActive && this._pendingBoundary is { } pending)
        {
            if (this.InvalidHandle(pending))
            {
                this._pendingBoundary = null;
            }
            else
            {
                if (this.Boundary(pending, ref work, now, out bool reached) is { } error)
                    return error;
                if (!reached)
                {
                    result = PrepareResult.Of(PrepareOutcome.Deferred);
                    return null;
                }
            }
        }
        RenderError? driven = this.Drive(ref work, skipping);
        if (skipping && driven == RenderError.FuturePlaybackEpoch)
            this.FinishSkip();
        if (driven is { } failure)
            return failure;
        if (this.ActiveInvalid())
        {
            // A cancellation may have become visible while ingesting End: hold back a batch known to read a cancelled
            // segment
            result = PrepareResult.Of(PrepareOutcome.Deferred);
            return null;
        }
        if (this._active is { } staged)
        {
            result = PrepareResult.FromBatch(PreparedAudioBatch.FromPcm(this._staging.View(staged)));
            return null;
        }
        if (this._activeDsd is not null)
            return this.DsdView(out result);
        if (skipping && work.Deferred)
        {
            // The pool held back a queued record: resume ingesting next call, so the skip waits for the whole data
            result = PrepareResult.Of(PrepareOutcome.Deferred);
            return null;
        }
        if (skipping && this._timeline.Ready == 0 && this._timeline.ReadyDsd == 0 && this.SkipWindowClosed)
        {
            this.FinishSkip();
            result = PrepareResult.Of(PrepareOutcome.Deferred);
            return null;
        }
        ulong? transitionFrames = null;
        if (content)
        {
            if (this.StepFormatDelay(bound, skipping, now, ref work, out transitionFrames, out bool settled, out result) is { } delayError)
                return delayError;
            if (settled)
                return null;
            content = transitionFrames is null;
        }
        if (bound.AsBitstream is { } bitstream)
            return this.PrepareDsd(request, bitstream, now, content, skipping, transitionFrames, ref work, out result);
        return this.PreparePcm(request, bound.AsPcm!.Value, now, content, skipping, transitionFrames, ref work, out result);
    }

    /// <summary>
    /// Whether the execution state lets content play: held and paused play silence, and a scheduled start begins
    /// running once the silence up to its deadline, rounded down, is under one frame
    /// </summary>
    private RenderError? ReleaseContent(OutputBinding bound, MonotonicTime now, out bool released)
    {
        released = true;
        switch (this._execution.Kind)
        {
            case ExecutionStateKind.Held:
            case ExecutionStateKind.Paused:
                released = false;
                break;
            case ExecutionStateKind.Scheduled:
            {
                bool start = now >= this._execution.Deadline;
                if (!start)
                {
                    if (ScheduledSilence(this._execution.Deadline, now, bound.ClientRate, ulong.MaxValue, out ulong silence) is { } error)
                        return error;
                    start = silence == 0;
                }
                if (start)
                    this._execution = ExecutionState.Running;
                else
                    released = false;
                break;
            }
            case ExecutionStateKind.Running:
            case ExecutionStateKind.Skipping:
                break;
        }
        return null;
    }

    /// <summary>
    /// Steps the format delay of the front segment: silence before the change, the format asked of the output, then
    /// silence after it once a new endpoint is bound. A skip stops at a format change: the delay silence is not source
    /// content, and its Pre and Post halves play in full.
    /// </summary>
    /// <param name="bound">The bound output</param>
    /// <param name="skipping">A skip is running</param>
    /// <param name="now">Time of the prepare</param>
    /// <param name="work">Progress of the prepare</param>
    /// <param name="transitionFrames">Frames of delay silence to play now; null when content plays</param>
    /// <param name="settled">The prepare ends with <paramref name="result"/></param>
    /// <param name="result">The outcome when <paramref name="settled"/></param>
    private RenderError? StepFormatDelay(
        OutputBinding bound, bool skipping, MonotonicTime now, scoped ref WorkProgress work, out ulong? transitionFrames,
        out bool settled, out PrepareResult result)
    {
        transitionFrames = null;
        settled = false;
        result = default;
        bool incompatible = this._timeline.Head is { } head && this._timeline.Tracks[head].Live
            && !Compatible(bound, this._timeline.Tracks[head].Handle.Descriptor.Format);
        if (skipping && (this._formatDelay is not null || incompatible))
        {
            this.FinishSkip();
            result = PrepareResult.Of(PrepareOutcome.Deferred);
            settled = true;
            return null;
        }
        SegmentHandle? front = null;
        if (this._timeline.Head is { } frontIndex && this._timeline.Tracks[frontIndex].Live)
        {
            ref Track track = ref this._timeline.Tracks[frontIndex];
            if (track.Produced > track.Consumed && !this.InvalidHandle(track.Handle))
                front = track.Handle;
        }
        if (this._formatDelay is { } stale && stale.Segment != front)
            this._formatDelay = null;
        if (front is not { } handle || (this._formatDelay is null && Compatible(bound, handle.Descriptor.Format)))
            return null;
        CanonicalAudioFormat required = handle.Descriptor.Format;
        if (this._formatDelay is null)
        {
            // Within one output mode an incompatible format is a rate change. A switch between PCM and bitstream
            // takes the DSD delay, even when it is zero. The first segment qualifies too when the bound endpoint
            // does not fit it.
            uint millis = bound.IsBitstream != required.IsDsd ? this._delays.DsdMs : this._delays.RateMs;
            // The delay plays in two halves, before and after the format change
            this._formatDelay = new FormatDelay(handle, bound, null, millis, DelayPhase.Pre, (ulong)bound.ClientRate * millis / 2000);
        }
        FormatDelay delay = this._formatDelay.Value;
        if (delay.Phase == DelayPhase.Pre && !SameOutputFormat(bound, delay.Old))
            return RenderError.BindingConflict;
        if (delay.Phase == DelayPhase.Pre && delay.Remaining != 0)
        {
            transitionFrames = delay.Remaining;
            return null;
        }
        if (delay.Phase == DelayPhase.Pre)
        {
            delay = delay with { Phase = DelayPhase.FormatRequired };
            this._formatDelay = delay;
        }
        if (delay.Phase == DelayPhase.FormatRequired)
        {
            if (!Compatible(bound, required))
            {
                result = PrepareResult.FormatRequired(required);
                settled = true;
                return null;
            }
            // Post starts only once a new endpoint is actually bound
            if (bound.Endpoint == delay.Old.Endpoint)
                return RenderError.BindingConflict;
            ulong remaining = (ulong)bound.ClientRate * delay.Millis / 2000;
            if (this.Boundary(handle, ref work, now, out bool reached) is { } error)
                return error;
            if (!reached)
            {
                result = PrepareResult.Of(PrepareOutcome.Deferred);
                settled = true;
                return null;
            }
            delay = delay with { Phase = DelayPhase.Post, Post = bound, Remaining = remaining };
            this._formatDelay = delay;
        }
        if (delay.Post is not { } post || !SameOutputFormat(bound, post))
            return RenderError.BindingConflict;
        if (delay.Remaining != 0)
            transitionFrames = delay.Remaining;
        else
            this._formatDelay = null;
        return null;
    }

    /// <summary>
    /// Bounds a batch of <paramref name="frames"/> by the delay silence to play, a pause, the rest of a skip, or the
    /// silence up to a scheduled start at <paramref name="rate"/>
    /// </summary>
    private RenderError? LimitFrames(
        ulong frames, ulong? transitionFrames, bool skipping, PrepareMode mode, MonotonicTime now, uint rate, out ulong limited)
    {
        limited = frames;
        if (transitionFrames is { } delayFrames)
            limited = Math.Min(limited, delayFrames);
        switch (this._execution.Kind)
        {
            case ExecutionStateKind.Paused:
                limited = Math.Min(limited, this._execution.Remaining.Value);
                break;
            case ExecutionStateKind.Skipping:
                if (skipping)
                    limited = Math.Min(limited, this._execution.Requested.Value - this._execution.Advanced.Value);
                break;
            case ExecutionStateKind.Scheduled:
                if (mode == PrepareMode.Content && ScheduledSilence(this._execution.Deadline, now, rate, limited, out limited) is { } error)
                    return error;
                break;
            case ExecutionStateKind.Running:
            case ExecutionStateKind.Held:
                break;
        }
        return null;
    }

    /// <summary>
    /// The outcome when the front holds no content to stage: a skip defers, and ends once its window is closed;
    /// otherwise the renderer defers when the pool held work back, reports the drained stream, or awaits input
    /// </summary>
    private PrepareResult NothingReady(bool skipping, bool deferred, bool drained)
    {
        if (skipping)
        {
            if (this.SkipWindowClosed)
                this.FinishSkip();
            return PrepareResult.Of(PrepareOutcome.Deferred);
        }
        return PrepareResult.Of(deferred ? PrepareOutcome.Deferred : drained ? PrepareOutcome.Drained : PrepareOutcome.AwaitingInput);
    }

    /// <summary>
    /// A DSD batch of content from the edge and the front block, of delay silence, or of DSD silence; a skip advances
    /// over it without output frames
    /// </summary>
    private RenderError? PrepareDsd(
        PrepareRequest request, BitstreamBinding bitstream, MonotonicTime now, bool content, bool skipping, ulong? transitionFrames,
        scoped ref WorkProgress work, out PrepareResult result)
    {
        result = default;
        ulong quantum = bitstream.Mode.Quantum;
        ulong limit = this._limits.BitstreamBatchBits.Value / quantum;
        ulong frames = skipping ? limit : Math.Min(request.Frames.Count, limit);
        if (this.LimitFrames(frames, transitionFrames, skipping, request.Mode, now, bitstream.ClientRate, out frames) is { } limitError)
            return limitError;
        DsdSelection selection = default;
        if (content)
        {
            if (this.SelectDsd(skipping, quantum, now, ref frames, ref work, out selection, out bool settled, out result) is { } selectError)
                return selectError;
            if (settled)
                return null;
        }
        if (frames == 0)
            return RenderError.ZeroRequest;
        if (this.IssueBatch(out BatchId id) is { } exhausted)
            return exhausted;
        DsdSegmentDescriptor? kind = selection.Segment is { } segment ? segment.Descriptor.AsDsd : null;
        DsdBatchPlan plan = new DsdBatchPlan(
            id, this._position.Snapshot.Playback, bitstream, kind, bitstream.Frames(frames), new DsdBits(selection.Valid),
            // DSD stays at full scale, except volume 0 when the player outputs silence
            this.PlayerSilence, this._storage.DopPhase, new PlanExecutionSnapshot(this._execution, this._lastApplied),
            this._position.Snapshot.Content);
        ActiveDsdBatch batch = new ActiveDsdBatch(
            plan, selection.Segment, selection.LogicalStart, selection.First, selection.Second, 0, transitionFrames is not null);
        if (skipping)
            return this.SkipDsd(batch, frames, out result);
        this._activeDsd = batch;
        return this.DsdView(out result);
    }

    /// <summary>
    /// Picks the DSD spans of the front segment for a batch of at most <paramref name="frames"/>: whole frames of the
    /// front block, or the edge, bridged with the next block when it holds under one frame. A block tail under one
    /// frame moves into the edge first. The boundary is reported before the first content is staged.
    /// </summary>
    /// <param name="skipping">A skip is running</param>
    /// <param name="quantum">Bits per channel of one output frame</param>
    /// <param name="now">Time of the prepare</param>
    /// <param name="frames">The batch size, reduced to the frames the spans hold</param>
    /// <param name="work">Progress of the prepare</param>
    /// <param name="selection">The spans picked</param>
    /// <param name="settled">The prepare ends with <paramref name="result"/></param>
    /// <param name="result">The outcome when <paramref name="settled"/></param>
    private RenderError? SelectDsd(
        bool skipping, ulong quantum, MonotonicTime now, scoped ref ulong frames, scoped ref WorkProgress work, out DsdSelection selection,
        out bool settled, out PrepareResult result)
    {
        selection = default;
        settled = true;
        result = default;
        if (this._timeline.Head is not { } index)
        {
            result = this.NothingReady(skipping, work.Deferred, this._timeline.ObservedEnd);
            return null;
        }
        ref Track track = ref this._timeline.TrackAt(index);
        if (this.InvalidHandle(track.Handle) || track.Discarding)
        {
            result = PrepareResult.Of(PrepareOutcome.Deferred);
            return null;
        }
        if (track.Produced == track.Consumed)
        {
            result = this.NothingReady(skipping, work.Deferred, false);
            return null;
        }
        if (track.Handle.Descriptor.AsDsd is null)
            return RenderError.PoolState;
        SegmentHandle segment = track.Handle;
        ulong logicalStart = track.Consumed;
        DsdSpan? first = null;
        DsdSpan? second = null;
        ulong valid = 0;
        bool edgeLive = this._edge.Segment == segment && this._edge.Consumed < this._edge.Valid;
        if (!edgeLive && track.First is { } nodeIndex)
        {
            ref AudioNode node = ref this._timeline.NodeAt(nodeIndex);
            ulong remaining = node.Used - node.Offset;
            if (remaining >= quantum)
            {
                frames = Math.Min(frames, remaining / quantum);
                if (frames > ulong.MaxValue / quantum)
                    return RenderError.Arithmetic;
                valid = frames * quantum;
                first = new DsdSpan(DsdSource.FromBlock(node.Block), node.Offset, valid);
            }
            else if (remaining != 0)
            {
                if (this.MoveTailToEdge(index, nodeIndex, segment, logicalStart, ref work, out bool moved) is { } edgeError)
                    return edgeError;
                if (!moved)
                {
                    result = PrepareResult.Of(PrepareOutcome.Deferred);
                    return null;
                }
            }
        }
        if (first is null && this._edge.Segment == segment)
        {
            ulong remaining = this._edge.Valid - this._edge.Consumed;
            if (remaining >= quantum)
            {
                frames = Math.Min(frames, remaining / quantum);
                if (frames > ulong.MaxValue / quantum)
                    return RenderError.Arithmetic;
                valid = frames * quantum;
                first = new DsdSpan(DsdSource.Edge(this._edge.Generation), this._edge.Consumed, valid);
            }
            else
            {
                frames = Math.Min(frames, 1);
                valid = remaining;
                first = new DsdSpan(DsdSource.Edge(this._edge.Generation), this._edge.Consumed, remaining);
                // The edge move above detached the track's first node: read the track as it is now
                if (track.First is { } bridgeIndex)
                {
                    ref AudioNode bridge = ref this._timeline.NodeAt(bridgeIndex);
                    ulong bridged = Math.Min(bridge.Used - bridge.Offset, quantum - valid);
                    second = new DsdSpan(DsdSource.FromBlock(bridge.Block), bridge.Offset, bridged);
                    valid += bridged;
                }
                if (valid < quantum)
                {
                    bool terminal = (track.End == ProductionOutcome.Complete || track.End == ProductionOutcome.Failed
                            || track.End == ProductionOutcome.Superseded)
                        && track.Produced - track.Consumed == valid;
                    if (!terminal)
                    {
                        result = this.NothingReady(skipping, work.Deferred, false);
                        return null;
                    }
                }
            }
        }
        if (first is null || valid == 0)
        {
            result = PrepareResult.Of(work.Deferred ? PrepareOutcome.Deferred : PrepareOutcome.AwaitingInput);
            return null;
        }
        if (this.Boundary(segment, ref work, now, out bool reached) is { } boundaryError)
            return boundaryError;
        if (!reached)
        {
            result = PrepareResult.Of(PrepareOutcome.Deferred);
            return null;
        }
        selection = new DsdSelection(segment, logicalStart, first, second, valid);
        settled = false;
        return null;
    }

    /// <summary>
    /// Copies the unconsumed tail (under 32 bits) of the track's first block into the edge and returns the block's
    /// slot, so the tail plays with the next block. The tail is copied before the slot goes back to the pool.
    /// </summary>
    /// <param name="index">The track</param>
    /// <param name="nodeIndex">Its first node, whose block holds the tail</param>
    /// <param name="segment">The track's segment</param>
    /// <param name="logicalStart">Bit position of the tail in the segment</param>
    /// <param name="work">Progress of the prepare, deferred when the pool cannot take the slot yet</param>
    /// <param name="moved">The tail is in the edge</param>
    private RenderError? MoveTailToEdge(
        int index, int nodeIndex, SegmentHandle segment, ulong logicalStart, scoped ref WorkProgress work, out bool moved)
    {
        moved = false;
        ref AudioNode node = ref this._timeline.NodeAt(nodeIndex);
        ulong remaining = node.Used - node.Offset;
        if (node.Offset > node.Used || this._edge.Segment is not null || remaining >= 32 || node.Offset % 8 != 0)
            return RenderError.PoolState;
        if (this._edge.Generation == ulong.MaxValue)
            return RenderError.BatchExhausted;
        ulong generation = this._edge.Generation + 1;
        RetainedBlockId block = node.Block;
        int offset = (int)(node.Offset / 8);
        int pairs = (int)((remaining + 7) / 8);
        Span<byte> raw = stackalloc byte[8];
        raw.Clear();
        if (this._receiver.ViewDsd(block, out DsdBlockView view) is not null || (offset + pairs) * 2 > view.Pairs.Length)
            return RenderError.PoolState;
        view.Pairs.Slice(offset * 2, pairs * 2).CopyTo(raw);
        if (PoolProgress(this._receiver.ReturnBlockToEdge(block, generation), out bool returned) is { } fatal)
            return fatal;
        if (!returned)
        {
            work.Deferred = true;
            return null;
        }
        // The writes below cannot fail
        raw.CopyTo(this._edge.Pairs);
        this._edge.Segment = segment;
        this._edge.LogicalStart = logicalStart;
        this._edge.Generation = generation;
        this._edge.Valid = remaining;
        this._edge.Consumed = 0;
        this._timeline.DetachEdgeNode(index, nodeIndex);
        moved = true;
        return null;
    }

    /// <summary>
    /// Advances a running skip over the content of <paramref name="batch"/>, <paramref name="frames"/> output frames,
    /// without output frames; the skip ends once complete, or once the timeline and the skip window are empty
    /// </summary>
    private RenderError? SkipDsd(ActiveDsdBatch batch, ulong frames, out PrepareResult result)
    {
        result = default;
        if (this._execution.Kind != ExecutionStateKind.Skipping)
            return RenderError.PoolState;
        ControlFrames requested = this._execution.Requested;
        OutputBinding origin = this._execution.Origin;
        if (!this._execution.Advanced.TryAdd(new ControlFrames(frames), out ControlFrames advanced))
            return RenderError.Arithmetic;
        if (advanced.Value > requested.Value)
            return RenderError.PoolState;
        if (this.AdvanceDsd(batch, frames, false) is { } skipError)
            return skipError == CommitError.Arithmetic ? RenderError.Arithmetic : RenderError.PoolState;
        this._execution = ExecutionState.Skipping(requested, advanced, origin);
        this._skipAdvanced = true;
        if (advanced == requested || (this._timeline.ReadyDsd == 0 && this.SkipWindowClosed))
            this.FinishSkip();
        result = PrepareResult.Of(PrepareOutcome.Deferred);
        return null;
    }

    /// <summary>
    /// A PCM batch of content from the front block, of delay silence, or of silence, copied into staging with the
    /// gain; a skip advances over the content without output frames
    /// </summary>
    private RenderError? PreparePcm(
        PrepareRequest request, PcmBinding pcm, MonotonicTime now, bool content, bool skipping, ulong? transitionFrames,
        scoped ref WorkProgress work, out PrepareResult result)
    {
        result = default;
        ulong stagingFrames = this._limits.StagingFrames.Value;
        // A skip emits no audio, so its step is bounded by staging, whatever the request
        ulong frames = skipping ? stagingFrames : Math.Min(request.Frames.Count, stagingFrames);
        if (this.LimitFrames(frames, transitionFrames, skipping, request.Mode, now, pcm.Rate.Value, out frames) is { } limitError)
            return limitError;
        SourceSpan? source = null;
        PcmGainSnapshot gain = PcmGainSnapshot.Unity;
        if (content)
        {
            if (this.SelectPcm(pcm, now, ref frames, ref work, out source, out gain, out bool settled, out result) is { } selectError)
                return selectError;
            if (settled)
                return null;
        }
        if (skipping)
            return this.SkipPcm(source, frames, out result);
        if (this.IssueBatch(out BatchId id) is { } exhausted)
            return exhausted;
        int count = (int)frames;
        Span<CanonicalPcmFrame> destination = this._staging.Samples.AsSpan(0, count);
        SegmentDescriptor? kind = null;
        if (source is { } read)
        {
            if (this._receiver.View(read.Block, out PcmFrameView view) is not null)
                return RenderError.PoolState;
            int start = (int)read.Start;
            PcmGain.RenderPcm(view.Slice(start, start + count), destination, gain);
            kind = read.Segment.Pcm;
        }
        else
        {
            destination.Clear();
        }
        FadeOut.Apply(destination);
        ActiveBatch batch = new ActiveBatch(
            new BatchPlan(
                id, this._position.Snapshot.Playback, pcm, kind, gain, new PlanExecutionSnapshot(this._execution, this._lastApplied),
                new PcmFrames(frames), this._position.Snapshot.AcceptedTransport, this._position.Snapshot.Content),
            source, 0, transitionFrames is not null);
        this._active = batch;
        result = PrepareResult.FromBatch(PreparedAudioBatch.FromPcm(this._staging.View(batch)));
        return null;
    }

    /// <summary>
    /// Picks the first PCM span of the front segment for a batch of at most <paramref name="frames"/>, reports its
    /// boundary before the first content is staged, and composes its gain
    /// </summary>
    /// <param name="pcm">The bound output</param>
    /// <param name="now">Time of the prepare</param>
    /// <param name="frames">The batch size, reduced to the frames the span holds</param>
    /// <param name="work">Progress of the prepare</param>
    /// <param name="source">The span picked</param>
    /// <param name="gain">The gain of the batch</param>
    /// <param name="settled">The prepare ends with <paramref name="result"/></param>
    /// <param name="result">The outcome when <paramref name="settled"/></param>
    private RenderError? SelectPcm(
        PcmBinding pcm, MonotonicTime now, scoped ref ulong frames, scoped ref WorkProgress work, out SourceSpan? source,
        out PcmGainSnapshot gain, out bool settled, out PrepareResult result)
    {
        source = null;
        gain = PcmGainSnapshot.Unity;
        settled = true;
        result = default;
        if (this._timeline.Head is not { } index)
        {
            result = this.NothingReady(false, work.Deferred, this._timeline.ObservedEnd);
            return null;
        }
        ref Track track = ref this._timeline.TrackAt(index);
        if (track.Discarding || track.Handle.Cancelled || track.Handle.Descriptor.PlaybackEpoch != this._position.Snapshot.Playback)
        {
            result = PrepareResult.Of(PrepareOutcome.Deferred);
            return null;
        }
        if (this.PcmSpan(index, out ulong available) is not { } span)
        {
            result = this.NothingReady(false, work.Deferred, false);
            return null;
        }
        CanonicalPcmFormat format = track.Handle.Pcm.Format;
        if (pcm.Rate != format.Rate)
        {
            result = PrepareResult.FormatRequired(CanonicalAudioFormat.Pcm(format));
            return null;
        }
        frames = Math.Min(frames, available);
        if (this.Boundary(span.Segment, ref work, now, out bool reached) is { } error)
            return error;
        if (!reached)
        {
            result = PrepareResult.Of(PrepareOutcome.Deferred);
            return null;
        }
        PcmGainSnapshot composed = PcmGain.Compose(this._pcmControls, this._volumeMode);
        if (this.InvalidHandle(span.Segment))
        {
            result = PrepareResult.Of(PrepareOutcome.Deferred);
            return null;
        }
        source = span;
        gain = composed;
        settled = false;
        return null;
    }

    /// <summary>
    /// Advances a running skip over <paramref name="frames"/> frames of <paramref name="source"/> without output
    /// frames; the skip ends once complete, or once the timeline and the skip window are empty
    /// </summary>
    private RenderError? SkipPcm(SourceSpan? source, ulong frames, out PrepareResult result)
    {
        result = default;
        if (this._execution.Kind != ExecutionStateKind.Skipping)
            throw new InvalidOperationException("skip state");
        ControlFrames requested = this._execution.Requested;
        OutputBinding origin = this._execution.Origin;
        if (!this._execution.Advanced.TryAdd(new ControlFrames(frames), out ControlFrames next) || next.Value > requested.Value)
            return RenderError.Arithmetic;
        if (this.AdvanceSource(source, 0, frames, false) is { } skipError)
            return skipError == CommitError.Arithmetic ? RenderError.Arithmetic : RenderError.PoolState;
        this._execution = ExecutionState.Skipping(requested, next, origin);
        this._skipAdvanced = true;
        if (next == requested || (this._timeline.Ready == 0 && this.SkipWindowClosed))
            this.FinishSkip();
        result = PrepareResult.Of(PrepareOutcome.Deferred);
        return null;
    }

    /// <summary>
    /// Commits <paramref name="count"/> output frames of the active DSD batch
    /// </summary>
    private CommitError? CommitDsd(BatchId batch, BitstreamBinding bitstream, ulong count, out CommitResult result)
    {
        result = default;
        if (this._activeDsd is not { } current || current.Plan.Id != batch || current.Plan.Playback != this._position.Snapshot.Playback)
            return CommitError.StaleBatch;
        if (current.Plan.Binding != bitstream)
            return CommitError.Binding;
        if (this.ActiveInvalid())
        {
            this._activeDsd = null;
            return CommitError.StaleBatch;
        }
        if (current.Accepted > ulong.MaxValue - count)
            return CommitError.Arithmetic;
        ulong accepted = current.Accepted + count;
        if (accepted > current.Plan.Frames.Count)
            return CommitError.ExcessFrames;
        ulong? pause = null;
        ExecutionState state = current.Plan.Execution.State;
        if (state.Kind == ExecutionStateKind.Paused)
        {
            if (state.Remaining.Value < accepted)
                return CommitError.PoolState;
            pause = state.Remaining.Value - accepted;
        }
        if (this.PreviewDelayCommit(current.TransitionSilence, count, out ulong? delayRemaining) is { } delayError)
            return delayError;
        if (this.AdvanceDsd(current, count, true) is { } advanceError)
            return advanceError;
        this.ApplyCommittedControls(delayRemaining, pause, state.Origin);
        ulong remaining = current.Plan.Frames.Count - accepted;
        this._activeDsd = remaining == 0 ? null : current with { Accepted = accepted };
        result = new CommitResult(bitstream.Frames(accepted), bitstream.Frames(remaining), remaining == 0 && current.Segment is not null);
        return null;
    }

    /// <summary>
    /// Commits <paramref name="count"/> frames of the active PCM batch
    /// </summary>
    private CommitError? CommitPcm(BatchId batch, OutputBinding target, OutputFrames count, out CommitResult result)
    {
        result = default;
        if (count.Unit != OutputUnit.Pcm)
            return CommitError.Unit;
        ulong frames = count.Count;
        EndpointEpoch endpoint = target.Endpoint;
        if (this._active is not { } current || current.Plan.Id != batch || current.Plan.Playback != this._position.Snapshot.Playback)
            return CommitError.StaleBatch;
        if (endpoint != current.Plan.Binding.Endpoint || endpoint != this._position.Snapshot.Endpoint)
            return CommitError.EndpointEpoch;
        if (this._binding != OutputBinding.Pcm(current.Plan.Binding))
            return CommitError.Binding;
        if (this.ActiveInvalid())
        {
            this._active = null;
            return CommitError.StaleBatch;
        }
        if (current.Accepted > ulong.MaxValue - frames)
            return CommitError.Arithmetic;
        ulong accepted = current.Accepted + frames;
        if (accepted > current.Plan.Frames.Value)
            return CommitError.ExcessFrames;
        if (this.PreviewDelayCommit(current.TransitionSilence, frames, out ulong? delayRemaining) is { } delayError)
            return delayError;
        ulong? pause = null;
        ExecutionState state = current.Plan.Execution.State;
        if (state.Kind == ExecutionStateKind.Paused)
        {
            if (state.Remaining.Value < accepted)
                return CommitError.PoolState;
            pause = state.Remaining.Value - accepted;
        }
        if (this.AdvanceSource(current.Source, current.Accepted, frames, true) is { } advanceError)
            return advanceError;
        this.ApplyCommittedControls(delayRemaining, pause, state.Origin);
        ulong remaining = current.Plan.Frames.Value - accepted;
        this._active = remaining == 0 ? null : current with { Accepted = accepted };
        result = new CommitResult(
            OutputFrames.Pcm(new PcmFrames(accepted)), OutputFrames.Pcm(new PcmFrames(remaining)),
            remaining == 0 && current.Source is not null);
        return null;
    }

    /// <summary>
    /// The format delay left after committing <paramref name="count"/> frames of its silence; null when the batch is
    /// not delay silence
    /// </summary>
    private CommitError? PreviewDelayCommit(bool transition, ulong count, out ulong? remaining)
    {
        remaining = null;
        if (!transition)
            return null;
        if (this._formatDelay is not { } delay || this.InvalidHandle(delay.Segment) || delay.Phase == DelayPhase.FormatRequired)
            return CommitError.StaleBatch;
        if (delay.Remaining < count)
            return CommitError.ExcessFrames;
        remaining = delay.Remaining - count;
        return null;
    }

    /// <summary>
    /// Carries committed frames into the format delay and the pause they belong to: a Pre delay played in full asks
    /// for the format, and a pause played in full resumes running
    /// </summary>
    /// <param name="delayRemaining">Delay silence left, when the batch is delay silence</param>
    /// <param name="pause">Pause frames left, when the batch was prepared paused</param>
    /// <param name="origin">The binding the pause counts in</param>
    private void ApplyCommittedControls(ulong? delayRemaining, ulong? pause, OutputBinding origin)
    {
        if (delayRemaining is { } left)
        {
            FormatDelay delay = this._formatDelay ?? throw new InvalidOperationException("prevalidated delay");
            this._formatDelay = delay with
            {
                Remaining = left,
                Phase = left == 0 && delay.Phase == DelayPhase.Pre ? DelayPhase.FormatRequired : delay.Phase,
            };
        }
        if (pause is { } paused)
            this._execution = paused == 0 ? ExecutionState.Running : ExecutionState.Paused(new ControlFrames(paused), origin);
    }

    /// <summary>
    /// The prepared view of the active DSD batch: its spans, read from the edge or the pool blocks
    /// </summary>
    private RenderError? DsdView(out PrepareResult result)
    {
        result = default;
        if (this._activeDsd is not { } current)
            return RenderError.PoolState;
        DsdDataView first = default;
        DsdDataView second = default;
        int spans = 0;
        for (int index = 0; index < 2; index++)
        {
            if ((index == 0 ? current.First : current.Second) is not { } span)
                continue;
            ReadOnlySpan<byte> pairs;
            if (span.Source.IsEdge)
            {
                if (this._edge.Generation != span.Source.Generation || this._edge.Segment != current.Segment)
                    return RenderError.PoolState;
                pairs = this._edge.Pairs;
            }
            else
            {
                if (this._receiver.ViewDsd(span.Source.Block, out DsdBlockView view) is not null)
                    return RenderError.PoolState;
                pairs = view.Pairs;
            }
            DsdDataView data = new DsdDataView(pairs, new DsdBits(span.Start), new DsdBits(span.Valid));
            if (index == 0)
                first = data;
            else
                second = data;
            spans++;
        }
        result = PrepareResult.FromBatch(PreparedAudioBatch.FromDsd(new PreparedDsdBatch(
            current.Plan, current.Plan.Binding.Frames(current.Accepted), spans, first, second)));
        return null;
    }

    /// <summary>
    /// Moves the batch's spans on by <paramref name="delta"/> output frames, after checking every cursor and counter.
    /// With <paramref name="transport"/> false (a skip) content advances without output frames.
    /// </summary>
    private CommitError? AdvanceDsd(ActiveDsdBatch batch, ulong delta, bool transport)
    {
        if (batch.Accepted > ulong.MaxValue - delta)
            return CommitError.Arithmetic;
        ulong accepted = batch.Accepted + delta;
        if (accepted > batch.Plan.Frames.Count)
            return CommitError.ExcessFrames;
        ulong quantum = batch.Plan.Binding.Mode.Quantum;
        if (batch.Accepted > ulong.MaxValue / quantum || accepted > ulong.MaxValue / quantum)
            return CommitError.Arithmetic;
        ulong before = Math.Min(batch.Accepted * quantum, batch.Plan.ValidBits.Value);
        ulong after = Math.Min(accepted * quantum, batch.Plan.ValidBits.Value);
        ulong amount = after - before;
        PositionSnapshot nextPosition;
        Interval? interval = null;
        if (transport)
        {
            if (this._position.PreviewAudio(delta, batch.Segment is null ? null : new ContentAdvance(amount, true), out nextPosition) is { } error)
                return error;
            if (this._position.PreviewInterval(nextPosition, delta, batch.Segment is null ? 0 : quantum, amount, out interval)
                is { } intervalError)
                return intervalError;
        }
        else if (this._position.PreviewSkipAudio(amount, true, out nextPosition) is { } skipError)
        {
            return skipError;
        }
        Span<ulong> offsets = stackalloc ulong[2];
        int? nextNode = null;
        if (batch.Segment is { } segment)
        {
            if ((uint)segment.Index >= (uint)this._timeline.Tracks.Length || !this._timeline.Tracks[segment.Index].Live
                || this._timeline.Tracks[segment.Index].Handle != segment)
                return CommitError.PoolState;
            ref Track track = ref this._timeline.Tracks[segment.Index];
            if (batch.LogicalStart > ulong.MaxValue - before)
                return CommitError.Arithmetic;
            if (track.Consumed != batch.LogicalStart + before)
                return CommitError.PoolState;
            if (batch.LogicalStart > ulong.MaxValue - after)
                return CommitError.Arithmetic;
            if (batch.LogicalStart + after > track.Produced || amount > this._timeline.ReadyDsd)
                return CommitError.PoolState;
            nextNode = track.First;
        }
        if (this.CheckDsdSpans(in batch, before, after, nextNode, offsets) is { } spanError)
            return spanError;
        if (batch.Segment is { } retiring)
        {
            if (this._receiver.CheckRetirement(retiring, amount, out _) is not null)
                return CommitError.PoolState;
            for (int index = 0; index < 2; index++)
            {
                if ((index == 0 ? batch.First : batch.Second) is not { } span)
                    continue;
                HandleError? check = span.Source.IsEdge
                    ? this._receiver.CheckEdgeConsumed(retiring, span.Source.Generation, offsets[index], out _)
                    : this._receiver.CheckConsumed(span.Source.Block, offsets[index], out _);
                if (check is not null)
                    return CommitError.PoolState;
            }
        }
        // All checks, position and history arithmetic included, ran above
        for (int index = 0; index < 2; index++)
        {
            if ((index == 0 ? batch.First : batch.Second) is not { } span)
                continue;
            if (span.Source.IsEdge)
            {
                SegmentHandle owner = batch.Segment ?? throw new InvalidOperationException("edge segment");
                if (this._receiver.AckEdgeConsumed(owner, span.Source.Generation, offsets[index]) is not null)
                    throw new InvalidOperationException("prevalidated edge ACK");
                this._edge.Consumed = offsets[index];
            }
            else
            {
                if (this._receiver.AckConsumed(span.Source.Block, offsets[index]) is not null)
                    throw new InvalidOperationException("prevalidated block ACK");
                this._timeline.NodeAt(span.Source.Block.Index).Offset = offsets[index];
            }
        }
        if (batch.Segment is { } consumed)
        {
            this._timeline.TrackAt(consumed.Index).Consumed += amount;
            this._timeline.ReadyDsd -= amount;
            this._timeline.RefreshPrefixTrack(consumed.Index, this._receiver.Pool);
        }
        if (this._edge.Segment is not null && this._edge.Consumed == this._edge.Valid)
            this._edge.Clear();
        this._position.Accept(nextPosition, interval);
        if (transport && batch.Plan.Binding.Mode == BitstreamMode.Dop)
            this._storage.DopPhase = this._storage.DopPhase.Advanced(delta);
        return null;
    }

    /// <summary>
    /// Checks the cursor of every span of the batch, in the edge or in its timeline node and pool block, and computes
    /// the offset each span reaches; the spans together hold the batch's valid bits
    /// </summary>
    /// <param name="batch">The batch advanced</param>
    /// <param name="before">Valid bits per channel consumed before the advance</param>
    /// <param name="after">Valid bits per channel consumed after it</param>
    /// <param name="nextNode">The node the first block span must read: the track's first</param>
    /// <param name="offsets">The offset each span reaches, by span</param>
    private CommitError? CheckDsdSpans(in ActiveDsdBatch batch, ulong before, ulong after, int? nextNode, Span<ulong> offsets)
    {
        ulong prefix = 0;
        for (int index = 0; index < 2; index++)
        {
            if ((index == 0 ? batch.First : batch.Second) is not { } span)
                continue;
            ulong previous = Math.Min(before > prefix ? before - prefix : 0, span.Valid);
            ulong next = Math.Min(after > prefix ? after - prefix : 0, span.Valid);
            if (span.Start > ulong.MaxValue - next)
                return CommitError.Arithmetic;
            ulong expected = span.Start + previous;
            offsets[index] = span.Start + next;
            if (span.Source.IsEdge)
            {
                ulong? edgeStart = this._edge.LogicalStart <= ulong.MaxValue - expected ? this._edge.LogicalStart + expected : null;
                ulong? batchStart = batch.LogicalStart <= ulong.MaxValue - prefix
                    && batch.LogicalStart + prefix <= ulong.MaxValue - previous
                        ? batch.LogicalStart + prefix + previous
                        : null;
                if (this._edge.Generation != span.Source.Generation || this._edge.Segment != batch.Segment || this._edge.Consumed != expected
                    || offsets[index] > this._edge.Valid || edgeStart != batchStart)
                    return CommitError.PoolState;
            }
            else
            {
                RetainedBlockId block = span.Source.Block;
                if ((uint)block.Index >= (uint)this._timeline.Nodes.Length || !this._timeline.Nodes[block.Index].Live
                    || this._timeline.Nodes[block.Index].Block != block)
                    return CommitError.PoolState;
                ref AudioNode node = ref this._timeline.Nodes[block.Index];
                if (nextNode != block.Index || node.Offset != expected || offsets[index] > node.Used
                    || this._receiver.ViewDsd(block, out DsdBlockView view) is not null || batch.Segment is not { } owner
                    || owner.Descriptor != StreamSegmentDescriptor.Dsd(view.Segment) || view.ValidBits.Value != node.Used
                    || (index == 1 && batch.First is { Source.IsEdge: false } earlier && earlier.Source.Block == block))
                    return CommitError.PoolState;
                nextNode = node.Next;
            }
            if (prefix > ulong.MaxValue - span.Valid)
                return CommitError.Arithmetic;
            prefix += span.Valid;
        }
        if (prefix != batch.Plan.ValidBits.Value)
            return CommitError.PoolState;
        return null;
    }

    /// <summary>
    /// Advances the PCM source, if any, by <paramref name="delta"/> frames, after checking its cursor and counters.
    /// Only counters change: samples, allocations, markers and slot returns are handled elsewhere.
    /// </summary>
    private CommitError? AdvanceSource(SourceSpan? source, ulong previous, ulong delta, bool transport)
    {
        PcmFrames frames = new PcmFrames(delta);
        if (previous > ulong.MaxValue - delta)
            return CommitError.Arithmetic;
        ulong accepted = previous + delta;
        PositionSnapshot nextPosition;
        if (transport)
        {
            if (this._position.Preview(frames, source is not null, out nextPosition) is { } error)
                return error;
        }
        else if (this._position.PreviewSkip(frames, out nextPosition) is { } skipError)
        {
            return skipError;
        }
        ulong nextOffset = 0;
        if (source is { } span)
        {
            RetainedBlockId block = span.Block;
            if ((uint)block.Index >= (uint)this._timeline.Nodes.Length || !this._timeline.Nodes[block.Index].Live
                || this._timeline.Nodes[block.Index].Block != block)
                return CommitError.PoolState;
            ref AudioNode node = ref this._timeline.Nodes[block.Index];
            if (span.Start > ulong.MaxValue - accepted || span.LogicalStart > ulong.MaxValue - accepted)
                return CommitError.Arithmetic;
            nextOffset = span.Start + accepted;
            ref Track track = ref this._timeline.Tracks[span.Segment.Index];
            if (!track.Live || track.Handle != span.Segment || node.Offset != span.Start + previous || nextOffset > node.Used
                || track.Consumed != span.LogicalStart + previous || span.LogicalStart + accepted > track.Produced
                || this._receiver.CheckConsumed(block, nextOffset, out _) is not null || delta > this._timeline.Ready)
                return CommitError.PoolState;
        }
        Interval? interval = null;
        if (transport && this._position.PreviewInterval(
                nextPosition, delta, source is null ? 0UL : 1UL, source is null ? 0 : delta, out interval) is { } intervalError)
            return intervalError;
        // Nothing below can fail. The device already took these frames, so the commit stands even if reclamation
        // later runs short of records or receipt capacity.
        if (source is { } advanced)
        {
            if (this._receiver.AckConsumed(advanced.Block, nextOffset) is not null)
                throw new InvalidOperationException("prevalidated PCM ACK");
            this._timeline.NodeAt(advanced.Block.Index).Offset = nextOffset;
            this._timeline.TrackAt(advanced.Segment.Index).Consumed += delta;
            this._timeline.RefreshPrefixTrack(advanced.Segment.Index, this._receiver.Pool);
            this._timeline.Ready -= delta;
        }
        this._position.Accept(nextPosition, interval);
        return null;
    }

    #endregion

    #region Nested types

    /// <summary>
    /// The phases of a format delay
    /// </summary>
    private enum DelayPhase
    {
        /// <summary>
        /// Silence before the change, on the old format
        /// </summary>
        Pre,
        /// <summary>
        /// The new format is asked of the output
        /// </summary>
        FormatRequired,
        /// <summary>
        /// Silence after the change, on the new endpoint
        /// </summary>
        Post,
    }

    /// <summary>
    /// Silence played around one format change (the delays of <see cref="DelayPolicy"/>), tied to the incarnation of
    /// the segment that needs the new format. The silence advances no source cursor. Endpoint invalidation drops
    /// staging and keeps the committed remainder; playback invalidation cancels the whole delay.
    /// </summary>
    /// <param name="Segment">The segment that needs the new format</param>
    /// <param name="Old">The binding before the change</param>
    /// <param name="Post">The binding after the change, once bound</param>
    /// <param name="Millis">The whole delay, in milliseconds</param>
    /// <param name="Phase">The phase in progress</param>
    /// <param name="Remaining">Frames of silence left in the phase</param>
    private readonly record struct FormatDelay(
        SegmentHandle Segment, OutputBinding Old, OutputBinding? Post, uint Millis, DelayPhase Phase, ulong Remaining);

    /// <summary>
    /// The DSD spans a batch reads; the default is silence
    /// </summary>
    /// <param name="Segment">The segment read; null for silence</param>
    /// <param name="LogicalStart">Bit position in the segment where the batch starts</param>
    /// <param name="First">The first span, if any</param>
    /// <param name="Second">The span bridged after an edge shorter than one frame</param>
    /// <param name="Valid">Bits per channel the spans hold</param>
    private readonly record struct DsdSelection(SegmentHandle? Segment, ulong LogicalStart, DsdSpan? First, DsdSpan? Second, ulong Valid);

    #endregion
}
