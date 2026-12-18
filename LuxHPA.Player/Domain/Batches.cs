// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using System.Buffers.Binary;

namespace LuxHPA.Player.Domain;

/// <summary>
/// Marker byte of the next DoP frame. Markers alternate between <c>0x05</c> and <c>0xFA</c> frame by frame.
/// </summary>
internal enum DopPhase
{
    /// <summary>
    /// The next marker is <c>0x05</c>
    /// </summary>
    Marker05,
    /// <summary>
    /// The next marker is <c>0xFA</c>
    /// </summary>
    MarkerFa,
}

/// <summary>
/// The marker of a DoP phase and the phase that follows it
/// </summary>
internal static class DopPhases
{
    extension(DopPhase phase)
    {
        /// <summary>
        /// DoP marker byte of this phase
        /// </summary>
        public byte Marker => phase == DopPhase.Marker05 ? (byte)0x05 : (byte)0xfa;

        /// <summary>
        /// Phase after <paramref name="frames"/> more DoP frames
        /// </summary>
        /// <param name="frames">DoP frames to advance by</param>
        /// <returns>The phase of the frame that follows them</returns>
        public DopPhase Advanced(ulong frames)
        {
            if (frames % 2 == 0)
                return phase;
            return phase == DopPhase.Marker05 ? DopPhase.MarkerFa : DopPhase.Marker05;
        }
    }
}

/// <summary>
/// Read view over canonical PCM frames stored as pool byte pairs, four pairs a frame; samples are decoded
/// little-endian on access
/// </summary>
/// <param name="bytes">The stored bytes, eight a frame</param>
internal readonly ref struct PcmFrameView(ReadOnlySpan<byte> bytes)
{
    /// <summary>
    /// The stored bytes, eight a frame
    /// </summary>
    private readonly ReadOnlySpan<byte> _bytes = bytes;

    /// <summary>
    /// Whole frames in the view
    /// </summary>
    public int Length => this._bytes.Length / 8;

    /// <summary>
    /// Frame at <paramref name="index"/>, which must be below <see cref="Length"/>
    /// </summary>
    /// <param name="index">Index of the frame</param>
    /// <returns>The decoded frame</returns>
    public CanonicalPcmFrame Frame(int index) => new CanonicalPcmFrame(
        BinaryPrimitives.ReadInt32LittleEndian(this._bytes.Slice(index * 8, 4)),
        BinaryPrimitives.ReadInt32LittleEndian(this._bytes.Slice(index * 8 + 4, 4)));

    /// <summary>
    /// View of the frames from <paramref name="start"/> to <paramref name="end"/>, which must not pass
    /// <see cref="Length"/>
    /// </summary>
    /// <param name="start">First frame of the view</param>
    /// <param name="end">Frame after the last one of the view</param>
    /// <returns>The view</returns>
    public PcmFrameView Slice(int start, int end) => new PcmFrameView(this._bytes.Slice(start * 8, (end - start) * 8));
}

/// <summary>
/// Why publishing a lease failed: a count of zero or above capacity, an overflowing published total, a cancelled or
/// superseded segment, or a full forward queue
/// </summary>
internal enum PublishError
{
    /// <summary>
    /// The segment's published total would overflow <see cref="ulong"/>
    /// </summary>
    Arithmetic,
    /// <summary>
    /// A PCM frame count of zero or above the slot capacity
    /// </summary>
    InvalidFrameCount,
    /// <summary>
    /// A DSD bit count of zero or above the slot capacity
    /// </summary>
    InvalidBitCount,
    /// <summary>
    /// The segment was cancelled
    /// </summary>
    Cancelled,
    /// <summary>
    /// Further production of the segment was revoked; what it already published stays playable
    /// </summary>
    Superseded,
    /// <summary>
    /// The forward queue to the renderer is full; a later publish can succeed
    /// </summary>
    QueueFull,
}

/// <summary>
/// The origin of the batch identities of one renderer storage: the generation of the last batch it issued
/// </summary>
internal sealed class BatchOrigin
{
    /// <summary>
    /// Generation of the last batch issued
    /// </summary>
    public ulong Generation;
}

/// <summary>
/// Batch identity, unique within one renderer storage origin, which it compares by reference. The generation does
/// not wrap.
/// </summary>
/// <param name="Origin">Renderer storage origin that issued the batch</param>
/// <param name="Generation">Generation of the batch within its origin</param>
internal readonly record struct BatchId(BatchOrigin Origin, ulong Generation);

/// <summary>
/// Execution state captured when the batch is built; later controls apply to the next batch. A paused silence batch
/// commits against its initial residue.
/// </summary>
/// <param name="State">Execution state when the batch was built</param>
/// <param name="Sequence">Sequence of the last execution action applied when the batch was built; null before the
/// first</param>
internal readonly record struct PlanExecutionSnapshot(ExecutionState State, CommandSeq? Sequence);

/// <summary>
/// PCM batch built by the renderer for one prepare: identity, binding, content or silence, gains and execution
/// state, frame count, and the transport and content positions it starts at
/// </summary>
/// <param name="Id">Identity of the batch, which its commits name</param>
/// <param name="Playback">Playback epoch of the batch</param>
/// <param name="Binding">PCM binding the batch was built for</param>
/// <param name="Content">The segment whose content the batch plays; null for silence the renderer generates</param>
/// <param name="PcmGain">Final stereo scaling</param>
/// <param name="Execution">Execution state of the batch</param>
/// <param name="Frames">PCM frames in the batch</param>
/// <param name="TransportBase">Output frames the endpoint had accepted before this batch</param>
/// <param name="ContentBase">Position within the current segment before this batch</param>
internal readonly record struct BatchPlan(
    BatchId Id, PlaybackEpoch Playback, PcmBinding Binding, SegmentDescriptor? Content, PcmGainSnapshot PcmGain,
    PlanExecutionSnapshot Execution, PcmFrames Frames, OutputFrames TransportBase, ContentPosition ContentBase);

/// <summary>
/// What a prepare asks for: content when available, or silence only
/// </summary>
internal enum PrepareMode
{
    /// <summary>
    /// Content when the execution state allows it, silence otherwise
    /// </summary>
    Content,
    /// <summary>
    /// Silence, whatever is queued
    /// </summary>
    Silence,
}

/// <summary>
/// Request to the renderer for at most <paramref name="Frames"/> output frames on <paramref name="Binding"/>
/// </summary>
/// <param name="Binding">Binding the frames are for; it must be the bound one, if any</param>
/// <param name="Mode">Content or silence only</param>
/// <param name="Frames">Most frames the batch may hold, in the binding's unit; zero is refused</param>
internal readonly record struct PrepareRequest(OutputBinding Binding, PrepareMode Mode, OutputFrames Frames);

/// <summary>
/// PCM batch ready to pack: its plan, the frames committed so far, and the samples still to output; an active batch
/// keeps its plan until consumed
/// </summary>
/// <param name="plan">Plan of the batch</param>
/// <param name="accepted">Frames of the batch committed so far</param>
/// <param name="samples">Remaining samples of the batch</param>
internal readonly ref struct PreparedBatch(BatchPlan plan, PcmFrames accepted, ReadOnlySpan<CanonicalPcmFrame> samples)
{
    /// <summary>
    /// Plan of the batch
    /// </summary>
    public BatchPlan Plan { get; } = plan;

    /// <summary>
    /// Frames of the batch committed so far
    /// </summary>
    public PcmFrames Accepted { get; } = accepted;

    /// <summary>
    /// Remaining samples of the batch
    /// </summary>
    public ReadOnlySpan<CanonicalPcmFrame> Samples { get; } = samples;
}

/// <summary>
/// DSD batch built by the renderer for one prepare: identity, binding, content or silence, frame and valid-bit
/// counts, mute, DoP phase, execution state, and the content position it starts at
/// </summary>
/// <param name="Id">Identity of the batch, which its commits name</param>
/// <param name="Playback">Playback epoch of the batch</param>
/// <param name="Binding">Bitstream binding of the batch</param>
/// <param name="Content">The DSD segment whose content the batch plays; null for DSD silence (<c>0x69</c>) the
/// renderer generates, with no valid bits</param>
/// <param name="Frames">Output frames in the batch, in the binding's unit</param>
/// <param name="ValidBits">Content bits per channel; zero for silence. Short of the frames times the quantum only at
/// a segment's end, where the rest of the last frame is DSD silence.</param>
/// <param name="Muted">Volume 0 the player outputs itself: the batch carries DSD silence in place of its
/// content</param>
/// <param name="Phase">DoP marker of the first frame of the batch</param>
/// <param name="Execution">Execution state of the batch</param>
/// <param name="ContentBase">Position within the current segment before this batch</param>
internal readonly record struct DsdBatchPlan(
    BatchId Id, PlaybackEpoch Playback, BitstreamBinding Binding, DsdSegmentDescriptor? Content, OutputFrames Frames,
    DsdBits ValidBits, bool Muted, DopPhase Phase, PlanExecutionSnapshot Execution,
    ContentPosition ContentBase);

/// <summary>
/// Stored bits of a DSD segment: <see cref="ValidBits"/> bits per channel, starting <see cref="BitOffset"/> bits
/// into <see cref="Pairs"/>
/// </summary>
/// <param name="pairs">Stereo byte pairs holding the bits, left byte first</param>
/// <param name="bitOffset">Bits per channel skipped at the start of the pairs</param>
/// <param name="validBits">Bits per channel of content from the offset on</param>
internal readonly ref struct DsdDataView(ReadOnlySpan<byte> pairs, DsdBits bitOffset, DsdBits validBits)
{
    /// <summary>
    /// Stereo byte pairs holding the bits, left byte first
    /// </summary>
    public ReadOnlySpan<byte> Pairs { get; } = pairs;

    /// <summary>
    /// Bits per channel skipped at the start of <see cref="Pairs"/>
    /// </summary>
    public DsdBits BitOffset { get; } = bitOffset;

    /// <summary>
    /// Bits per channel of content from <see cref="BitOffset"/> on
    /// </summary>
    public DsdBits ValidBits { get; } = validBits;
}

/// <summary>
/// DSD batch ready to pack. The spans, at most two and set ones first, cover the whole original plan, and the packer
/// selects the accepted bit prefix itself; silence has none.
/// </summary>
/// <param name="plan">Plan of the batch</param>
/// <param name="accepted">Output frames of the batch committed so far</param>
/// <param name="spanCount">Spans of content: zero for silence, one or two</param>
/// <param name="first">The first span, when there is one</param>
/// <param name="second">The second span, when there are two</param>
internal readonly ref struct PreparedDsdBatch(
    DsdBatchPlan plan, OutputFrames accepted, int spanCount, DsdDataView first, DsdDataView second)
{
    /// <summary>
    /// Plan of the batch
    /// </summary>
    public DsdBatchPlan Plan { get; } = plan;

    /// <summary>
    /// Output frames of the batch committed so far
    /// </summary>
    public OutputFrames Accepted { get; } = accepted;

    /// <summary>
    /// Spans of content in order: zero for silence, one or two
    /// </summary>
    public int SpanCount { get; } = spanCount;

    /// <summary>
    /// The first span, when <see cref="SpanCount"/> is at least one
    /// </summary>
    public DsdDataView First { get; } = first;

    /// <summary>
    /// The second span, when <see cref="SpanCount"/> is two
    /// </summary>
    public DsdDataView Second { get; } = second;
}

/// <summary>
/// A prepared PCM or DSD batch
/// </summary>
internal readonly ref struct PreparedAudioBatch
{
    #region Constructor

    /// <summary>
    /// Holds one of the two batches
    /// </summary>
    /// <param name="pcm">The PCM batch, default for DSD</param>
    /// <param name="dsd">The DSD batch, default for PCM</param>
    /// <param name="isDsd">The batch is DSD</param>
    private PreparedAudioBatch(PreparedBatch pcm, PreparedDsdBatch dsd, bool isDsd)
    {
        this.Pcm = pcm;
        this.Dsd = dsd;
        this.IsDsd = isDsd;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// A PCM batch
    /// </summary>
    /// <param name="batch">The PCM batch</param>
    /// <returns>The prepared batch</returns>
    public static PreparedAudioBatch FromPcm(PreparedBatch batch) => new PreparedAudioBatch(batch, default, false);

    /// <summary>
    /// A DSD batch
    /// </summary>
    /// <param name="batch">The DSD batch</param>
    /// <returns>The prepared batch</returns>
    public static PreparedAudioBatch FromDsd(PreparedDsdBatch batch) => new PreparedAudioBatch(default, batch, true);

    #endregion

    #region Properties

    /// <summary>
    /// The batch is DSD
    /// </summary>
    public bool IsDsd { get; }

    /// <summary>
    /// The PCM batch, when <see cref="IsDsd"/> is false
    /// </summary>
    public PreparedBatch Pcm { get; }

    /// <summary>
    /// The DSD batch, when <see cref="IsDsd"/> is true
    /// </summary>
    public PreparedDsdBatch Dsd { get; }

    #endregion
}

/// <summary>
/// Borrowed stereo output storage: one buffer holding both channels, with the stride in bytes between successive
/// frames. Left and right samples are adjacent and padding bytes are left untouched. Every packing call validates the
/// layout, even for zero frames.
/// </summary>
internal readonly ref struct PcmOutputLayout
{
    #region Constructor

    /// <summary>
    /// Holds the buffer and its stride
    /// </summary>
    /// <param name="bytes">The interleaved buffer</param>
    /// <param name="stride">Bytes from one frame to the next</param>
    private PcmOutputLayout(Span<byte> bytes, PackedBytes stride)
    {
        this.Bytes = bytes;
        this.Stride = stride;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// One buffer holding both channels, <paramref name="stride"/> bytes from one frame to the next
    /// </summary>
    /// <param name="bytes">The interleaved buffer</param>
    /// <param name="stride">Bytes from one frame to the next</param>
    /// <returns>The layout</returns>
    public static PcmOutputLayout Interleaved(Span<byte> bytes, PackedBytes stride) => new PcmOutputLayout(bytes, stride);

    #endregion

    #region Properties

    /// <summary>
    /// The interleaved buffer
    /// </summary>
    public Span<byte> Bytes { get; }

    /// <summary>
    /// Bytes from one frame to the next
    /// </summary>
    public PackedBytes Stride { get; }

    #endregion
}

/// <summary>
/// PCM output buffer as described by the output adapter. Packing checks that the binding matches the batch on
/// endpoint and rate.
/// </summary>
/// <param name="binding">PCM binding of the output</param>
/// <param name="format">Sample format of the buffer</param>
/// <param name="layout">Buffer the samples are written to</param>
internal readonly ref struct PcmDestination(PcmBinding binding, PcmFormat format, PcmOutputLayout layout)
{
    /// <summary>
    /// PCM binding of the output; it must equal the batch's
    /// </summary>
    public PcmBinding Binding { get; } = binding;

    /// <summary>
    /// Sample format of the buffer; conversion applies no dither
    /// </summary>
    public PcmFormat Format { get; } = format;

    /// <summary>
    /// Buffer the samples are written to
    /// </summary>
    public PcmOutputLayout Layout { get; } = layout;
}

/// <summary>
/// DSD output buffer as described by the output adapter. Packing requires the batch's binding and a storage format
/// of the same bitstream mode.
/// </summary>
/// <param name="binding">Bitstream binding of the output</param>
/// <param name="format">Storage format</param>
/// <param name="layout">Buffer the words are written to</param>
internal readonly ref struct DsdDestination(BitstreamBinding binding, DsdFormat format, PcmOutputLayout layout)
{
    /// <summary>
    /// Bitstream binding of the output; it must equal the batch's
    /// </summary>
    public BitstreamBinding Binding { get; } = binding;

    /// <summary>
    /// Storage format, of the same bitstream mode as the binding
    /// </summary>
    public DsdFormat Format { get; } = format;

    /// <summary>
    /// Buffer the words are written to
    /// </summary>
    public PcmOutputLayout Layout { get; } = layout;
}

/// <summary>
/// Why a PCM or DSD pack was refused. Validation runs before the first write, so a refused pack writes nothing.
/// </summary>
internal enum PcmPackingError
{
    /// <summary>
    /// A frame count is not in the binding's unit
    /// </summary>
    Unit,
    /// <summary>
    /// The destination binding, or for DSD its storage mode, does not match the batch
    /// </summary>
    Binding,
    /// <summary>
    /// The batch contradicts itself: accepted, sample, span or valid-bit counts that do not agree with its plan
    /// </summary>
    InconsistentBatch,
    /// <summary>
    /// More frames than the batch has left
    /// </summary>
    ExcessFrames,
    /// <summary>
    /// A stride smaller than the bytes it has to hold
    /// </summary>
    InvalidStride,
    /// <summary>
    /// The frames would end past the end of the buffer
    /// </summary>
    DestinationTooSmall,
    /// <summary>
    /// A size or an offset overflowed
    /// </summary>
    Arithmetic,
}

/// <summary>
/// What a prepare gave
/// </summary>
internal enum PrepareOutcome
{
    /// <summary>
    /// A batch to pack and commit
    /// </summary>
    Batch,
    /// <summary>
    /// No output is bound yet
    /// </summary>
    Unbound,
    /// <summary>
    /// The front segment needs an output in another format
    /// </summary>
    FormatRequired,
    /// <summary>
    /// The renderer holds the batch back for now: a boundary, a cancellation, a skip or a format delay is in
    /// progress, and a later prepare may give one
    /// </summary>
    Deferred,
    /// <summary>
    /// No content is ready to read and the stream has not ended
    /// </summary>
    AwaitingInput,
    /// <summary>
    /// The software queue observed so far is empty; the stream may still continue
    /// </summary>
    Drained,
}

/// <summary>
/// Outcome of a prepare: a batch, or why there is none
/// </summary>
internal readonly ref struct PrepareResult
{
    #region Constructor

    /// <summary>
    /// Holds the outcome with its batch or required format
    /// </summary>
    /// <param name="outcome">What the prepare gave</param>
    /// <param name="batch">The batch, default unless <see cref="PrepareOutcome.Batch"/></param>
    /// <param name="required">The required format, default unless <see cref="PrepareOutcome.FormatRequired"/></param>
    private PrepareResult(PrepareOutcome outcome, PreparedAudioBatch batch, CanonicalAudioFormat required)
    {
        this.Outcome = outcome;
        this.Batch = batch;
        this.Required = required;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// A batch to pack and commit
    /// </summary>
    /// <param name="batch">The prepared batch</param>
    /// <returns>The result</returns>
    public static PrepareResult FromBatch(PreparedAudioBatch batch) => new PrepareResult(PrepareOutcome.Batch, batch, default);

    /// <summary>
    /// The front segment needs an output in <paramref name="format"/>
    /// </summary>
    /// <param name="format">The format the front segment needs</param>
    /// <returns>The result</returns>
    public static PrepareResult FormatRequired(CanonicalAudioFormat format) => new PrepareResult(PrepareOutcome.FormatRequired, default, format);

    /// <summary>
    /// An outcome without a batch or a format
    /// </summary>
    /// <param name="outcome">What the prepare gave</param>
    /// <returns>The result</returns>
    public static PrepareResult Of(PrepareOutcome outcome) => new PrepareResult(outcome, default, default);

    #endregion

    #region Properties

    /// <summary>
    /// What the prepare gave
    /// </summary>
    public PrepareOutcome Outcome { get; }

    /// <summary>
    /// The batch, for <see cref="PrepareOutcome.Batch"/>
    /// </summary>
    public PreparedAudioBatch Batch { get; }

    /// <summary>
    /// The format the front segment needs, for <see cref="PrepareOutcome.FormatRequired"/>
    /// </summary>
    public CanonicalAudioFormat Required { get; }

    #endregion
}

/// <summary>
/// Why the renderer refused a prepare, a control or an invalidation
/// </summary>
internal enum RenderError
{
    /// <summary>
    /// Controls are due that a pump must apply first, or the turn's work budget ran out
    /// </summary>
    NeedsPump,
    /// <summary>
    /// The request's frame count is not in its binding's unit
    /// </summary>
    Unit,
    /// <summary>
    /// Zero frames requested, or at construction a zero staging size or history capacity, or a DSD batch size that
    /// is not a nonzero multiple of 32 bits
    /// </summary>
    ZeroRequest,
    /// <summary>
    /// The batch identity counter or the DSD edge generation ran out
    /// </summary>
    BatchExhausted,
    /// <summary>
    /// A received segment belongs to a playback epoch later than the renderer's
    /// </summary>
    FuturePlaybackEpoch,
    /// <summary>
    /// The binding is for another endpoint epoch than the current one
    /// </summary>
    BindingEpoch,
    /// <summary>
    /// The binding differs from the bound one or does not fit a pending format change
    /// </summary>
    BindingConflict,
    /// <summary>
    /// The storage or the receiver still holds state of a previous renderer
    /// </summary>
    ReceiverBusy,
    /// <summary>
    /// The timeline cannot take a received record: its row is taken, or its segment is missing or already ended
    /// </summary>
    MetadataCapacity,
    /// <summary>
    /// A count or a size overflowed
    /// </summary>
    Arithmetic,
    /// <summary>
    /// The pool or a received record is in an unexpected state
    /// </summary>
    PoolState,
    /// <summary>
    /// A time earlier than the last one the renderer was given
    /// </summary>
    BackwardsTime,
}

/// <summary>
/// Why the renderer refused to commit frames of a batch
/// </summary>
internal enum CommitError
{
    /// <summary>
    /// The count is not in the binding's unit
    /// </summary>
    Unit,
    /// <summary>
    /// The batch is not the active one, belongs to another playback epoch or was invalidated
    /// </summary>
    StaleBatch,
    /// <summary>
    /// The batch belongs to another endpoint epoch than the current one
    /// </summary>
    EndpointEpoch,
    /// <summary>
    /// The binding is not the one the renderer is bound to
    /// </summary>
    Binding,
    /// <summary>
    /// More frames than the batch has left
    /// </summary>
    ExcessFrames,
    /// <summary>
    /// A frame count overflowed
    /// </summary>
    Arithmetic,
    /// <summary>
    /// The renderer or the pool is in an unexpected state
    /// </summary>
    PoolState,
}

/// <summary>
/// State of the active batch after a successful commit
/// </summary>
/// <param name="Accepted">Frames of the batch accepted so far, this commit included</param>
/// <param name="Remaining">Frames of the batch still to commit; zero ends the batch</param>
/// <param name="MaintenancePending">True when this commit ended a batch that read a segment</param>
internal readonly record struct CommitResult(OutputFrames Accepted, OutputFrames Remaining, bool MaintenancePending);
