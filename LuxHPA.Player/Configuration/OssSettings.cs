// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// OSS output settings on FreeBSD, from <c>-o</c> and <c>-a</c>
/// </summary>
public sealed class OssSettings
{
    /// <summary>
    /// The device, <c>/dev/dsp</c> until <c>-o</c> is resolved
    /// </summary>
    public string Device { get; internal set; } = "/dev/dsp";

    /// <summary>
    /// Buffer in ms, as four fragments; 40 by default
    /// </summary>
    public uint BufferMs { get; internal set; } = 40;

    /// <summary>
    /// Sample format of <c>-a</c>; null tries S32_LE, S24_3LE and S16_LE in this order
    /// </summary>
    public PcmFormat? Pcm { get; internal set; }
}
