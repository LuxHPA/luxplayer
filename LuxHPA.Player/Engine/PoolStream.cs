// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// What the stream of every wire format does around the pool producer: its admission as the segment of the playback
/// epoch, the staging block, the blocks published and not yet back with the credit each one carries, the need of the
/// device, and the end of production
/// </summary>
internal abstract class PoolStream
{
    #region Fields

    /// <summary>
    /// Every published block not yet reclaimed, oldest first
    /// </summary>
    private readonly Queue<PublishedBlock> _published = new Queue<PublishedBlock>();

    /// <summary>
    /// The bytes of an output frame
    /// </summary>
    private readonly int _frameBytes;

    /// <summary>
    /// Slots returned and not yet paired with a descriptor
    /// </summary>
    private ulong _pendingSlots;

    /// <summary>
    /// Descriptors returned and not yet paired with a slot
    /// </summary>
    private ulong _pendingDescriptors;

    /// <summary>
    /// Bytes published and not yet reclaimed: the audio the renderer holds
    /// </summary>
    private ulong _heldBytes;

    /// <summary>
    /// Output frames the device takes before it can play without starving, bounded by half the pool
    /// </summary>
    private ulong _needFrames;

    /// <summary>
    /// Playback started: from then on staged audio is published whenever the renderer holds less than the need
    /// </summary>
    private bool _playing;

    #endregion

    #region Constructor

    /// <summary>
    /// A stream of output frames of <paramref name="frameBytes"/> bytes, published in blocks of at most
    /// <paramref name="blockBytes"/>
    /// </summary>
    /// <param name="frameBytes">The bytes of an output frame</param>
    /// <param name="blockBytes">The bytes of a full block</param>
    protected PoolStream(int frameBytes, int blockBytes)
    {
        this._frameBytes = frameBytes;
        this.BlockBytesOfSlot = blockBytes;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Sets the output frames the opened device takes before it can play without starving, at most half of
    /// <paramref name="poolBytes"/>
    /// </summary>
    /// <param name="frames">The frames the device takes</param>
    /// <param name="poolBytes">The bytes of the pool</param>
    public void SetDeviceNeed(ulong frames, ulong poolBytes) =>
        this._needFrames = Math.Min(frames, poolBytes / 2 / (ulong)this._frameBytes);

    /// <summary>
    /// Records that playback started
    /// </summary>
    public void SetPlaying() => this._playing = true;

    /// <summary>
    /// Ends production as failed: the stream publishes nothing more. Does nothing once the stream finished.
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <returns>The error, null when production ended</returns>
    public RawError? Fail(PoolProducer producer)
    {
        if (this.Finished)
            return null;
        if (producer.Finish(ProductionOutcome.Failed) is { } error)
            return RawError.FromProducer(error);
        this.Finished = true;
        return null;
    }

    /// <summary>
    /// Reclaims one returned slot with its descriptor and returns the wire bytes it stands for, as credit for the
    /// sender. Credit is granted only when the pool gives a slot back.
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="bytes">The wire bytes, 0 when no slot came back</param>
    /// <returns>The error, null when the slot was reclaimed or none came back</returns>
    public virtual RawError? Reclaim(PoolProducer producer, out ulong bytes)
    {
        ReclaimProgress progress = producer.ReclaimOne();

        bytes = 0;
        if (progress.Slot)
            this._pendingSlots++;
        if (progress.Descriptor)
            this._pendingDescriptors++;
        if (this._pendingSlots == 0 || this._pendingDescriptors == 0)
            return null;
        this._pendingSlots--;
        this._pendingDescriptors--;
        if (!this._published.TryDequeue(out PublishedBlock block))
            return RawError.Of(RawErrorKind.Overflow);
        this._heldBytes -= (ulong)block.Bytes;
        this.ReclaimedBytes += (ulong)block.Bytes;
        bytes = block.WireBytes;
        return null;
    }

    #endregion

    #region Protected methods

    /// <summary>
    /// Admits a stream in <paramref name="canonical"/> as the one segment of the controller's playback epoch
    /// </summary>
    /// <param name="controller">The engine controller</param>
    /// <param name="producer">The pool producer</param>
    /// <param name="canonical">The engine format of the stream</param>
    /// <param name="layout">The wire layout of the output binding</param>
    /// <returns>The error, null when the stream is admitted</returns>
    protected static RawError? Admit(
        EngineController controller, PoolProducer producer, CanonicalAudioFormat canonical, WireLayout layout)
    {
        PlaybackEpoch playbackEpoch = controller.PlaybackEpoch;
        SegmentId id = new SegmentId(playbackEpoch.Value);
        StreamSegmentDescriptor descriptor = canonical.IsDsd
            ? StreamSegmentDescriptor.Dsd(new DsdSegmentDescriptor(id, playbackEpoch, canonical.AsDsd!.Value))
            : StreamSegmentDescriptor.Pcm(new SegmentDescriptor(id, playbackEpoch, canonical.AsPcm!.Value));

        if (controller.TryAdmitRaw(descriptor, layout, out AdmissionTicket? ticket) is { } admission)
            return admission;
        if (producer.Begin(ticket) is { } begin)
        {
            ticket.Dispose();
            return RawError.FromProducer(begin);
        }
        return null;
    }

    /// <summary>
    /// Records the block just published from the first <paramref name="bytes"/> staged bytes, and keeps the rest staged
    /// </summary>
    /// <param name="bytes">The staged bytes of the block</param>
    /// <param name="wireBytes">The wire bytes it stands for</param>
    protected void Published(int bytes, ulong wireBytes)
    {
        this._published.Enqueue(new PublishedBlock(bytes, wireBytes));
        this._heldBytes += (ulong)bytes;
        this.Staging.AsSpan(bytes, this.Staged - bytes).CopyTo(this.Staging);
        this.Staged -= bytes;
    }

    /// <summary>
    /// The producer End, once the whole stream is published: <see cref="FinishProgress.Pending"/> while the queue of
    /// the producer is full
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="progress">Whether production ended</param>
    /// <returns>The error, null when the stream progressed</returns>
    protected RawError? End(PoolProducer producer, out FinishProgress progress)
    {
        progress = FinishProgress.Pending;
        switch (producer.Finish(ProductionOutcome.Complete))
        {
            case ProducerError.QueueFull:
                return null;
            case { } error:
                return RawError.FromProducer(error);
        }
        this.Finished = true;
        progress = FinishProgress.Finished;
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The bytes of a full block, which a pool slot holds
    /// </summary>
    public int BlockBytesOfSlot { get; }

    /// <summary>
    /// True once production ended, complete or failed; no more blocks are accepted
    /// </summary>
    public bool Finished { get; private set; }

    /// <summary>
    /// Some published block has not come back to the pool yet
    /// </summary>
    public bool HoldsSlots => this._published.Count != 0;

    /// <summary>
    /// Whether the audio the stream has covers the device's need, or is the whole stream. The staged bytes count: the
    /// first flush after the start publishes them.
    /// </summary>
    public bool StartReady =>
        this.Finished || (this._heldBytes + (ulong)this.Staged) / (ulong)this._frameBytes >= this._needFrames;

    /// <summary>
    /// Whether the renderer needs a short block: it holds less than the device's need, or at most the block it is
    /// playing
    /// </summary>
    protected bool FlushDue =>
        this._published.Count <= 1 || (this._playing && this._heldBytes / (ulong)this._frameBytes < this._needFrames);

    /// <summary>
    /// The staging block, published when full or when the renderer needs it
    /// </summary>
    protected byte[] Staging { get; } = new byte[RawStream.BlockBytes];

    /// <summary>
    /// The bytes staged
    /// </summary>
    protected int Staged { get; set; }

    /// <summary>
    /// The bytes reclaimed: the audio the output took back
    /// </summary>
    protected ulong ReclaimedBytes { get; private set; }

    #endregion

    #region Nested types

    /// <summary>
    /// A published block
    /// </summary>
    /// <param name="Bytes">The staged bytes the block holds</param>
    /// <param name="WireBytes">The wire bytes it stands for</param>
    private readonly record struct PublishedBlock(int Bytes, ulong WireBytes);

    #endregion
}
