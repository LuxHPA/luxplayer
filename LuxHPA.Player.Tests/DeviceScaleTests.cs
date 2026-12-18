// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Middleware;
using LuxHPA.Protocol;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The device scale: a neutral volume as the level and the 16.16 gain it stands for, linear in dB between the ends
/// of the range, and back
/// </summary>
public sealed class DeviceScaleTests
{
    #region Public methods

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
            Assert.Equal(volume, Client.NeutralVolume(centiDb / 100.0, -96.0, 0.0));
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
            int gain = Client.NeutralGain(volume, ProtocolLimits.SoftwareVolumeMinDb, 0.0);
            Assert.Equal(volume, Client.NeutralVolume(Decibels(gain), ProtocolLimits.SoftwareVolumeMinDb, 0.0));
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
            int back = Client.NeutralVolume(Decibels(Client.NeutralGain(volume, -96.0, 0.0)), -96.0, 0.0);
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
        Assert.Equal(ProtocolLimits.UnityGainQ16_16, Client.NeutralGain(ProtocolLimits.MaxVolume, -96.0, 0.0));
        Assert.Equal(65, Client.NeutralGain(0, ProtocolLimits.SoftwareVolumeMinDb, 0.0));
        Assert.Equal(0, Client.NeutralVolume(double.NegativeInfinity, -96.0, 0.0));
        Assert.Equal(ProtocolLimits.MaxVolume, Client.NeutralVolume(0.0, -96.0, 0.0));
    }

    /// <summary>
    /// On a scale of a single level any level but minus infinity is the top
    /// </summary>
    [Fact]
    public void OnAScaleOfASingleLevelAnyLevelButMinusInfinityIsTheTop()
    {
        Assert.Equal(ProtocolLimits.MaxVolume, Client.NeutralVolume(-30.0, -20.0, -20.0));
        Assert.Equal(0, Client.NeutralVolume(double.NegativeInfinity, -20.0, -20.0));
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
