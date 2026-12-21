// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Protocol;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// OSS output settings on FreeBSD
/// </summary>
public sealed class OssSettings
{
    /// <summary>
    /// The device, <c>/dev/dsp</c> for the default device
    /// </summary>
    public string Device { get; internal set; } = "/dev/dsp";

    /// <summary>
    /// Buffer in ms, as four fragments; <see cref="OutputDefaults.OssBufferMs"/> by default
    /// </summary>
    public uint BufferMs { get; internal set; } = OutputDefaults.OssBufferMs;

    /// <summary>
    /// Sample format; null tries S32_LE, S24_3LE and S16_LE in this order
    /// </summary>
    public PcmFormat? Pcm { get; internal set; }
}
