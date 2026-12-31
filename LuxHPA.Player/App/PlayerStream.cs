// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;

namespace LuxHPA.Player.App;

/// <summary>
/// How the open output carries the stream
/// </summary>
public enum StreamEncoding
{
    /// <summary>
    /// PCM samples
    /// </summary>
    Pcm,

    /// <summary>
    /// DSD carried as DoP in PCM frames
    /// </summary>
    Dop,

    /// <summary>
    /// Native DSD
    /// </summary>
    NativeDsd,
}

/// <summary>
/// What the open output of an <see cref="EmbeddedPlayer"/> plays, and the underruns the output library counted
/// on it
/// </summary>
/// <param name="Rate">Frames per second the output opened at: the PCM sample rate, the DoP carrier rate or the
/// native DSD frame rate</param>
/// <param name="Encoding">How the output carries the stream</param>
/// <param name="Pcm">The PCM storage, for <see cref="StreamEncoding.Pcm"/></param>
/// <param name="Dsd">The DSD storage, for <see cref="StreamEncoding.Dop"/> and
/// <see cref="StreamEncoding.NativeDsd"/></param>
/// <param name="DsdBitRate">DSD bits per second per channel, for DSD</param>
/// <param name="Underruns">Times the ring ran empty while the output was playing, and on Android the device ran dry,
/// since the output opened</param>
public sealed record PlayerStream(
    uint Rate, StreamEncoding Encoding, PcmFormat? Pcm, DsdFormat? Dsd, uint? DsdBitRate, ulong Underruns);
