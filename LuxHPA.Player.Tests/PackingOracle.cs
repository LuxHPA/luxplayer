// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace LuxHPA.Player.Tests;

// Reference implementations of the packing and wire conversions, one sample, word or byte at a time. The equality
// tests compare the production code with them.

/// <summary>
/// Validated byte addressing of an interleaved buffer
/// </summary>
/// <param name="Start">Byte of the first frame</param>
/// <param name="Stride">Bytes from one frame to the next; zero when at most one frame is written</param>
internal readonly record struct OracleAddressing(int Start, int Stride)
{
    #region Public methods

    /// <summary>
    /// Checks that <paramref name="count"/> frames of <paramref name="width"/> bytes,
    /// <paramref name="stride"/> bytes apart from frame <paramref name="offset"/> on, fit in
    /// <paramref name="length"/> bytes
    /// </summary>
    public static PcmPackingError? Validate(
        int length, PackedBytes stride, ulong offset, ulong count, ulong width, out OracleAddressing addressing)
    {
        addressing = default;
        ulong step = stride.Value;
        if (step < width)
            return PcmPackingError.InvalidStride;
        if (offset != 0 && step > ulong.MaxValue / offset)
            return PcmPackingError.Arithmetic;
        ulong start = offset * step;
        // Zero frames write nothing, but the start must still lie within the buffer or exactly
        // at its end
        ulong end = start;
        if (count != 0)
        {
            if (count - 1 != 0 && step > ulong.MaxValue / (count - 1))
                return PcmPackingError.Arithmetic;
            ulong tail = (count - 1) * step;
            if (start > ulong.MaxValue - tail || start + tail > ulong.MaxValue - width)
                return PcmPackingError.Arithmetic;
            end = start + tail + width;
        }
        if (end > (ulong)length)
            return PcmPackingError.DestinationTooSmall;
        // The last frame ends within the buffer, so the start fits in int, and so does the
        // stride whenever a second frame follows; with at most one frame it is not used
        addressing = new OracleAddressing((int)start, count > 1 ? (int)step : 0);
        return null;
    }

    #endregion
}

/// <summary>
/// Packs a prepared PCM batch into the endpoint's integer sample format
/// </summary>
internal static class OraclePcmPacker
{
    #region Public methods

    /// <summary>
    /// Writes <paramref name="frames"/> of the batch's remaining samples into
    /// <paramref name="destination"/> from frame <paramref name="destinationOffset"/> on. Every
    /// check runs before the first write.
    /// </summary>
    public static PcmPackingError? Pack(
        PreparedBatch batch, PcmDestination destination, PcmFrames destinationOffset, PcmFrames frames)
    {
        if (destination.Binding != batch.Plan.Binding)
            return PcmPackingError.Binding;
        if (batch.Accepted.Value > batch.Plan.Frames.Value)
            return PcmPackingError.InconsistentBatch;
        ulong remaining = batch.Plan.Frames.Value - batch.Accepted.Value;
        if ((ulong)batch.Samples.Length != remaining)
            return PcmPackingError.InconsistentBatch;
        if (frames.Value > remaining)
            return PcmPackingError.ExcessFrames;
        // Used once the range is validated: it holds at least one byte a frame, so the count fits
        int count = (int)frames.Value;
        ulong width = destination.Format.SampleBytes.Value;
        int sampleWidth = (int)width;
        PcmOutputLayout layout = destination.Layout;
        if (OracleAddressing.Validate(
                layout.Bytes.Length, layout.Stride, destinationOffset.Value, frames.Value, width * 2,
                out OracleAddressing span) is { } error)
            return error;
        // Frames of S32Le back to back are the bytes of the samples on a little-endian host
        if (destination.Format == PcmFormat.S32Le && BitConverter.IsLittleEndian && (count <= 1 || span.Stride == 8))
        {
            MemoryMarshal.AsBytes(batch.Samples.Slice(0, count)).CopyTo(layout.Bytes.Slice(span.Start));
            return null;
        }
        // Indexing stays within the validated last frame, and `count` within the batch
        // samples
        for (int index = 0; index < count; index++)
        {
            int start = span.Start + index * span.Stride;
            CanonicalPcmFrame samples = batch.Samples[index];
            WriteSample(destination.Format, samples.Left, layout.Bytes.Slice(start, sampleWidth));
            WriteSample(destination.Format, samples.Right, layout.Bytes.Slice(start + sampleWidth, sampleWidth));
        }
        return null;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Writes the bytes of <paramref name="sample"/> in <paramref name="format"/>
    /// </summary>
    private static void WriteSample(PcmFormat format, int sample, Span<byte> destination)
    {
        switch (format)
        {
            case PcmFormat.S16Le:
                // The upper two bytes: an arithmetic shift right by 16, rounding negatives down
                destination[0] = (byte)(sample >> 16);
                destination[1] = (byte)(sample >> 24);
                break;
            case PcmFormat.S24In32Le:
                BinaryPrimitives.WriteInt32LittleEndian(destination, sample >> 8);
                break;
            case PcmFormat.S24PackedLe:
                destination[0] = (byte)(sample >> 8);
                destination[1] = (byte)(sample >> 16);
                destination[2] = (byte)(sample >> 24);
                break;
            case PcmFormat.S32Le:
                BinaryPrimitives.WriteInt32LittleEndian(destination, sample);
                break;
            case PcmFormat.S16Be:
                destination[0] = (byte)(sample >> 24);
                destination[1] = (byte)(sample >> 16);
                break;
            case PcmFormat.S24PackedBe:
                destination[0] = (byte)(sample >> 24);
                destination[1] = (byte)(sample >> 16);
                destination[2] = (byte)(sample >> 8);
                break;
            case PcmFormat.S32Be:
                BinaryPrimitives.WriteInt32BigEndian(destination, sample);
                break;
            default:
                BinaryPrimitives.WriteSingleLittleEndian(destination, (sample >> 8) / 8_388_608.0f);
                break;
        }
    }

    #endregion
}

/// <summary>
/// Packs a prepared DSD batch as native DSD bytes or DoP words
/// </summary>
internal static class OracleDsdPacker
{
    #region Public methods

    /// <summary>
    /// Writes <paramref name="frames"/> output frames of the batch, from its first
    /// uncommitted frame, into <paramref name="destination"/> from frame
    /// <paramref name="destinationOffset"/> on. Every check runs before the first write.
    /// </summary>
    public static PcmPackingError? Pack(
        PreparedDsdBatch batch, DsdDestination destination, OutputFrames destinationOffset, OutputFrames frames)
    {
        OutputBinding binding = OutputBinding.Bitstream(batch.Plan.Binding);
        if (!binding.Validate(destinationOffset) || !binding.Validate(frames) || !binding.Validate(batch.Accepted)
            || !binding.Validate(batch.Plan.Frames))
            return PcmPackingError.Unit;
        if (destination.Binding != batch.Plan.Binding || destination.Format.Mode != batch.Plan.Binding.Mode)
            return PcmPackingError.Binding;
        if (batch.Accepted.Count > batch.Plan.Frames.Count)
            return PcmPackingError.InconsistentBatch;
        ulong remaining = batch.Plan.Frames.Count - batch.Accepted.Count;
        if (frames.Count > remaining)
            return PcmPackingError.ExcessFrames;
        ulong quantum = batch.Plan.Binding.Mode.Quantum;
        if (batch.Plan.Frames.Count > ulong.MaxValue / quantum)
            return PcmPackingError.Arithmetic;
        ulong total = batch.Plan.Frames.Count * quantum;
        if ((uint)batch.SpanCount > 2)
            return PcmPackingError.InconsistentBatch;
        ulong valid = 0UL;
        for (int index = 0; index < batch.SpanCount; index++)
        {
            DsdDataView span = index == 0 ? batch.First : batch.Second;
            if (span.ValidBits.Value == 0)
                return PcmPackingError.InconsistentBatch;
            if (span.BitOffset.Value > ulong.MaxValue - span.ValidBits.Value)
                return PcmPackingError.Arithmetic;
            if (span.BitOffset.Value + span.ValidBits.Value > (ulong)span.Pairs.Length * 4)
                return PcmPackingError.InconsistentBatch;
            if (valid > ulong.MaxValue - span.ValidBits.Value)
                return PcmPackingError.Arithmetic;
            valid += span.ValidBits.Value;
        }
        if (valid != batch.Plan.ValidBits.Value || valid > total)
            return PcmPackingError.InconsistentBatch;
        if (batch.Plan.Content is { } content)
        {
            if (content.Format.Rate != batch.Plan.Binding.Bitrate || valid == 0 || total - valid >= quantum)
                return PcmPackingError.InconsistentBatch;
        }
        else if (valid != 0)
        {
            return PcmPackingError.InconsistentBatch;
        }
        // Used once the range is validated: it holds at least one byte a frame, so the count fits
        int count = (int)frames.Count;
        ulong width = destination.Format.SampleBytes;
        int w = (int)width;
        ulong offset = destinationOffset.Count;
        PcmOutputLayout layout = destination.Layout;
        if (OracleAddressing.Validate(layout.Bytes.Length, layout.Stride, offset, frames.Count, width * 2, out OracleAddressing addressing)
            is { } error)
            return error;
        // Native DSD whose word holds the bytes of the payload in order takes the bytes of each
        // channel as the spans store them, a run of whole frames of one span from a byte on at a
        // time, word by word: only the other frames go through the word of each channel
        DsdBatchPlan plan = batch.Plan;
        bool direct = plan.Content is not null && !plan.Muted && quantum == 8 * width
                     && (destination.Format == DsdFormat.U8 || destination.Format == DsdFormat.U16Be || destination.Format == DsdFormat.U32Be)
                     && (count <= 1 || addressing.Stride == 2 * w) && (w == 1 || BitConverter.IsLittleEndian);
        DsdDataView firstSpan = batch.First;
        DsdDataView secondSpan = batch.Second;
        for (int index = 0; index < count;)
        {
            ulong frame = batch.Accepted.Count + (ulong)index;
            int start = addressing.Start + index * addressing.Stride;
            if (direct)
            {
                ulong bit = frame * quantum;
                ulong firstValid = firstSpan.ValidBits.Value;
                ReadOnlySpan<byte> pairs = default;
                ulong source = 1;
                ulong run = 0;
                if (batch.SpanCount > 0 && bit + quantum <= firstValid)
                {
                    pairs = firstSpan.Pairs;
                    source = firstSpan.BitOffset.Value + bit;
                    run = (firstValid - bit) / quantum;
                }
                else if (batch.SpanCount == 2 && bit >= firstValid && bit - firstValid + quantum <= secondSpan.ValidBits.Value)
                {
                    pairs = secondSpan.Pairs;
                    source = secondSpan.BitOffset.Value + bit - firstValid;
                    run = (secondSpan.ValidBits.Value - (bit - firstValid)) / quantum;
                }
                if (source % 8 == 0)
                {
                    // The run is whole frames of the span, so its bytes lie in both buffers
                    int length = (int)Math.Min(run, (ulong)(count - index));
                    int bytes = length * 2 * w;
                    ReadOnlySpan<byte> from = pairs.Slice((int)(source / 8) * 2, bytes);
                    Span<byte> target = layout.Bytes.Slice(start, bytes);
                    if (w == 1)
                    {
                        from.CopyTo(target);
                    }
                    else
                    {
                        // The pairs L0 R0 L1 R1 L2 R2 L3 R3 become L0 L1 L2 L3 R0 R1 R2 R3 with
                        // 32-bit words, L0 L1 R0 R1 L2 L3 R2 R3 with 16-bit ones
                        int words = bytes / 8;
                        ReadOnlySpan<ulong> input = MemoryMarshal.Cast<byte, ulong>(from.Slice(0, words * 8));
                        Span<ulong> output = MemoryMarshal.Cast<byte, ulong>(target.Slice(0, words * 8));
                        for (int k = 0; k < input.Length; k++)
                        {
                            ulong x = input[k];
                            x = (x & 0xFF0000FFFF0000FFUL) | ((x & 0x0000FF000000FF00UL) << 8) | ((x >> 8) & 0x0000FF000000FF00UL);
                            if (w == 4)
                                x = (x & 0xFFFF00000000FFFFUL) | ((x & 0x00000000FFFF0000UL) << 16) | ((x >> 16) & 0x00000000FFFF0000UL);
                            output[k] = x;
                        }
                        // A last 16-bit frame of an odd run
                        if (bytes % 8 != 0)
                        {
                            ReadOnlySpan<byte> tail = from.Slice(words * 8);
                            Span<byte> into = target.Slice(words * 8);
                            into[0] = tail[0];
                            into[1] = tail[2];
                            into[2] = tail[1];
                            into[3] = tail[3];
                        }
                    }
                    index += length;
                    continue;
                }
            }
            WriteWord(Sample(batch, frame, 0, destination.Format), layout.Bytes.Slice(start, w));
            WriteWord(Sample(batch, frame, 1, destination.Format), layout.Bytes.Slice(start + w, w));
            index++;
        }
        return null;
    }

    /// <summary>
    /// The bytes of <paramref name="payload"/> laid out for <paramref name="format"/>,
    /// with <paramref name="marker"/> for DoP; byte <c>k</c> in bits <c>8k</c> to
    /// <c>8k + 7</c>
    /// </summary>
    internal static uint Word(uint payload, byte marker, DsdFormat format)
    {
        byte b0 = (byte)payload;
        byte b1 = (byte)(payload >> 8);
        byte b2 = (byte)(payload >> 16);
        byte b3 = (byte)(payload >> 24);
        return format switch
        {
            DsdFormat.U8 => Bytes(b0, 0, 0, 0),
            DsdFormat.U8Lsb => Bytes(Reverse(b0), 0, 0, 0),
            DsdFormat.U16Le => Bytes(b1, b0, 0, 0),
            DsdFormat.U16Be => Bytes(b0, b1, 0, 0),
            DsdFormat.U32Le => Bytes(b3, b2, b1, b0),
            DsdFormat.U32Be => Bytes(b0, b1, b2, b3),
            DsdFormat.U32BeLsb => Bytes(Reverse(b0), Reverse(b1), Reverse(b2), Reverse(b3)),
            DsdFormat.U8In16Le => Bytes(0, b0, 0, 0),
            DsdFormat.U8In24Le => Bytes(0, 0, b0, 0),
            DsdFormat.U8In32Le => Bytes(0, 0, 0, b0),
            DsdFormat.U16In24Le => Bytes(0, b1, b0, 0),
            DsdFormat.U16In32Le => Bytes(0, 0, b1, b0),
            DsdFormat.DopPacked24Le => Bytes(b1, b0, marker, 0),
            DsdFormat.DopS32LeftLe => Bytes(0, b1, b0, marker),
            DsdFormat.Dop24In32Le => Bytes(b1, b0, marker, marker == 0xfa ? (byte)0xff : (byte)0),
            _ => Bytes(marker, b0, b1, 0),
        };
    }

    /// <summary>
    /// Writes the first <c>destination.Length</c> bytes of <paramref name="word"/>, byte
    /// <c>k</c> from bits <c>8k</c> to <c>8k + 7</c>
    /// </summary>
    internal static void WriteWord(uint word, Span<byte> destination)
    {
        for (int k = 0; k < destination.Length; k++)
            destination[k] = (byte)(word >> (8 * k));
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Word of one channel for output frame <paramref name="frame"/>: the frame's bits
    /// gathered from the batch spans, DSD silence (<c>0x69</c>) past the valid bits or for a
    /// muted batch, laid out for <paramref name="format"/>. Byte <c>k</c> of the payload and of
    /// the word sits in bits <c>8k</c> to <c>8k + 7</c>.
    /// </summary>
    private static uint Sample(PreparedDsdBatch batch, ulong frame, int channel, DsdFormat format)
    {
        ulong quantum = batch.Plan.Binding.Mode.Quantum;
        uint payload = 0x69696969u;
        if (batch.Plan.Content is not null && !batch.Plan.Muted)
        {
            // The usual case: the frame's bits lie in one span from a whole byte on, and its
            // bytes are copied. Only a frame across the span boundary goes bit by bit.
            ulong start = frame * quantum;
            ulong local = start;
            bool copied = false;
            if (start + quantum <= batch.Plan.ValidBits.Value)
            {
                for (int index = 0; index < batch.SpanCount; index++)
                {
                    DsdDataView span = index == 0 ? batch.First : batch.Second;
                    if (local < span.ValidBits.Value)
                    {
                        ulong source = span.BitOffset.Value + local;
                        if (local + quantum <= span.ValidBits.Value && source % 8 == 0)
                        {
                            int first = (int)(source / 8);
                            for (int k = 0; k < (int)(quantum / 8); k++)
                            {
                                payload = (payload & ~(0xffu << (8 * k)))
                                    | ((uint)span.Pairs[(first + k) * 2 + channel] << (8 * k));
                            }
                            copied = true;
                        }
                        break;
                    }
                    local -= span.ValidBits.Value;
                }
            }
            if (!copied)
            {
                for (ulong bit = 0UL; bit < quantum; bit++)
                {
                    ulong logical = frame * quantum + bit;
                    if (logical >= batch.Plan.ValidBits.Value)
                        break;
                    ulong position = logical;
                    for (int index = 0; index < batch.SpanCount; index++)
                    {
                        DsdDataView span = index == 0 ? batch.First : batch.Second;
                        if (position < span.ValidBits.Value)
                        {
                            ulong source = span.BitOffset.Value + position;
                            uint value = (uint)(span.Pairs[(int)(source / 8) * 2 + channel] >> (int)(7 - source % 8)) & 1;
                            int shift = (int)(bit / 8 * 8 + (7 - bit % 8));
                            payload = (payload & ~(1u << shift)) | (value << shift);
                            break;
                        }
                        position -= span.ValidBits.Value;
                    }
                }
            }
        }
        return Word(payload, batch.Plan.Phase.Advanced(frame).Marker, format);
    }

    /// <summary>
    /// The word of four bytes, <paramref name="o0"/> lowest
    /// </summary>
    private static uint Bytes(byte o0, byte o1, byte o2, byte o3) =>
        o0 | ((uint)o1 << 8) | ((uint)o2 << 16) | ((uint)o3 << 24);

    /// <summary>
    /// <paramref name="value"/> with its bits in reverse order
    /// </summary>
    private static byte Reverse(byte value) =>
        (byte)(((value * 0x0202020202UL) & 0x010884422010UL) % 1023);

    #endregion
}

/// <summary>
/// Silence written in the device representation, as the oracle writes it
/// </summary>
internal static class OraclePacking
{
    #region Public methods

    /// <summary>
    /// Writes <paramref name="frames"/> of silence in the device representation, to
    /// prime a native buffer. Uses the same serializers as rendered audio and leaves every counter
    /// untouched; DoP markers start at <paramref name="phase"/>.
    /// </summary>
    public static PcmPackingError? PrefillSilence(
        OutputRepresentation representation, DopPhase phase, PcmOutputLayout destination, uint frames)
    {
        ulong width = representation.Kind == RepresentationKind.Pcm
            ? representation.PcmFormat.SampleBytes.Value
            : representation.DsdFormat.SampleBytes;
        if (OracleAddressing.Validate(destination.Bytes.Length, destination.Stride, 0, frames, 2 * width, out OracleAddressing span)
            is { } error)
            return error;
        int sampleWidth = (int)width;
        for (int index = 0; index < (int)frames; index++)
        {
            uint word = representation.Kind == RepresentationKind.Pcm
                ? 0u
                : OracleDsdPacker.Word(0x69696969u, phase.Advanced((ulong)index).Marker, representation.DsdFormat);
            int start = span.Start + index * span.Stride;
            OracleDsdPacker.WriteWord(word, destination.Bytes.Slice(start, sampleWidth));
            OracleDsdPacker.WriteWord(word, destination.Bytes.Slice(start + sampleWidth, sampleWidth));
        }
        return null;
    }

    #endregion
}

/// <summary>
/// The conversions of wire bytes into pool samples, one sample or byte at a time
/// </summary>
internal static class OracleRaw
{
    #region Public methods

    /// <summary>
    /// Wire PCM of <paramref name="sampleBytes"/> bytes a sample into engine words
    /// </summary>
    public static void Widen(ReadOnlySpan<byte> wire, Span<byte> samples, int sampleBytes)
    {
        int count = wire.Length / sampleBytes;
        switch (sampleBytes)
        {
            case 4:
                wire.CopyTo(samples);
                break;
            case 2:
                for (int index = 0; index < count; index++)
                    BinaryPrimitives.WriteInt32LittleEndian(
                        samples.Slice(4 * index), BinaryPrimitives.ReadInt16LittleEndian(wire.Slice(2 * index)) << 16);
                break;
            default:
                int low = 4 - sampleBytes;
                for (int index = 0; index < count; index++)
                {
                    Span<byte> word = samples.Slice(4 * index, 4);
                    word.Slice(0, low).Clear();
                    wire.Slice(sampleBytes * index, sampleBytes).CopyTo(word.Slice(low));
                }
                break;
        }
    }

    /// <summary>
    /// Reverses the bit order of every byte
    /// </summary>
    public static void Reverse(ReadOnlySpan<byte> staging, Span<byte> pairs)
    {
        for (int i = 0; i < staging.Length; i++)
        {
            byte source = staging[i];
            pairs[i] = (byte)((source * 0x0202020202UL & 0x010884422010UL) % 1023);
        }
    }

    #endregion
}

/// <summary>
/// The spans of a DSD batch: a first span and an optional second one
/// </summary>
/// <param name="Offset">Bit offset of the first span</param>
/// <param name="FirstValid">Valid bits of the first span</param>
/// <param name="SecondOffset">Bit offset of the second span</param>
/// <param name="SecondValid">Valid bits of the second span; zero when there is none</param>
internal readonly record struct DsdSpanShape(ulong Offset, ulong FirstValid, ulong SecondOffset, ulong SecondValid);
