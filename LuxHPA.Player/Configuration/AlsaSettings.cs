// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// ALSA output settings on Linux, from <c>-o</c>, <c>-a</c>, <c>-D</c>, <c>-V</c> and <c>-p</c>
/// </summary>
public sealed class AlsaSettings
{
    /// <summary>
    /// The PCM name, <c>default</c> until <c>-o</c> is resolved
    /// </summary>
    public string Device { get; internal set; } = "default";

    /// <summary>
    /// Transfer method, from the mmap field of <c>-a</c>
    /// </summary>
    public AlsaIo Io { get; internal set; }

    /// <summary>
    /// Buffer time in ms, from a buffer field of <c>-a</c> below 500; 40 by default
    /// </summary>
    public uint BufferMs { get; internal set; } = 40;

    /// <summary>
    /// Buffer size in frames, from a buffer field of <c>-a</c> of 500 or more; 0 when the buffer is a time
    /// </summary>
    public ulong BufferFrames { get; internal set; }

    /// <summary>
    /// Periods per buffer, from a period field of <c>-a</c> below 50; 4 by default
    /// </summary>
    public uint PeriodCount { get; internal set; } = 4;

    /// <summary>
    /// Period size in frames, from a period field of <c>-a</c> of 50 or more; 0 when the period is a count
    /// </summary>
    public ulong PeriodFrames { get; internal set; }

    /// <summary>
    /// Sample format of <c>-a</c>; null tries S32_LE, S24_LE, S24_3LE and S16_LE in this order
    /// </summary>
    public PcmFormat? Pcm { get; internal set; }

    /// <summary>
    /// DSD storage, from the <c>-D</c> format; DoP in 32-bit words by default. With <c>:native</c>, the storage of
    /// the native word the last read of the device declares, null when it declares none.
    /// </summary>
    public DsdFormat? Bitstream { get; internal set; } = DsdFormat.DopS32LeftLe;

    /// <summary>
    /// <c>-D :native</c>: each read of the device sets <see cref="Bitstream"/>
    /// </summary>
    public bool NativeDsd { get; internal set; }

    /// <summary>
    /// Hardware volume control of <c>-V</c>; null without it
    /// </summary>
    public AlsaMixer? Mixer { get; internal set; }

    /// <summary>
    /// Open workarounds, from the flags field of <c>-a</c>
    /// </summary>
    public AlsaFlags Flags { get; internal set; }

    /// <summary>
    /// Real-time priority of the output thread (<c>-p</c>), 45 by default
    /// </summary>
    public uint Priority { get; internal set; } = 45;
}

/// <summary>
/// The ALSA control of <c>-V &lt;control&gt;[,&lt;index&gt;]</c>
/// </summary>
/// <param name="Name">The control name</param>
/// <param name="Index">The control index, 0 when not given</param>
public sealed record AlsaMixer(string Name, uint Index);
