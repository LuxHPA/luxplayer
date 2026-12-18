// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Configuration;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The tests that wake the control loop through the volume of an embedding application run apart from the others,
/// which wait on the same wakeup
/// </summary>
[CollectionDefinition(nameof(EmbedderVolumeCollection), DisableParallelization = true)]
public sealed class EmbedderVolumeCollection;

/// <summary>
/// The volume of an embedding application: the neutral volumes it reports, and the volumes of the server that
/// reach it
/// </summary>
[Collection(nameof(EmbedderVolumeCollection))]
public sealed class EmbedderVolumeTests
{
    #region Public methods

    /// <summary>
    /// A neutral volume reported goes to the server once, as steps of the neutral scale, and again after a new
    /// connection
    /// </summary>
    [Fact]
    public void ANeutralVolumeReportedGoesOnceAsStepsOfTheNeutralScale()
    {
        EmbedderVolume volume = new EmbedderVolume((_, _, _, _) => { });
        volume.Report(37);

        VolumeReport report = volume.TakeReport()!.Value;
        Assert.Equal(37, report.NeutralVolume);
        Assert.Equal(new DeviceVolume.Steps { Left = 37, Right = 37, Minimum = 0, Maximum = 100, Muted = false }, report.Device);
        Assert.Null(volume.TakeReport());
        Assert.Throws<ArgumentOutOfRangeException>(() => volume.Report(101));

        volume.Connected();
        Assert.Equal(37, volume.TakeReport()!.Value.NeutralVolume);
    }

    /// <summary>
    /// The volume the LuxDSP server marks as the level reported stays off the application, and any other reaches it
    /// </summary>
    [Fact]
    public void TheVolumeOfTheReportedLevelStaysOffTheApplicationAndAnyOtherReachesIt()
    {
        List<MusicServerVolume> received = new List<MusicServerVolume>();
        EmbedderVolume volume = new EmbedderVolume((left, right, neutral, isFixed) => received.Add(new MusicServerVolume(left, right, neutral, isFixed)));
        volume.Report(37);
        volume.TakeReport();

        volume.MusicServer(Volume(3_000, 37, reported: true));
        Assert.Empty(received);

        volume.MusicServer(Volume(5_000, 45, reported: false));
        Assert.Equal([new MusicServerVolume(5_000, 5_000, 45, false)], received);
        // The application took the level of the server: no level reported goes again
        volume.Connected();
        Assert.Null(volume.TakeReport());
    }

    /// <summary>
    /// A fixed output level brings the application back to unity, marked fixed, and keeps the levels it reports
    /// from the server
    /// </summary>
    [Fact]
    public void AFixedLevelBringsTheApplicationBackToUnityMarkedFixedAndKeepsItsReportsFromTheServer()
    {
        List<MusicServerVolume> received = new List<MusicServerVolume>();
        EmbedderVolume volume = new EmbedderVolume((left, right, neutral, isFixed) => received.Add(new MusicServerVolume(left, right, neutral, isFixed)));

        volume.MusicServer(Volume(ProtocolLimits.UnityGainQ16_16, ProtocolLimits.MaxVolume, reported: false, isFixed: true));
        volume.Report(20);
        Assert.Null(volume.TakeReport());
        volume.Restore();

        Assert.Equal(
            [
                new MusicServerVolume(ProtocolLimits.UnityGainQ16_16, ProtocolLimits.UnityGainQ16_16, 100, true),
                new MusicServerVolume(ProtocolLimits.UnityGainQ16_16, ProtocolLimits.UnityGainQ16_16, 100, true),
            ],
            received);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A volume control of the server
    /// </summary>
    /// <param name="gain">The left and right gain, 16.16 fixed point</param>
    /// <param name="neutral">The neutral volume</param>
    /// <param name="reported">Whether the LuxDSP server marks it as the level reported</param>
    /// <param name="isFixed">Whether the server holds the output level fixed</param>
    /// <returns>The control</returns>
    private static ControlMessage.Volume Volume(int gain, int neutral, bool reported, bool isFixed = false) => new ControlMessage.Volume
    {
        Session = new SessionId(new byte[16]), Epoch = new WireU64(1), LeftGainQ16_16 = gain, RightGainQ16_16 = gain,
        NeutralVolume = neutral, Fixed = isFixed, Reported = reported,
    };

    #endregion

    #region Nested types

    /// <summary>
    /// What the application receives from the server
    /// </summary>
    /// <param name="Left">The left gain</param>
    /// <param name="Right">The right gain</param>
    /// <param name="Neutral">The neutral volume</param>
    /// <param name="Fixed">Whether the server holds the output level fixed</param>
    private readonly record struct MusicServerVolume(int Left, int Right, int Neutral, bool Fixed);

    #endregion
}
