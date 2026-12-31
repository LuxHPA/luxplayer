// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Protocol;
using System.Globalization;
using System.Runtime.InteropServices;

namespace LuxHPA.Player.Domain;

/// <summary>
/// Which audio format parameter was invalid
/// </summary>
internal enum FormatErrorKind
{
    /// <summary>
    /// A PCM sample rate or a DSD bit rate of zero
    /// </summary>
    ZeroRate,
    /// <summary>
    /// PCM valid bits outside 1 to 32
    /// </summary>
    UnsupportedValidBits,
}

/// <summary>
/// Invalid audio format parameter: a zero rate, or PCM valid bits outside 1 to 32, with the rejected bit count
/// </summary>
/// <param name="Kind">Which parameter was invalid</param>
/// <param name="RejectedBits">The rejected bit count; zero for a zero rate</param>
internal readonly record struct FormatError(FormatErrorKind Kind, byte RejectedBits)
{
    /// <summary>
    /// A rate of zero
    /// </summary>
    public static FormatError ZeroRate => new FormatError(FormatErrorKind.ZeroRate, 0);

    /// <summary>
    /// Valid bits outside 1 to 32
    /// </summary>
    /// <param name="value">The rejected bit count</param>
    /// <returns>The error</returns>
    public static FormatError UnsupportedValidBits(byte value) => new FormatError(FormatErrorKind.UnsupportedValidBits, value);
}

/// <summary>
/// Significant bits of the source PCM (1 to 32), independent of storage width
/// </summary>
internal readonly record struct ValidBits
{
    /// <summary>
    /// Wraps a bit count the caller checks
    /// </summary>
    /// <param name="value">Bit count</param>
    private ValidBits(byte value) => this.Value = value;

    /// <summary>
    /// Bit count, 1 to 32
    /// </summary>
    public byte Value { get; }

    /// <summary>
    /// Fails with <see cref="FormatErrorKind.UnsupportedValidBits"/> outside 1 to 32
    /// </summary>
    /// <param name="value">Bit count</param>
    /// <param name="bits">The valid bits, meaningful only on success</param>
    /// <returns>Null on success, otherwise the error</returns>
    public static FormatError? Create(byte value, out ValidBits bits)
    {
        bits = new ValidBits(value);
        return value >= 1 && value <= 32 ? null : FormatError.UnsupportedValidBits(value);
    }
}

/// <summary>
/// PCM frames per second, never zero
/// </summary>
internal readonly record struct SampleRate
{
    /// <summary>
    /// Wraps a rate the caller checks
    /// </summary>
    /// <param name="value">Frames per second</param>
    private SampleRate(uint value) => this.Value = value;

    /// <summary>
    /// Frames per second, never zero
    /// </summary>
    public uint Value { get; }

    /// <summary>
    /// Fails with <see cref="FormatErrorKind.ZeroRate"/> on zero
    /// </summary>
    /// <param name="framesPerSecond">Frames per second</param>
    /// <param name="rate">The rate, meaningful only on success</param>
    /// <returns>Null on success, otherwise the error</returns>
    public static FormatError? Create(uint framesPerSecond, out SampleRate rate)
    {
        rate = new SampleRate(framesPerSecond);
        return framesPerSecond == 0 ? FormatError.ZeroRate : null;
    }
}

/// <summary>
/// Engine PCM format: stereo interleaved <see cref="int"/> at <see cref="Rate"/>, annotated with the source depth;
/// the canonical samples stay 32-bit whatever the depth
/// </summary>
/// <param name="Rate">Sample rate</param>
/// <param name="ValidBits">Significant bits of the source</param>
internal readonly record struct CanonicalPcmFormat(SampleRate Rate, ValidBits ValidBits);

/// <summary>
/// One canonical PCM frame: the left, then the right 32-bit sample
/// </summary>
/// <param name="Left">Left sample</param>
/// <param name="Right">Right sample</param>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct CanonicalPcmFrame(int Left, int Right);

/// <summary>
/// Signed 16.16 fixed-point gain, where <see cref="ProtocolLimits.UnityGainQ16_16"/> is unity; zero mutes
/// </summary>
/// <param name="Raw">The 16.16 fixed-point value</param>
internal readonly record struct FixedGain(int Raw)
{
    /// <summary>
    /// Gain 1.0, 0 dB
    /// </summary>
    public static FixedGain Unity => new FixedGain(ProtocolLimits.UnityGainQ16_16);

    /// <summary>
    /// Zero gain, which mutes
    /// </summary>
    public static FixedGain Zero => new FixedGain(0);

    /// <summary>
    /// The gain in decibels with two decimals, <c>-inf</c> at zero, for the log
    /// </summary>
    /// <returns>The formatted gain</returns>
    public string DecibelsText() =>
        this.Raw == 0 ? "-inf" : (20.0 * Math.Log10((double)this.Raw / Unity.Raw)).ToString("F2", CultureInfo.InvariantCulture);
}

/// <summary>
/// Per-channel gain coefficients for a batch, 16.16 fixed point: 32-bit gains widened to 64 bits, so the product
/// with a sample fits
/// </summary>
/// <param name="Left">Left coefficient</param>
/// <param name="Right">Right coefficient</param>
internal readonly record struct PcmGainSnapshot(long Left, long Right)
{
    /// <summary>
    /// Unity on both channels
    /// </summary>
    public static PcmGainSnapshot Unity => new PcmGainSnapshot(FixedGain.Unity.Raw, FixedGain.Unity.Raw);
}

/// <summary>
/// A PCM segment as it is admitted: identity, playback epoch and canonical format
/// </summary>
/// <param name="Id">Segment identity, allocated by the producer</param>
/// <param name="PlaybackEpoch">Playback epoch the segment was produced for</param>
/// <param name="Format">Canonical format of the decoded samples</param>
internal readonly record struct SegmentDescriptor(SegmentId Id, PlaybackEpoch PlaybackEpoch, CanonicalPcmFormat Format);

/// <summary>
/// DSD bits per second per channel, never zero
/// </summary>
internal readonly record struct DsdBitRate
{
    /// <summary>
    /// Wraps a bit rate the caller checks
    /// </summary>
    /// <param name="value">Bits per second per channel</param>
    private DsdBitRate(uint value) => this.Value = value;

    /// <summary>
    /// Bits per second per channel, never zero
    /// </summary>
    public uint Value { get; }

    /// <summary>
    /// Fails with <see cref="FormatErrorKind.ZeroRate"/> on zero
    /// </summary>
    /// <param name="bitsPerSecondPerChannel">Bits per second per channel</param>
    /// <param name="rate">The bit rate, meaningful only on success</param>
    /// <returns>Null on success, otherwise the error</returns>
    public static FormatError? Create(uint bitsPerSecondPerChannel, out DsdBitRate rate)
    {
        rate = new DsdBitRate(bitsPerSecondPerChannel);
        return bitsPerSecondPerChannel == 0 ? FormatError.ZeroRate : null;
    }
}

/// <summary>
/// Engine DSD format: stereo, with the earliest bit in bit 7 of each byte. One byte per channel, left then right,
/// makes a byte pair.
/// </summary>
/// <param name="Rate">DSD bit rate per channel</param>
internal readonly record struct CanonicalDsdFormat(DsdBitRate Rate);

/// <summary>
/// A DSD segment as it is admitted: identity, playback epoch and canonical format
/// </summary>
/// <param name="Id">Segment identity, allocated by the producer</param>
/// <param name="PlaybackEpoch">Playback epoch the segment was produced for</param>
/// <param name="Format">Canonical format of the DSD bits</param>
internal readonly record struct DsdSegmentDescriptor(SegmentId Id, PlaybackEpoch PlaybackEpoch, CanonicalDsdFormat Format);

/// <summary>
/// Descriptor of a PCM or a DSD segment
/// </summary>
internal readonly record struct StreamSegmentDescriptor
{
    #region Fields

    /// <summary>
    /// The PCM descriptor, when the segment is PCM
    /// </summary>
    private readonly SegmentDescriptor _pcm;

    /// <summary>
    /// The DSD descriptor, when the segment is DSD
    /// </summary>
    private readonly DsdSegmentDescriptor _dsd;

    #endregion

    #region Constructor

    /// <summary>
    /// Holds one of the two descriptors
    /// </summary>
    /// <param name="pcm">The PCM descriptor, default for DSD</param>
    /// <param name="dsd">The DSD descriptor, default for PCM</param>
    /// <param name="isDsd">The segment carries DSD</param>
    private StreamSegmentDescriptor(SegmentDescriptor pcm, DsdSegmentDescriptor dsd, bool isDsd)
    {
        this._pcm = pcm;
        this._dsd = dsd;
        this.IsDsd = isDsd;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// A PCM segment
    /// </summary>
    /// <param name="descriptor">The PCM descriptor</param>
    /// <returns>The segment descriptor</returns>
    public static StreamSegmentDescriptor Pcm(SegmentDescriptor descriptor) => new StreamSegmentDescriptor(descriptor, default, false);

    /// <summary>
    /// A DSD segment
    /// </summary>
    /// <param name="descriptor">The DSD descriptor</param>
    /// <returns>The segment descriptor</returns>
    public static StreamSegmentDescriptor Dsd(DsdSegmentDescriptor descriptor) => new StreamSegmentDescriptor(default, descriptor, true);

    #endregion

    #region Properties

    /// <summary>
    /// The segment carries DSD
    /// </summary>
    public bool IsDsd { get; }

    /// <summary>
    /// Segment identity
    /// </summary>
    public SegmentId Id => this.IsDsd ? this._dsd.Id : this._pcm.Id;

    /// <summary>
    /// Playback epoch the segment was produced for
    /// </summary>
    public PlaybackEpoch PlaybackEpoch => this.IsDsd ? this._dsd.PlaybackEpoch : this._pcm.PlaybackEpoch;

    /// <summary>
    /// Canonical format of the segment's audio
    /// </summary>
    public CanonicalAudioFormat Format => this.IsDsd ? CanonicalAudioFormat.Dsd(this._dsd.Format) : CanonicalAudioFormat.Pcm(this._pcm.Format);

    /// <summary>
    /// The PCM descriptor, or null for a DSD segment
    /// </summary>
    public SegmentDescriptor? AsPcm => this.IsDsd ? null : this._pcm;

    /// <summary>
    /// The DSD descriptor, or null for a PCM segment
    /// </summary>
    public DsdSegmentDescriptor? AsDsd => this.IsDsd ? this._dsd : null;

    #endregion
}

/// <summary>
/// Canonical format of a segment's audio in the engine: PCM or DSD
/// </summary>
internal readonly record struct CanonicalAudioFormat
{
    #region Fields

    /// <summary>
    /// The PCM format, when the audio is PCM
    /// </summary>
    private readonly CanonicalPcmFormat _pcm;

    /// <summary>
    /// The DSD format, when the audio is DSD
    /// </summary>
    private readonly CanonicalDsdFormat _dsd;

    #endregion

    #region Constructor

    /// <summary>
    /// Holds one of the two formats
    /// </summary>
    /// <param name="pcm">The PCM format, default for DSD</param>
    /// <param name="dsd">The DSD format, default for PCM</param>
    /// <param name="isDsd">The format is DSD</param>
    private CanonicalAudioFormat(CanonicalPcmFormat pcm, CanonicalDsdFormat dsd, bool isDsd)
    {
        this._pcm = pcm;
        this._dsd = dsd;
        this.IsDsd = isDsd;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Stereo 32-bit PCM at a sample rate
    /// </summary>
    /// <param name="format">The PCM format</param>
    /// <returns>The audio format</returns>
    public static CanonicalAudioFormat Pcm(CanonicalPcmFormat format) => new CanonicalAudioFormat(format, default, false);

    /// <summary>
    /// Stereo DSD at a bit rate
    /// </summary>
    /// <param name="format">The DSD format</param>
    /// <returns>The audio format</returns>
    public static CanonicalAudioFormat Dsd(CanonicalDsdFormat format) => new CanonicalAudioFormat(default, format, true);

    #endregion

    #region Properties

    /// <summary>
    /// The format is DSD
    /// </summary>
    public bool IsDsd { get; }

    /// <summary>
    /// The PCM format, or null for DSD
    /// </summary>
    public CanonicalPcmFormat? AsPcm => this.IsDsd ? null : this._pcm;

    /// <summary>
    /// The DSD format, or null for PCM
    /// </summary>
    public CanonicalDsdFormat? AsDsd => this.IsDsd ? this._dsd : null;

    #endregion
}

/// <summary>
/// Bitstream modes and storage formats: the quantum of each mode, and the mode and width of each DSD and PCM storage
/// </summary>
public static class StorageFormats
{
    extension(BitstreamMode mode)
    {
        /// <summary>
        /// DSD bits per channel carried by one output frame
        /// </summary>
        public ulong Quantum
        {
            get
            {
                switch (mode)
                {
                    case BitstreamMode.Native8:
                        return 8;
                    case BitstreamMode.Native16:
                    case BitstreamMode.Dop:
                        return 16;
                    default:
                        return 32;
                }
            }
        }
    }

    extension(PcmFormat format)
    {
        /// <summary>
        /// Bytes of one sample of one channel, padding included
        /// </summary>
        internal PackedBytes SampleBytes
        {
            get
            {
                switch (format)
                {
                    case PcmFormat.S16Le:
                    case PcmFormat.S16Be:
                        return new PackedBytes(2);
                    case PcmFormat.S24PackedLe:
                    case PcmFormat.S24PackedBe:
                        return new PackedBytes(3);
                    default:
                        return new PackedBytes(4);
                }
            }
        }
    }

    extension(DsdFormat format)
    {
        /// <summary>
        /// Storage for raw little-endian output in 16, packed 24 or 32 bits, the stdout formats
        /// </summary>
        /// <param name="mode">Bitstream mode to carry</param>
        /// <param name="sampleBytes">Width per channel</param>
        /// <returns>The storage, or null when the payload does not fit or the container is 8 bits wide</returns>
        internal static DsdFormat? ForRawLe(
            BitstreamMode mode, PackedBytes sampleBytes) => (mode, sampleBytes.Value) switch
        {
            (BitstreamMode.Native8, 2) => DsdFormat.U8In16Le,
            (BitstreamMode.Native8, 3) => DsdFormat.U8In24Le,
            (BitstreamMode.Native8, 4) => DsdFormat.U8In32Le,
            (BitstreamMode.Native16, 2) => DsdFormat.U16Le,
            (BitstreamMode.Native16, 3) => DsdFormat.U16In24Le,
            (BitstreamMode.Native16, 4) => DsdFormat.U16In32Le,
            (BitstreamMode.Native32, 4) => DsdFormat.U32Le,
            (BitstreamMode.Dop, 3) => DsdFormat.DopPacked24Le,
            (BitstreamMode.Dop, 4) => DsdFormat.DopS32LeftLe,
            _ => null,
        };

        /// <summary>
        /// Bitstream mode this storage carries
        /// </summary>
        public BitstreamMode Mode
        {
            get
            {
                switch (format)
                {
                    case DsdFormat.U8:
                    case DsdFormat.U8Lsb:
                    case DsdFormat.U8In16Le:
                    case DsdFormat.U8In24Le:
                    case DsdFormat.U8In32Le:
                        return BitstreamMode.Native8;
                    case DsdFormat.U16Le:
                    case DsdFormat.U16Be:
                    case DsdFormat.U16In24Le:
                    case DsdFormat.U16In32Le:
                        return BitstreamMode.Native16;
                    case DsdFormat.U32Le:
                    case DsdFormat.U32Be:
                    case DsdFormat.U32BeLsb:
                        return BitstreamMode.Native32;
                    default:
                        return BitstreamMode.Dop;
                }
            }
        }

        /// <summary>
        /// Bytes per channel of one output frame, padding included
        /// </summary>
        internal ulong SampleBytes
        {
            get
            {
                switch (format)
                {
                    case DsdFormat.U8:
                    case DsdFormat.U8Lsb:
                        return 1;
                    case DsdFormat.U16Le:
                    case DsdFormat.U16Be:
                    case DsdFormat.U8In16Le:
                        return 2;
                    case DsdFormat.DopPacked24Le:
                    case DsdFormat.DopPacked24Be:
                    case DsdFormat.U8In24Le:
                    case DsdFormat.U16In24Le:
                        return 3;
                    default:
                        return 4;
                }
            }
        }
    }

    extension(DsdWord word)
    {
        /// <summary>
        /// The storage of this native DSD word; null for a word the player does not write
        /// </summary>
        public DsdFormat? Storage => word switch
        {
            DsdWord.U8 => DsdFormat.U8,
            DsdWord.U16Le => DsdFormat.U16Le,
            DsdWord.U16Be => DsdFormat.U16Be,
            DsdWord.U32Le => DsdFormat.U32Le,
            DsdWord.U32Be => DsdFormat.U32Be,
            _ => null,
        };
    }
}
