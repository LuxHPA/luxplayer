// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// DSD packing: native DSD and DoP sample formats with padding and silence, DoP renderer
/// batches and retries, and rejection of unsupported layouts and bindings
/// </summary>
public sealed class BitstreamPackingTests
{
    #region Public methods

    /// <summary>
    /// Native DSD and DoP formats pack literal bits, padding and silence
    /// </summary>
    [Fact]
    public void DsdNativeAndDopFormatsPackLiteralBitsPaddingAndSilence()
    {
        byte[] source = [0xd3, 0x2c, 0x4a, 0xb1];
        DsdFormatCase[] cases =
        [
            new DsdFormatCase(DsdFormat.U8, BitstreamMode.Native8, [0xd3, 0x2c]),
            new DsdFormatCase(DsdFormat.U16Le, BitstreamMode.Native16, [0x49, 0xd3, 0xb1, 0x2c]),
            new DsdFormatCase(DsdFormat.U8In16Le, BitstreamMode.Native8, [0x00, 0xd3, 0x00, 0x2c]),
            new DsdFormatCase(DsdFormat.U8In24Le, BitstreamMode.Native8, [0x00, 0x00, 0xd3, 0x00, 0x00, 0x2c]),
            new DsdFormatCase(DsdFormat.U8In32Le, BitstreamMode.Native8, [0x00, 0x00, 0x00, 0xd3, 0x00, 0x00, 0x00, 0x2c]),
            new DsdFormatCase(DsdFormat.U16In24Le, BitstreamMode.Native16, [0x00, 0x49, 0xd3, 0x00, 0xb1, 0x2c]),
            new DsdFormatCase(DsdFormat.U16In32Le, BitstreamMode.Native16, [0x00, 0x00, 0x49, 0xd3, 0x00, 0x00, 0xb1, 0x2c]),
            new DsdFormatCase(DsdFormat.U16Be, BitstreamMode.Native16, [0xd3, 0x49, 0x2c, 0xb1]),
            new DsdFormatCase(DsdFormat.U32Le, BitstreamMode.Native32, [0x69, 0x69, 0x49, 0xd3, 0x69, 0x69, 0xb1, 0x2c]),
            new DsdFormatCase(DsdFormat.U32Be, BitstreamMode.Native32, [0xd3, 0x49, 0x69, 0x69, 0x2c, 0xb1, 0x69, 0x69]),
            new DsdFormatCase(DsdFormat.DopPacked24Le, BitstreamMode.Dop, [0x49, 0xd3, 0x05, 0xb1, 0x2c, 0x05]),
            new DsdFormatCase(DsdFormat.DopS32LeftLe, BitstreamMode.Dop, [0, 0x49, 0xd3, 0x05, 0, 0xb1, 0x2c, 0x05]),
            new DsdFormatCase(DsdFormat.DopPacked24Be, BitstreamMode.Dop, [0x05, 0xd3, 0x49, 0x05, 0x2c, 0xb1]),
            new DsdFormatCase(DsdFormat.DopS32LeftBe, BitstreamMode.Dop, [0x05, 0xd3, 0x49, 0, 0x05, 0x2c, 0xb1, 0]),
            new DsdFormatCase(DsdFormat.Dop24In32Le, BitstreamMode.Dop, [0x49, 0xd3, 0x05, 0, 0xb1, 0x2c, 0x05, 0]),
            new DsdFormatCase(DsdFormat.U8Lsb, BitstreamMode.Native8, [0xcb, 0x34]),
        ];

        foreach (DsdFormatCase testCase in cases)
        {
            DsdFormat format = testCase.Format;
            BitstreamMode mode = testCase.Mode;
            byte[] expected = testCase.Expected;
            ValidatedPoolLayout validated = Layout();
            PoolParts parts = new PoolStorage(validated).Split();
            AdmissionLedger ledger = parts.Ledger;
            PoolProducer producer = parts.Producer;
            PoolReceiver receiver = parts.Receiver;
            DsdBitRate bitrate = Bitrate(mode);
            Produce(ledger, producer, Descriptor(1, bitrate), source, 13);
            Rig renderer = Attach(receiver, validated);
            BitstreamBinding binding = Binding(mode);
            Assert.Null(renderer.BindEndpoint(OutputBinding.Bitstream(binding)));

            const ulong frames = 1;
            Assert.Null(renderer.Prepare(
                new PrepareRequest(OutputBinding.Bitstream(binding), PrepareMode.Content, binding.Frames(frames)),
                out PrepareResult result));
            Assert.Equal(PrepareOutcome.Batch, result.Outcome);
            Assert.True(result.Batch.IsDsd);
            PreparedDsdBatch batch = result.Batch.Dsd;
            Assert.Equal(Descriptor(1, bitrate), batch.Plan.Content);
            Assert.Equal(new DsdBits(mode == BitstreamMode.Native8 ? 8UL : 13UL), batch.Plan.ValidBits);
            Assert.Equal(binding.Frames(0), batch.Accepted);
            byte[] bytes = Enumerable.Repeat((byte)0xa5, expected.Length).ToArray();
            PackedBytes stride = new PackedBytes(format.SampleBytes * 2);
            PcmPackingError? warm = DsdPacker.Pack(
                batch, new DsdDestination(binding, format, PcmOutputLayout.Interleaved(bytes, stride)),
                binding.Frames(0), binding.Frames(frames));
            long before = GC.GetAllocatedBytesForCurrentThread();
            PcmPackingError? packed = DsdPacker.Pack(
                batch, new DsdDestination(binding, format, PcmOutputLayout.Interleaved(bytes, stride)),
                binding.Frames(0), binding.Frames(frames));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Null(warm);
            Assert.Null(packed);
            Assert.Equal(0, allocated);
            Assert.Equal(expected, bytes);

            if (format == DsdFormat.U8)
            {
                byte[] tooShort = [0x5a];
                Assert.Equal(
                    PcmPackingError.DestinationTooSmall,
                    DsdPacker.Pack(
                        batch,
                        new DsdDestination(binding, format, PcmOutputLayout.Interleaved(tooShort, new PackedBytes(2))),
                        binding.Frames(0), binding.Frames(1)));
                Assert.Equal([0x5a], tooShort);
            }

            BatchId batchId = batch.Plan.Id;
            Assert.Null(renderer.Commit(batchId, OutputBinding.Bitstream(binding), binding.Frames(frames), out _));
            if (format == DsdFormat.U8)
            {
                Assert.Null(renderer.Prepare(
                    new PrepareRequest(OutputBinding.Bitstream(binding), PrepareMode.Content, binding.Frames(1)),
                    out PrepareResult tailResult));
                Assert.Equal(PrepareOutcome.Batch, tailResult.Outcome);
                Assert.True(tailResult.Batch.IsDsd);
                PreparedDsdBatch tail = tailResult.Batch.Dsd;
                Assert.Equal(new DsdBits(5), tail.Plan.ValidBits);
                byte[] tailBytes = Enumerable.Repeat((byte)0xa5, 2).ToArray();
                Assert.Null(DsdPacker.Pack(
                    tail,
                    new DsdDestination(binding, format, PcmOutputLayout.Interleaved(tailBytes, new PackedBytes(2))),
                    binding.Frames(0), binding.Frames(1)));
                Assert.Equal([0x49, 0xb1], tailBytes);
                Assert.Null(renderer.Commit(tail.Plan.Id, OutputBinding.Bitstream(binding), binding.Frames(1), out _));
            }
            renderer.Dispose();
            Assert.True(parts.Recover().Complete);
        }

        ValidatedPoolLayout silenceLayout = Layout();
        PoolParts silenceParts = new PoolStorage(silenceLayout).Split();
        Rig silenceRenderer = Attach(silenceParts.Receiver, silenceLayout);
        BitstreamBinding silenceBinding = Binding(BitstreamMode.Dop);
        Assert.Null(silenceRenderer.BindEndpoint(OutputBinding.Bitstream(silenceBinding)));
        Assert.Null(silenceRenderer.Prepare(
            new PrepareRequest(OutputBinding.Bitstream(silenceBinding), PrepareMode.Silence, silenceBinding.Frames(1)),
            out PrepareResult silenceResult));
        Assert.Equal(PrepareOutcome.Batch, silenceResult.Outcome);
        Assert.True(silenceResult.Batch.IsDsd);
        PreparedDsdBatch silenceBatch = silenceResult.Batch.Dsd;
        Assert.Null(silenceBatch.Plan.Content);
        Assert.Equal(new DsdBits(0), silenceBatch.Plan.ValidBits);
        byte[] silenceBytes = Enumerable.Repeat((byte)0xa5, 6).ToArray();
        Assert.Null(DsdPacker.Pack(
            silenceBatch,
            new DsdDestination(silenceBinding, DsdFormat.DopPacked24Le, PcmOutputLayout.Interleaved(silenceBytes, new PackedBytes(6))),
            silenceBinding.Frames(0), silenceBinding.Frames(1)));
        Assert.Equal([0x69, 0x69, 0x05, 0x69, 0x69, 0x05], silenceBytes);

        DsdFormatBytes[] bigEndian =
        [
            new DsdFormatBytes(DsdFormat.DopPacked24Be, [0x05, 0x69, 0x69, 0x05, 0x69, 0x69]),
            new DsdFormatBytes(DsdFormat.DopS32LeftBe, [0x05, 0x69, 0x69, 0, 0x05, 0x69, 0x69, 0]),
        ];
        foreach (DsdFormatBytes bigEndianCase in bigEndian)
        {
            DsdFormat format = bigEndianCase.Format;
            byte[] expected = bigEndianCase.Expected;
            byte[] formatBytes = Enumerable.Repeat((byte)0xa5, expected.Length).ToArray();
            Assert.Null(DsdPacker.Pack(
                silenceBatch,
                new DsdDestination(
                    silenceBinding, format,
                    PcmOutputLayout.Interleaved(formatBytes, new PackedBytes(format.SampleBytes * 2))),
                silenceBinding.Frames(0), silenceBinding.Frames(1)));
            Assert.Equal(expected, formatBytes);
        }
        Assert.Null(silenceRenderer.Commit(silenceBatch.Plan.Id, OutputBinding.Bitstream(silenceBinding), silenceBinding.Frames(1), out _));
        silenceRenderer.Dispose();
        Assert.True(silenceParts.Recover().Complete);
    }

    /// <summary>
    /// Formats in payload order match the word of each channel over runs and spans
    /// </summary>
    [Fact]
    public void PayloadOrderedFormatsMatchTheWordOfEachChannelOverRunsAndSpans()
    {
        // U8, U16Be and U32Be copy runs of whole frames; the same frames written word by word as
        // U8In16Le, U16Le and U32Le carry each word reversed or padded
        FormatPair[] formats =
        [
            new FormatPair(DsdFormat.U8, DsdFormat.U8In16Le, BitstreamMode.Native8),
            new FormatPair(DsdFormat.U16Be, DsdFormat.U16Le, BitstreamMode.Native16),
            new FormatPair(DsdFormat.U32Be, DsdFormat.U32Le, BitstreamMode.Native32),
        ];
        Random random = new Random(7);
        byte[] first = new byte[96];
        byte[] second = new byte[96];
        random.NextBytes(first);
        random.NextBytes(second);
        foreach (FormatPair pair in formats)
        {
            DsdFormat direct = pair.Direct;
            DsdFormat reference = pair.Reference;
            BitstreamMode mode = pair.Mode;
            BitstreamBinding binding = Binding(mode);
            ulong quantum = mode.Quantum;
            int width = (int)direct.SampleBytes;
            // Byte-aligned and unaligned starts, one span and two meeting within or between frames
            DsdSpanShape[] spans =
            [
                new DsdSpanShape(0, 40 * 8, 0, 0),
                new DsdSpanShape(8, 37 * 8, 0, 0),
                new DsdSpanShape(3, 40 * 8 - 3, 0, 0),
                new DsdSpanShape(0, 9 * quantum, 16, 11 * quantum),
                new DsdSpanShape(16, 9 * quantum + 8, 0, 11 * quantum - 8),
                new DsdSpanShape(5, 9 * quantum, 3, 11 * quantum),
            ];
            foreach (DsdSpanShape shape in spans)
            {
                ulong offset = shape.Offset;
                ulong firstValid = shape.FirstValid;
                ulong secondOffset = shape.SecondOffset;
                ulong secondValid = shape.SecondValid;
                ulong valid = firstValid + secondValid;
                ulong planFrames = (valid + quantum - 1) / quantum;
                DsdBatchPlan plan = new DsdBatchPlan(
                    default, new PlaybackEpoch(1), binding, Descriptor(1, binding.Bitrate), binding.Frames(planFrames),
                    new DsdBits(valid), false, default, default, default);
                for (ulong accepted = 0UL; accepted < Math.Min(planFrames, 3); accepted++)
                {
                    for (ulong count = 1UL; count <= planFrames - accepted; count += 3)
                    {
                        PreparedDsdBatch batch = new PreparedDsdBatch(
                            plan, binding.Frames(accepted), secondValid == 0 ? 1 : 2,
                            new DsdDataView(first, new DsdBits(offset), new DsdBits(firstValid)),
                            new DsdDataView(second, new DsdBits(secondOffset), new DsdBits(secondValid)));
                        int bytes = (int)(count + 1) * 2 * width;
                        byte[] packed = Enumerable.Repeat((byte)0xa5, bytes).ToArray();
                        Assert.Null(DsdPacker.Pack(
                            batch, new DsdDestination(binding, direct, PcmOutputLayout.Interleaved(packed, new PackedBytes(2 * direct.SampleBytes))),
                            binding.Frames(1), binding.Frames(count)));
                        byte[] expected = Enumerable.Repeat((byte)0xa5, bytes).ToArray();
                        byte[] words = new byte[(int)count * 2 * (int)reference.SampleBytes];
                        Assert.Null(DsdPacker.Pack(
                            batch,
                            new DsdDestination(
                                binding, reference,
                                PcmOutputLayout.Interleaved(words, new PackedBytes(2 * reference.SampleBytes))),
                            binding.Frames(0), binding.Frames(count)));
                        for (int word = 0; word < (int)count * 2; word++)
                        {
                            Span<byte> from = words.AsSpan(word * (int)reference.SampleBytes, (int)reference.SampleBytes);
                            from.Slice(from.Length - width).CopyTo(expected.AsSpan(2 * width + word * width, width));
                            if (width > 1)
                                expected.AsSpan(2 * width + word * width, width).Reverse();
                        }
                        Assert.Equal(expected, packed);
                    }
                }
            }
        }
    }

    /// <summary>
    /// DoP batches keep their suffixes across commit retries, and invalid units and bindings are rejected
    /// </summary>
    [Fact]
    public void DopRendererBatchesPreserveSuffixesCommitRetriesAndTypedValidation()
    {
        byte[] source =
        [
            0x81, 0x24,
            0x7e, 0xdb,
            0x55, 0x96,
            0xaa, 0x69,
            0x12, 0xf0,
            0xed, 0x0f,
            0x34, 0x3c,
            0xcb, 0xc3,
        ];
        byte[] expected =
        [
            0x7e, 0x81, 0x05, 0xdb, 0x24, 0x05, 0xaa, 0x55, 0xfa, 0x69, 0x96, 0xfa, 0xed, 0x12, 0x05,
            0x0f, 0xf0, 0x05, 0xcb, 0x34, 0xfa, 0xc3, 0x3c, 0xfa,
        ];
        byte[] expectedBe =
        [
            0x05, 0x81, 0x7e, 0x05, 0x24, 0xdb, 0xfa, 0x55, 0xaa, 0xfa, 0x96, 0x69, 0x05, 0x12, 0xed,
            0x05, 0xf0, 0x0f, 0xfa, 0x34, 0xcb, 0xfa, 0x3c, 0xc3,
        ];
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Produce(ledger, producer, Descriptor(2, Bitrate(BitstreamMode.Dop)), source, 64);
        Rig renderer = Attach(receiver, validated);
        BitstreamBinding binding = Binding(BitstreamMode.Dop);
        OutputBinding output = OutputBinding.Bitstream(binding);
        Assert.Null(renderer.BindEndpoint(output));
        byte[] bytes = Enumerable.Repeat((byte)0xa5, 30).ToArray();
        byte[] bytesBe = Enumerable.Repeat((byte)0xa5, 30).ToArray();
        Assert.Null(renderer.Prepare(new PrepareRequest(output, PrepareMode.Content, binding.Frames(4)), out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.True(result.Batch.IsDsd);
        PreparedDsdBatch batch = result.Batch.Dsd;
        Assert.Equal(new DsdBits(64), batch.Plan.ValidBits);
        Assert.Null(DsdPacker.Pack(
            batch,
            new DsdDestination(binding, DsdFormat.DopPacked24Le, PcmOutputLayout.Interleaved(bytes, new PackedBytes(6))),
            binding.Frames(1), binding.Frames(1)));
        Assert.Equal(expected.AsSpan(0, 6).ToArray(), bytes.AsSpan(6, 6).ToArray());
        Assert.Null(DsdPacker.Pack(
            batch,
            new DsdDestination(binding, DsdFormat.DopPacked24Be, PcmOutputLayout.Interleaved(bytesBe, new PackedBytes(6))),
            binding.Frames(1), binding.Frames(1)));
        Assert.Equal(expectedBe.AsSpan(0, 6).ToArray(), bytesBe.AsSpan(6, 6).ToArray());
        BatchId batchId = batch.Plan.Id;
        Assert.Equal(Enumerable.Repeat((byte)0xa5, 6), bytes.AsSpan(0, 6).ToArray());
        Assert.Equal(Enumerable.Repeat((byte)0xa5, 18), bytes.AsSpan(12).ToArray());
        Assert.Null(renderer.Commit(batchId, output, binding.Frames(1), out _));

        Assert.Null(renderer.Prepare(new PrepareRequest(output, PrepareMode.Content, binding.Frames(4)), out PrepareResult retry));
        Assert.Equal(PrepareOutcome.Batch, retry.Outcome);
        Assert.True(retry.Batch.IsDsd);
        PreparedDsdBatch retryBatch = retry.Batch.Dsd;
        Assert.True(BitstreamBinding.TryCreate(
            new EndpointEpoch(2), BitstreamMode.Dop, Bitrate(BitstreamMode.Dop), 48_000, out BitstreamBinding wrongBinding));
        byte[] bindingBytes = Enumerable.Repeat((byte)0x5a, 6).ToArray();
        Assert.Equal(
            PcmPackingError.Binding,
            DsdPacker.Pack(
                retryBatch,
                new DsdDestination(
                    wrongBinding, DsdFormat.DopPacked24Le, PcmOutputLayout.Interleaved(bindingBytes, new PackedBytes(6))),
                binding.Frames(0), binding.Frames(0)));
        Assert.Equal(Enumerable.Repeat((byte)0x5a, 6), bindingBytes);
        byte[] destinationBytes = Enumerable.Repeat((byte)0x5a, 6).ToArray();
        PcmPackingError? wrongUnitResult = DsdPacker.Pack(
            retryBatch,
            new DsdDestination(
                binding, DsdFormat.DopPacked24Le, PcmOutputLayout.Interleaved(destinationBytes, new PackedBytes(6))),
            OutputFrames.Native(new NativeDsdFrames(0)), binding.Frames(0));
        Assert.Equal(Enumerable.Repeat((byte)0x5a, 6), destinationBytes);
        Assert.Equal(PcmPackingError.Unit, wrongUnitResult);
        Assert.Null(renderer.Commit(batchId, output, binding.Frames(0), out _));

        Assert.Null(renderer.Prepare(new PrepareRequest(output, PrepareMode.Content, binding.Frames(3)), out PrepareResult suffixResult));
        Assert.Equal(PrepareOutcome.Batch, suffixResult.Outcome);
        Assert.True(suffixResult.Batch.IsDsd);
        PreparedDsdBatch suffix = suffixResult.Batch.Dsd;
        Assert.Equal(batchId, suffix.Plan.Id);
        Assert.Equal(binding.Frames(1), suffix.Accepted);
        PcmPackingError? warm = DsdPacker.Pack(
            suffix,
            new DsdDestination(binding, DsdFormat.DopPacked24Le, PcmOutputLayout.Interleaved(bytes, new PackedBytes(6))),
            binding.Frames(2), binding.Frames(3));
        long before = GC.GetAllocatedBytesForCurrentThread();
        PcmPackingError? packed = DsdPacker.Pack(
            suffix,
            new DsdDestination(binding, DsdFormat.DopPacked24Le, PcmOutputLayout.Interleaved(bytes, new PackedBytes(6))),
            binding.Frames(2), binding.Frames(3));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(warm);
        Assert.Null(packed);
        Assert.Equal(0, allocated);
        Assert.Equal(expected.AsSpan(6, 18).ToArray(), bytes.AsSpan(12, 18).ToArray());
        warm = DsdPacker.Pack(
            suffix,
            new DsdDestination(binding, DsdFormat.DopPacked24Be, PcmOutputLayout.Interleaved(bytesBe, new PackedBytes(6))),
            binding.Frames(2), binding.Frames(3));
        before = GC.GetAllocatedBytesForCurrentThread();
        packed = DsdPacker.Pack(
            suffix,
            new DsdDestination(binding, DsdFormat.DopPacked24Be, PcmOutputLayout.Interleaved(bytesBe, new PackedBytes(6))),
            binding.Frames(2), binding.Frames(3));
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(warm);
        Assert.Null(packed);
        Assert.Equal(0, allocated);
        Assert.Equal(expectedBe.AsSpan(6, 18).ToArray(), bytesBe.AsSpan(12, 18).ToArray());
        Assert.Null(renderer.Commit(batchId, output, binding.Frames(3), out _));
        Assert.Equal(4UL, renderer.Snapshot().Position.AcceptedTransport.Count);
        Assert.Equal(64UL, renderer.Snapshot().Position.Content.Count);
        Assert.Equal(CommitError.StaleBatch, renderer.Commit(batchId, output, binding.Frames(0), out _));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// The raw little-endian format matrix maps each supported mode and width and rejects the rest
    /// </summary>
    [Fact]
    public void RawLeMatrixRejectsUnsupportedDiscriminants()
    {
        RawLeCase[] supported =
        [
            new RawLeCase(BitstreamMode.Native8, 2, DsdFormat.U8In16Le),
            new RawLeCase(BitstreamMode.Native8, 3, DsdFormat.U8In24Le),
            new RawLeCase(BitstreamMode.Native8, 4, DsdFormat.U8In32Le),
            new RawLeCase(BitstreamMode.Native16, 2, DsdFormat.U16Le),
            new RawLeCase(BitstreamMode.Native16, 3, DsdFormat.U16In24Le),
            new RawLeCase(BitstreamMode.Native16, 4, DsdFormat.U16In32Le),
            new RawLeCase(BitstreamMode.Native32, 4, DsdFormat.U32Le),
            new RawLeCase(BitstreamMode.Dop, 3, DsdFormat.DopPacked24Le),
            new RawLeCase(BitstreamMode.Dop, 4, DsdFormat.DopS32LeftLe),
        ];
        foreach (RawLeCase entry in supported)
        {
            BitstreamMode mode = entry.Mode;
            ulong width = entry.Width;
            DsdFormat format = entry.Format;
            Assert.Equal(format, DsdFormat.ForRawLe(mode, new PackedBytes(width)));
            Assert.Equal(mode, format.Mode);
            Assert.Equal(width, format.SampleBytes);
        }
        foreach (BitstreamMode mode in (BitstreamMode[])[BitstreamMode.Native8, BitstreamMode.Native16, BitstreamMode.Native32, BitstreamMode.Dop])
            Assert.Null(DsdFormat.ForRawLe(mode, new PackedBytes(1)));
        RawLeWidth[] unsupported =
        [
            new RawLeWidth(BitstreamMode.Native8, 5),
            new RawLeWidth(BitstreamMode.Native16, 5),
            new RawLeWidth(BitstreamMode.Native32, 2),
            new RawLeWidth(BitstreamMode.Native32, 3),
            new RawLeWidth(BitstreamMode.Dop, 2),
        ];
        foreach (RawLeWidth entry in unsupported)
            Assert.Null(DsdFormat.ForRawLe(entry.Mode, new PackedBytes(entry.Width)));

        Assert.Null(DsdBitRate.Create((uint)(48_000 * BitstreamMode.Native8.Quantum), out DsdBitRate nativeBitrate));
        Assert.True(BitstreamBinding.TryCreate(
            new EndpointEpoch(1), BitstreamMode.Native8, nativeBitrate, 48_000, out BitstreamBinding validNativeBinding));
        Assert.Equal(48_000U, validNativeBinding.ClientRate);
    }

    /// <summary>
    /// U8In24Le packs content, silence, retries and prefixes, and its guards reject out-of-range writes
    /// </summary>
    [Fact]
    public void U8In24LeContentSilenceRetryPrefixAndGuardsAreBounded()
    {
        const DsdFormat format = DsdFormat.U8In24Le;
        const BitstreamMode mode = BitstreamMode.Native8;
        byte[] source = [0xd3, 0x2c, 0x4a, 0xb1, 0x55, 0x96];
        DsdBitRate bitrate = Bitrate(mode);
        ValidatedPoolLayout validated = Layout();
        PoolParts parts = new PoolStorage(validated).Split();
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        DsdSegmentDescriptor segment = Descriptor(7, bitrate);
        Produce(ledger, producer, segment, source, 17);
        Rig renderer = Attach(receiver, validated);
        BitstreamBinding binding = Binding(mode);
        OutputBinding output = OutputBinding.Bitstream(binding);
        Assert.Null(renderer.BindEndpoint(output));

        Assert.Null(renderer.Prepare(new PrepareRequest(output, PrepareMode.Content, binding.Frames(2)), out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.True(result.Batch.IsDsd);
        PreparedDsdBatch batch = result.Batch.Dsd;
        Assert.Equal(segment, batch.Plan.Content);
        Assert.Equal(new DsdBits(16), batch.Plan.ValidBits);

        byte[] wrongBytes = Enumerable.Repeat((byte)0x5a, 6).ToArray();
        Assert.Null(DsdBitRate.Create(48_000 * 16, out DsdBitRate wrongBitrate));
        Assert.True(BitstreamBinding.TryCreate(
            new EndpointEpoch(1), BitstreamMode.Native16, wrongBitrate, 48_000, out BitstreamBinding wrongBinding));
        Assert.Equal(
            PcmPackingError.Binding,
            DsdPacker.Pack(
                batch,
                new DsdDestination(wrongBinding, format, PcmOutputLayout.Interleaved(wrongBytes, new PackedBytes(6))),
                binding.Frames(0), binding.Frames(1)));
        Assert.Equal(Enumerable.Repeat((byte)0x5a, 6), wrongBytes);

        byte[] shortBytes = Enumerable.Repeat((byte)0x5a, 5).ToArray();
        Assert.Equal(
            PcmPackingError.DestinationTooSmall,
            DsdPacker.Pack(
                batch,
                new DsdDestination(binding, format, PcmOutputLayout.Interleaved(shortBytes, new PackedBytes(6))),
                binding.Frames(0), binding.Frames(1)));
        Assert.Equal(Enumerable.Repeat((byte)0x5a, 5), shortBytes);

        byte[] bytes = Enumerable.Repeat((byte)0xa5, 6).ToArray();
        PcmPackingError? warm = DsdPacker.Pack(
            batch, new DsdDestination(binding, format, PcmOutputLayout.Interleaved(bytes, new PackedBytes(6))),
            binding.Frames(0), binding.Frames(1));
        long before = GC.GetAllocatedBytesForCurrentThread();
        PcmPackingError? packed = DsdPacker.Pack(
            batch, new DsdDestination(binding, format, PcmOutputLayout.Interleaved(bytes, new PackedBytes(6))),
            binding.Frames(0), binding.Frames(1));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(warm);
        Assert.Null(packed);
        Assert.Equal(0, allocated);
        Assert.Equal([0x00, 0x00, 0xd3, 0x00, 0x00, 0x2c], bytes);
        BatchId batchId = batch.Plan.Id;
        Assert.Null(renderer.Commit(batchId, output, binding.Frames(1), out _));

        Assert.Null(renderer.Prepare(new PrepareRequest(output, PrepareMode.Content, binding.Frames(1)), out PrepareResult retryResult));
        Assert.Equal(PrepareOutcome.Batch, retryResult.Outcome);
        Assert.True(retryResult.Batch.IsDsd);
        PreparedDsdBatch retry = retryResult.Batch.Dsd;
        Assert.Equal(batchId, retry.Plan.Id);
        Assert.Equal(binding.Frames(1), retry.Accepted);
        Assert.Equal(new DsdBits(16), retry.Plan.ValidBits);
        byte[] retryBytes = Enumerable.Repeat((byte)0xa5, 12).ToArray();
        warm = DsdPacker.Pack(
            retry, new DsdDestination(binding, format, PcmOutputLayout.Interleaved(retryBytes, new PackedBytes(6))),
            binding.Frames(1), binding.Frames(1));
        before = GC.GetAllocatedBytesForCurrentThread();
        packed = DsdPacker.Pack(
            retry, new DsdDestination(binding, format, PcmOutputLayout.Interleaved(retryBytes, new PackedBytes(6))),
            binding.Frames(1), binding.Frames(1));
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(warm);
        Assert.Null(packed);
        Assert.Equal(0, allocated);
        Assert.Equal(Enumerable.Repeat((byte)0xa5, 6), retryBytes.AsSpan(0, 6).ToArray());
        Assert.Equal([0x00, 0x00, 0x4a, 0x00, 0x00, 0xb1], retryBytes.AsSpan(6).ToArray());
        Assert.Null(renderer.Commit(retry.Plan.Id, output, binding.Frames(1), out _));

        Assert.Null(renderer.Prepare(new PrepareRequest(output, PrepareMode.Content, binding.Frames(1)), out PrepareResult tailResult));
        Assert.Equal(PrepareOutcome.Batch, tailResult.Outcome);
        Assert.True(tailResult.Batch.IsDsd);
        PreparedDsdBatch tail = tailResult.Batch.Dsd;
        Assert.NotEqual(batchId, tail.Plan.Id);
        Assert.Equal(new DsdBits(1), tail.Plan.ValidBits);
        byte[] tailBytes = Enumerable.Repeat((byte)0xa5, 6).ToArray();
        warm = DsdPacker.Pack(
            tail, new DsdDestination(binding, format, PcmOutputLayout.Interleaved(tailBytes, new PackedBytes(6))),
            binding.Frames(0), binding.Frames(1));
        before = GC.GetAllocatedBytesForCurrentThread();
        packed = DsdPacker.Pack(
            tail, new DsdDestination(binding, format, PcmOutputLayout.Interleaved(tailBytes, new PackedBytes(6))),
            binding.Frames(0), binding.Frames(1));
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(warm);
        Assert.Null(packed);
        Assert.Equal(0, allocated);
        Assert.Equal([0x00, 0x00, 0x69, 0x00, 0x00, 0xe9], tailBytes);
        Assert.Null(renderer.Commit(tail.Plan.Id, output, binding.Frames(1), out _));

        Assert.Null(renderer.Prepare(new PrepareRequest(output, PrepareMode.Silence, binding.Frames(1)), out PrepareResult silenceResult));
        Assert.Equal(PrepareOutcome.Batch, silenceResult.Outcome);
        Assert.True(silenceResult.Batch.IsDsd);
        PreparedDsdBatch silence = silenceResult.Batch.Dsd;
        Assert.Null(silence.Plan.Content);
        Assert.Equal(new DsdBits(0), silence.Plan.ValidBits);
        byte[] silenceBytes = Enumerable.Repeat((byte)0xa5, 6).ToArray();
        warm = DsdPacker.Pack(
            silence, new DsdDestination(binding, format, PcmOutputLayout.Interleaved(silenceBytes, new PackedBytes(6))),
            binding.Frames(0), binding.Frames(1));
        before = GC.GetAllocatedBytesForCurrentThread();
        packed = DsdPacker.Pack(
            silence, new DsdDestination(binding, format, PcmOutputLayout.Interleaved(silenceBytes, new PackedBytes(6))),
            binding.Frames(0), binding.Frames(1));
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(warm);
        Assert.Null(packed);
        Assert.Equal(0, allocated);
        Assert.Equal([0x00, 0x00, 0x69, 0x00, 0x00, 0x69], silenceBytes);
        Assert.Null(renderer.Commit(silence.Plan.Id, output, binding.Frames(1), out _));
        renderer.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A pool of four slots of 16 bytes and four segments
    /// </summary>
    private static ValidatedPoolLayout Layout()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(4), new StorageBytes(16), new SegmentCount(4), new RecordCount(4), new RecordCount(12),
            new FactCount(4), new FactCount(4));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        return validated;
    }

    /// <summary>
    /// A DSD segment of playback 1 at <paramref name="bitrate"/>
    /// </summary>
    private static DsdSegmentDescriptor Descriptor(ulong id, DsdBitRate bitrate) =>
        new DsdSegmentDescriptor(new SegmentId(id), new PlaybackEpoch(1), new CanonicalDsdFormat(bitrate));

    /// <summary>
    /// The DSD bitrate of <paramref name="mode"/> at 48 kHz
    /// </summary>
    private static DsdBitRate Bitrate(BitstreamMode mode)
    {
        Assert.Null(DsdBitRate.Create((uint)(48_000 * mode.Quantum), out DsdBitRate bitrate));
        return bitrate;
    }

    /// <summary>
    /// A 48 kHz bitstream binding of endpoint 1 in <paramref name="mode"/>
    /// </summary>
    private static BitstreamBinding Binding(BitstreamMode mode)
    {
        Assert.True(BitstreamBinding.TryCreate(new EndpointEpoch(1), mode, Bitrate(mode), 48_000, out BitstreamBinding binding));
        return binding;
    }

    /// <summary>
    /// Admits <paramref name="descriptor"/> and produces <paramref name="validBits"/> bits of <paramref name="pairs"/> as one complete block
    /// </summary>
    private static void Produce(
        AdmissionLedger ledger, PoolProducer producer, DsdSegmentDescriptor descriptor, byte[] pairs, ulong validBits)
    {
        Assert.Null(ledger.TryAdmitDsd(descriptor, out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        DsdProducerLease lease = TestSupport.DsdLease(producer);
        pairs.CopyTo(lease.Pairs);
        Assert.Null(lease.Publish(new DsdBits(validBits)));
        Assert.Null(producer.Finish(ProductionOutcome.Complete));
    }

    /// <summary>
    /// A held rig on <paramref name="receiver"/> with one frame of staging and DSD batches of 64 bits
    /// </summary>
    private static Rig Attach(PoolReceiver receiver, ValidatedPoolLayout validated)
    {
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(8), new DsdBits(64)), out RenderStorage? storage));
        Assert.Null(Renderer.AttachHeld(
            storage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? renderer));
        return Rig.Create(renderer);
    }

    #endregion

    #region Nested types

    /// <summary>
    /// The bytes one DSD frame packs to
    /// </summary>
    /// <param name="Format">The sample format</param>
    /// <param name="Mode">The bitstream mode</param>
    /// <param name="Expected">The bytes packed</param>
    private readonly record struct DsdFormatCase(DsdFormat Format, BitstreamMode Mode, byte[] Expected);

    /// <summary>
    /// The bytes a batch packs to in one format
    /// </summary>
    /// <param name="Format">The sample format</param>
    /// <param name="Expected">The bytes packed</param>
    private readonly record struct DsdFormatBytes(DsdFormat Format, byte[] Expected);

    /// <summary>
    /// A format packed in runs and the format packed word by word it is compared with
    /// </summary>
    /// <param name="Direct">The format packed in runs</param>
    /// <param name="Reference">The format packed word by word</param>
    /// <param name="Mode">The bitstream mode of both</param>
    private readonly record struct FormatPair(DsdFormat Direct, DsdFormat Reference, BitstreamMode Mode);

    /// <summary>
    /// A supported raw little-endian format
    /// </summary>
    /// <param name="Mode">The bitstream mode</param>
    /// <param name="Width">Bytes of one sample</param>
    /// <param name="Format">The format they map to</param>
    private readonly record struct RawLeCase(BitstreamMode Mode, ulong Width, DsdFormat Format);

    /// <summary>
    /// A raw little-endian mode and width with no format
    /// </summary>
    /// <param name="Mode">The bitstream mode</param>
    /// <param name="Width">Bytes of one sample</param>
    private readonly record struct RawLeWidth(BitstreamMode Mode, ulong Width);

    #endregion
}
