// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// Settings of an output of the Android drivers of the output library, which an embedding application sets;
/// the command line never selects it
/// </summary>
public sealed class AndroidSettings
{
    /// <summary>
    /// The PCM samples asked for, in order of preference: the device takes the first it plays at the rate
    /// </summary>
    internal static readonly PcmFormat[] PcmOrder =
        [PcmFormat.S32Le, PcmFormat.S24PackedLe, PcmFormat.S24In32Le, PcmFormat.F32Le, PcmFormat.S16Le];

    /// <summary>
    /// The driver: one of the Android backends, from <see cref="Backend.AndroidUsb"/> to
    /// <see cref="Backend.AndroidOpenSl"/>
    /// </summary>
    public Backend? Driver { get; set; }

    /// <summary>
    /// The output the driver plays on, by the ID the Android drivers list it with
    /// </summary>
    public string? OutputId { get; set; }

    /// <summary>
    /// How the LuxDSP server names the output, such as the application and the driver: 1 to
    /// <see cref="LuxHPA.Protocol.ProtocolLimits.MaxInfoText"/> bytes without control characters
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The highest PCM rate the player offers; the device query drops the higher ones. Null offers every rate
    /// of the output.
    /// </summary>
    public uint? MaxRate { get; set; }

    /// <summary>
    /// The DSD representation, asked for when <see cref="AppConfig.Dop"/> is set; DoP in 32-bit words by
    /// default
    /// </summary>
    public DsdFormat Bitstream { get; set; } = DsdFormat.DopS32LeftLe;
}
