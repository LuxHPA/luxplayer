// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// Settings of <c>-o -</c>: the sample format of <c>-a</c> and the DSD mode of <c>-D</c>
/// </summary>
public sealed class StdoutSettings
{
    /// <summary>
    /// Sample format, 32-bit by default
    /// </summary>
    public PcmFormat Format { get; internal set; } = PcmFormat.S32Le;

    /// <summary>
    /// DSD mode, DoP by default
    /// </summary>
    public BitstreamMode DsdMode { get; internal set; } = BitstreamMode.Dop;
}
