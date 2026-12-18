// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// A received block in its track's list; <see cref="Offset"/> is the part already
/// consumed. Nodes only index blocks; the pool receiver keeps ownership of the slots.
/// </summary>
internal struct AudioNode
{
    /// <summary>
    /// The row holds a node
    /// </summary>
    public bool Live;

    /// <summary>
    /// The retained block
    /// </summary>
    public RetainedBlockId Block;

    /// <summary>
    /// Valid content of the block, in the segment's native unit
    /// </summary>
    public ulong Used;

    /// <summary>
    /// Content of the block already consumed
    /// </summary>
    public ulong Offset;

    /// <summary>
    /// Next node of the same track
    /// </summary>
    public int? Next;
}

/// <summary>
/// A track's share of the prefix totals, valid for one prefix generation
/// </summary>
/// <param name="Generation">The prefix generation the share belongs to</param>
/// <param name="Handle">The track's segment</param>
/// <param name="Value">The track's contribution</param>
internal readonly record struct PrefixMember(ulong Generation, SegmentHandle Handle, Contribution Value);

/// <summary>
/// A track's unconsumed raw content, the whole device units it fills, and 1 if the track
/// ended with a partial last unit that will be padded
/// </summary>
/// <param name="Raw">Unconsumed raw content</param>
/// <param name="Units">Whole device units the content fills</param>
/// <param name="Padded">1 when a partial last unit will be padded, otherwise 0</param>
internal readonly record struct Contribution(ulong Raw, ulong Units, ulong Padded);

/// <summary>
/// One received segment in playback order, with its nodes and content counters
/// </summary>
internal struct Track
{
    /// <summary>
    /// The row holds a track
    /// </summary>
    public bool Live;

    /// <summary>
    /// Handle of the segment
    /// </summary>
    public SegmentHandle Handle;

    /// <summary>
    /// First node not yet returned
    /// </summary>
    public int? First;

    /// <summary>
    /// Last node received
    /// </summary>
    public int? Last;

    /// <summary>
    /// Next track in playback order
    /// </summary>
    public int? Next;

    /// <summary>
    /// How production ended, once End was received
    /// </summary>
    public ProductionOutcome? End;

    /// <summary>
    /// Content received, in the segment's native unit
    /// </summary>
    public ulong Produced;

    /// <summary>
    /// Content consumed, in the segment's native unit
    /// </summary>
    public ulong Consumed;

    /// <summary>
    /// Playback reached this segment's boundary
    /// </summary>
    public bool Boundary;

    /// <summary>
    /// The segment is being discarded
    /// </summary>
    public bool Discarding;

    /// <summary>
    /// The track's share of the prefix, if it was visited
    /// </summary>
    public PrefixMember? Member;
}

/// <summary>
/// The renderer's ordered view of received segments: one track per segment, each with a
/// linked list of audio nodes, plus the front-availability prefix built one track at a time.
/// Tracks and nodes are indexed by segment and slot index, with the tracks linked in playback
/// order from <see cref="Head"/>. <see cref="Ready"/> and <see cref="ReadyDsd"/> count unconsumed
/// PCM frames and DSD bits of the current playback epoch.
/// </summary>
internal sealed class Timeline
{
    #region Fields

    /// <summary>
    /// The front-availability prefix
    /// </summary>
    private readonly Prefix _prefix = new Prefix();

    /// <summary>
    /// Last track in playback order
    /// </summary>
    private int? _tail;

    /// <summary>
    /// Unconsumed PCM frames of the current playback epoch
    /// </summary>
    public ulong Ready;

    /// <summary>
    /// Unconsumed DSD bits per channel of the current playback epoch
    /// </summary>
    public ulong ReadyDsd;

    /// <summary>
    /// End of a segment of the current playback epoch was received
    /// </summary>
    public bool ObservedEnd;

    /// <summary>
    /// Lane where the renderer's next round-robin of housekeeping steps starts, kept
    /// across calls so that no lane starves
    /// </summary>
    public byte WorkTurn;

    #endregion

    #region Constructor

    /// <summary>
    /// An empty timeline for <paramref name="slots"/> nodes and
    /// <paramref name="segments"/> tracks
    /// </summary>
    public Timeline(int slots, int segments)
    {
        this.Nodes = new AudioNode[slots];
        this.Tracks = new Track[segments];
    }

    #endregion

    #region Public methods

    /// <summary>
    /// The live track at <paramref name="index"/>
    /// </summary>
    public ref Track TrackAt(int index)
    {
        ref Track track = ref this.Tracks[index];
        if (!track.Live)
            throw new InvalidOperationException("live track");
        return ref track;
    }

    /// <summary>
    /// The live node at <paramref name="index"/>
    /// </summary>
    public ref AudioNode NodeAt(int index)
    {
        ref AudioNode node = ref this.Nodes[index];
        if (!node.Live)
            throw new InvalidOperationException("live node");
        return ref node;
    }

    /// <summary>
    /// Empties the timeline before it is attached to a new execution scope (non-RT).
    /// Handles from the previous scope give no access to receiver state; the receiver cleans up
    /// after them.
    /// </summary>
    public void Reset()
    {
        Array.Clear(this.Nodes);
        Array.Clear(this.Tracks);
        this.Head = null;
        this._tail = null;
        this.Ready = 0;
        this.ReadyDsd = 0;
        this.ObservedEnd = false;
        this.WorkTurn = 0;
        this._prefix.Invalidate(FrontUnknown.Rebuilding);
    }

    /// <summary>
    /// Checks that <paramref name="record"/> can be inserted; <see cref="Insert"/> relies
    /// on it
    /// </summary>
    public RenderError? Check(ReceivedRecord record, PlaybackEpoch epoch)
    {
        SegmentHandle handle = record.Segment;
        if (handle.Descriptor.PlaybackEpoch.Value > epoch.Value)
            return RenderError.FuturePlaybackEpoch;
        switch (record.Kind)
        {
            case RecordKind.Begin:
                if ((uint)handle.Index >= (uint)this.Tracks.Length || this.Tracks[handle.Index].Live)
                    return RenderError.MetadataCapacity;
                break;
            case RecordKind.Audio:
            {
                ulong length = record.Length.Value;
                if (handle.Descriptor.IsDsd != record.Length.IsDsd)
                    return RenderError.PoolState;
                if ((uint)record.Block.Index >= (uint)this.Nodes.Length || this.Nodes[record.Block.Index].Live
                    || (uint)handle.Index >= (uint)this.Tracks.Length || !this.Tracks[handle.Index].Live
                    || this.Tracks[handle.Index].Handle != handle || this.Tracks[handle.Index].End is not null)
                    return RenderError.MetadataCapacity;
                if (this.Tracks[handle.Index].Produced > ulong.MaxValue - length
                    || (handle.Descriptor.PlaybackEpoch == epoch
                        && (handle.Descriptor.IsDsd ? this.ReadyDsd : this.Ready) > ulong.MaxValue - length))
                    return RenderError.Arithmetic;
                break;
            }
            default:
                if ((uint)handle.Index >= (uint)this.Tracks.Length || !this.Tracks[handle.Index].Live
                    || this.Tracks[handle.Index].Handle != handle || this.Tracks[handle.Index].End is not null)
                    return RenderError.PoolState;
                break;
        }
        return null;
    }

    /// <summary>
    /// Applies a record that passed <see cref="Check"/> and was received with a sequence
    /// pin
    /// </summary>
    public void Insert(ReceivedRecord record, PlaybackEpoch epoch, PoolIdentity pool)
    {
        SegmentHandle handle = record.Segment;
        switch (record.Kind)
        {
            case RecordKind.Begin:
            {
                int index = handle.Index;
                this.Tracks[index] = new Track { Live = true, Handle = handle };
                if (this._tail is { } last)
                    this.TrackAt(last).Next = index;
                else
                    this.Head = index;
                this._tail = index;
                if (this._prefix.Stamp is not null && this._prefix.Check(pool))
                {
                    if (this._prefix.Front is null)
                    {
                        this._prefix.Invalidate(FrontUnknown.Rebuilding);
                    }
                    else if (this._prefix.Coverage == FrontCoverage.ThroughAcquiredTail)
                    {
                        this._prefix.Cursor = handle;
                        this._prefix.Coverage = FrontCoverage.Partial;
                    }
                    if (this._prefix.Stamp is not null)
                        this._prefix.Check(pool);
                }
                break;
            }
            case RecordKind.Audio:
            {
                ulong length = record.Length.Value;
                RetainedBlockId block = record.Block;
                ref Track track = ref this.TrackAt(handle.Index);
                track.Produced += length;
                if (track.Last is { } last)
                    this.NodeAt(last).Next = block.Index;
                else
                    track.First = block.Index;
                track.Last = block.Index;
                this.Nodes[block.Index] = new AudioNode { Live = true, Block = block, Used = length };
                if (handle.Descriptor.PlaybackEpoch == epoch)
                {
                    if (handle.Descriptor.IsDsd)
                        this.ReadyDsd += length;
                    else
                        this.Ready += length;
                }
                this.RefreshPrefixTrack(handle.Index, pool);
                break;
            }
            default:
                this.TrackAt(handle.Index).End = record.Outcome;
                if (handle.Descriptor.PlaybackEpoch == epoch)
                    this.ObservedEnd = true;
                this.RefreshPrefixTrack(handle.Index, pool);
                break;
        }
    }

    /// <summary>
    /// Unlinks the track's first node after its block went back to the pool, counting
    /// its unconsumed rest as consumed
    /// </summary>
    public void PopNode(int track, int node, PlaybackEpoch epoch, PoolIdentity pool)
    {
        ref AudioNode popped = ref this.NodeAt(node);
        ulong rest = popped.Used - popped.Offset;
        int? next = popped.Next;
        popped = default;
        ref Track row = ref this.TrackAt(track);
        if (row.Handle.Descriptor.PlaybackEpoch == epoch)
        {
            if (row.Handle.Descriptor.IsDsd)
                this.ReadyDsd -= rest;
            else
                this.Ready -= rest;
        }
        row.Consumed += rest;
        row.First = next;
        if (row.First is null)
            row.Last = null;
        this.RefreshPrefixTrack(track, pool);
    }

    /// <summary>
    /// Unlinks a node whose unconsumed tail moved to the DSD edge; content counters stay
    /// as they are
    /// </summary>
    public void DetachEdgeNode(int track, int node)
    {
        ref AudioNode detached = ref this.NodeAt(node);
        int? next = detached.Next;
        detached = default;
        ref Track row = ref this.TrackAt(track);
        row.First = next;
        if (row.First is null)
            row.Last = null;
    }

    /// <summary>
    /// Removes the track at <paramref name="index"/>, which follows
    /// <paramref name="previous"/> in playback order
    /// </summary>
    public void PopTrack(int index, int? previous, PoolIdentity pool)
    {
        ref Track slot = ref this.TrackAt(index);
        Track row = slot;
        slot = default;
        // Check the prefix stamp even if the cancellation finished before this call
        if (this._prefix.Stamp is not null && this._prefix.Check(pool))
        {
            if (row.Member is { } member && member.Generation == this._prefix.Generation && member.Handle == row.Handle)
                this._prefix.Replace(member.Value, default);
            SegmentHandle? next = null;
            PrefixMember? nextMember = null;
            if (row.Next is { } following && this.Tracks[following].Live)
            {
                next = this.Tracks[following].Handle;
                nextMember = this.Tracks[following].Member;
            }
            if (this._prefix.Cursor == row.Handle)
            {
                this._prefix.Cursor = next;
                this._prefix.Coverage = next is not null ? FrontCoverage.Partial : FrontCoverage.ThroughAcquiredTail;
            }
            if (this._prefix.Front == row.Handle)
            {
                if (next is { } nextHandle && nextMember is { } m && m.Generation == this._prefix.Generation
                    && m.Handle == nextHandle)
                    this._prefix.Front = nextHandle;
                else
                    this._prefix.Invalidate(FrontUnknown.Rebuilding);
            }
            if (this._prefix.Stamp is not null)
                this._prefix.Check(pool);
        }
        if (previous is { } before)
            this.TrackAt(before).Next = row.Next;
        else
            this.Head = row.Next;
        if (this._tail == index)
            this._tail = previous;
    }

    /// <summary>
    /// Restarts the front-availability prefix
    /// </summary>
    public void InvalidatePrefix() => this._prefix.Invalidate(FrontUnknown.Rebuilding);

    /// <summary>
    /// Updates the prefix in constant time after a track's audio changed. It cannot make
    /// the commit fail.
    /// </summary>
    public void RefreshPrefixTrack(int index, PoolIdentity pool)
    {
        if (this._prefix.Stamp is null || !this._prefix.Check(pool))
            return;
        ref Track track = ref this.Tracks[index];
        if (!track.Live)
            return;
        if (track.Member is not { } member || member.Generation != this._prefix.Generation || member.Handle != track.Handle)
            return;
        if (track.Handle.Cancelled)
        {
            this._prefix.Invalidate(FrontUnknown.Cancellation);
            return;
        }
        if (Contribute(track, this._prefix.Binding) is not { } value)
        {
            this._prefix.Invalidate(FrontUnknown.Arithmetic);
            return;
        }
        if (this._prefix.Replace(member.Value, value))
        {
            track.Member = member with { Value = value };
            this._prefix.Check(pool);
        }
    }

    /// <summary>
    /// True if a <see cref="PrefixStep"/> would make progress now
    /// </summary>
    public bool PrefixWork(PoolIdentity pool)
    {
        CancellationStamp stamp = pool.CancellationStamp();
        // FrontAvailability reports unknown meanwhile. Scanning cannot help with an active
        // cancellation or poison, so the credits go to audio.
        if (this._prefix.Exhausted || !stamp.Quiet)
            return false;
        if (this._prefix.Stamp != stamp)
            return true;
        if (this._prefix.Coverage == FrontCoverage.StoppedAtIncompatible)
            return false;
        if (this._prefix.Cursor is not { } handle)
            return false;
        if ((uint)handle.Index >= (uint)this.Tracks.Length || !this.Tracks[handle.Index].Live
            || this.Tracks[handle.Index].Handle != handle)
        {
            // The next prefix step drops the stale member
            return true;
        }
        // A cursor on a cancelled, discarding or other-epoch row waits until the row retires or
        // the prefix is invalidated: skipping it would overstate the bound
        return !handle.Cancelled && !this.Tracks[handle.Index].Discarding
            && handle.Descriptor.PlaybackEpoch == this._prefix.Playback;
    }

    /// <summary>
    /// Adds one track to the prefix, per record credit of the caller, after restarting
    /// from the head if the cancellation stamp, playback epoch or binding changed. Reads track
    /// counters only, without walking nodes.
    /// </summary>
    public void PrefixStep(PoolIdentity pool, PlaybackEpoch playback, OutputBinding? binding)
    {
        CancellationStamp before = pool.CancellationStamp();
        if (this._prefix.Exhausted)
            return;
        if (!before.Quiet)
        {
            this._prefix.Invalidate(before.Poisoned ? FrontUnknown.Poisoned : FrontUnknown.Cancellation);
            return;
        }
        if (this._prefix.Stamp != before || this._prefix.Playback != playback || this._prefix.Binding != binding)
        {
            this._prefix.Invalidate(FrontUnknown.Rebuilding);
            if (this._prefix.Generation == ulong.MaxValue)
            {
                this._prefix.Invalidate(FrontUnknown.MembershipExhausted);
                return;
            }
            this._prefix.Generation++;
            this._prefix.Stamp = before;
            this._prefix.Playback = playback;
            this._prefix.Binding = binding;
            this._prefix.Front = this.Head is { } head && this.Tracks[head].Live ? this.Tracks[head].Handle : null;
            this._prefix.Cursor = this._prefix.Front;
            this._prefix.Class = this._prefix.Front?.Descriptor.Format;
            this._prefix.Coverage = FrontCoverage.Partial;
        }
        if (this._prefix.Cursor is not { } handle)
        {
            this._prefix.Coverage = FrontCoverage.ThroughAcquiredTail;
            this._prefix.Check(pool);
            return;
        }
        if ((uint)handle.Index >= (uint)this.Tracks.Length || !this.Tracks[handle.Index].Live
            || this.Tracks[handle.Index].Handle != handle)
        {
            this._prefix.Invalidate(FrontUnknown.Rebuilding);
            return;
        }
        ref Track track = ref this.Tracks[handle.Index];
        if (handle.Cancelled || handle.Descriptor.PlaybackEpoch != playback || track.Discarding)
        {
            // Wait on this row: skipping it would overstate the lower bound
            this._prefix.Check(pool);
            return;
        }
        CanonicalAudioFormat format = handle.Descriptor.Format;
        bool compatible = this._prefix.Class is { } @class && (@class.IsDsd
            ? format.AsDsd is { } dsd && @class.AsDsd!.Value.Rate == dsd.Rate
            : format.AsPcm is { } pcm && @class.AsPcm!.Value.Rate == pcm.Rate);
        if (!compatible)
        {
            this._prefix.Coverage = FrontCoverage.StoppedAtIncompatible;
            this._prefix.Check(pool);
            return;
        }
        if (Contribute(track, binding) is not { } value)
        {
            this._prefix.Invalidate(FrontUnknown.Arithmetic);
            return;
        }
        SegmentHandle? next = track.Next is { } following && this.Tracks[following].Live ? this.Tracks[following].Handle : null;
        if (!this._prefix.Replace(default, value))
            return;
        track.Member = new PrefixMember(this._prefix.Generation, handle, value);
        this._prefix.Cursor = next;
        this._prefix.Coverage = next is not null ? FrontCoverage.Partial : FrontCoverage.ThroughAcquiredTail;
        this._prefix.Check(pool);
    }

    /// <summary>
    /// Content available from the front, as summed by the prefix; unknown while the
    /// prefix is rebuilding or a cancellation is in progress or happens during the read
    /// </summary>
    public FrontAvailability FrontAvailability(PoolIdentity pool)
    {
        CancellationStamp before = pool.CancellationStamp();
        if (before.Poisoned)
            return Domain.FrontAvailability.Unknown(FrontUnknown.Poisoned);
        if (!before.Quiet || this._prefix.Stamp != before)
            return Domain.FrontAvailability.Unknown(this._prefix.Stamp is null ? this._prefix.Unknown : FrontUnknown.Cancellation);
        FrontSegment? front = null;
        if (this._prefix.Front is { } handle)
        {
            if ((uint)handle.Index >= (uint)this.Tracks.Length || !this.Tracks[handle.Index].Live
                || this.Tracks[handle.Index].Handle != handle)
                return Domain.FrontAvailability.Unknown(FrontUnknown.Rebuilding);
            ref Track track = ref this.Tracks[handle.Index];
            if (handle.Cancelled || track.Discarding || handle.Descriptor.PlaybackEpoch != this._prefix.Playback)
                return Domain.FrontAvailability.Unknown(FrontUnknown.Cancellation);
            front = new FrontSegment(handle.Descriptor, handle.Generation, track.End);
        }
        FrontContent? content = null;
        FrontProjection? projected = null;
        if (this._prefix.Class is { } @class)
        {
            content = @class.IsDsd
                ? FrontContent.Dsd(new DsdBits(this._prefix.Raw))
                : FrontContent.Pcm(new PcmFrames(this._prefix.Raw));
            if (Projection(this._prefix.Binding, @class) is not null && this._prefix.Binding is { } binding)
                projected = new FrontProjection(binding.Frames(this._prefix.Units), binding.Frames(this._prefix.Padded));
        }
        FrontAvailability result = Domain.FrontAvailability.Valid(
            new ValidFrontAvailability(before, front, this._prefix.Coverage, content, projected));
        return pool.CancellationStamp() == before ? result : Domain.FrontAvailability.Unknown(FrontUnknown.Cancellation);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Content units per output frame of <paramref name="binding"/> for content of
    /// <paramref name="class"/>; null when the binding does not fit it
    /// </summary>
    private static ulong? Projection(OutputBinding? binding, CanonicalAudioFormat @class)
    {
        if (binding is not { } bound)
            return null;
        if (bound.AsPcm is { } pcm && @class.AsPcm is { } format && pcm.Rate == format.Rate)
            return 1;
        if (bound.AsBitstream is { } bitstream && @class.AsDsd is { } dsd && bitstream.Bitrate == dsd.Rate)
            return bitstream.Mode.Quantum;
        return null;
    }

    /// <summary>
    /// The track's unconsumed raw content, the whole device units it fills, and 1 if the
    /// track ended with a partial last unit that will be padded; null when the counters are
    /// inconsistent
    /// </summary>
    private static Contribution? Contribute(in Track track, OutputBinding? binding)
    {
        if (track.Consumed > track.Produced)
            return null;
        ulong raw = track.Produced - track.Consumed;
        ulong? quantum = Projection(binding, track.Handle.Descriptor.Format);
        ulong units = quantum is { } q ? raw / q : 0;
        ulong padded = quantum is { } unit && raw % unit != 0
            && (track.End == ProductionOutcome.Complete || track.End == ProductionOutcome.Failed
                || track.End == ProductionOutcome.Superseded)
            ? 1UL
            : 0UL;
        return new Contribution(raw, units, padded);
    }

    #endregion

    #region Properties

    /// <summary>
    /// Nodes, by slot index
    /// </summary>
    public AudioNode[] Nodes { get; }

    /// <summary>
    /// Tracks, by segment index
    /// </summary>
    public Track[] Tracks { get; }

    /// <summary>
    /// First track in playback order
    /// </summary>
    public int? Head { get; private set; }

    #endregion

    #region Nested types

    /// <summary>
    /// Running totals over the leading tracks of compatible format: raw content, whole
    /// device units and padded partial units. Built one track per step from <see cref="Front"/> to
    /// <see cref="Cursor"/>, and valid only while the pool's cancellation stamp equals
    /// <see cref="Stamp"/>.
    /// </summary>
    private sealed class Prefix
    {
        #region Fields

        /// <summary>
        /// Generation of the members; a member of another generation is stale
        /// </summary>
        public ulong Generation;

        /// <summary>
        /// Overflow or exhausted generations stopped the prefix for good
        /// </summary>
        public bool Exhausted;

        /// <summary>
        /// Cancellation stamp the totals are valid for; null while invalid
        /// </summary>
        public CancellationStamp? Stamp;

        /// <summary>
        /// Playback epoch of the summed tracks
        /// </summary>
        public PlaybackEpoch? Playback;

        /// <summary>
        /// Binding the device units are counted for
        /// </summary>
        public OutputBinding? Binding;

        /// <summary>
        /// First summed track
        /// </summary>
        public SegmentHandle? Front;

        /// <summary>
        /// Next track to add
        /// </summary>
        public SegmentHandle? Cursor;

        /// <summary>
        /// Content format of the summed tracks
        /// </summary>
        public CanonicalAudioFormat? Class;

        /// <summary>
        /// How far the totals reach
        /// </summary>
        public FrontCoverage Coverage = FrontCoverage.Partial;

        /// <summary>
        /// Unconsumed raw content summed
        /// </summary>
        public ulong Raw;

        /// <summary>
        /// Whole device units summed
        /// </summary>
        public ulong Units;

        /// <summary>
        /// Partial units that will be padded, summed
        /// </summary>
        public ulong Padded;

        /// <summary>
        /// Why the totals are unknown while invalid
        /// </summary>
        public FrontUnknown Unknown = FrontUnknown.Rebuilding;

        #endregion

        #region Public methods

        /// <summary>
        /// Empties the totals with <paramref name="reason"/>, unless an earlier reason made
        /// the prefix exhausted
        /// </summary>
        public void Invalidate(FrontUnknown reason)
        {
            // Overflow and exhausted generations stop prefix scanning for good while audio keeps
            // playing. That first reason sticks across reset, rebind and cancellation.
            if (!this.Exhausted)
            {
                this.Unknown = reason;
                this.Exhausted = reason == FrontUnknown.Arithmetic || reason == FrontUnknown.MembershipExhausted;
            }
            this.Stamp = null;
            this.Front = null;
            this.Cursor = null;
            this.Class = null;
            this.Raw = 0;
            this.Units = 0;
            this.Padded = 0;
        }

        /// <summary>
        /// True while the pool's cancellation stamp is quiet and equals <see cref="Stamp"/>;
        /// otherwise invalidates the totals
        /// </summary>
        public bool Check(PoolIdentity pool)
        {
            CancellationStamp stamp = pool.CancellationStamp();
            if (!stamp.Quiet || this.Stamp != stamp)
            {
                this.Invalidate(stamp.Poisoned ? FrontUnknown.Poisoned : FrontUnknown.Cancellation);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Swaps a member's <paramref name="old"/> contribution for <paramref name="value"/>;
        /// false, with the totals invalidated, when they would overflow
        /// </summary>
        public bool Replace(Contribution old, Contribution value)
        {
            if (this.Raw < old.Raw || this.Raw - old.Raw > ulong.MaxValue - value.Raw
                || this.Units < old.Units || this.Units - old.Units > ulong.MaxValue - value.Units
                || this.Padded < old.Padded || this.Padded - old.Padded > ulong.MaxValue - value.Padded)
            {
                this.Invalidate(FrontUnknown.Arithmetic);
                return false;
            }
            this.Raw = this.Raw - old.Raw + value.Raw;
            this.Units = this.Units - old.Units + value.Units;
            this.Padded = this.Padded - old.Padded + value.Padded;
            return true;
        }

        #endregion
    }

    #endregion
}
