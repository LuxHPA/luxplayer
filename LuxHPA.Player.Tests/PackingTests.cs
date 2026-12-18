// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// PCM packing: literal sample vectors for every format, bounds checks before writing,
/// padding, and renderer suffixes packed without allocating
/// </summary>
public sealed class PackingTests
{
    #region Public methods

    /// <summary>
    /// Every PCM format packs literal signed vectors, whatever the source bit depth
    /// </summary>
    [Fact]
    public void PcmFormatsPackLiteralSignedVectorsWithoutSourceMetadataConversion()
    {
        CanonicalPcmFrame[] samples =
        [
            new CanonicalPcmFrame(0, 0),
            new CanonicalPcmFrame(int.MaxValue, int.MinValue),
            new CanonicalPcmFrame(-65_537, 65_535),
            new CanonicalPcmFrame(0x1234_5678, -0x1234_5678),
        ];
        PcmFormatCase[] cases =
        [
            new PcmFormatCase(PcmFormat.S16Le,
            [
                0x00, 0x00, 0x00, 0x00, 0xff, 0x7f, 0x00, 0x80, 0xfe, 0xff, 0x00, 0x00, 0x34, 0x12,
                0xcb, 0xed,
            ]),
            new PcmFormatCase(PcmFormat.S24In32Le,
            [
                0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0x7f, 0x00, 0x00, 0x00,
                0x80, 0xff, 0xff, 0xfe, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x56, 0x34, 0x12, 0x00,
                0xa9, 0xcb, 0xed, 0xff,
            ]),
            new PcmFormatCase(PcmFormat.S24PackedLe,
            [
                0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0x7f, 0x00, 0x00, 0x80, 0xff, 0xfe,
                0xff, 0xff, 0x00, 0x00, 0x56, 0x34, 0x12, 0xa9, 0xcb, 0xed,
            ]),
            new PcmFormatCase(PcmFormat.S32Le,
            [
                0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0x7f, 0x00, 0x00,
                0x00, 0x80, 0xff, 0xff, 0xfe, 0xff, 0xff, 0xff, 0x00, 0x00, 0x78, 0x56, 0x34, 0x12,
                0x88, 0xa9, 0xcb, 0xed,
            ]),
            new PcmFormatCase(PcmFormat.S16Be,
            [
                0x00, 0x00, 0x00, 0x00, 0x7f, 0xff, 0x80, 0x00, 0xff, 0xfe, 0x00, 0x00, 0x12, 0x34,
                0xed, 0xcb,
            ]),
            new PcmFormatCase(PcmFormat.S24PackedBe,
            [
                0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x7f, 0xff, 0xff, 0x80, 0x00, 0x00, 0xff, 0xfe,
                0xff, 0x00, 0x00, 0xff, 0x12, 0x34, 0x56, 0xed, 0xcb, 0xa9,
            ]),
            new PcmFormatCase(PcmFormat.S32Be,
            [
                0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x7f, 0xff, 0xff, 0xff, 0x80, 0x00,
                0x00, 0x00, 0xff, 0xfe, 0xff, 0xff, 0x00, 0x00, 0xff, 0xff, 0x12, 0x34, 0x56, 0x78,
                0xed, 0xcb, 0xa9, 0x88,
            ]),
        ];

        foreach (PcmFormatCase testCase in cases)
        {
            PcmFormat format = testCase.Format;
            byte[] expected = testCase.Expected;
            ValidatedPoolLayout validated = Layout();
            PoolParts parts = new PoolStorage(validated).Split();
            AdmissionLedger ledger = parts.Ledger;
            PoolProducer producer = parts.Producer;
            PoolReceiver receiver = parts.Receiver;
            Produce(ledger, producer, TestSupport.PcmDescriptor(1), samples);
            Rig renderer = Rig.Create(Attach(receiver, validated, 4, VolumeMode.Fixed));
            Bind(renderer, 1);
            Assert.Null(renderer.Prepare(
                new PrepareRequest(NewPcmBinding(1), PrepareMode.Content, OutputFrames.Pcm(new PcmFrames(4))),
                out PrepareResult result));
            Assert.Equal(PrepareOutcome.Batch, result.Outcome);
            Assert.False(result.Batch.IsDsd);
            PreparedBatch batch = result.Batch.Pcm;
            byte[] bytes = Enumerable.Repeat((byte)0xa5, expected.Length).ToArray();
            PcmDestination destination = new PcmDestination(
                batch.Plan.Binding, format,
                PcmOutputLayout.Interleaved(bytes, new PackedBytes(format.SampleBytes.Value * 2)));
            Assert.Null(PcmPacker.Pack(batch, destination, new PcmFrames(0), new PcmFrames(4)));
            Assert.Equal(expected, bytes);
            BatchId batchId = batch.Plan.Id;
            Assert.Null(renderer.Commit(batchId, NewPcmBinding(1), OutputFrames.Pcm(new PcmFrames(4)), out _));
            renderer.Dispose();
            Assert.True(parts.Recover().Complete);
        }
    }

    /// <summary>
    /// Layouts check every bound before writing and leave padding bytes untouched
    /// </summary>
    [Fact]
    public void PcmLayoutsValidateAllBoundsBeforeWritingAndPreservePadding()
    {
        CanonicalPcmFrame[] samples =
        [
            new CanonicalPcmFrame(0x0012_0000, -0x0012_0000),
            new CanonicalPcmFrame(0x0034_0000, -0x0034_0000),
            new CanonicalPcmFrame(0x0056_0000, -0x0056_0000),
        ];
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, TestSupport.PcmDescriptor(2), samples);
        Rig renderer = Rig.Create(Attach(receiver, validated, 3, VolumeMode.Fixed));
        Bind(renderer, 1);
        Assert.Null(renderer.Prepare(
            new PrepareRequest(NewPcmBinding(1), PrepareMode.Content, OutputFrames.Pcm(new PcmFrames(3))),
            out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.False(result.Batch.IsDsd);
        PreparedBatch batch = result.Batch.Pcm;

        byte[] interleaved = Enumerable.Repeat((byte)0xa5, 32).ToArray();
        byte[] beforeInterleaved = interleaved.ToArray();
        Assert.Null(PcmPacker.Pack(
            batch,
            new PcmDestination(
                batch.Plan.Binding, PcmFormat.S16Le, PcmOutputLayout.Interleaved(interleaved, new PackedBytes(6))),
            new PcmFrames(1), new PcmFrames(2)));
        Assert.Equal([0x12, 0x00, 0xee, 0xff], interleaved.AsSpan(6, 4).ToArray());
        Assert.Equal([0x34, 0x00, 0xcc, 0xff], interleaved.AsSpan(12, 4).ToArray());
        Assert.Equal(beforeInterleaved.AsSpan(10, 2).ToArray(), interleaved.AsSpan(10, 2).ToArray());
        Assert.Equal(beforeInterleaved.AsSpan(16).ToArray(), interleaved.AsSpan(16).ToArray());

        byte[] be = Enumerable.Repeat((byte)0x3c, 24).ToArray();
        Assert.Null(PcmPacker.Pack(
            batch,
            new PcmDestination(
                batch.Plan.Binding, PcmFormat.S24PackedBe, PcmOutputLayout.Interleaved(be, new PackedBytes(7))),
            new PcmFrames(0), new PcmFrames(2)));
        Assert.Equal([0x00, 0x12, 0x00, 0xff, 0xee, 0x00], be.AsSpan(0, 6).ToArray());
        Assert.Equal([0x00, 0x34, 0x00, 0xff, 0xcc, 0x00], be.AsSpan(7, 6).ToArray());
        Assert.Equal(0x3c, be[6]);
        Assert.Equal(Enumerable.Repeat((byte)0x3c, 11), be.AsSpan(13).ToArray());

        byte[] invalidInterleaved = Enumerable.Repeat((byte)0x44, 2).ToArray();
        byte[] beforeInvalidInterleaved = invalidInterleaved.ToArray();
        Assert.Equal(
            PcmPackingError.DestinationTooSmall,
            PcmPacker.Pack(
                batch,
                new PcmDestination(
                    batch.Plan.Binding, PcmFormat.S16Le,
                    PcmOutputLayout.Interleaved(invalidInterleaved, new PackedBytes(4))),
                new PcmFrames(0), new PcmFrames(1)));
        Assert.Equal(beforeInvalidInterleaved, invalidInterleaved);

        byte[] zeroAtEnd = Enumerable.Repeat((byte)0x77, 16).ToArray();
        byte[] beforeZeroAtEnd = zeroAtEnd.ToArray();
        Assert.Null(PcmPacker.Pack(
            batch,
            new PcmDestination(
                batch.Plan.Binding, PcmFormat.S32Le, PcmOutputLayout.Interleaved(zeroAtEnd, new PackedBytes(8))),
            new PcmFrames(2), new PcmFrames(0)));
        Assert.Equal(beforeZeroAtEnd, zeroAtEnd);

        byte[] badZero = Enumerable.Repeat((byte)0x77, 16).ToArray();
        Assert.Equal(
            PcmPackingError.DestinationTooSmall,
            PcmPacker.Pack(
                batch,
                new PcmDestination(
                    batch.Plan.Binding, PcmFormat.S32Le, PcmOutputLayout.Interleaved(badZero, new PackedBytes(8))),
                new PcmFrames(3), new PcmFrames(0)));
        Assert.Equal(Enumerable.Repeat((byte)0x77, 16), badZero);

        byte[] badStride = Enumerable.Repeat((byte)0x88, 8).ToArray();
        Assert.Equal(
            PcmPackingError.InvalidStride,
            PcmPacker.Pack(
                batch,
                new PcmDestination(
                    batch.Plan.Binding, PcmFormat.S32Le, PcmOutputLayout.Interleaved(badStride, new PackedBytes(3))),
                new PcmFrames(0), new PcmFrames(1)));

        byte[] arithmeticBytes = Enumerable.Repeat((byte)0x66, 16).ToArray();
        byte[] beforeArithmetic = arithmeticBytes.ToArray();
        Assert.Equal(
            PcmPackingError.Arithmetic,
            PcmPacker.Pack(
                batch,
                new PcmDestination(
                    batch.Plan.Binding, PcmFormat.S32Le,
                    PcmOutputLayout.Interleaved(arithmeticBytes, new PackedBytes(8))),
                new PcmFrames(ulong.MaxValue), new PcmFrames(1)));
        Assert.Equal(beforeArithmetic, arithmeticBytes);

        CanonicalPcmFrame[] inconsistentSamples = [new CanonicalPcmFrame(1, 2)];
        PreparedBatch inconsistent = new PreparedBatch(batch.Plan, new PcmFrames(0), inconsistentSamples);
        byte[] inconsistentBytes = Enumerable.Repeat((byte)0x99, 8).ToArray();
        byte[] beforeInconsistent = inconsistentBytes.ToArray();
        Assert.Equal(
            PcmPackingError.InconsistentBatch,
            PcmPacker.Pack(
                inconsistent,
                new PcmDestination(
                    batch.Plan.Binding, PcmFormat.S32Le,
                    PcmOutputLayout.Interleaved(inconsistentBytes, new PackedBytes(8))),
                new PcmFrames(0), new PcmFrames(1)));
        Assert.Equal(beforeInconsistent, inconsistentBytes);

        byte[] wrongBindingBytes = Enumerable.Repeat((byte)0xaa, 8).ToArray();
        byte[] beforeWrongBinding = wrongBindingBytes.ToArray();
        Assert.Equal(
            PcmPackingError.Binding,
            PcmPacker.Pack(
                batch,
                new PcmDestination(
                    new PcmBinding(new EndpointEpoch(2), batch.Plan.Binding.Rate), PcmFormat.S32Le,
                    PcmOutputLayout.Interleaved(wrongBindingBytes, new PackedBytes(8))),
                new PcmFrames(0), new PcmFrames(1)));
        Assert.Equal(beforeWrongBinding, wrongBindingBytes);

        byte[] excessBytes = Enumerable.Repeat((byte)0xbb, 32).ToArray();
        Assert.Equal(
            PcmPackingError.ExcessFrames,
            PcmPacker.Pack(
                batch,
                new PcmDestination(
                    batch.Plan.Binding, PcmFormat.S32Le, PcmOutputLayout.Interleaved(excessBytes, new PackedBytes(8))),
                new PcmFrames(0), new PcmFrames(4)));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// The uncommitted suffix of a batch packs with its gain, consumes nothing and allocates nothing
    /// </summary>
    [Fact]
    public void RendererSuffixPacksTransformedSamplesWithoutConsumingOrAllocating()
    {
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(
            ledger, producer, TestSupport.PcmDescriptor(3),
            [new CanonicalPcmFrame(1000, -1000), new CanonicalPcmFrame(2000, -2000), new CanonicalPcmFrame(3000, -3000), new CanonicalPcmFrame(4000, -4000)]);
        Rig renderer = Rig.Create(Attach(receiver, validated, 4, VolumeMode.Software));
        Bind(renderer, 1);
        renderer.SetPcmControls(new PcmControls(new FixedGain(0x08000), new FixedGain(0x04000)));

        Assert.Null(renderer.Prepare(
            new PrepareRequest(NewPcmBinding(1), PrepareMode.Content, OutputFrames.Pcm(new PcmFrames(4))),
            out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.False(result.Batch.IsDsd);
        PreparedBatch batch = result.Batch.Pcm;
        byte[] bytes = Enumerable.Repeat((byte)0xee, 32).ToArray();
        PcmPackingError? warm = PcmPacker.Pack(
            batch,
            new PcmDestination(batch.Plan.Binding, PcmFormat.S32Le, PcmOutputLayout.Interleaved(bytes, new PackedBytes(8))),
            new PcmFrames(0), new PcmFrames(4));
        long before = GC.GetAllocatedBytesForCurrentThread();
        PcmPackingError? packed = PcmPacker.Pack(
            batch,
            new PcmDestination(batch.Plan.Binding, PcmFormat.S32Le, PcmOutputLayout.Interleaved(bytes, new PackedBytes(8))),
            new PcmFrames(0), new PcmFrames(4));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(warm);
        Assert.Null(packed);
        Assert.Equal(0, allocated);
        Assert.Equal(
        [
            0xf4, 0x01, 0x00, 0x00, 0x06, 0xff, 0xff, 0xff, 0xe8, 0x03, 0x00, 0x00,
            0x0c, 0xfe, 0xff, 0xff, 0xdc, 0x05, 0x00, 0x00, 0x12, 0xfd, 0xff, 0xff,
            0xd0, 0x07, 0x00, 0x00, 0x18, 0xfc, 0xff, 0xff,
        ], bytes);
        BatchId batchId = batch.Plan.Id;
        PcmBinding binding = batch.Plan.Binding;

        Assert.Null(renderer.Commit(batchId, NewPcmBinding(1), OutputFrames.Pcm(new PcmFrames(0)), out _));
        Assert.Null(renderer.Prepare(
            new PrepareRequest(NewPcmBinding(1), PrepareMode.Silence, OutputFrames.Pcm(new PcmFrames(4))),
            out PrepareResult sameResult));
        Assert.Equal(PrepareOutcome.Batch, sameResult.Outcome);
        Assert.False(sameResult.Batch.IsDsd);
        PreparedBatch same = sameResult.Batch.Pcm;
        Assert.Equal(batchId, same.Plan.Id);
        Assert.Equal(new PcmFrames(0), same.Accepted);
        Assert.Equal(
            [new CanonicalPcmFrame(500, -250), new CanonicalPcmFrame(1000, -500), new CanonicalPcmFrame(1500, -750), new CanonicalPcmFrame(2000, -1000)],
            same.Samples.ToArray());
        byte[] offsetBytes = Enumerable.Repeat((byte)0xdd, 48).ToArray();
        byte[] beforeOffset = offsetBytes.ToArray();
        warm = PcmPacker.Pack(
            same,
            new PcmDestination(binding, PcmFormat.S32Le, PcmOutputLayout.Interleaved(offsetBytes, new PackedBytes(8))),
            new PcmFrames(2), new PcmFrames(4));
        before = GC.GetAllocatedBytesForCurrentThread();
        packed = PcmPacker.Pack(
            same,
            new PcmDestination(binding, PcmFormat.S32Le, PcmOutputLayout.Interleaved(offsetBytes, new PackedBytes(8))),
            new PcmFrames(2), new PcmFrames(4));
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(warm);
        Assert.Null(packed);
        Assert.Equal(0, allocated);
        Assert.Equal(beforeOffset.AsSpan(0, 16).ToArray(), offsetBytes.AsSpan(0, 16).ToArray());
        Assert.Equal([0xf4, 0x01, 0, 0, 0x06, 0xff, 0xff, 0xff], offsetBytes.AsSpan(16, 8).ToArray());
        Assert.Equal([0xe8, 0x03, 0, 0, 0x0c, 0xfe, 0xff, 0xff], offsetBytes.AsSpan(24, 8).ToArray());

        Assert.Null(renderer.Commit(batchId, NewPcmBinding(1), OutputFrames.Pcm(new PcmFrames(2)), out _));
        Assert.Equal(ContentPosition.Pcm(new PcmFrames(2)), renderer.Snapshot().Position.Content);
        Assert.Equal(2UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Null(renderer.Prepare(
            new PrepareRequest(NewPcmBinding(1), PrepareMode.Content, OutputFrames.Pcm(new PcmFrames(2))),
            out PrepareResult suffixResult));
        Assert.Equal(PrepareOutcome.Batch, suffixResult.Outcome);
        Assert.False(suffixResult.Batch.IsDsd);
        PreparedBatch suffix = suffixResult.Batch.Pcm;
        Assert.Equal(batchId, suffix.Plan.Id);
        Assert.Equal(new PcmFrames(2), suffix.Accepted);
        Assert.Equal([new CanonicalPcmFrame(1500, -750), new CanonicalPcmFrame(2000, -1000)], suffix.Samples.ToArray());
        byte[] suffixBytes = Enumerable.Repeat((byte)0xcc, 40).ToArray();
        warm = PcmPacker.Pack(
            suffix,
            new PcmDestination(binding, PcmFormat.S32Le, PcmOutputLayout.Interleaved(suffixBytes, new PackedBytes(8))),
            new PcmFrames(1), new PcmFrames(2));
        before = GC.GetAllocatedBytesForCurrentThread();
        packed = PcmPacker.Pack(
            suffix,
            new PcmDestination(binding, PcmFormat.S32Le, PcmOutputLayout.Interleaved(suffixBytes, new PackedBytes(8))),
            new PcmFrames(1), new PcmFrames(2));
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(warm);
        Assert.Null(packed);
        Assert.Equal(0, allocated);
        Assert.Equal([0xdc, 0x05, 0, 0, 0x12, 0xfd, 0xff, 0xff], suffixBytes.AsSpan(8, 8).ToArray());
        Assert.Equal([0xd0, 0x07, 0, 0, 0x18, 0xfc, 0xff, 0xff], suffixBytes.AsSpan(16, 8).ToArray());
        Assert.Null(renderer.Commit(batchId, NewPcmBinding(1), OutputFrames.Pcm(new PcmFrames(2)), out _));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A pool of four slots of 32 bytes and four segments
    /// </summary>
    private static ValidatedPoolLayout Layout()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(4), new StorageBytes(4 * 8), new SegmentCount(4), new RecordCount(4), new RecordCount(12),
            new FactCount(4), new FactCount(4));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        return validated;
    }

    /// <summary>
    /// Admits <paramref name="descriptor"/> and produces <paramref name="frames"/> one frame at a time
    /// </summary>
    private static void Produce(
        AdmissionLedger ledger, PoolProducer producer, SegmentDescriptor descriptor, CanonicalPcmFrame[] frames)
    {
        Assert.Null(ledger.TryAdmit(descriptor, out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        for (int offset = 0; offset < frames.Length; offset++)
            Assert.True(lease.TryWriteFrames(new PcmFrames((ulong)offset), frames.AsSpan(offset, 1)));
        Assert.Null(lease.Publish(new PcmFrames((ulong)frames.Length)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
    }

    /// <summary>
    /// Binds the renderer to <paramref name="endpoint"/> at 48 kHz
    /// </summary>
    private static void Bind(Rig renderer, ulong endpoint) => Assert.Null(renderer.BindEndpoint(NewPcmBinding(endpoint)));

    /// <summary>
    /// A 48 kHz PCM binding of <paramref name="endpoint"/>
    /// </summary>
    private static OutputBinding NewPcmBinding(ulong endpoint)
    {
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        return OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(endpoint), rate));
    }

    /// <summary>
    /// A held renderer on <paramref name="receiver"/> with <paramref name="stagingFrames"/> frames of staging, in
    /// <paramref name="mode"/>
    /// </summary>
    private static Renderer Attach(PoolReceiver receiver, ValidatedPoolLayout validated, ulong stagingFrames, VolumeMode mode)
    {
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(stagingFrames), new RecordCount(8), new DsdBits(128)),
            out RenderStorage? storage));
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), mode, out Renderer? renderer));
        return renderer;
    }

    #endregion

    #region Nested types

    /// <summary>
    /// The bytes the test frames pack to in one format
    /// </summary>
    /// <param name="Format">The sample format</param>
    /// <param name="Expected">The bytes packed</param>
    private readonly record struct PcmFormatCase(PcmFormat Format, byte[] Expected);

    #endregion
}
