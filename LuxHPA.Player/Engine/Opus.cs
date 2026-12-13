using LuxHPA.Player.Configuration;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Session;
using LuxHPA.Protocol.Messages;
using System.Buffers.Binary;
using LogLevel = LuxHPA.Output.LogLevel;

namespace LuxHPA.Player.Engine;

/// <summary>
/// The Opus packets of an epoch in front of the pool producer. Whole blocks wait compressed in a queue of about ten
/// seconds; the packets are decoded one at a time into 16-bit stereo PCM at 48 kHz, staged as the engine's 32-bit
/// words, whenever the pool has a free slot. Each packet decodes to the units its TOC declares. The pre-skip at the start of the epoch and the units past the last block are dropped. Every
/// published block carries the wire bytes of the packets decoded into it, which <see cref="Reclaim"/> gives back as
/// credit.
/// </summary>
internal sealed class OpusStream : IAudioStream
{
    #region Constants

    /// <summary>
    /// The compressed audio the stream queues: ten seconds at the highest bit rate LuxDSP encodes, 320 kbps
    /// </summary>
    public const ulong QueueBytes = 10 * 320_000 / 8;

    /// <summary>
    /// The decoded PCM rate
    /// </summary>
    private const uint RATE_HZ = 48_000;

    /// <summary>
    /// The bytes of a decoded frame in the pool: two 32-bit words
    /// </summary>
    private const int FRAME_BYTES = 8;

    #endregion

    #region Fields

    /// <summary>
    /// The decoder of the output
    /// </summary>
    private readonly IOpusDecoder _decoder;

    /// <summary>
    /// The compressed packets received and not yet decoded, each with its 16-bit big-endian length, from
    /// <see cref="_queueStart"/> to <see cref="_queueEnd"/>
    /// </summary>
    private readonly byte[] _queue = new byte[QueueBytes + RawStream.BlockBytes];

    /// <summary>
    /// The frames of the last packet decoded, interleaved
    /// </summary>
    private readonly short[] _decoded = new short[IOpusDecoder.MAX_PACKET_FRAMES * IOpusDecoder.CHANNELS];

    /// <summary>
    /// The staging block: decoded frames as the engine's words, published when full or when the renderer needs them
    /// </summary>
    private readonly byte[] _staging = new byte[RawStream.BlockBytes];

    /// <summary>
    /// Every published block not yet reclaimed, oldest first
    /// </summary>
    private readonly Queue<PublishedBlock> _published = new Queue<PublishedBlock>();

    /// <summary>
    /// The start of the queued packets
    /// </summary>
    private int _queueStart;

    /// <summary>
    /// The end of the queued packets
    /// </summary>
    private int _queueEnd;

    /// <summary>
    /// The next frame of <see cref="_decoded"/> to stage
    /// </summary>
    private int _decodedOffset;

    /// <summary>
    /// The frames of <see cref="_decoded"/> that play: those past them are the padding of the last block
    /// </summary>
    private int _decodedFrames;

    /// <summary>
    /// The frames staged
    /// </summary>
    private int _stagedFrames;

    /// <summary>
    /// The pre-skip of the epoch
    /// </summary>
    private readonly ulong _codecDelay;

    /// <summary>
    /// The pre-skip units still to drop
    /// </summary>
    private ulong _preSkip;

    /// <summary>
    /// The units the received blocks declare
    /// </summary>
    private ulong _declaredUnits;

    /// <summary>
    /// The declared units decoded, the dropped ones included
    /// </summary>
    private ulong _decodedUnits;

    /// <summary>
    /// The wire bytes of the packets decoded and not yet carried by a published block
    /// </summary>
    private ulong _unpublishedBytes;

    /// <summary>
    /// The wire bytes of the packets decoded after the last published block, given back by the next
    /// <see cref="Reclaim"/> once the stream finished
    /// </summary>
    private ulong _finishedBytes;

    /// <summary>
    /// Slots returned and not yet paired with a descriptor
    /// </summary>
    private ulong _pendingSlots;

    /// <summary>
    /// Descriptors returned and not yet paired with a slot
    /// </summary>
    private ulong _pendingDescriptors;

    /// <summary>
    /// Frames published and not yet reclaimed: the audio the renderer holds
    /// </summary>
    private ulong _heldFrames;

    /// <summary>
    /// Frames reclaimed: the audio the output took back
    /// </summary>
    private ulong _reclaimedFrames;

    /// <summary>
    /// Output frames the device takes before it can play without starving, bounded by half the pool
    /// </summary>
    private ulong _needFrames;

    /// <summary>
    /// Playback started: from then on staged frames are published whenever the renderer holds less than the need
    /// </summary>
    private bool _playing;

    #endregion

    #region Constructor

    /// <summary>
    /// A stream that decodes with <paramref name="decoder"/> and drops the first <paramref name="preSkip"/> units
    /// </summary>
    /// <param name="decoder">The decoder, at the start of a stream</param>
    /// <param name="preSkip">The pre-skip of the epoch</param>
    private OpusStream(IOpusDecoder decoder, ulong preSkip)
    {
        this._decoder = decoder;
        this._codecDelay = preSkip;
        this._preSkip = preSkip;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Admits the stream as the one segment of the controller's playback epoch, with the decoder returned to the start
    /// of a stream
    /// </summary>
    /// <param name="controller">The engine controller</param>
    /// <param name="producer">The pool producer</param>
    /// <param name="format">The wire format</param>
    /// <param name="preSkip">The <c>codec_delay_units</c> of the epoch</param>
    /// <param name="decoder">The decoder of the output</param>
    /// <param name="stream">The stream, null on an error</param>
    /// <returns>The error, null when the stream is admitted</returns>
    public static RawError? Prepare(
        EngineController controller, PoolProducer producer, AudioFormat.Opus format, uint preSkip, IOpusDecoder decoder,
        out OpusStream stream)
    {
        PlaybackEpoch playbackEpoch;
        StreamSegmentDescriptor descriptor;

        stream = null!;
        if (CanonicalFormat(format, out CanonicalAudioFormat canonical) is { } formatError)
            return formatError;
        try
        {
            decoder.Reset();
        }
        catch (OpusDecodeException resetError)
        {
            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"Opus decoder reset: {resetError.Message}");
            return RawError.Of(RawErrorKind.Decode);
        }
        playbackEpoch = controller.PlaybackEpoch;
        descriptor = StreamSegmentDescriptor.Pcm(new SegmentDescriptor(new SegmentId(playbackEpoch.Value), playbackEpoch, canonical.AsPcm!.Value));
        if (controller.TryAdmitRaw(descriptor, WireLayout.Pcm, out AdmissionTicket? ticket) is { } admission)
            return admission;
        if (producer.Begin(ticket) is { } begin)
        {
            ticket.Dispose();
            return RawError.FromProducer(begin);
        }
        stream = new OpusStream(decoder, preSkip);
        return null;
    }

    /// <summary>
    /// The engine format of Opus: PCM at 48 kHz in 32-bit words; <see cref="RawErrorKind.Format"/> for any other rate
    /// or channel count
    /// </summary>
    /// <param name="format">The wire format</param>
    /// <param name="canonical">The canonical format</param>
    /// <returns>The error, null when the stream takes the format</returns>
    public static RawError? CanonicalFormat(AudioFormat.Opus format, out CanonicalAudioFormat canonical)
    {
        canonical = default;
        if (format.SampleRateHz != RATE_HZ || format.Channels != RawStream.StreamChannels
            || SampleRate.Create(RATE_HZ, out SampleRate rate) is not null || ValidBits.Create(32, out ValidBits bits) is not null)
            return RawError.Of(RawErrorKind.Format);
        canonical = CanonicalAudioFormat.Pcm(new CanonicalPcmFormat(rate, bits));
        return null;
    }

    /// <summary>
    /// Adds the units of the next block to those the stream plays: the decoded units past them are the padding of the
    /// last block. The segment is to publish every declared unit past the pre-skip, so a skip reaches into the queued
    /// packets.
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="units">The units the block declares</param>
    /// <returns>The error, null when the units were recorded</returns>
    public RawError? Declare(PoolProducer producer, uint units)
    {
        this._declaredUnits += units;
        return producer.Promise(this._declaredUnits - Math.Min(this._declaredUnits, this._codecDelay)) is { } error
            ? RawError.FromProducer(error)
            : null;
    }

    /// <summary>
    /// Queues the data of a protocol block whole, then decodes what the pool has room for. The credit of the sender
    /// never exceeds the queue, so a block that does not fit is refused as <see cref="RawErrorKind.Overflow"/>
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="data">The data of the block, or the rest of it</param>
    /// <param name="copied">The bytes taken: all of them</param>
    /// <returns>The error, null when the data was queued</returns>
    public RawError? Push(PoolProducer producer, ReadOnlySpan<byte> data, out int copied)
    {
        copied = 0;
        if (this.Finished || data.IsEmpty || data.Length > RawStream.BlockBytes)
            return RawError.Of(RawErrorKind.Phase);
        if (this._queueEnd + data.Length > this._queue.Length)
        {
            this._queue.AsSpan(this._queueStart, this._queueEnd - this._queueStart).CopyTo(this._queue);
            this._queueEnd -= this._queueStart;
            this._queueStart = 0;
            if (this._queueEnd + data.Length > this._queue.Length)
                return RawError.Of(RawErrorKind.Overflow);
        }
        data.CopyTo(this._queue.AsSpan(this._queueEnd));
        this._queueEnd += data.Length;
        copied = data.Length;
        return this.Decode(producer);
    }

    /// <summary>
    /// Sets the output frames the opened device takes before it can play without starving, at most half of
    /// <paramref name="poolBytes"/>
    /// </summary>
    /// <param name="frames">The frames the device takes</param>
    /// <param name="poolBytes">The bytes of the pool</param>
    public void SetDeviceNeed(ulong frames, ulong poolBytes) => this._needFrames = Math.Min(frames, poolBytes / 2 / FRAME_BYTES);

    /// <summary>
    /// Records that playback started
    /// </summary>
    public void SetPlaying() => this._playing = true;

    /// <summary>
    /// Decodes what the pool has room for, then publishes the staged frames as a short block when the renderer holds
    /// less than the device's need, or at most the block it is playing
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <returns>The error, null when the stream published what it could</returns>
    public RawError? TryFlush(PoolProducer producer)
    {
        bool shortOfNeed;

        if (this.Finished)
            return null;
        if (this.Decode(producer) is { } decodeError)
            return decodeError;
        shortOfNeed = this._playing && this._heldFrames < this._needFrames;
        if (this._stagedFrames == 0 || ((ulong)this._published.Count > 1 && !shortOfNeed))
            return null;
        return this.Publish(producer, this._stagedFrames) is { } error && !error.NoRoom ? error : null;
    }

    /// <summary>
    /// Decodes and publishes every queued packet, then the producer End. When a slot or queue is temporarily full it
    /// answers <see cref="FinishProgress.Pending"/> and the next call resumes where it stopped. A queue that ends
    /// inside a packet is refused as <see cref="RawErrorKind.Alignment"/>
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="progress">Whether production ended</param>
    /// <returns>The error, null when the stream progressed</returns>
    public RawError? TryFinish(PoolProducer producer, out FinishProgress progress)
    {
        progress = FinishProgress.Pending;
        if (this.Finished)
            return RawError.Of(RawErrorKind.Phase);
        if (this.Decode(producer) is { } decodeError)
            return decodeError;
        if (this._decodedOffset < this._decodedFrames || this._stagedFrames == RawStream.BlockBytes / FRAME_BYTES)
            return null;
        if (this._queueEnd - this._queueStart >= 2
            && this._queueEnd - this._queueStart >= 2 + BinaryPrimitives.ReadUInt16BigEndian(this._queue.AsSpan(this._queueStart)))
            return null;
        if (this._queueEnd != this._queueStart)
            return RawError.Of(RawErrorKind.Alignment);
        if (this._stagedFrames != 0 && this.Publish(producer, this._stagedFrames) is { } tail)
            return tail.NoRoom ? null : tail;
        switch (producer.Finish(ProductionOutcome.Complete))
        {
            case ProducerError.QueueFull:
                return null;
            case { } error:
                return RawError.FromProducer(error);
        }
        // Packets that decoded to dropped units only follow the last block published
        this._finishedBytes = this._unpublishedBytes;
        this._unpublishedBytes = 0;
        this.Finished = true;
        progress = FinishProgress.Finished;
        return null;
    }

    /// <summary>
    /// Ends production as failed, dropping the queued packets and the staged frames, and returns the decoder to the
    /// start of a stream. Does nothing once the stream finished.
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
        try
        {
            this._decoder.Reset();
        }
        catch (OpusDecodeException resetError)
        {
            Log.Write(LogComponent.Middleware, LogLevel.Warn, $"Opus decoder reset: {resetError.Message}");
            return RawError.Of(RawErrorKind.Decode);
        }
        return null;
    }

    /// <summary>
    /// Reclaims one returned slot with its descriptor and returns the wire bytes of the packets decoded into it, as
    /// credit for the sender. Once the stream finished, the bytes of packets that decoded to dropped units only come
    /// back with the next call.
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="bytes">The wire bytes, 0 when no slot came back</param>
    /// <returns>The error, null when the slot was reclaimed or none came back</returns>
    public RawError? Reclaim(PoolProducer producer, out ulong bytes)
    {
        ReclaimProgress progress;
        PublishedBlock block;

        bytes = this._finishedBytes;
        this._finishedBytes = 0;
        if (bytes != 0)
            return null;
        progress = producer.ReclaimOne();
        if (progress.Slot)
            this._pendingSlots++;
        if (progress.Descriptor)
            this._pendingDescriptors++;
        if (this._pendingSlots == 0 || this._pendingDescriptors == 0)
            return null;
        this._pendingSlots--;
        this._pendingDescriptors--;
        if (!this._published.TryDequeue(out block) || (ulong)block.Frames > this._heldFrames)
            return RawError.Of(RawErrorKind.Overflow);
        this._heldFrames -= (ulong)block.Frames;
        this._reclaimedFrames += (ulong)block.Frames;
        bytes = block.WireBytes;
        return null;
    }

    /// <summary>
    /// The credit window of an Opus stream is its queue: the packets in the pool were decoded out of it
    /// </summary>
    /// <param name="poolBytes">The bytes of the pool</param>
    /// <returns><see cref="QueueBytes"/></returns>
    public ulong CreditWindow(ulong poolBytes) => QueueBytes;

    #endregion

    #region Private methods

    /// <summary>
    /// Stages the frames of the decoded packets and publishes every full block, decoding the next queued packet
    /// whenever the staging block has room, until the queue holds no whole packet or the pool has no free slot
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <returns>The error, null when the stream decoded what it could</returns>
    private RawError? Decode(PoolProducer producer)
    {
        int slotFrames = RawStream.BlockBytes / FRAME_BYTES;

        while (true)
        {
            int length;
            ReadOnlySpan<byte> packet;
            int frames;
            ulong plays;
            ulong dropped;

            if (this._stagedFrames == slotFrames)
            {
                if (this.Publish(producer, slotFrames) is { } full)
                    return full.NoRoom ? null : full;
                continue;
            }
            if (this._decodedOffset < this._decodedFrames)
            {
                int count = Math.Min(slotFrames - this._stagedFrames, this._decodedFrames - this._decodedOffset);
                ReadOnlySpan<short> samples = this._decoded.AsSpan(this._decodedOffset * IOpusDecoder.CHANNELS, count * IOpusDecoder.CHANNELS);
                Span<byte> words = this._staging.AsSpan(this._stagedFrames * FRAME_BYTES, count * FRAME_BYTES);

                // A 16-bit sample fills the top of its word
                for (int index = 0; index < samples.Length; index++)
                    BinaryPrimitives.WriteInt32LittleEndian(words.Slice(4 * index), samples[index] << 16);
                this._stagedFrames += count;
                this._decodedOffset += count;
                continue;
            }
            if (this._queueEnd - this._queueStart < 2)
                return null;
            length = BinaryPrimitives.ReadUInt16BigEndian(this._queue.AsSpan(this._queueStart));
            if (this._queueEnd - this._queueStart < 2 + length)
                return null;
            packet = this._queue.AsSpan(this._queueStart + 2, length);
            try
            {
                frames = this._decoder.Decode(packet, this._decoded);
            }
            catch (OpusDecodeException decodeError)
            {
                Log.Write(LogComponent.Middleware, LogLevel.Warn, $"Opus packet of {length} bytes: {decodeError.Message}");
                return RawError.Of(RawErrorKind.Decode);
            }
            // The positions of the epoch count the units of the TOC: every packet decodes to the units it declares
            if ((uint)frames != AudioFormat.Opus.PacketUnits(packet))
            {
                Log.Write(LogComponent.Middleware, LogLevel.Warn,
                    $"Opus packet of {length} bytes: {frames} frames decoded, {AudioFormat.Opus.PacketUnits(packet)} in its TOC");
                return RawError.Of(RawErrorKind.Decode);
            }
            this._queueStart += 2 + length;
            this._unpublishedBytes += (ulong)(2 + length);
            // The units past those declared are the padding of the last block; the pre-skip comes first
            plays = Math.Min((ulong)frames, this._declaredUnits - Math.Min(this._declaredUnits, this._decodedUnits));
            dropped = Math.Min(plays, this._preSkip);
            this._decodedUnits += plays;
            this._preSkip -= dropped;
            this.DroppedUnits += dropped;
            this._decodedOffset = (int)dropped;
            this._decodedFrames = (int)plays;
        }
    }

    /// <summary>
    /// Publishes the first <paramref name="frames"/> staged frames as one block carrying the wire bytes of the packets
    /// decoded since the last block, and keeps the rest staged
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="frames">The frames of the block</param>
    /// <returns>The error, null when the block was published</returns>
    private RawError? Publish(PoolProducer producer, int frames)
    {
        int bytes = frames * FRAME_BYTES;

        if (producer.Acquire(out AudioWriteLease lease) is { } refused)
            return RawError.FromProducer(refused);
        if (lease.IsDsd || bytes > lease.Pcm.Samples.Length)
        {
            lease.Dispose();
            return RawError.Of(RawErrorKind.Format);
        }
        this._staging.AsSpan(0, bytes).CopyTo(lease.Pcm.Samples);
        if (lease.Pcm.Publish(new PcmFrames((ulong)frames)) is { } failure)
        {
            lease.Dispose();
            return RawError.FromPublish(failure);
        }
        this._published.Enqueue(new PublishedBlock(frames, this._unpublishedBytes));
        this._unpublishedBytes = 0;
        this._heldFrames += (ulong)frames;
        this._staging.AsSpan(bytes, (this._stagedFrames - frames) * FRAME_BYTES).CopyTo(this._staging);
        this._stagedFrames -= frames;
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The bytes of a full block, which a pool slot holds
    /// </summary>
    public int BlockBytesOfSlot => RawStream.BlockBytes;

    /// <summary>
    /// True once production ended through <see cref="TryFinish"/> or <see cref="Fail"/>; no more blocks are accepted
    /// </summary>
    public bool Finished { get; private set; }

    /// <summary>
    /// Some published block has not come back to the pool yet
    /// </summary>
    public bool HoldsSlots => this._published.Count != 0;

    /// <summary>
    /// Whether the decoded audio covers the device's need, or is the whole stream. The staged frames count: the first
    /// flush after the start publishes them.
    /// </summary>
    public bool StartReady => this.Finished || this._heldFrames + (ulong)this._stagedFrames >= this._needFrames;

    /// <summary>
    /// The frames the output took back and the pre-skip dropped
    /// </summary>
    public ulong PassedUnits => this._reclaimedFrames + this.DroppedUnits;

    /// <summary>
    /// The pre-skip units dropped: they count as played
    /// </summary>
    public ulong DroppedUnits { get; private set; }

    #endregion

    #region Nested types

    /// <summary>
    /// A published block
    /// </summary>
    /// <param name="Frames">The frames the block holds</param>
    /// <param name="WireBytes">The wire bytes of the packets decoded into it</param>
    private readonly record struct PublishedBlock(int Frames, ulong WireBytes);

    #endregion
}
