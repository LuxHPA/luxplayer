// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Configuration;
using LuxHPA.Protocol;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The device scale: a neutral volume as the level and the 16.16 gain it stands for, linear in dB between the ends
/// of the range, and back
/// </summary>
public sealed class DeviceScaleTests
{
    #region Static fields

    /// <summary>
    /// The range of a DAC that goes down to the lowest level a gain tells apart from mute
    /// </summary>
    private static readonly DeviceScale s_dac = new DeviceScale(-96.0, 0.0);

    #endregion

    #region Public methods

    /// <summary>
    /// Every neutral volume goes to its level and back
    /// </summary>
    /// <param name="bottom">The level of neutral volume 0 in dB</param>
    /// <param name="top">The level of the top neutral volume in dB</param>
    [Theory]
    [InlineData(-96.0, 0.0)]
    [InlineData(ProtocolLimits.SoftwareVolumeMinDb, 0.0)]
    [InlineData(-80.5, -2.0)]
    public void EveryNeutralVolumeGoesToItsLevelAndBack(double bottom, double top)
    {
        DeviceScale scale = new DeviceScale(bottom, top);

        for (int volume = 0; volume <= ProtocolLimits.MaxVolume; volume++)
            Assert.Equal(volume, scale.VolumeOf(scale.Db(volume)));
    }

    /// <summary>
    /// Every neutral volume reads back as itself from the level a decibel control reads back
    /// </summary>
    [Fact]
    public void EveryNeutralVolumeReadsBackAsItselfFromTheLevelOfADecibelControl()
    {
        // A DAC of -97..0 dB reaches the player as -96..0 dB; its control reads back the level of
        // each neutral volume, -96 + k * 0.96 dB, in hundredths of a dB
        for (int volume = 0; volume <= ProtocolLimits.MaxVolume; volume++)
        {
            int centiDb = (int)Math.Round((-96.0 + volume * 0.96) * 100.0);
            Assert.Equal(volume, s_dac.VolumeOf(centiDb / 100.0));
        }
    }

    /// <summary>
    /// Every neutral volume of the software scale reads back as itself from its gain
    /// </summary>
    [Fact]
    public void EveryNeutralVolumeOfTheSoftwareScaleReadsBackAsItselfFromItsGain()
    {
        for (int volume = 0; volume <= ProtocolLimits.MaxVolume; volume++)
        {
            int gain = DeviceScale.Software.Gain(volume);
            Assert.Equal(volume, DeviceScale.Software.VolumeOf(Decibels(gain)));
        }
    }

    /// <summary>
    /// Through its gain on a range down to the gain floor a neutral volume reads back at or below itself, and as
    /// itself from 23 up
    /// </summary>
    [Fact]
    public void FromTheGainsOnARangeDownToTheGainFloorTheNeutralVolumeNeverReadsBackLouder()
    {
        // The quantisation of a 16.16 gain: below about -75 dB the gains of one level and the next
        // differ by less than one unit, so the bottom neutral volumes read back at or below
        // themselves through their gain
        for (int volume = 0; volume <= ProtocolLimits.MaxVolume; volume++)
        {
            int back = s_dac.VolumeOf(Decibels(s_dac.Gain(volume)));
            Assert.InRange(back, 0, volume);
            if (volume >= 23)
                Assert.Equal(volume, back);
        }
    }

    /// <summary>
    /// The ends of the scale are the ends of its range, with unity at the top
    /// </summary>
    [Fact]
    public void TheEndsOfTheScaleAreItsRangeAndUnityAtTheTop()
    {
        Assert.Equal(ProtocolLimits.UnityGainQ16_16, s_dac.Gain(ProtocolLimits.MaxVolume));
        Assert.Equal(1, s_dac.Gain(0));
        Assert.Equal(65, DeviceScale.Software.Gain(0));
        Assert.Equal(0, s_dac.VolumeOf(double.NegativeInfinity));
        Assert.Equal(ProtocolLimits.MaxVolume, s_dac.VolumeOf(0.0));
    }

    /// <summary>
    /// On a scale of a single level any level but minus infinity is the top
    /// </summary>
    [Fact]
    public void OnAScaleOfASingleLevelAnyLevelButMinusInfinityIsTheTop()
    {
        DeviceScale scale = new DeviceScale(-20.0, -20.0);

        Assert.Equal(ProtocolLimits.MaxVolume, scale.VolumeOf(-30.0));
        Assert.Equal(0, scale.VolumeOf(double.NegativeInfinity));
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The level in dB of a 16.16 gain
    /// </summary>
    /// <param name="gain">The gain</param>
    /// <returns>The level in dB</returns>
    private static double Decibels(int gain) => 20.0 * Math.Log10((double)gain / ProtocolLimits.UnityGainQ16_16);

    #endregion
}
