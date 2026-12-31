// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using System.Runtime.InteropServices;

namespace LuxHPA.Player.Engine;

/// <summary>
/// Packs stereo audio into the frames of an output ring with the packers of the player, for an application that fills
/// a ring of its own. The DoP markers alternate across the calls, and a call allocates nothing
/// </summary>
/// <param name="kind">PCM or DSD</param>
/// <param name="format">The <see cref="PcmFormat"/> or the <see cref="DsdFormat"/> of the ring</param>
public sealed class FramePacker(SampleKind kind, uint format)
{
    #region Class fields

    /// <summary>
    /// The DoP marker of the next frame
    /// </summary>
    private DopPhase _phase = DopPhase.Marker05;

    #endregion

    #region Public methods

    /// <summary>
    /// Packs the whole frames of <paramref name="content"/>, which <paramref name="output"/> holds
    /// </summary>
    /// <param name="content">PCM as 32-bit samples in the byte order of the host, shallower samples in their top bits;
    /// DSD as one byte a channel, the earliest bit most significant. The channels are interleaved</param>
    /// <param name="output">The frames of the ring</param>
    /// <returns>The bytes written</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="output"/> is too short for the frames</exception>
    public int Pack(ReadOnlySpan<byte> content, Span<byte> output)
    {
        int frames = content.Length / this.ContentBytes;
        Span<byte> written = output.Slice(0, frames * this.FrameBytes);
        Addressing left = new Addressing(0, this.FrameBytes);
        Addressing right = new Addressing(this.FrameBytes / 2, this.FrameBytes);

        content = content.Slice(0, frames * this.ContentBytes);
        if (kind == SampleKind.Pcm)
        {
            PcmPacker.Write(
                MemoryMarshal.Cast<byte, CanonicalPcmFrame>(content), (PcmFormat)format, written, left, right);
        }
        else
        {
            DsdPacker.Write(content, (DsdFormat)format, written, left, right, this._phase.Marker);
            this._phase = this._phase.Advanced((ulong)frames);
        }
        return written.Length;
    }

    #endregion

    #region Properties

    /// <summary>
    /// Bytes of content in one frame of the ring
    /// </summary>
    public int ContentBytes { get; } =
        2 * (kind == SampleKind.Pcm ? sizeof(int) : (int)((DsdFormat)format).Mode.Quantum / 8);

    /// <summary>
    /// Bytes of one frame of the ring
    /// </summary>
    public int FrameBytes { get; } =
        2 * (int)(kind == SampleKind.Pcm ? ((PcmFormat)format).SampleBytes.Value : ((DsdFormat)format).SampleBytes);

    #endregion
}
