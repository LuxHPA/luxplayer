// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace LuxHPA.Player.Configuration;

/// <summary>
/// ASIO output settings on Windows, from <c>-o</c>, <c>-a</c>, <c>-D</c> and <c>-V</c>
/// </summary>
public sealed class AsioSettings
{
    /// <summary>
    /// The driver CLSID, braces included, once <c>-o</c> is resolved
    /// </summary>
    public string Clsid { get; internal set; } = "";

    /// <summary>
    /// The WASAPI render endpoint of the same DAC whose volume <c>-V</c> controls; null without hardware
    /// volume
    /// </summary>
    public string? VolumeEndpoint { get; internal set; }

    /// <summary>
    /// DSD mode, DoP by default; <c>:native</c> gives native DSD packed in 32-bit words
    /// </summary>
    public BitstreamMode DsdMode { get; internal set; } = BitstreamMode.Dop;

    /// <summary>
    /// Latency in ms; 0 takes the largest buffer of the driver
    /// </summary>
    public ulong LatencyMs { get; internal set; }
}
