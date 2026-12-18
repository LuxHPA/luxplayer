// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// WASAPI output settings on Windows, from <c>-o</c>, <c>-a</c> and <c>-D</c>
/// </summary>
public sealed class WasapiSettings
{
    /// <summary>
    /// The endpoint ID once <c>-o</c> is resolved; null for the default endpoint
    /// </summary>
    public string? Endpoint { get; internal set; }

    /// <summary>
    /// Sample format of <c>-a</c>; null tries S32, S24 packed and S16 in this order
    /// </summary>
    public PcmFormat? Pcm { get; internal set; }

    /// <summary>
    /// DoP container, in exclusive mode only; 32-bit by default
    /// </summary>
    public DsdFormat Dop { get; internal set; } = DsdFormat.DopS32LeftLe;

    /// <summary>
    /// Latency in ms on top of one device period; 0 asks one more device period
    /// </summary>
    public ulong LatencyMs { get; internal set; }
}
