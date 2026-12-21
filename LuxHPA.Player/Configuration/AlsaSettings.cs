// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Protocol;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// ALSA output settings on Linux
/// </summary>
public sealed class AlsaSettings
{
    /// <summary>
    /// The PCM name, <c>default</c> for the default device
    /// </summary>
    public string Device { get; internal set; } = "default";

    /// <summary>
    /// Transfer method
    /// </summary>
    public AlsaIo Io { get; internal set; }

    /// <summary>
    /// Buffer time in ms; <see cref="OutputDefaults.AlsaBufferMs"/> by default
    /// </summary>
    public uint BufferMs { get; internal set; } = OutputDefaults.AlsaBufferMs;

    /// <summary>
    /// Buffer size in frames; 0 when the buffer is a time
    /// </summary>
    public ulong BufferFrames { get; internal set; }

    /// <summary>
    /// Periods per buffer; <see cref="OutputDefaults.AlsaPeriods"/> by default
    /// </summary>
    public uint PeriodCount { get; internal set; } = OutputDefaults.AlsaPeriods;

    /// <summary>
    /// Period size in frames; 0 when the period is a count
    /// </summary>
    public ulong PeriodFrames { get; internal set; }

    /// <summary>
    /// Sample format; null tries S32_LE, S24_LE, S24_3LE and S16_LE in this order
    /// </summary>
    public PcmFormat? Pcm { get; internal set; }

    /// <summary>
    /// DSD storage; DoP in 32-bit words by default. With <see cref="NativeDsd"/>, the storage of
    /// the native word the last read of the device declares, null when it declares none.
    /// </summary>
    public DsdFormat? Bitstream { get; internal set; } = DsdFormat.DopS32LeftLe;

    /// <summary>
    /// Native DSD in the word the device declares: each read of the device sets <see cref="Bitstream"/>
    /// </summary>
    public bool NativeDsd { get; internal set; }

    /// <summary>
    /// Hardware volume control; null without it
    /// </summary>
    public AlsaMixer? Mixer { get; internal set; }

    /// <summary>
    /// Open workarounds
    /// </summary>
    public AlsaFlags Flags { get; internal set; }

    /// <summary>
    /// Real-time priority of the output thread, <see cref="OutputDefaults.RealtimePriority"/> by default
    /// </summary>
    public uint Priority { get; internal set; } = OutputDefaults.RealtimePriority;
}

/// <summary>
/// An ALSA control of the card
/// </summary>
/// <param name="Name">The control name</param>
/// <param name="Index">The control index</param>
public sealed record AlsaMixer(string Name, uint Index);
