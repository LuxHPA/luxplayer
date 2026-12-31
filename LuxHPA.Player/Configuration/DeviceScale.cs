// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Protocol;

namespace LuxHPA.Player.Configuration;

/// <summary>
/// The device scale a neutral volume stands on, linear in dB from <paramref name="Bottom"/> at 0 to
/// <paramref name="Top"/> at <see cref="ProtocolLimits.MaxVolume"/>: the range of a hardware control, or
/// <see cref="Software"/> for the player on the samples
/// </summary>
/// <param name="Bottom">The level of neutral volume 0, in dB</param>
/// <param name="Top">The level of the top neutral volume, in dB</param>
public readonly record struct DeviceScale(double Bottom, double Top)
{
    #region Public methods

    /// <summary>
    /// The level of a neutral volume
    /// </summary>
    /// <param name="volume">The neutral volume, 0 to <see cref="ProtocolLimits.MaxVolume"/></param>
    /// <returns>The level in dB</returns>
    public double Db(int volume)
    {
        return this.Bottom + volume * (this.Top - this.Bottom) / ProtocolLimits.MaxVolume;
    }

    /// <summary>
    /// The 16.16 gain of a neutral volume, rounded down, so that it sets at most the level of the volume
    /// </summary>
    /// <param name="volume">The neutral volume, 0 to <see cref="ProtocolLimits.MaxVolume"/></param>
    /// <returns>The gain, 16.16 fixed point</returns>
    public int Gain(int volume)
    {
        return (int)Math.Floor(Math.Pow(10.0, this.Db(volume) / 20.0) * ProtocolLimits.UnityGainQ16_16);
    }

    /// <summary>
    /// The neutral volume of a level: where it lies between <see cref="Bottom"/> and <see cref="Top"/>, rounded and
    /// within 0 to <see cref="ProtocolLimits.MaxVolume"/>. Minus infinity is 0; on a scale of a single level any other
    /// level is the top
    /// </summary>
    /// <param name="db">The level in dB</param>
    /// <returns>The neutral volume</returns>
    public int VolumeOf(double db)
    {
        double volume;

        if (double.IsNegativeInfinity(db))
            return 0;
        if (this.Top <= this.Bottom)
            return ProtocolLimits.MaxVolume;
        volume = Math.Round(
            (db - this.Bottom) / (this.Top - this.Bottom) * ProtocolLimits.MaxVolume, MidpointRounding.AwayFromZero);
        return (int)Math.Clamp(volume, 0, ProtocolLimits.MaxVolume);
    }

    #endregion

    #region Internal methods

    /// <summary>
    /// The scale of the range of a hardware control
    /// </summary>
    /// <param name="level">The level the control holds, with its range in hundredths of a dB</param>
    /// <returns>The scale</returns>
    internal static DeviceScale Of(FollowedVolume level)
    {
        return new DeviceScale(level.MinimumCentiDb / 100.0, level.MaximumCentiDb / 100.0);
    }

    #endregion

    #region Properties

    /// <summary>
    /// The scale of the player on the samples, from <see cref="ProtocolLimits.SoftwareVolumeMinDb"/> to 0 dB
    /// </summary>
    public static DeviceScale Software => new DeviceScale(ProtocolLimits.SoftwareVolumeMinDb, 0.0);

    #endregion
}
