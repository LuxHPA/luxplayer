// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Engine;

/// <summary>
/// Where a PCM batch reads
/// </summary>
/// <param name="Segment">The segment the block belongs to</param>
/// <param name="Block">The retained block read</param>
/// <param name="Start">Frame offset in the block</param>
/// <param name="LogicalStart">The matching frame position in the segment</param>
internal readonly record struct SourceSpan(SegmentHandle Segment, RetainedBlockId Block, ulong Start, ulong LogicalStart);

/// <summary>
/// A DSD block tail shorter than one 32-bit word, kept after its slot went back to the
/// pool so it can play with the next block. It is the only copy of that content.
/// </summary>
internal sealed class DsdEdge
{
    #region Fields

    /// <summary>
    /// The segment of the tail; null while the edge is empty
    /// </summary>
    public SegmentHandle? Segment;

    /// <summary>
    /// Bit position of the tail in its segment
    /// </summary>
    public ulong LogicalStart;

    /// <summary>
    /// Generation of the tail, matching the receiver's edge credit
    /// </summary>
    public ulong Generation;

    /// <summary>
    /// The tail's four stereo byte pairs, left byte first
    /// </summary>
    public readonly byte[] Pairs = new byte[8];

    /// <summary>
    /// Bits per channel of the tail
    /// </summary>
    public ulong Valid;

    /// <summary>
    /// Bits per channel already consumed
    /// </summary>
    public ulong Consumed;

    #endregion

    #region Public methods

    /// <summary>
    /// Empties the edge; its generation stays
    /// </summary>
    public void Clear()
    {
        this.Segment = null;
        this.Valid = 0;
        this.Consumed = 0;
    }

    #endregion
}

/// <summary>
/// Source of a DSD span: the edge, by its generation, or a retained block
/// </summary>
internal readonly record struct DsdSource
{
    /// <summary>
    /// A source with its fields
    /// </summary>
    /// <param name="isEdge">The source is the edge</param>
    /// <param name="generation">Generation of the edge</param>
    /// <param name="block">The retained block</param>
    private DsdSource(bool isEdge, ulong generation, RetainedBlockId block)
    {
        this.IsEdge = isEdge;
        this.Generation = generation;
        this.Block = block;
    }

    /// <summary>
    /// The edge of <paramref name="generation"/>
    /// </summary>
    public static DsdSource Edge(ulong generation) => new DsdSource(true, generation, default);

    /// <summary>
    /// A retained block
    /// </summary>
    public static DsdSource FromBlock(RetainedBlockId block) => new DsdSource(false, 0, block);

    /// <summary>
    /// The source is the edge
    /// </summary>
    public bool IsEdge { get; }

    /// <summary>
    /// Generation of the edge, when <see cref="IsEdge"/>
    /// </summary>
    public ulong Generation { get; }

    /// <summary>
    /// The retained block, unless <see cref="IsEdge"/>
    /// </summary>
    public RetainedBlockId Block { get; }
}

/// <summary>
/// Bits a DSD batch reads from one source
/// </summary>
/// <param name="Source">The edge or a retained block</param>
/// <param name="Start">First bit per channel in the source</param>
/// <param name="Valid">Bits per channel read</param>
internal readonly record struct DsdSpan(DsdSource Source, ulong Start, ulong Valid);

/// <summary>
/// A prepared DSD batch waiting for commits. DSD is packed straight from its spans,
/// without staging.
/// </summary>
/// <param name="Plan">Plan of the batch</param>
/// <param name="Segment">The segment the batch reads; null for silence</param>
/// <param name="LogicalStart">Bit position in the segment where the batch starts</param>
/// <param name="First">The first span, if any</param>
/// <param name="Second">The second span, set only after the first</param>
/// <param name="Accepted">Output frames already committed</param>
/// <param name="TransitionSilence">The batch is the silence of a format delay</param>
internal readonly record struct ActiveDsdBatch(
    DsdBatchPlan Plan, SegmentHandle? Segment, ulong LogicalStart, DsdSpan? First, DsdSpan? Second, ulong Accepted,
    bool TransitionSilence);

/// <summary>
/// A prepared PCM batch whose frames sit in staging
/// </summary>
/// <param name="Plan">Plan of the batch</param>
/// <param name="Source">Where the batch reads; null for silence</param>
/// <param name="Accepted">Frames already committed</param>
/// <param name="TransitionSilence">The batch is the silence of a format delay</param>
internal readonly record struct ActiveBatch(BatchPlan Plan, SourceSpan? Source, ulong Accepted, bool TransitionSilence);

/// <summary>
/// Preallocated PCM frames of the batch being played, already gain-processed
/// </summary>
internal sealed class Staging
{
    #region Constructor

    /// <summary>
    /// A staging of <paramref name="frames"/> frames
    /// </summary>
    public Staging(int frames)
    {
        this.Samples = new CanonicalPcmFrame[frames];
    }

    #endregion

    #region Public methods

    /// <summary>
    /// The batch's frames not yet committed
    /// </summary>
    public PreparedBatch View(ActiveBatch batch) => new PreparedBatch(
        batch.Plan, new PcmFrames(batch.Accepted),
        this.Samples.AsSpan((int)batch.Accepted, (int)(batch.Plan.Frames.Value - batch.Accepted)));

    #endregion

    #region Properties

    /// <summary>
    /// The staged frames
    /// </summary>
    public CanonicalPcmFrame[] Samples { get; }

    #endregion
}
