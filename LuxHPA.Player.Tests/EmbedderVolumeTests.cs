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
    #region Constants

    /// <summary>The gain of an application capped below unity</summary>
    private const int Cap = ProtocolLimits.UnityGainQ16_16 / 100;

    #endregion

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

        volume.MusicServer(Volume(3_000, 37, reported: true), true);
        Assert.Empty(received);

        volume.MusicServer(Volume(5_000, 45, reported: false), true);
        Assert.Equal([new MusicServerVolume(5_000, 5_000, 45, false)], received);
        // The application took the level of the server: no level reported goes again
        volume.Connected();
        Assert.Null(volume.TakeReport());
    }

    /// <summary>
    /// A volume of the server that comes while a level reported waits to go stays off the application, and the level
    /// goes to the server; once it went, a volume of the server reaches the application
    /// </summary>
    [Fact]
    public void ALevelStillToGoWinsOverAVolumeOfTheServer()
    {
        List<MusicServerVolume> received = new List<MusicServerVolume>();
        EmbedderVolume volume = new EmbedderVolume((left, right, neutral, isFixed) => received.Add(new MusicServerVolume(left, right, neutral, isFixed)));
        volume.Report(0);

        volume.MusicServer(Volume(ProtocolLimits.UnityGainQ16_16, ProtocolLimits.MaxVolume, reported: false), true);
        Assert.Empty(received);
        Assert.Equal(0, volume.TakeReport()!.Value.NeutralVolume);

        volume.MusicServer(Volume(5_000, 45, reported: false), true);
        Assert.Equal([new MusicServerVolume(5_000, 5_000, 45, false)], received);
    }

    /// <summary>
    /// A level reported that waits to go gives way to a fixed output level, whether the volume of the player returns
    /// to the music server or not
    /// </summary>
    /// <param name="returns">Whether the volume of the player returns to the music server</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALevelStillToGoGivesWayToAFixedLevel(bool returns)
    {
        List<MusicServerVolume> received = new List<MusicServerVolume>();
        EmbedderVolume volume = new EmbedderVolume((left, right, neutral, fixedLevel) => received.Add(new MusicServerVolume(left, right, neutral, fixedLevel)));
        volume.Report(20);

        volume.MusicServer(
            Volume(ProtocolLimits.UnityGainQ16_16, ProtocolLimits.MaxVolume, reported: false, isFixed: true), returns);

        Assert.Equal(
            [new MusicServerVolume(
                ProtocolLimits.UnityGainQ16_16, ProtocolLimits.UnityGainQ16_16, ProtocolLimits.MaxVolume, true)],
            received);
        Assert.Null(volume.TakeReport());
    }

    /// <summary>
    /// On a new connection a volume of the server that comes before the server marks one as the level reported is older
    /// than that level and stays off the application, also once the level went; the next one reaches it
    /// </summary>
    [Fact]
    public void AVolumeSentBeforeTheServerTookTheLevelStaysOffTheApplication()
    {
        List<MusicServerVolume> received = new List<MusicServerVolume>();
        EmbedderVolume volume = new EmbedderVolume((left, right, neutral, isFixed) => received.Add(new MusicServerVolume(left, right, neutral, isFixed)));
        volume.Report(0);
        volume.Connected();
        Assert.Equal(0, volume.TakeReport()!.Value.NeutralVolume);

        volume.MusicServer(Volume(ProtocolLimits.UnityGainQ16_16, ProtocolLimits.MaxVolume, reported: false), true);
        volume.MusicServer(Volume(1, 0, reported: true), true);
        Assert.Empty(received);

        volume.MusicServer(Volume(5_000, 45, reported: false), true);
        Assert.Equal([new MusicServerVolume(5_000, 5_000, 45, false)], received);
    }

    /// <summary>
    /// The volumes of an epoch the server knows is prepared are newer than the level that went before: they reach the
    /// application without a volume marked as the level reported, while a level still to go keeps them off
    /// </summary>
    /// <param name="sent">Whether the level went before the epoch was prepared</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheVolumesOfAPreparedEpochAreNewerThanTheLevelSentBefore(bool sent)
    {
        int asked = 0;
        EmbedderVolume volume = new EmbedderVolume((_, _, _, _) => asked++);
        volume.Report(0);
        volume.Connected();
        if (sent)
            volume.TakeReport();
        volume.Prepared();

        volume.MusicServer(Volume(5_000, 45, reported: false), true);
        Assert.Equal(sent ? 1 : 0, asked);
    }

    /// <summary>
    /// The first volume of a music server the volume does not return to leaves the application at its level, sent again
    /// as well, and so do the steps of a fade; a volume that then stands reaches the application, and the next ones at
    /// once
    /// </summary>
    [Fact]
    public void TheFirstOneWayVolumeLeavesTheApplicationAtItsLevelUntilTheMusicServerMoves()
    {
        List<MusicServerVolume> received = new List<MusicServerVolume>();
        EmbedderVolume volume = new EmbedderVolume((left, right, neutral, isFixed) => received.Add(new MusicServerVolume(left, right, neutral, isFixed)));
        volume.Report(0);
        volume.Connected();

        volume.MusicServer(Volume(60_000, 90, reported: false), false);
        Stand(volume);
        volume.MusicServer(Volume(60_000, 90, reported: false), false);
        volume.MusicServer(Volume(30_000, 60, reported: false), false);
        volume.MusicServer(Volume(60_000, 90, reported: false), false);
        Stand(volume);
        Assert.Empty(received);

        volume.MusicServer(Volume(5_000, 45, reported: false), false);
        volume.Restore();
        Assert.Empty(received);
        Stand(volume);
        Assert.Equal([new MusicServerVolume(5_000, 5_000, 45, false)], received);

        volume.MusicServer(Volume(6_000, 50, reported: false), false);
        Assert.Equal(new MusicServerVolume(6_000, 6_000, 50, false), received[^1]);
    }

    /// <summary>
    /// A mute of a music server the volume does not return to silences the application at once, and its end brings the
    /// application back to its own level and gain, not to the volume of the music server
    /// </summary>
    [Fact]
    public void AOneWayMuteEndsAtTheLevelOfTheApplication()
    {
        List<MusicServerVolume> received = new List<MusicServerVolume>();
        EmbedderVolume volume = null!;
        volume = new EmbedderVolume((left, right, neutral, isFixed) =>
        {
            received.Add(new MusicServerVolume(left, right, neutral, isFixed));
            volume.Set(left, right);
        });
        volume.Set(700, 700);
        volume.Report(20);
        volume.Connected();

        volume.MusicServer(Volume(60_000, 90, reported: false), false);
        volume.MusicServer(Volume(0, 90, reported: false), false);
        Assert.Equal(new StereoGain(0, 0), volume.Gain);
        volume.MusicServer(Volume(60_000, 90, reported: false), false);

        Assert.Equal([new MusicServerVolume(0, 0, 90, false), new MusicServerVolume(700, 700, 20, false)], received);
        Assert.Equal(new StereoGain(700, 700), volume.Gain);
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

        volume.MusicServer(Volume(ProtocolLimits.UnityGainQ16_16, ProtocolLimits.MaxVolume, reported: false, isFixed: true), true);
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

    /// <summary>
    /// At a fixed output level the player keeps the gain the application answers with, below unity as well, and asks
    /// once; a key, a mute, a level reported, even the top one, each bring the application back to it, once
    /// </summary>
    [Fact]
    public void AFixedLevelKeepsTheGainTheApplicationAnswersWith()
    {
        int asked = 0;
        EmbedderVolume volume = null!;
        volume = new EmbedderVolume((_, _, _, _) =>
        {
            asked++;
            volume.Set(Cap, Cap);
        });

        volume.MusicServer(Volume(ProtocolLimits.UnityGainQ16_16, ProtocolLimits.MaxVolume, reported: false, isFixed: true), true);
        ExpectCap(1);
        volume.Set(Cap / 2, Cap / 2);
        ExpectCap(2);
        volume.Set(ProtocolLimits.UnityGainQ16_16, ProtocolLimits.UnityGainQ16_16);
        ExpectCap(3);
        volume.Set(0, 0);
        ExpectCap(4);
        volume.Report(20);
        ExpectCap(5);
        volume.Report(ProtocolLimits.MaxVolume);
        ExpectCap(6);
        volume.Set(Cap, Cap);
        ExpectCap(6);

        void ExpectCap(int times)
        {
            for (int turn = 0; turn < 3; turn++)
                volume.Take();
            Assert.Equal(new StereoGain(Cap, Cap), volume.Gain);
            Assert.Equal(times, asked);
            Assert.Null(volume.TakeReport());
        }
    }

    /// <summary>
    /// A key pressed on another thread while the application answers a fixed output level is no answer: the player
    /// keeps the answer and brings the application back to it
    /// </summary>
    /// <param name="keyFirst">Whether the key comes before the answer</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AKeyPressedDuringTheAnswerIsNoAnswer(bool keyFirst)
    {
        int asked = 0;
        EmbedderVolume volume = null!;
        volume = new EmbedderVolume((_, _, _, _) =>
        {
            Thread key = new Thread(() => volume.Set(Cap * 2, Cap * 2));

            asked++;
            if (!keyFirst)
                volume.Set(Cap, Cap);
            if (asked == 1)
            {
                key.Start();
                key.Join();
            }
            if (keyFirst)
                volume.Set(Cap, Cap);
        });

        volume.MusicServer(Volume(ProtocolLimits.UnityGainQ16_16, ProtocolLimits.MaxVolume, reported: false, isFixed: true), true);
        Assert.Equal(new StereoGain(Cap, Cap), volume.Gain);
        volume.Restore();
        volume.Restore();
        Assert.Equal(new StereoGain(Cap, Cap), volume.Gain);
        Assert.Equal(2, asked);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Lets the latest volume of the server stand, and gives <paramref name="volume"/> the turn of the control loop that
    /// follows
    /// </summary>
    /// <param name="volume">The volume of the application</param>
    private static void Stand(EmbedderVolume volume)
    {
        Thread.Sleep(1_100);
        volume.Restore();
    }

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
