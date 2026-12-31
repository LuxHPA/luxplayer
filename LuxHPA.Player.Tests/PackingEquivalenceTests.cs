// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using System.Buffers.Binary;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The packers and the bit reversal against the one-sample-at-a-time oracle: same input, same bytes, gaps and
/// surroundings included, over every format, layout, offset and batch shape
/// </summary>
public sealed class PackingEquivalenceTests
{
    #region Constants

    /// <summary>
    /// The byte every buffer starts with, so that a write outside the frames shows
    /// </summary>
    private const byte Sentinel = 0xa5;

    #endregion

    #region Public methods

    /// <summary>
    /// Every PCM format matches the oracle, padded or not, from the first and a later frame
    /// </summary>
    [Fact]
    public void PcmFormatsMatchTheOracle()
    {
        Random random = new Random(11);
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        PcmBinding binding = new PcmBinding(new EndpointEpoch(1), rate);
        CanonicalPcmFrame[] samples = new CanonicalPcmFrame[48];
        int[] extremes = [int.MinValue, int.MaxValue, -1, 0, 1, 0x7f_ff_ff_00, -0x100];
        for (int index = 0; index < samples.Length; index++)
        {
            samples[index] = index < extremes.Length
                ? new CanonicalPcmFrame(extremes[index], extremes[extremes.Length - 1 - index])
                : new CanonicalPcmFrame(random.Next(int.MinValue, int.MaxValue), random.Next(int.MinValue, int.MaxValue));
        }
        PcmFormat[] formats =
        [
            PcmFormat.S16Le, PcmFormat.S16Be, PcmFormat.S24PackedLe, PcmFormat.S24PackedBe, PcmFormat.S24In32Le,
            PcmFormat.S32Le, PcmFormat.S32Be, PcmFormat.F32Le,
        ];
        int checks = 0;
        foreach (PcmFormat format in formats)
        {
            int width = (int)format.SampleBytes.Value;
            foreach (int padding in new[] { 0, 3 })
            {
                foreach (ulong accepted in new ulong[] { 0, 5 })
                {
                    BatchPlan plan = new BatchPlan(
                        default, new PlaybackEpoch(1), binding, null, default, default,
                        new PcmFrames((ulong)samples.Length), default, default);
                    PreparedBatch batch = new PreparedBatch(
                        plan, new PcmFrames(accepted), samples.AsSpan((int)accepted));
                    foreach (ulong offset in new ulong[] { 0, 2 })
                    {
                        foreach (int count in new[] { 0, 1, 2, 7, samples.Length - (int)accepted })
                        {
                            int stride = 2 * width + padding;
                            int length = (int)(offset + (ulong)count) * stride + 5;
                            byte[] actual = Filled(length);
                            byte[] expected = Filled(length);
                            PcmFrames frames = new PcmFrames((ulong)count);
                            Assert.Null(PcmPacker.Pack(
                                batch, new PcmDestination(binding, format, PcmOutputLayout.Interleaved(actual, new PackedBytes((ulong)stride))),
                                new PcmFrames(offset), frames));
                            Assert.Null(OraclePcmPacker.Pack(
                                batch, new PcmDestination(binding, format, PcmOutputLayout.Interleaved(expected, new PackedBytes((ulong)stride))),
                                new PcmFrames(offset), frames));
                            Assert.Equal(expected, actual);
                            checks++;
                        }
                    }
                }
            }
        }
        Assert.Equal(8 * 2 * 2 * 2 * 5, checks);
    }

    /// <summary>
    /// Every DSD format matches the oracle over every span shape, DoP phase, mute and silence
    /// </summary>
    [Fact]
    public void DsdFormatsMatchTheOracleOverEveryBatchShape()
    {
        Random random = new Random(13);
        byte[] first = new byte[400];
        byte[] second = new byte[400];
        random.NextBytes(first);
        random.NextBytes(second);
        DsdFormat[] formats =
        [
            DsdFormat.U8, DsdFormat.U8Lsb, DsdFormat.U16Le, DsdFormat.U16Be, DsdFormat.U32Le, DsdFormat.U32Be,
            DsdFormat.U32BeLsb, DsdFormat.U8In16Le, DsdFormat.U8In24Le, DsdFormat.U8In32Le, DsdFormat.U16In24Le,
            DsdFormat.U16In32Le, DsdFormat.DopPacked24Le, DsdFormat.DopS32LeftLe, DsdFormat.Dop24In32Le,
            DsdFormat.DopPacked24Be, DsdFormat.DopS32LeftBe,
        ];
        int checks = 0;
        foreach (DsdFormat format in formats)
        {
            BitstreamMode mode = format.Mode;
            ulong quantum = mode.Quantum;
            Assert.Null(DsdBitRate.Create((uint)(48_000 * quantum), out DsdBitRate bitrate));
            Assert.True(BitstreamBinding.TryCreate(new EndpointEpoch(1), mode, bitrate, 48_000, out BitstreamBinding binding));
            DsdSegmentDescriptor descriptor = new DsdSegmentDescriptor(
                new SegmentId(1), new PlaybackEpoch(1), new CanonicalDsdFormat(bitrate));
            int width = (int)format.SampleBytes;
            // Spans: one aligned, one from a later byte, one off a byte boundary, two meeting between frames, two
            // meeting within a frame, a second span off a byte boundary, and a last frame short of valid bits
            DsdSpanShape[] spans =
            [
                new DsdSpanShape(0, 40 * quantum, 0, 0),
                new DsdSpanShape(8, 37 * quantum, 0, 0),
                new DsdSpanShape(3, 40 * quantum - 3, 0, 0),
                new DsdSpanShape(0, 9 * quantum, 16, 11 * quantum),
                new DsdSpanShape(16, 9 * quantum + 8, 0, 11 * quantum - 8),
                new DsdSpanShape(5, 9 * quantum, 3, 11 * quantum),
                new DsdSpanShape(0, 21 * quantum - 5, 0, 0),
            ];
            foreach (DsdSpanShape shape in spans)
            {
                ulong spanOffset = shape.Offset;
                ulong firstValid = shape.FirstValid;
                ulong secondOffset = shape.SecondOffset;
                ulong secondValid = shape.SecondValid;
                ulong valid = firstValid + secondValid;
                ulong planFrames = (valid + quantum - 1) / quantum;
                // Content, muted content and silence, each from both DoP phases
                foreach (int variant in new[] { 0, 1, 2 })
                {
                    foreach (DopPhase phase in new[] { DopPhase.Marker05, DopPhase.MarkerFa })
                    {
                        bool silence = variant == 2;
                        DsdBatchPlan plan = new DsdBatchPlan(
                            default, new PlaybackEpoch(1), binding, silence ? null : descriptor, binding.Frames(planFrames),
                            new DsdBits(silence ? 0 : valid), variant == 1, phase, default, default);
                        foreach (ulong accepted in new ulong[] { 0, 1, 2 })
                        {
                            PreparedDsdBatch batch = new PreparedDsdBatch(
                                plan, binding.Frames(accepted), silence ? 0 : secondValid == 0 ? 1 : 2,
                                silence ? default : new DsdDataView(first, new DsdBits(spanOffset), new DsdBits(firstValid)),
                                silence ? default : new DsdDataView(second, new DsdBits(secondOffset), new DsdBits(secondValid)));
                            foreach (ulong count in new ulong[] { 1, 2, 3, planFrames - accepted })
                            {
                                foreach (int padding in new[] { 0, 3 })
                                {
                                    int stride = 2 * width + padding;
                                    int length = (int)(1 + count) * stride + 5;
                                    byte[] actual = Filled(length);
                                    byte[] expected = Filled(length);
                                    Assert.Null(DsdPacker.Pack(
                                        batch,
                                        new DsdDestination(binding, format, PcmOutputLayout.Interleaved(actual, new PackedBytes((ulong)stride))),
                                        binding.Frames(1), binding.Frames(count)));
                                    Assert.Null(OracleDsdPacker.Pack(
                                        batch,
                                        new DsdDestination(binding, format, PcmOutputLayout.Interleaved(expected, new PackedBytes((ulong)stride))),
                                        binding.Frames(1), binding.Frames(count)));
                                    Assert.Equal(expected, actual);
                                    checks++;
                                }
                            }
                        }
                    }
                }
            }
        }
        Assert.Equal(17 * 7 * 3 * 2 * 3 * 4 * 2, checks);
    }

    /// <summary>
    /// The frame packer writes the words of the oracle over calls of any length, with the DoP markers alternating
    /// across them
    /// </summary>
    [Fact]
    public void TheFramePackerCarriesTheMarkersAcrossCalls()
    {
        const int frames = 301;
        DsdFormat[] formats = [DsdFormat.U8, DsdFormat.U32Le, DsdFormat.DopPacked24Le, DsdFormat.DopS32LeftLe];
        Random random = new Random(23);

        foreach (DsdFormat format in formats)
        {
            FramePacker packer = new FramePacker(SampleKind.Dsd, (uint)format);
            int payload = packer.ContentBytes / 2;
            int width = packer.FrameBytes / 2;
            byte[] content = new byte[frames * packer.ContentBytes];
            byte[] actual = new byte[frames * packer.FrameBytes];
            byte[] expected = new byte[actual.Length];

            random.NextBytes(content);
            for (int word = 0; word < 2 * frames; word++)
            {
                uint bits = 0;
                for (int index = 0; index < payload; index++)
                    bits |= (uint)content[word / 2 * packer.ContentBytes + 2 * index + word % 2] << (8 * index);
                OracleDsdPacker.WriteWord(
                    OracleDsdPacker.Word(bits, DopPhase.Marker05.Advanced((ulong)word / 2).Marker, format),
                    expected.AsSpan(word * width, width));
            }
            for (int at = 0, count = 1; at < frames; at += count, count = Math.Min(count % 11 + 2, frames - at))
            {
                Assert.Equal(
                    count * packer.FrameBytes,
                    packer.Pack(
                        content.AsSpan(at * packer.ContentBytes, count * packer.ContentBytes),
                        actual.AsSpan(at * packer.FrameBytes)));
            }
            Assert.Equal(expected, actual);
        }
    }

    /// <summary>
    /// Silence prefill matches the oracle over PCM, native DSD and DoP representations and both DoP phases
    /// </summary>
    [Fact]
    public void SilencePrefillMatchesTheOracle()
    {
        List<OutputRepresentation> representations = new List<OutputRepresentation>();
        foreach (PcmFormat format in new[] { PcmFormat.S16Le, PcmFormat.S24PackedBe, PcmFormat.S32Le, PcmFormat.F32Le })
            representations.Add(OutputRepresentation.Pcm(format));
        foreach (DsdFormat format in new[] { DsdFormat.U8Lsb, DsdFormat.U16Le, DsdFormat.U32BeLsb, DsdFormat.U8In24Le })
            representations.Add(OutputRepresentation.NativeDsd(format));
        foreach (DsdFormat format in new[] { DsdFormat.DopPacked24Le, DsdFormat.Dop24In32Le, DsdFormat.DopS32LeftBe })
            representations.Add(OutputRepresentation.Dop(format));
        foreach (OutputRepresentation representation in representations)
        {
            int width = representation.Kind == RepresentationKind.Pcm
                ? (int)representation.PcmFormat.SampleBytes.Value
                : (int)representation.DsdFormat.SampleBytes;
            foreach (DopPhase phase in new[] { DopPhase.Marker05, DopPhase.MarkerFa })
            {
                foreach (uint frames in new uint[] { 0, 1, 5 })
                {
                    int stride = 2 * width + 1;
                    int length = (int)frames * stride + 3;
                    byte[] actual = Filled(length);
                    byte[] expected = Filled(length);
                    Assert.Null(Packing.PrefillSilence(
                        representation, phase, PcmOutputLayout.Interleaved(actual, new PackedBytes((ulong)stride)), frames));
                    Assert.Null(OraclePacking.PrefillSilence(
                        representation, phase, PcmOutputLayout.Interleaved(expected, new PackedBytes((ulong)stride)), frames));
                    Assert.Equal(expected, actual);
                }
            }
        }
    }

    /// <summary>
    /// Bit reversal matches the oracle on every byte value
    /// </summary>
    [Fact]
    public void BitReversalMatchesTheOracle()
    {
        byte[] source = new byte[256 + 13];
        for (int index = 0; index < 256; index++)
            source[index] = (byte)index;
        new Random(17).NextBytes(source.AsSpan(256));
        for (int length = 0; length <= source.Length; length += length < 24 ? 1 : 61)
        {
            byte[] actual = Filled(length + 2);
            byte[] expected = Filled(length + 2);
            ByteOrder.ReverseBits(source.AsSpan(0, length), actual);
            OracleRaw.Reverse(source.AsSpan(0, length), expected);
            Assert.Equal(expected, actual);
        }
    }

    /// <summary>
    /// Wire PCM blocks of <paramref name="bits"/> bits decode as the oracle does
    /// </summary>
    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(24)]
    [InlineData(32)]
    public void WirePcmBlocksMatchTheOracle(int bits)
    {
        const int frames = 301;
        PoolLayout poolLayout = new PoolLayout(
            new SlotCount(2), new StorageBytes(16 * 1024), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
            new FactCount(2), new FactCount(2));
        Assert.Null(poolLayout.Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(frames), new RecordCount(2), new DsdBits(32)),
            out RenderStorage renderStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, parts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer renderer));
        using Rig rig = Rig.Create(renderer);
        Assert.Null(EngineController.WithOutput(
            parts.Ledger, new PlaybackEpoch(1), new CommandSeq(0), rig.Owner, out EngineController controller));
        LuxHPA.Protocol.Messages.AudioFormat.Pcm format = new LuxHPA.Protocol.Messages.AudioFormat.Pcm
        {
            SampleType = LuxHPA.Protocol.Messages.PcmSampleType.SignedInteger, ValidBits = (ushort)bits,
            SlotBits = (ushort)((bits + 7) / 8 * 8), Endianness = LuxHPA.Protocol.Messages.Endianness.Little,
            SampleRateHz = 48_000, Channels = RawStream.StreamChannels,
        };
        Assert.Null(RawStream.Prepare(controller, parts.Producer, format, WireLayout.Pcm, out RawStream stream));
        int sampleBytes = (bits + 7) / 8;
        byte[] wire = new byte[frames * 2 * sampleBytes];
        new Random(bits).NextBytes(wire);
        Assert.Null(stream.Push(parts.Producer, wire, out int copied));
        Assert.Equal(wire.Length, copied);
        Assert.Null(stream.TryFlush(parts.Producer));

        OutputBinding binding = TestSupport.PcmBinding();
        Assert.Null(rig.BindEndpoint(binding));
        Assert.Null(rig.Prepare(new PrepareRequest(binding, PrepareMode.Content, binding.Frames(frames)), out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        byte[] expected = new byte[frames * 8];
        OracleRaw.Widen(wire, expected, sampleBytes);
        CanonicalPcmFrame[] actual = result.Batch.Pcm.Samples.ToArray();
        Assert.Equal(frames, actual.Length);
        for (int index = 0; index < frames; index++)
        {
            Assert.Equal(BinaryPrimitives.ReadInt32LittleEndian(expected.AsSpan(8 * index)), actual[index].Left);
            Assert.Equal(BinaryPrimitives.ReadInt32LittleEndian(expected.AsSpan(8 * index + 4)), actual[index].Right);
        }
    }

    /// <summary>
    /// LSB-first wire DSD decodes as the oracle does
    /// </summary>
    [Fact]
    public void LsbFirstWireDsdMatchesTheOracle()
    {
        const int bytes = 2 * 4 * 301;
        PoolLayout poolLayout = new PoolLayout(
            new SlotCount(2), new StorageBytes(16 * 1024), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
            new FactCount(2), new FactCount(2));
        Assert.Null(poolLayout.Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(bytes * 4)),
            out RenderStorage renderStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, parts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Software,
            out Renderer renderer));
        using Rig rig = Rig.Create(renderer);
        Assert.Null(EngineController.WithOutput(
            parts.Ledger, new PlaybackEpoch(1), new CommandSeq(0), rig.Owner, out EngineController controller));
        Assert.Null(DsdBitRate.Create(5_644_800, out DsdBitRate bitrate));
        LuxHPA.Protocol.Messages.AudioFormat.Dsd format = new LuxHPA.Protocol.Messages.AudioFormat.Dsd
        {
            Packing = LuxHPA.Protocol.Messages.DsdPacking.Raw, Layout = LuxHPA.Protocol.Messages.DsdLayout.Interleaved,
            BitRateHz = bitrate.Value, Channels = RawStream.StreamChannels,
            BitOrder = LuxHPA.Protocol.Messages.DsdBitOrder.LsbFirst,
        };
        Assert.Null(RawStream.Prepare(
            controller, parts.Producer, format, WireLayout.Dsd(BitstreamMode.Native32, bitrate), out RawStream stream));
        byte[] wire = new byte[bytes];
        new Random(19).NextBytes(wire);
        Assert.Null(stream.Push(parts.Producer, wire, out int copied));
        Assert.Equal(wire.Length, copied);
        Assert.Null(stream.TryFlush(parts.Producer));

        Assert.True(BitstreamBinding.TryCreate(
            new EndpointEpoch(1), BitstreamMode.Native32, bitrate, 176_400, out BitstreamBinding bitstream));
        OutputBinding binding = OutputBinding.Bitstream(bitstream);
        Assert.Null(rig.BindEndpoint(binding));
        Assert.Null(rig.Prepare(
            new PrepareRequest(binding, PrepareMode.Content, binding.Frames(bytes / 8)), out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        PreparedDsdBatch batch = result.Batch.Dsd;
        Assert.Equal(1, batch.SpanCount);
        Assert.Equal((ulong)bytes * 4, batch.First.ValidBits.Value);
        byte[] expected = new byte[bytes];
        OracleRaw.Reverse(wire, expected);
        Assert.Equal(expected, batch.First.Pairs.Slice((int)(batch.First.BitOffset.Value / 8) * 2, bytes).ToArray());
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A buffer of <paramref name="length"/> sentinel bytes
    /// </summary>
    private static byte[] Filled(int length)
    {
        byte[] bytes = new byte[length];
        Array.Fill(bytes, Sentinel);
        return bytes;
    }

    #endregion
}
