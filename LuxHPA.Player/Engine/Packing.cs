// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace LuxHPA.Player.Engine;

/// <summary>
/// Validated byte addressing of one channel in an interleaved buffer
/// </summary>
/// <param name="Start">Byte of the first frame</param>
/// <param name="Stride">Bytes from one frame to the next; zero when at most one frame is written</param>
internal readonly record struct Addressing(int Start, int Stride)
{
    #region Public methods

    /// <summary>
    /// Checks that <paramref name="count"/> frames of two samples of <paramref name="width"/> bytes, from frame
    /// <paramref name="offset"/> on, fit <paramref name="layout"/>, before any write
    /// </summary>
    /// <param name="layout">The destination buffer and its stride</param>
    /// <param name="offset">First frame written</param>
    /// <param name="count">Frames written</param>
    /// <param name="width">Bytes of one sample</param>
    /// <param name="left">Addressing of the left samples</param>
    /// <param name="right">Addressing of the right samples</param>
    public static PcmPackingError? ValidateLayout(
        PcmOutputLayout layout, ulong offset, ulong count, ulong width, out Addressing left, out Addressing right)
    {
        right = default;
        if (Validate(layout.Bytes.Length, layout.Stride, offset, count, width * 2, out left) is { } error)
            return error;
        right = new Addressing(left.Start + (int)width, left.Stride);
        return null;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Checks that <paramref name="count"/> frames of <paramref name="width"/> bytes, <paramref name="stride"/> bytes
    /// apart from frame <paramref name="offset"/> on, fit in <paramref name="length"/> bytes
    /// </summary>
    private static PcmPackingError? Validate(
        int length, PackedBytes stride, ulong offset, ulong count, ulong width, out Addressing addressing)
    {
        addressing = default;
        ulong step = stride.Value;
        if (step < width)
            return PcmPackingError.InvalidStride;
        if (offset != 0 && step > ulong.MaxValue / offset)
            return PcmPackingError.Arithmetic;
        ulong start = offset * step;
        // Zero frames write nothing, but the start must still lie within the buffer or exactly at its end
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
        // The last frame ends within the buffer, so the start fits in int, and so does the stride whenever a second
        // frame follows; with at most one frame it is not used
        addressing = new Addressing((int)start, count > 1 ? (int)step : 0);
        return null;
    }

    #endregion
}

/// <summary>
/// Stores of little-endian words and bit reversal of DSD bytes, shared by the packers and the raw stream. The stores
/// write past no validated range: callers address them through <see cref="Addressing"/>
/// </summary>
internal static class ByteOrder
{
    #region Public methods

    /// <summary>
    /// Writes the low <paramref name="width"/> bytes of <paramref name="word"/> at <paramref name="destination"/>,
    /// byte <c>k</c> from bits <c>8k</c> to <c>8k + 7</c>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(ref byte destination, uint word, int width)
    {
        switch (width)
        {
            case 1:
                destination = (byte)word;
                break;
            case 2:
                StoreLe16(ref destination, (ushort)word);
                break;
            case 3:
                StoreLe16(ref destination, (ushort)word);
                Unsafe.Add(ref destination, 2) = (byte)(word >> 16);
                break;
            default:
                StoreLe32(ref destination, word);
                break;
        }
    }

    /// <summary>
    /// Writes <paramref name="value"/> little-endian at <paramref name="destination"/>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreLe16(ref byte destination, ushort value) =>
        Unsafe.WriteUnaligned(ref destination, BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value));

    /// <summary>
    /// Writes <paramref name="value"/> little-endian at <paramref name="destination"/>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreLe32(ref byte destination, uint value) =>
        Unsafe.WriteUnaligned(ref destination, BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value));

    /// <summary>
    /// Reads a little-endian 16-bit value at <paramref name="source"/>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort LoadLe16(ref byte source)
    {
        ushort value = Unsafe.ReadUnaligned<ushort>(ref source);
        return BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);
    }

    /// <summary>
    /// Reads a little-endian 32-bit value at <paramref name="source"/>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint LoadLe32(ref byte source)
    {
        uint value = Unsafe.ReadUnaligned<uint>(ref source);
        return BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);
    }

    /// <summary>
    /// Reads a little-endian 64-bit value at <paramref name="source"/>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong LoadLe64(ref byte source)
    {
        ulong value = Unsafe.ReadUnaligned<ulong>(ref source);
        return BitConverter.IsLittleEndian ? value : BinaryPrimitives.ReverseEndianness(value);
    }

    /// <summary>
    /// Reverses the bit order within every byte of <paramref name="value"/>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ReverseBits(ulong value)
    {
        value = ((value >> 1) & 0x5555555555555555UL) | ((value & 0x5555555555555555UL) << 1);
        value = ((value >> 2) & 0x3333333333333333UL) | ((value & 0x3333333333333333UL) << 2);
        return ((value >> 4) & 0x0F0F0F0F0F0F0F0FUL) | ((value & 0x0F0F0F0F0F0F0F0FUL) << 4);
    }

    /// <summary>
    /// Writes the bytes of <paramref name="source"/> into <paramref name="destination"/>, which is at least as long,
    /// with the bit order of each byte reversed, eight bytes at a time
    /// </summary>
    public static void ReverseBits(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(source);
        Span<ulong> reversed = MemoryMarshal.Cast<byte, ulong>(destination.Slice(0, words.Length * sizeof(ulong)));
        for (int index = 0; index < words.Length; index++)
            reversed[index] = ReverseBits(words[index]);
        for (int index = words.Length * sizeof(ulong); index < source.Length; index++)
            destination[index] = (byte)ReverseBits(source[index]);
    }

    #endregion
}

/// <summary>
/// Packs a prepared PCM batch into the endpoint's integer sample format
/// </summary>
internal static class PcmPacker
{
    #region Public methods

    /// <summary>
    /// Writes <paramref name="frames"/> of the batch's remaining samples into <paramref name="destination"/> from
    /// frame <paramref name="destinationOffset"/> on. Every check runs before the first write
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
        ulong width = destination.Format.SampleBytes.Value;
        PcmOutputLayout layout = destination.Layout;
        if (Addressing.ValidateLayout(layout, destinationOffset.Value, frames.Value, width, out Addressing left, out Addressing right)
            is { } error)
            return error;
        Write(batch.Samples.Slice(0, (int)frames.Value), destination.Format, layout.Bytes, left, right);
        return null;
    }

    /// <summary>
    /// Writes <paramref name="samples"/> in <paramref name="format"/>. The caller has checked that every frame lies
    /// within <paramref name="destination"/>
    /// </summary>
    /// <param name="samples">The frames</param>
    /// <param name="format">The format to write</param>
    /// <param name="destination">The buffer</param>
    /// <param name="left">Addressing of the left samples</param>
    /// <param name="right">Addressing of the right samples, adjacent to the left ones</param>
    public static void Write(
        ReadOnlySpan<CanonicalPcmFrame> samples, PcmFormat format, Span<byte> destination, Addressing left,
        Addressing right)
    {
        int count = samples.Length;
        // Frames of S32Le back to back are the bytes of the samples on a little-endian host
        if (format == PcmFormat.S32Le && BitConverter.IsLittleEndian && (count <= 1 || left.Stride == 8))
        {
            MemoryMarshal.AsBytes(samples).CopyTo(destination.Slice(left.Start));
            return;
        }

        // Every frame lies within the buffer, so the stores go through references; the format is chosen once, and each
        // loop converts the two samples of a frame
        ref byte bytes = ref MemoryMarshal.GetReference(destination);
        int leftAt = left.Start;
        int rightAt = right.Start;
        switch (format)
        {
            case PcmFormat.S16Le:
                // The upper two bytes: an arithmetic shift right by 16, rounding negatives down
                for (int index = 0; index < count; index++, leftAt += left.Stride, rightAt += right.Stride)
                {
                    ByteOrder.StoreLe16(ref Unsafe.Add(ref bytes, leftAt), (ushort)(samples[index].Left >> 16));
                    ByteOrder.StoreLe16(ref Unsafe.Add(ref bytes, rightAt), (ushort)(samples[index].Right >> 16));
                }
                break;
            case PcmFormat.S16Be:
                for (int index = 0; index < count; index++, leftAt += left.Stride, rightAt += right.Stride)
                {
                    ByteOrder.StoreLe16(
                        ref Unsafe.Add(ref bytes, leftAt),
                        BinaryPrimitives.ReverseEndianness((ushort)(samples[index].Left >> 16)));
                    ByteOrder.StoreLe16(
                        ref Unsafe.Add(ref bytes, rightAt),
                        BinaryPrimitives.ReverseEndianness((ushort)(samples[index].Right >> 16)));
                }
                break;
            case PcmFormat.S24PackedLe:
                for (int index = 0; index < count; index++, leftAt += left.Stride, rightAt += right.Stride)
                {
                    ByteOrder.Store(ref Unsafe.Add(ref bytes, leftAt), (uint)samples[index].Left >> 8, 3);
                    ByteOrder.Store(ref Unsafe.Add(ref bytes, rightAt), (uint)samples[index].Right >> 8, 3);
                }
                break;
            case PcmFormat.S24PackedBe:
                // Bytes 3, 2 and 1 of the sample, most significant first
                for (int index = 0; index < count; index++, leftAt += left.Stride, rightAt += right.Stride)
                {
                    ByteOrder.Store(
                        ref Unsafe.Add(ref bytes, leftAt), BinaryPrimitives.ReverseEndianness((uint)samples[index].Left), 3);
                    ByteOrder.Store(
                        ref Unsafe.Add(ref bytes, rightAt), BinaryPrimitives.ReverseEndianness((uint)samples[index].Right), 3);
                }
                break;
            case PcmFormat.S24In32Le:
                for (int index = 0; index < count; index++, leftAt += left.Stride, rightAt += right.Stride)
                {
                    ByteOrder.StoreLe32(ref Unsafe.Add(ref bytes, leftAt), (uint)(samples[index].Left >> 8));
                    ByteOrder.StoreLe32(ref Unsafe.Add(ref bytes, rightAt), (uint)(samples[index].Right >> 8));
                }
                break;
            case PcmFormat.S32Le:
                for (int index = 0; index < count; index++, leftAt += left.Stride, rightAt += right.Stride)
                {
                    ByteOrder.StoreLe32(ref Unsafe.Add(ref bytes, leftAt), (uint)samples[index].Left);
                    ByteOrder.StoreLe32(ref Unsafe.Add(ref bytes, rightAt), (uint)samples[index].Right);
                }
                break;
            case PcmFormat.S32Be:
                for (int index = 0; index < count; index++, leftAt += left.Stride, rightAt += right.Stride)
                {
                    ByteOrder.StoreLe32(
                        ref Unsafe.Add(ref bytes, leftAt), BinaryPrimitives.ReverseEndianness((uint)samples[index].Left));
                    ByteOrder.StoreLe32(
                        ref Unsafe.Add(ref bytes, rightAt), BinaryPrimitives.ReverseEndianness((uint)samples[index].Right));
                }
                break;
            default:
                // The 24 upper bits over 2^23: dividing by a power of two is exact
                for (int index = 0; index < count; index++, leftAt += left.Stride, rightAt += right.Stride)
                {
                    ByteOrder.StoreLe32(
                        ref Unsafe.Add(ref bytes, leftAt),
                        (uint)BitConverter.SingleToInt32Bits((samples[index].Left >> 8) / 8_388_608.0f));
                    ByteOrder.StoreLe32(
                        ref Unsafe.Add(ref bytes, rightAt),
                        (uint)BitConverter.SingleToInt32Bits((samples[index].Right >> 8) / 8_388_608.0f));
                }
                break;
        }
    }

    #endregion
}

/// <summary>
/// How a DSD storage format lays the payload of one channel and one output frame out in its word: the payload bytes
/// as they are, byte-swapped or bit-reversed, shifted into the container, with the DoP marker. Byte <c>k</c> of the
/// payload and of the word sits in bits <c>8k</c> to <c>8k + 7</c>
/// </summary>
/// <param name="Mask">The payload bits the mode carries</param>
/// <param name="Swap">Bits the payload bytes are reversed over: 0, 16 or 32</param>
/// <param name="Reverse">Each payload byte goes least significant bit first</param>
/// <param name="Shift">Bits the payload moves up in the word</param>
/// <param name="MarkerShift">Bits the DoP marker moves up in the word; negative without a marker</param>
/// <param name="MarkerPad">The byte above the marker is <c>0xFF</c> with the <c>0xFA</c> marker</param>
internal readonly record struct DsdWordShape(uint Mask, int Swap, bool Reverse, int Shift, int MarkerShift, bool MarkerPad)
{
    #region Public methods

    /// <summary>
    /// The shape of <paramref name="format"/>
    /// </summary>
    public static DsdWordShape Of(DsdFormat format) => format switch
    {
        DsdFormat.U8 => new DsdWordShape(0xff, 0, false, 0, -1, false),
        DsdFormat.U8Lsb => new DsdWordShape(0xff, 0, true, 0, -1, false),
        DsdFormat.U16Le => new DsdWordShape(0xffff, 16, false, 0, -1, false),
        DsdFormat.U16Be => new DsdWordShape(0xffff, 0, false, 0, -1, false),
        DsdFormat.U32Le => new DsdWordShape(uint.MaxValue, 32, false, 0, -1, false),
        DsdFormat.U32Be => new DsdWordShape(uint.MaxValue, 0, false, 0, -1, false),
        DsdFormat.U32BeLsb => new DsdWordShape(uint.MaxValue, 0, true, 0, -1, false),
        DsdFormat.U8In16Le => new DsdWordShape(0xff, 0, false, 8, -1, false),
        DsdFormat.U8In24Le => new DsdWordShape(0xff, 0, false, 16, -1, false),
        DsdFormat.U8In32Le => new DsdWordShape(0xff, 0, false, 24, -1, false),
        DsdFormat.U16In24Le => new DsdWordShape(0xffff, 16, false, 8, -1, false),
        DsdFormat.U16In32Le => new DsdWordShape(0xffff, 16, false, 16, -1, false),
        DsdFormat.DopPacked24Le => new DsdWordShape(0xffff, 16, false, 0, 16, false),
        DsdFormat.DopS32LeftLe => new DsdWordShape(0xffff, 16, false, 8, 24, false),
        DsdFormat.Dop24In32Le => new DsdWordShape(0xffff, 16, false, 0, 16, true),
        _ => new DsdWordShape(0xffff, 0, false, 8, 0, false),
    };

    /// <summary>
    /// The word of <paramref name="payload"/>, with <paramref name="marker"/> for DoP
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Word(uint payload, byte marker)
    {
        uint word = payload & this.Mask;
        if (this.Reverse)
            word = (uint)ByteOrder.ReverseBits(word);
        else if (this.Swap == 16)
            word = BinaryPrimitives.ReverseEndianness((ushort)word);
        else if (this.Swap == 32)
            word = BinaryPrimitives.ReverseEndianness(word);
        word <<= this.Shift;
        if (this.MarkerShift >= 0)
        {
            word |= (uint)marker << this.MarkerShift;
            if (this.MarkerPad && marker == 0xfa)
                word |= 0xffu << (this.MarkerShift + 8);
        }
        return word;
    }

    #endregion
}

/// <summary>
/// Packs a prepared DSD batch as native DSD bytes or DoP words
/// </summary>
internal static class DsdPacker
{
    #region Constants

    /// <summary>
    /// DSD silence, in every payload byte
    /// </summary>
    internal const uint Silence = 0x69696969u;

    /// <summary>
    /// The two DoP markers combined: one marker XOR this is the other
    /// </summary>
    internal const byte MarkerFlip = 0x05 ^ 0xfa;

    #endregion

    #region Public methods

    /// <summary>
    /// Writes <paramref name="frames"/> output frames of the batch, from its first uncommitted frame, into
    /// <paramref name="destination"/> from frame <paramref name="destinationOffset"/> on. Every check runs before the
    /// first write
    /// </summary>
    public static PcmPackingError? Pack(
        PreparedDsdBatch batch, DsdDestination destination, OutputFrames destinationOffset, OutputFrames frames)
    {
        if (CheckBatch(batch, destination, destinationOffset, frames) is { } batchError)
            return batchError;
        // Used once the range is validated: it holds at least one byte a frame, so the count fits
        int count = (int)frames.Count;
        ulong width = destination.Format.SampleBytes;
        int wordBytes = (int)width;
        PcmOutputLayout layout = destination.Layout;
        if (Addressing.ValidateLayout(layout, destinationOffset.Count, frames.Count, width, out Addressing left, out Addressing right)
            is { } error)
            return error;

        // Frames go in runs: a run of content lies in one span from a whole byte on, and is written whole; silence is
        // one run of a constant payload. A frame across the span boundary, off a byte boundary or past the valid bits
        // gathers its bits one by one
        DsdBatchPlan plan = batch.Plan;
        ulong quantum = plan.Binding.Mode.Quantum;
        DsdFormat format = destination.Format;
        DsdWordShape shape = DsdWordShape.Of(format);
        bool audible = plan.Content is not null && !plan.Muted;
        ref byte bytes = ref MemoryMarshal.GetReference(layout.Bytes);
        DsdDataView firstSpan = batch.First;
        DsdDataView secondSpan = batch.Second;
        int bytesPerFrame = (int)(quantum / 8);
        byte marker = plan.Phase.Advanced(batch.Accepted.Count).Marker;
        for (int index = 0; index < count;)
        {
            ulong frame = batch.Accepted.Count + (ulong)index;
            int leftAt = left.Start + index * left.Stride;
            int rightAt = right.Start + index * right.Stride;
            if (!audible)
            {
                for (; index < count; index++, leftAt += left.Stride, rightAt += right.Stride, marker ^= MarkerFlip)
                {
                    uint word = shape.Word(Silence, marker);
                    ByteOrder.Store(ref Unsafe.Add(ref bytes, leftAt), word, wordBytes);
                    ByteOrder.Store(ref Unsafe.Add(ref bytes, rightAt), word, wordBytes);
                }
                break;
            }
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
            if (source % 8 != 0)
            {
                ByteOrder.Store(ref Unsafe.Add(ref bytes, leftAt), shape.Word(Gather(batch, frame, 0), marker), wordBytes);
                ByteOrder.Store(ref Unsafe.Add(ref bytes, rightAt), shape.Word(Gather(batch, frame, 1), marker), wordBytes);
                marker ^= MarkerFlip;
                index++;
                continue;
            }
            // The run is whole frames of the span, so its bytes lie in both buffers
            int length = (int)Math.Min(run, (ulong)(count - index));
            Write(
                pairs.Slice((int)(source / 8) * 2, length * 2 * bytesPerFrame), format, layout.Bytes,
                new Addressing(leftAt, left.Stride), new Addressing(rightAt, right.Stride), marker);
            index += length;
            if (length % 2 != 0)
                marker ^= MarkerFlip;
        }
        return null;
    }

    /// <summary>
    /// Writes the whole frames of <paramref name="pairs"/> in <paramref name="format"/>, the first DoP frame with
    /// <paramref name="marker"/>. The caller has checked that every frame lies within <paramref name="destination"/>
    /// </summary>
    /// <param name="pairs">Stereo byte pairs, left byte first, the earliest bit of each byte most significant</param>
    /// <param name="format">The format to write</param>
    /// <param name="destination">The buffer</param>
    /// <param name="left">Addressing of the left words</param>
    /// <param name="right">Addressing of the right words, adjacent to the left ones</param>
    /// <param name="marker">DoP marker of the first frame</param>
    public static void Write(
        ReadOnlySpan<byte> pairs, DsdFormat format, Span<byte> destination, Addressing left, Addressing right,
        byte marker)
    {
        int wordBytes = (int)format.SampleBytes;
        int bytesPerFrame = (int)(format.Mode.Quantum / 8);
        int count = pairs.Length / (2 * bytesPerFrame);
        int leftAt = left.Start;
        int rightAt = right.Start;
        int index = 0;
        // Native DSD in a word as wide as the payload, frames back to back: the pairs turn into words eight bytes at a
        // time, split by channel and laid out for the format all at once
        if (bytesPerFrame == wordBytes && (count <= 1 || left.Stride == 2 * wordBytes) && BitConverter.IsLittleEndian)
        {
            // Eight bytes hold whole frames: four of 8 bits, two of 16 or one of 32; the rest goes frame by frame below
            index = count - count % (4 / wordBytes);
            int bytes = index * 2 * wordBytes;
            ConvertWords(format, pairs.Slice(0, bytes), destination.Slice(leftAt, bytes));
            if (index == count)
                return;
            leftAt += bytes;
            rightAt += bytes;
        }
        DsdWordShape shape = DsdWordShape.Of(format);
        ref byte to = ref MemoryMarshal.GetReference(destination);
        // Each frame reads the pairs of its payload bytes and splits them by channel: L0 R0 L1 R1 L2 R2 L3 R3
        // becomes the words L3 L2 L1 L0 and R3 R2 R1 R0, payload byte k in bits 8k to 8k + 7
        ref byte from = ref MemoryMarshal.GetReference(pairs);
        int at = index * 2 * bytesPerFrame;
        for (; index < count;
             index++, at += 2 * bytesPerFrame, leftAt += left.Stride, rightAt += right.Stride, marker ^= MarkerFlip)
        {
            uint leftPayload;
            uint rightPayload;
            switch (bytesPerFrame)
            {
                case 1:
                    leftPayload = Unsafe.Add(ref from, at);
                    rightPayload = Unsafe.Add(ref from, at + 1);
                    break;
                case 2:
                {
                    uint x = (uint)Split16(ByteOrder.LoadLe32(ref Unsafe.Add(ref from, at)));
                    leftPayload = x & 0xffff;
                    rightPayload = x >> 16;
                    break;
                }
                default:
                {
                    ulong x = Split32(ByteOrder.LoadLe64(ref Unsafe.Add(ref from, at)));
                    leftPayload = (uint)x;
                    rightPayload = (uint)(x >> 32);
                    break;
                }
            }
            ByteOrder.Store(ref Unsafe.Add(ref to, leftAt), shape.Word(leftPayload, marker), wordBytes);
            ByteOrder.Store(ref Unsafe.Add(ref to, rightAt), shape.Word(rightPayload, marker), wordBytes);
        }
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Checks the units, the binding and the consistency of the batch: its frames, and spans that hold exactly its
    /// valid bits, content within one frame of its end, or none for silence
    /// </summary>
    private static PcmPackingError? CheckBatch(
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
        ulong valid = 0;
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
        return null;
    }

    /// <summary>
    /// Turns the pairs of whole frames of native DSD into words as wide as the payload, eight bytes at a time:
    /// split by channel and laid out for <paramref name="format"/>
    /// </summary>
    /// <param name="format">A native format whose word is as wide as the payload</param>
    /// <param name="from">The pairs, a multiple of eight bytes</param>
    /// <param name="target">The words written, as long as <paramref name="from"/></param>
    private static void ConvertWords(DsdFormat format, ReadOnlySpan<byte> from, Span<byte> target)
    {
        ReadOnlySpan<ulong> input = MemoryMarshal.Cast<byte, ulong>(from);
        Span<ulong> output = MemoryMarshal.Cast<byte, ulong>(target);
        switch (format)
        {
            case DsdFormat.U8:
                from.CopyTo(target);
                break;
            case DsdFormat.U8Lsb:
                for (int k = 0; k < input.Length; k++)
                    output[k] = ByteOrder.ReverseBits(input[k]);
                break;
            case DsdFormat.U16Be:
                for (int k = Shuffle(input, output, Vector128.Create((byte)0, 2, 1, 3, 4, 6, 5, 7, 8, 10, 9, 11, 12, 14, 13, 15));
                     k < input.Length; k++)
                    output[k] = Split16(input[k]);
                break;
            case DsdFormat.U16Le:
                for (int k = Shuffle(input, output, Vector128.Create((byte)2, 0, 3, 1, 6, 4, 7, 5, 10, 8, 11, 9, 14, 12, 15, 13));
                     k < input.Length; k++)
                {
                    ulong x = Split16(input[k]);
                    output[k] = ((x & 0x00FF00FF00FF00FFUL) << 8) | ((x >> 8) & 0x00FF00FF00FF00FFUL);
                }
                break;
            case DsdFormat.U32Be:
                for (int k = Shuffle(input, output, Vector128.Create((byte)0, 2, 4, 6, 1, 3, 5, 7, 8, 10, 12, 14, 9, 11, 13, 15));
                     k < input.Length; k++)
                    output[k] = Split32(input[k]);
                break;
            case DsdFormat.U32Le:
                for (int k = Shuffle(input, output, Vector128.Create((byte)6, 4, 2, 0, 7, 5, 3, 1, 14, 12, 10, 8, 15, 13, 11, 9));
                     k < input.Length; k++)
                    output[k] = BitOperations.RotateLeft(BinaryPrimitives.ReverseEndianness(Split32(input[k])), 32);
                break;
            default:
                for (int k = 0; k < input.Length; k++)
                    output[k] = ByteOrder.ReverseBits(Split32(input[k]));
                break;
        }
    }

    /// <summary>
    /// Moves the bytes of the pairs of <paramref name="input"/> as <paramref name="order"/> picks them, sixteen bytes
    /// at a time, where the hardware shuffles vectors
    /// </summary>
    /// <param name="input">The pairs, eight bytes a word</param>
    /// <param name="output">The words written, as long as <paramref name="input"/></param>
    /// <param name="order">The input byte of each output byte in sixteen bytes</param>
    /// <returns>The words written: the rest is left to the caller</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Shuffle(ReadOnlySpan<ulong> input, Span<ulong> output, Vector128<byte> order)
    {
        if (!Vector128.IsHardwareAccelerated)
            return 0;
        ref byte from = ref Unsafe.As<ulong, byte>(ref MemoryMarshal.GetReference(input));
        ref byte to = ref Unsafe.As<ulong, byte>(ref MemoryMarshal.GetReference(output));
        nuint bytes = (nuint)input.Length * 8;
        nuint done = 0;
        for (; done + 16 <= bytes; done += 16)
            Vector128.Shuffle(Vector128.LoadUnsafe(ref from, done), order).StoreUnsafe(ref to, done);
        return (int)(done / 8);
    }

    /// <summary>
    /// Pairs of bytes L0 R0 L1 R1, in bytes 0 to 3 and again in bytes 4 to 7, regrouped by channel as L0 L1 R0 R1:
    /// the 16-bit payloads of two channels
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Split16(ulong pairs) =>
        (pairs & 0xFF0000FFFF0000FFUL) | ((pairs & 0x0000FF000000FF00UL) << 8) | ((pairs >> 8) & 0x0000FF000000FF00UL);

    /// <summary>
    /// Pairs of bytes L0 R0 L1 R1 L2 R2 L3 R3 regrouped by channel as L0 L1 L2 L3 R0 R1 R2 R3: the 32-bit payloads of
    /// two channels
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Split32(ulong pairs)
    {
        ulong x = Split16(pairs);
        return (x & 0xFFFF00000000FFFFUL) | ((x & 0x00000000FFFF0000UL) << 16) | ((x >> 16) & 0x00000000FFFF0000UL);
    }

    /// <summary>
    /// Payload of one channel for output frame <paramref name="frame"/> of a batch with content, gathered bit by bit
    /// from the batch spans, DSD silence past the valid bits. Byte <c>k</c> of
    /// the payload sits in bits <c>8k</c> to <c>8k + 7</c>
    /// </summary>
    private static uint Gather(PreparedDsdBatch batch, ulong frame, int channel)
    {
        ulong quantum = batch.Plan.Binding.Mode.Quantum;
        uint payload = Silence;
        for (ulong bit = 0; bit < quantum; bit++)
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
        return payload;
    }

    #endregion
}

/// <summary>
/// Silence written in the device representation
/// </summary>
internal static class Packing
{
    #region Public methods

    /// <summary>
    /// Writes <paramref name="frames"/> of silence in the device representation, to prime a native buffer. Writes
    /// the words of the audio packers and leaves every counter untouched; DoP markers start at
    /// <paramref name="phase"/>
    /// </summary>
    public static PcmPackingError? PrefillSilence(
        OutputRepresentation representation, DopPhase phase, PcmOutputLayout destination, uint frames)
    {
        ulong width = representation.SampleBytes;
        if (Addressing.ValidateLayout(destination, 0, frames, width, out Addressing left, out Addressing right) is { } error)
            return error;
        ref byte bytes = ref MemoryMarshal.GetReference(destination.Bytes);
        bool pcm = representation.Kind == RepresentationKind.Pcm;
        DsdWordShape shape = pcm ? default : DsdWordShape.Of(representation.DsdFormat);
        byte marker = phase.Marker;
        int leftAt = left.Start;
        int rightAt = right.Start;
        for (int index = 0; index < (int)frames; index++, leftAt += left.Stride, rightAt += right.Stride, marker ^= DsdPacker.MarkerFlip)
        {
            uint word = pcm ? 0u : shape.Word(DsdPacker.Silence, marker);
            ByteOrder.Store(ref Unsafe.Add(ref bytes, leftAt), word, (int)width);
            ByteOrder.Store(ref Unsafe.Add(ref bytes, rightAt), word, (int)width);
        }
        return null;
    }

    #endregion
}
