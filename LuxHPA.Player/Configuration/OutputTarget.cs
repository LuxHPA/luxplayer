// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace LuxHPA.Player.Configuration;

/// <summary>
/// The backend selected by <c>-o</c>. The default is the native backend of the platform: ALSA on Linux, OSS
/// on FreeBSD, WASAPI on Windows, Core Audio otherwise.
/// </summary>
public enum OutputTarget
{
    /// <summary>
    /// Core Audio on macOS
    /// </summary>
    CoreAudio,

    /// <summary>
    /// ALSA on Linux
    /// </summary>
    Alsa,

    /// <summary>
    /// WASAPI on Windows, also selected by the <c>wasapi:</c> prefix of <c>-o</c>
    /// </summary>
    Wasapi,

    /// <summary>
    /// ASIO on Windows with a library built with ASIO, selected by the <c>asio:</c> prefix of <c>-o</c>
    /// </summary>
    Asio,

    /// <summary>
    /// OSS on FreeBSD
    /// </summary>
    Oss,

    /// <summary>
    /// Raw samples written to standard output, selected by <c>-o -</c>
    /// </summary>
    Stdout,

    /// <summary>
    /// An output of the Android drivers, in <see cref="AppConfig.Android"/>; only an embedding application
    /// selects it
    /// </summary>
    Android,
}
