// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Session;
using LuxHPA.Protocol.Messages;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LuxHPA.Player.Engine;

/// <summary>
/// Kind of <see cref="RawError"/>
/// </summary>
internal enum RawErrorKind
{
    /// <summary>
    /// The ledger refused the segment
    /// </summary>
    Admission,
    /// <summary>
    /// The wire layout does not fit the segment
    /// </summary>
    Qualification,
    /// <summary>
    /// The pool producer refused an operation
    /// </summary>
    Producer,
    /// <summary>
    /// The pool refused to publish a block
    /// </summary>
    Publish,
    /// <summary>
    /// The controller already holds a segment, a source or a barrier
    /// </summary>
    Busy,
    /// <summary>
    /// Called after the stream finished, or with an empty or oversized block
    /// </summary>
    Phase,
    /// <summary>
    /// The wire format is not little-endian signed stereo PCM or stereo DSD, or its rate
    /// or bit depth is out of range
    /// </summary>
    Format,
    /// <summary>
    /// A block does not end on a whole frame
    /// </summary>
    Alignment,
    /// <summary>
    /// A counter overflowed
    /// </summary>
    Overflow,
    /// <summary>
    /// The Opus decoder refused a packet or its reset
    /// </summary>
    Decode,
}

/// <summary>
/// Reason the raw path refused a stream operation, with the ledger's, the
/// qualification's, the producer's or the pool's own reason
/// </summary>
internal readonly record struct RawError
{
    /// <summary>
    /// An error of <paramref name="kind"/> with its nested reasons
    /// </summary>
    private RawError(
        RawErrorKind kind, AdmissionError admission, QualificationError qualification, ProducerError producer,
        PublishError publish)
    {
        this.Kind = kind;
        this.Admission = admission;
        this.Qualification = qualification;
        this.Producer = producer;
        this.Publish = publish;
    }

    /// <summary>
    /// An error without a nested reason
    /// </summary>
    public static RawError Of(RawErrorKind kind) => new RawError(kind, default, default, default, default);

    /// <summary>
    /// The ledger refused the segment
    /// </summary>
    public static RawError FromAdmission(AdmissionError error) =>
        new RawError(RawErrorKind.Admission, error, default, default, default);

    /// <summary>
    /// The wire layout does not fit the segment
    /// </summary>
    public static RawError FromQualification(QualificationError error) =>
        new RawError(RawErrorKind.Qualification, default, error, default, default);

    /// <summary>
    /// The pool producer refused an operation
    /// </summary>
    public static RawError FromProducer(ProducerError error) =>
        new RawError(RawErrorKind.Producer, default, default, error, default);

    /// <summary>
    /// The pool refused to publish a block
    /// </summary>
    public static RawError FromPublish(PublishError error) =>
        new RawError(RawErrorKind.Publish, default, default, default, error);

    /// <summary>
    /// Why the operation was refused
    /// </summary>
    public RawErrorKind Kind { get; }

    /// <summary>
    /// The ledger's reason, for <see cref="RawErrorKind.Admission"/>
    /// </summary>
    public AdmissionError Admission { get; }

    /// <summary>
    /// The qualification's reason, for <see cref="RawErrorKind.Qualification"/>
    /// </summary>
    public QualificationError Qualification { get; }

    /// <summary>
    /// The producer's reason, for <see cref="RawErrorKind.Producer"/>
    /// </summary>
    public ProducerError Producer { get; }

    /// <summary>
    /// The pool's reason, for <see cref="RawErrorKind.Publish"/>
    /// </summary>
    public PublishError Publish { get; }

    /// <summary>
    /// A transient shortage of slots or descriptors: the call can be repeated
    /// </summary>
    public bool NoRoom => this.Kind == RawErrorKind.Producer && (this.Producer == ProducerError.NoSlot || this.Producer == ProducerError.NoDescriptor);
}

/// <summary>
/// Engine controller wrapped for the middleware session, with its own sequence of
/// invalidation ids for power and endpoint changes. It is the playback model of the
/// <see cref="Outputs.OutputCoordinator"/>.
/// </summary>
internal sealed class RawPlayback
{
    #region Fields

    /// <summary>
    /// Id of the next invalidation; null once ids are exhausted
    /// </summary>
    private InvalidationSeq? _nextInvalidation = new InvalidationSeq(1);

    /// <summary>
    /// The output failed beyond recovery
    /// </summary>
    private bool _failed;

    #endregion

    #region Constructor

    /// <summary>
    /// The playback of <paramref name="controller"/>
    /// </summary>
    public RawPlayback(EngineController controller)
    {
        this.Controller = controller;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Ends the playback epoch: what it admitted is cancelled and the output moves to the
    /// next epoch, held and still open
    /// </summary>
    public SessionError? RequestBarrier(ControlOwner owner)
    {
        if (this._nextInvalidation is not { } id)
            return SessionError.IdentityExhausted;
        if (this.Controller.RequestBarrier(id, owner, out _) is { } error)
            return SessionError.FromBarrier(error);
        this.AdvanceInvalidation(id);
        return null;
    }

    /// <summary>
    /// Disables the output as <see cref="EngineController.DisableOutput"/>,
    /// under the next invalidation id
    /// </summary>
    public SessionError? DisableOutput(MonotonicTime now, ControlOwner owner)
    {
        if (this._nextInvalidation is not { } id)
            return SessionError.IdentityExhausted;
        if (this.Controller.DisableOutput(now, id, owner) is { } error)
            return SessionError.FromPower(error);
        this.AdvanceInvalidation(id);
        return null;
    }

    /// <summary>
    /// Queues an execution action as <see cref="EngineController.QueueOutput"/> and
    /// returns its sequence
    /// </summary>
    public SessionError? QueueExecution(ControlOwner owner, ExecutionAction action, out CommandSeq sequence) =>
        this.Controller.QueueOutput(owner, OrderedAction.FromExecution(action), out sequence) is { } error
            ? SessionError.FromOutput(error)
            : null;

    /// <summary>
    /// Queues a software gain setter, applied from the next prepared
    /// batch
    /// </summary>
    public SessionError? QueuePcmVolume(ControlOwner owner, PcmControls controls, out CommandSeq sequence) =>
        this.Controller.QueueOutput(owner, OrderedAction.FromPcm(controls), out sequence) is { } error
            ? SessionError.FromOutput(error)
            : null;

    /// <summary>
    /// Queues a hardware volume write; the new level applies once the output owner
    /// completes the write
    /// </summary>
    public SessionError? QueueHardwareVolume(ControlOwner owner, PcmControls controls, out CommandSeq sequence) =>
        this.Controller.QueueOutput(owner, OrderedAction.FromHardwareVolume(controls), out sequence) is { } error
            ? SessionError.FromOutput(error)
            : null;

    /// <summary>
    /// As <see cref="EngineController.OutputApplied"/>
    /// </summary>
    public bool OutputApplied(CommandSeq sequence) => this.Controller.OutputApplied(sequence);

    /// <summary>
    /// As <see cref="EngineController.OutputOrderedApplied"/>
    /// </summary>
    public bool OutputOrderedApplied(CommandSeq sequence) => this.Controller.OutputOrderedApplied(sequence);

    /// <summary>
    /// One control step of the middleware session: advances output power, dispatches the
    /// power request, polls the output and sends at most one command, then polls the ledger for
    /// the raw segment. An output refused as busy, as during a barrier, is not an error.
    /// </summary>
    public SessionError? Drive(MonotonicTime now, ControlOwner owner, IEndpointPowerPort power)
    {
        if (this._nextInvalidation is not { } id)
            return SessionError.IdentityExhausted;
        if (this.Controller.ProgressPower(now, id, owner, out IngressDispatch dispatch) is { } powerError)
            return SessionError.FromPower(powerError);
        if (dispatch == IngressDispatch.Accepted)
            this.AdvanceInvalidation(id);
        this.Controller.DispatchPower(power);
        // A barrier closes the output's admission until it completes
        if (this.Controller.ProgressOutput(owner, out _) is { } outputError && outputError.Kind != OutputErrorKind.Busy)
            return SessionError.FromOutput(outputError);
        this.Controller.PollRaw();
        return null;
    }

    /// <summary>
    /// Reports an output that failed or was lost beyond recovery; playback stops
    /// </summary>
    public void OutputFailed()
    {
        this._failed = true;
        this.Controller.CancelRaw();
    }

    /// <summary>
    /// Hands the engine the output's acknowledgement of a power request
    /// </summary>
    public SessionError? AcceptPowerAck(EndpointPowerAck receipt, ControlOwner owner)
    {
        bool close = receipt.Request.Action == EndpointPowerAction.Close;
        if (this.Controller.AcceptPowerAck(receipt, owner, out _) is { } error)
            return SessionError.FromPower(error);
        if (close)
            this.ClosedAt = Stopwatch.GetTimestamp();
        return null;
    }

    /// <summary>
    /// Hands the engine the output's report that an open failed; playback stops
    /// </summary>
    public SessionError? AcceptOpenFailed(EndpointOpenFailed receipt, ControlOwner owner) =>
        this.Controller.AcceptOpenFailed(receipt, owner) is { } error ? SessionError.FromPower(error) : null;

    /// <summary>
    /// Whether <paramref name="change"/> is still the pending endpoint change and no stop
    /// or shutdown has overtaken it
    /// </summary>
    public bool EndpointChangeCurrent(EndpointChange change) => this.Controller.EndpointChangeCurrent(change);

    /// <summary>
    /// Asks the engine to move the output to the format of <paramref name="need"/>; an
    /// <see cref="OutputErrorKind.Busy"/> output error means the output coordinator retries on a later
    /// turn
    /// </summary>
    public SessionError? RequestEndpointChange(FormatNeed need, ControlOwner owner, out EndpointChange change)
    {
        change = default;
        if (this._nextInvalidation is not { } id)
            return SessionError.IdentityExhausted;
        if (this.Controller.RequestEndpointChange(need, id, owner, out change) is { } error)
            return SessionError.FromOutput(error);
        this.AdvanceInvalidation(id);
        return null;
    }

    /// <summary>
    /// Completes the endpoint change the output acknowledged with its new binding
    /// </summary>
    public SessionError? AcceptEndpointChange(EndpointChangeAck receipt, ControlOwner owner) =>
        this.Controller.AcceptEndpointChange(receipt, owner) is { } error ? SessionError.FromOutput(error) : null;

    /// <summary>
    /// Starts closing an endpoint unused by playback; a
    /// <see cref="PowerErrorKind.Busy"/> power error means the output coordinator retries on a later
    /// turn
    /// </summary>
    public SessionError? RetireClosedEndpoint(ControlOwner owner)
    {
        if (this._nextInvalidation is not { } id)
            return SessionError.IdentityExhausted;
        if (this.Controller.RetireClosedEndpoint(id, owner) is { } error)
            return SessionError.FromPower(error);
        this.AdvanceInvalidation(id);
        return null;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Moves to the id after <paramref name="used"/> when it was the next one
    /// </summary>
    private void AdvanceInvalidation(InvalidationSeq used)
    {
        if (this._nextInvalidation == used)
            this._nextInvalidation = used.TryNext(out InvalidationSeq next) ? next : null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// The wrapped controller, which admits, cancels and releases the raw segment
    /// </summary>
    public EngineController Controller { get; }

    /// <summary>
    /// When the output last closed, at the idle time or on request, as a
    /// <see cref="Stopwatch"/> timestamp; null if it never closed
    /// </summary>
    public long? ClosedAt { get; private set; }

    /// <summary>
    /// As <see cref="EngineController.OutputExecution"/>
    /// </summary>
    public ExecutionSnapshot? OutputExecution => this.Controller.OutputExecution;

    /// <summary>
    /// As <see cref="EngineController.OutputUnderruns"/>
    /// </summary>
    public ulong OutputUnderruns => this.Controller.OutputUnderruns;

    /// <summary>
    /// Whether the output takes no new work because it failed beyond recovery
    /// </summary>
    public bool OutputAdmissionClosed => this._failed;

    #endregion
}

/// <summary>
/// Result of <see cref="IAudioStream.TryFinish"/>: <see cref="Pending"/> when a slot or
/// queue was full and the call must be repeated
/// </summary>
internal enum FinishProgress
{
    /// <summary>
    /// A slot or queue was full: call again
    /// </summary>
    Pending,
    /// <summary>
    /// Production ended
    /// </summary>
    Finished,
}

/// <summary>
/// One staging block for network bytes in front of the pool producer. The block is
/// published when full, and as a shorter block when the renderer is about to run out of audio or
/// at End.
/// </summary>
internal sealed class RawStream : IAudioStream
{
    #region Constants

    /// <summary>
    /// Size of the staging block, and the largest block <see cref="Push"/> accepts
    /// </summary>
    public const int BlockBytes = 16 * 1024;

    /// <summary>
    /// The render pipeline carries interleaved stereo only; other channel counts are
    /// refused
    /// </summary>
    public const ushort StreamChannels = 2;

    #endregion

    #region Fields

    /// <summary>
    /// The staging block
    /// </summary>
    private readonly byte[] _staging = new byte[BlockBytes];

    /// <summary>
    /// Bytes of a little-endian PCM sample, aligned to the most significant bit; 0 for DSD
    /// </summary>
    private readonly int _sampleBytes;

    /// <summary>
    /// DSD bytes come least significant bit first
    /// </summary>
    private readonly bool _reverseBits;

    /// <summary>
    /// One output frame: a PCM frame, or one bitstream quantum per channel. A short block
    /// carries a multiple of it and the rest stays staged, so every block ends on an output
    /// frame and only the stream's own tail can be shorter.
    /// </summary>
    private readonly int _flushBytes;

    /// <summary>
    /// Every published short block not yet reclaimed, oldest first
    /// </summary>
    private readonly Queue<ShortSlot> _shortSlots = new Queue<ShortSlot>();

    /// <summary>
    /// Bytes staged
    /// </summary>
    private int _used;

    /// <summary>
    /// Blocks published
    /// </summary>
    private ulong _publishedSlots;

    /// <summary>
    /// Blocks reclaimed with both their slot and their descriptor
    /// </summary>
    private ulong _reclaimedSlots;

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
    /// Bytes reclaimed: the audio the output took back
    /// </summary>
    private ulong _reclaimedBytes;

    /// <summary>
    /// Output frames the device takes before it can play without starving, bounded by half
    /// the pool
    /// </summary>
    private ulong _needFrames;

    /// <summary>
    /// Playback started: from then on staged bytes are published whenever the renderer holds
    /// less than the need
    /// </summary>
    private bool _playing;

    #endregion

    #region Constructor

    /// <summary>
    /// A stream whose wire samples have <paramref name="sampleBytes"/> bytes, flushed in
    /// multiples of <paramref name="flushBytes"/> and published in blocks of at most
    /// <paramref name="blockBytes"/>
    /// </summary>
    private RawStream(int sampleBytes, bool reverseBits, int flushBytes, int blockBytes)
    {
        this._sampleBytes = sampleBytes;
        this._reverseBits = reverseBits;
        this._flushBytes = flushBytes;
        this.BlockBytesOfSlot = blockBytes;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Admits the stream as the one segment of the controller's playback epoch
    /// </summary>
    public static RawError? Prepare(
        EngineController controller, PoolProducer producer, AudioFormat format, WireLayout layout, out RawStream stream)
    {
        stream = null!;
        if (WireFormat(format, out CanonicalAudioFormat canonical, out int sampleBytes, out bool reverseBits) is { } formatError)
            return formatError;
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
        int flushBytes;
        int blockBytes;
        if (sampleBytes != 0)
        {
            flushBytes = sampleBytes * StreamChannels;
            blockBytes = flushBytes * AppConfig.Block;
        }
        else
        {
            flushBytes = (int)(layout.Quantum / 8) * StreamChannels;
            blockBytes = BlockBytes;
        }
        stream = new RawStream(sampleBytes, reverseBits, flushBytes, blockBytes);
        return null;
    }

    /// <summary>
    /// A raw block holds exactly the units it declares: its data alone says what it plays
    /// </summary>
    /// <param name="producer">The pool producer</param>
    /// <param name="units">The units the block declares</param>
    /// <returns>Null</returns>
    public RawError? Declare(PoolProducer producer, uint units) => null;

    /// <summary>
    /// Copies as much of a protocol block as fits into the staging block and returns the
    /// bytes copied, 0 when no pool slot is free. The caller commits wire flow control only for the
    /// bytes copied.
    /// </summary>
    public RawError? Push(PoolProducer producer, ReadOnlySpan<byte> data, out int copied)
    {
        copied = 0;
        if (this.Finished || data.IsEmpty || data.Length > BlockBytes)
            return RawError.Of(RawErrorKind.Phase);
        if (this._used == this.BlockBytesOfSlot && this.Publish(producer, this.BlockBytesOfSlot) is { } full)
            return full.NoRoom ? null : full;
        copied = Math.Min(data.Length, this.BlockBytesOfSlot - this._used);
        data.Slice(0, copied).CopyTo(this._staging.AsSpan(this._used));
        this._used += copied;
        if (this._used == this.BlockBytesOfSlot && this.Publish(producer, this.BlockBytesOfSlot) is { } error && !error.NoRoom)
            return error;
        return null;
    }

    /// <summary>
    /// Sets the output frames the opened device takes before it can play without
    /// starving, at most half of <paramref name="poolBytes"/>
    /// </summary>
    public void SetDeviceNeed(ulong frames, ulong poolBytes) =>
        this._needFrames = Math.Min(frames, poolBytes / 2 / (ulong)this._flushBytes);

    /// <summary>
    /// Records that playback started
    /// </summary>
    public void SetPlaying() => this._playing = true;

    /// <summary>
    /// Publishes the staged whole output frames as a short block when the renderer holds
    /// less than the device's need, or at most the block it is playing: received audio plays
    /// without waiting for End. A slot or descriptor shortage leaves them for a
    /// retry.
    /// </summary>
    public RawError? TryFlush(PoolProducer producer)
    {
        bool shortOfNeed = this._playing && this._heldBytes / (ulong)this._flushBytes < this._needFrames;
        if (this.Finished || this._used < this._flushBytes || (this._publishedSlots - this._reclaimedSlots > 1 && !shortOfNeed))
            return null;
        return this.Publish(producer, this._used - this._used % this._flushBytes) is { } error && !error.NoRoom ? error : null;
    }

    /// <summary>
    /// Publishes the staged tail, then the producer End. When a slot or queue is
    /// temporarily full it answers <see cref="FinishProgress.Pending"/> and the next call resumes
    /// where it stopped.
    /// </summary>
    public RawError? TryFinish(PoolProducer producer, out FinishProgress progress)
    {
        progress = FinishProgress.Pending;
        if (this.Finished)
            return RawError.Of(RawErrorKind.Phase);
        if (this._used != 0 && this.Publish(producer, this._used) is { } tail)
            return tail.NoRoom ? null : tail;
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

    /// <summary>
    /// Ends production as failed, dropping the staged bytes. Does nothing once the stream
    /// finished.
    /// </summary>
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
    /// Reclaims one returned slot with its descriptor and returns the bytes it held, as
    /// wire credit for the sender. Credit is granted only when the pool gives a slot back.
    /// </summary>
    public RawError? Reclaim(PoolProducer producer, out ulong bytes)
    {
        bytes = 0;
        ReclaimProgress progress = producer.ReclaimOne();
        if (progress.Slot)
        {
            if (this._pendingSlots == ulong.MaxValue)
                return RawError.Of(RawErrorKind.Overflow);
            this._pendingSlots++;
        }
        if (progress.Descriptor)
        {
            if (this._pendingDescriptors == ulong.MaxValue)
                return RawError.Of(RawErrorKind.Overflow);
            this._pendingDescriptors++;
        }
        if (this._pendingSlots == 0 || this._pendingDescriptors == 0)
            return null;
        this._pendingSlots--;
        this._pendingDescriptors--;
        if (this._reclaimedSlots == ulong.MaxValue)
            return RawError.Of(RawErrorKind.Overflow);
        this._reclaimedSlots++;
        int length = this.BlockBytesOfSlot;
        if (this._shortSlots.TryPeek(out ShortSlot shortSlot) && shortSlot.Slot == this._reclaimedSlots)
        {
            this._shortSlots.Dequeue();
            length = shortSlot.Bytes;
        }
        if ((ulong)length > this._heldBytes)
            return RawError.Of(RawErrorKind.Overflow);
        this._heldBytes -= (ulong)length;
        this._reclaimedBytes += (ulong)length;
        bytes = (ulong)length;
        return null;
    }

    /// <summary>
    /// The credit window of a raw stream is its pool: what the sender has outstanding sits in the pool
    /// </summary>
    /// <param name="poolBytes">The bytes of the pool</param>
    /// <returns><paramref name="poolBytes"/></returns>
    public ulong CreditWindow(ulong poolBytes) => poolBytes;

    /// <summary>
    /// Canonical engine format for a wire format, or <see cref="RawErrorKind.Format"/> when
    /// the raw path refuses it
    /// </summary>
    public static RawError? CanonicalFormat(AudioFormat format, out CanonicalAudioFormat canonical) =>
        WireFormat(format, out canonical, out _, out _);

    #endregion

    #region Private methods

    /// <summary>
    /// Publishes the first <paramref name="bytes"/> staged bytes as one block, converting
    /// PCM samples to the engine's 32-bit words, and keeps the rest staged
    /// </summary>
    private RawError? Publish(PoolProducer producer, int bytes)
    {
        if (bytes % (this._sampleBytes != 0 ? this._flushBytes : 2) != 0)
            return RawError.Of(RawErrorKind.Alignment);
        if (producer.Acquire(out AudioWriteLease lease) is { } refused)
            return RawError.FromProducer(refused);
        if (lease.IsDsd == (this._sampleBytes != 0))
        {
            lease.Dispose();
            return RawError.Of(RawErrorKind.Format);
        }
        if (this._sampleBytes != 0)
        {
            PcmProducerLease pcm = lease.Pcm;
            Span<byte> samples = pcm.Samples;
            Span<byte> wire = this._staging.AsSpan(0, bytes);
            int count = bytes / this._sampleBytes;
            if (count > samples.Length / 4)
            {
                lease.Dispose();
                return RawError.Of(RawErrorKind.Format);
            }
            // A sample fills the top bytes of the engine's 32-bit word
            ref byte from = ref MemoryMarshal.GetReference(wire);
            ref byte to = ref MemoryMarshal.GetReference(samples);
            switch (this._sampleBytes)
            {
                case 4:
                    wire.CopyTo(samples);
                    break;
                case 2:
                    for (int index = 0; index < count; index++)
                        ByteOrder.StoreLe32(ref Unsafe.Add(ref to, 4 * index), (uint)ByteOrder.LoadLe16(ref Unsafe.Add(ref from, 2 * index)) << 16);
                    break;
                default:
                    for (int index = 0; index < count; index++)
                    {
                        ref byte sample = ref Unsafe.Add(ref from, 3 * index);
                        ByteOrder.StoreLe32(
                            ref Unsafe.Add(ref to, 4 * index),
                            ((uint)ByteOrder.LoadLe16(ref sample) << 8) | ((uint)Unsafe.Add(ref sample, 2) << 24));
                    }
                    break;
            }
            if (pcm.Publish(new PcmFrames((ulong)(bytes / this._flushBytes))) is { } failure)
            {
                lease.Dispose();
                return RawError.FromPublish(failure);
            }
        }
        else
        {
            DsdProducerLease dsd = lease.Dsd;
            Span<byte> pairs = dsd.Pairs;
            if (this._reverseBits)
                ByteOrder.ReverseBits(this._staging.AsSpan(0, bytes), pairs);
            else
                this._staging.AsSpan(0, bytes).CopyTo(pairs);
            if (dsd.Publish(new DsdBits((ulong)bytes / 2 * 8)) is { } failure)
            {
                lease.Dispose();
                return RawError.FromPublish(failure);
            }
        }
        if (this._publishedSlots == ulong.MaxValue)
            return RawError.Of(RawErrorKind.Overflow);
        this._publishedSlots++;
        if (bytes < this.BlockBytesOfSlot)
            this._shortSlots.Enqueue(new ShortSlot(this._publishedSlots, bytes));
        if ((ulong)bytes > ulong.MaxValue - this._heldBytes)
            return RawError.Of(RawErrorKind.Overflow);
        this._heldBytes += (ulong)bytes;
        this._staging.AsSpan(bytes, this._used - bytes).CopyTo(this._staging);
        this._used -= bytes;
        return null;
    }

    /// <summary>
    /// The canonical format of a wire format and how its bytes are read: the bytes of a PCM
    /// sample (0 for DSD) and whether DSD bytes come least significant bit first
    /// </summary>
    private static RawError? WireFormat(
        AudioFormat format, out CanonicalAudioFormat canonical, out int sampleBytes, out bool reverseBits)
    {
        canonical = default;
        sampleBytes = 0;
        reverseBits = false;
        switch (format)
        {
            case AudioFormat.Pcm pcm:
                if (pcm.SampleType != PcmSampleType.SignedInteger || pcm.Endianness != Endianness.Little
                    || pcm.Channels != StreamChannels || pcm.Validate() is not null
                    || SampleRate.Create(pcm.SampleRateHz, out SampleRate rate) is not null || pcm.ValidBits > byte.MaxValue
                    || ValidBits.Create((byte)pcm.ValidBits, out ValidBits bits) is not null)
                    return RawError.Of(RawErrorKind.Format);
                canonical = CanonicalAudioFormat.Pcm(new CanonicalPcmFormat(rate, bits));
                sampleBytes = (pcm.ValidBits + 7) / 8;
                return null;
            case AudioFormat.Dsd dsd:
                if (dsd.Channels != StreamChannels || DsdBitRate.Create(dsd.BitRateHz, out DsdBitRate bitRate) is not null)
                    return RawError.Of(RawErrorKind.Format);
                canonical = CanonicalAudioFormat.Dsd(new CanonicalDsdFormat(bitRate));
                reverseBits = dsd.BitOrder == DsdBitOrder.LsbFirst;
                return null;
            default:
                return RawError.Of(RawErrorKind.Format);
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// The bytes of a full block, which a pool slot holds
    /// </summary>
    public int BlockBytesOfSlot { get; }

    /// <summary>
    /// True once production ended through <see cref="TryFinish"/> or <see cref="Fail"/>;
    /// no more blocks are accepted
    /// </summary>
    public bool Finished { get; private set; }

    /// <summary>
    /// Some published block has not come back to the pool yet
    /// </summary>
    public bool HoldsSlots => this._publishedSlots > this._reclaimedSlots;

    /// <summary>
    /// The bytes reclaimed and the staged bytes shorter than a short block, as wire units: no flush publishes those
    /// bytes, so the stream holds them back until the audio that follows them or End, and they no longer count as
    /// buffered
    /// </summary>
    public ulong PassedUnits
    {
        get
        {
            ulong passed = this._reclaimedBytes + (this.Finished || this._used >= this._flushBytes ? 0 : (ulong)this._used);

            // A DSD byte carries 8 units of one channel
            return this._sampleBytes != 0 ? passed / (ulong)this._flushBytes : passed * 8 / StreamChannels;
        }
    }

    /// <summary>
    /// A raw stream passes every unit to the output
    /// </summary>
    public ulong DroppedUnits => 0;

    /// <summary>
    /// Whether the received audio covers the device's need, or is the whole stream. The
    /// staged bytes count: the first flush after the start publishes them.
    /// </summary>
    public bool StartReady => this.Finished || (this._heldBytes + (ulong)this._used) / (ulong)this._flushBytes >= this._needFrames;

    #endregion

    #region Nested types

    /// <summary>
    /// A published short block
    /// </summary>
    /// <param name="Slot">Ordinal of the block among the published ones</param>
    /// <param name="Bytes">Bytes the block holds</param>
    private readonly record struct ShortSlot(ulong Slot, int Bytes);

    #endregion
}
