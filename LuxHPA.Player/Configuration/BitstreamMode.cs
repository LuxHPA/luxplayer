// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace LuxHPA.Player.Configuration;

/// <summary>
/// How DSD leaves the player on the outputs that take a DSD mode: standard output and ASIO
/// </summary>
public enum BitstreamMode
{
    /// <summary>
    /// DSD over PCM
    /// </summary>
    Dop,

    /// <summary>
    /// Native DSD, eight bits per sample
    /// </summary>
    Native8,

    /// <summary>
    /// Native DSD, sixteen bits per sample
    /// </summary>
    Native16,

    /// <summary>
    /// Native DSD, thirty-two bits per sample
    /// </summary>
    Native32,
}
