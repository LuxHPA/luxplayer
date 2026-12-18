// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Middleware;
using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The wait of an epoch for its next credit: the units per second of each format and the bytes still due converted at
/// the units per byte received
/// </summary>
public sealed class EpochWaitTests
{
    #region Public methods

    /// <summary>
    /// PCM and Opus play their frames per second, DSD its bits per channel per second
    /// </summary>
    [Fact]
    public void UnitsPerSecondFollowTheFormat()
    {
        Assert.Equal(44_100UL, Epoch.UnitsPerSecond(new AudioFormat.Pcm
        {
            SampleType = PcmSampleType.SignedInteger, ValidBits = 24, SlotBits = 32, Endianness = Endianness.Little,
            SampleRateHz = 44_100, Channels = 2,
        }));
        Assert.Equal(5_644_800UL, Epoch.UnitsPerSecond(new AudioFormat.Dsd
        {
            Packing = DsdPacking.Raw, Layout = DsdLayout.Interleaved, BitRateHz = 5_644_800, Channels = 2,
            BitOrder = DsdBitOrder.MsbFirst,
        }));
        Assert.Equal(48_000UL, Epoch.UnitsPerSecond(new AudioFormat.Opus { SampleRateHz = 48_000, Channels = 2 }));
    }

    /// <summary>
    /// The bytes still due for the credit play at the units per byte received: eight bytes a frame for stereo 32-bit
    /// PCM, four bits per channel a byte for stereo DSD, the units a packet declares for its compressed bytes for Opus
    /// </summary>
    [Fact]
    public void CreditWaitConvertsTheBytesDueAtTheUnitsPerByteReceived()
    {
        // PCM at 48 kHz: one second of audio is 384 000 bytes, half of it already played
        Assert.Equal(TimeSpan.FromSeconds(1), Epoch.CreditWait(384_000, 0, 1024, 8192, 48_000));
        Assert.Equal(TimeSpan.FromSeconds(0.5), Epoch.CreditWait(384_000, 192_000, 1024, 8192, 48_000));
        Assert.Equal(TimeSpan.Zero, Epoch.CreditWait(384_000, 400_000, 1024, 8192, 48_000));
        // DSD64: 705 600 bytes carry one second of 2 822 400 bits per channel
        Assert.Equal(TimeSpan.FromSeconds(1), Epoch.CreditWait(705_600, 0, 4096, 1024, 2_822_400));
        // Opus: packets of 160 bytes declare 960 units, so 16 000 bytes are two seconds at 48 kHz
        Assert.Equal(TimeSpan.FromSeconds(2), Epoch.CreditWait(16_000, 0, 960, 160, 48_000));
    }

    #endregion
}
