// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Middleware;
using LuxHPA.Player.Outputs;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Framing;
using LuxHPA.Protocol.Messages;
using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using LogLine = LuxHPA.Protocol.Messages.LogLine;
using LogLevel = LuxHPA.Protocol.Messages.LogLevel;
using OutputConfig = LuxHPA.Protocol.Messages.OutputConfig;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Middleware mode end to end: the built player on the stdout output against a server played by the test on loopback.
/// The checks follow the messages on the wire and their order. The player whose devices the test plays runs in the
/// process of the tests, with its log
/// </summary>
[Collection(nameof(LogCollection))]
public sealed class MiddlewareSessionTests
{
    #region Constants

    /// <summary>The units of an audio block</summary>
    private const uint BlockUnits = 1024;

    /// <summary>The bytes of an audio block: stereo 32-bit PCM</summary>
    private const int BlockBytes = (int)BlockUnits * 8;

    /// <summary>The frames the stdout output takes before it starts or resumes</summary>
    private const ulong StdoutStartFrames = 4096;

    /// <summary>A pause that cannot elapse during a test</summary>
    private const uint HourMs = 3_600_000;

    /// <summary>A heartbeat interval that leaves the test time between two reads of the control lane</summary>
    private const uint UnhurriedMs = 10_000;

    /// <summary>The messages of a flood of audio: with <see cref="FloodFrames"/>, 64 MiB of frames</summary>
    private const int FloodMessages = 512;

    /// <summary>The audio frames of each message of a flood</summary>
    private const int FloodFrames = 16;

    #endregion

    #region Static fields

    /// <summary>The session the server opens</summary>
    private static readonly SessionId s_session = new SessionId(Convert.FromHexString("0123456789abcdef0123456789abcdef"));

    /// <summary>A session other than the one the server opens</summary>
    private static readonly SessionId s_otherSession = new SessionId(Convert.FromHexString("fedcba9876543210fedcba9876543210"));

    /// <summary>The token of the audio lane</summary>
    private static readonly AudioToken s_token = new AudioToken(Convert.FromHexString("abcdefabcdefabcdefabcdefabcdefab"));

    /// <summary>The token that resumes the session</summary>
    private static readonly ResumeToken s_resumeToken = new ResumeToken(Convert.FromHexString("00112233445566778899aabbccddeeff"));

    #endregion

    #region Public methods

    /// <summary>
    /// A session plays an epoch to its end, keeps the output for the next epoch of the same format, reopens it for
    /// another rate, refuses the epochs it cannot play, Opus among them since the command line does not decode it, sends its log lines unasked and takes a log level at once, and when it reconnects
    /// retries a duplicate player ID, which the server still holds after a broken connection, and ends with any other
    /// refusal
    /// </summary>
    [Fact]
    public void SessionPlaysEpochsAndReconnectsUntilRefused()
    {
        using FakeServer server = FakeServer.Start(Stdout(44_100, 48_000), "-d", "middleware=info");
        ControlMessage.Hello hello = server.Handshake();
        ControlMessage.Prepared prepared;
        ControlMessage.PrepareFailed failed;
        ControlMessage.PlaybackStatus ended;
        ControlMessage.Stopped stopped;
        ControlMessage.Heartbeat beat;
        ControlMessage.Hello again;

        Assert.Matches("^luxplayer-[0-9a-f]{16}$", hello.PlayerId);
        Assert.Equal(ProtocolVersion.Current, hello.ProtocolVersion);
        Assert.Contains(Pcm(48_000), server.Capabilities!.Formats.AsSpan().ToArray());
        Assert.Contains(Pcm(44_100), server.Capabilities.Formats.AsSpan().ToArray());
        Assert.DoesNotContain(server.Capabilities.Formats.AsSpan().ToArray(), format => format is AudioFormat.Opus);
        Assert.Null(server.Info!.Device!.Capabilities);

        // Between epochs: the lines the player logs come unasked, the level of the log applies at once, and the heartbeat
        Assert.Equal(LogLevel.Info, server.ExpectLog(line => line.Message.Contains("ready on")).Level);
        server.Send(new ControlMessage.SetLogLevel { Session = s_session, RequestId = 8, Level = LogLevel.Debug });
        Assert.Equal(LogLevel.Debug, server.Expect<ControlMessage.LogLevelApplied>().Level);
        server.Send(new ControlMessage.Heartbeat { Session = s_session, Nonce = 99 });
        beat = server.ExpectEcho(99);
        Assert.Equal(new WireU64(99), beat.Nonce);

        // The epochs the player cannot play
        server.Send(Prepare(s_otherSession, 1, Pcm(48_000)));
        failed = server.Expect<ControlMessage.PrepareFailed>();
        Assert.Equal(ErrorCode.InvalidState, failed.Code);
        Assert.Equal("epoch of another session", failed.Message);
        server.Send(Prepare(s_session, 1, Pcm(96_000)));
        failed = server.Expect<ControlMessage.PrepareFailed>();
        Assert.Equal(new WireU64(1), failed.Epoch);
        Assert.Equal(ErrorCode.UnsupportedFormat, failed.Code);
        Assert.Equal("format was not advertised by this player", failed.Message);

        // An epoch played to its end
        prepared = server.PrepareEpoch(2, Pcm(48_000));
        Assert.Equal(Pcm(48_000), prepared.Format);
        Assert.Equal(new WireU64(0), prepared.LatencyUnits);
        Assert.Equal(VolumeControl.Software, prepared.Output.Volume);
        Assert.Null(prepared.Output.Access);
        Assert.Null(prepared.Output.DelayUs);
        Assert.Equal(48_000u, Assert.IsType<DeviceFormat.Pcm>(prepared.Output.Format).SampleRateHz);
        server.SetVolume(2, ProtocolLimits.UnityGainQ16_16);
        for (ulong block = 0; block < 4; block++)
            server.SendAudio(2, block, block * BlockUnits);
        server.Send(new ControlMessage.EndOfStream { Session = s_session, Epoch = 2, NextSequence = 4, EndPosition = 4 * BlockUnits });
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 2 });
        ended = server.ExpectStatus(PlaybackState.Ended);
        Assert.Equal(new WireU64(4 * BlockUnits), ended.Position);
        Assert.Equal(new WireU64(0), ended.BufferedUnits);
        Assert.Equal(new WireU64(4 * BlockBytes), ended.TotalConsumedBytes);
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = 2 });
        stopped = server.Expect<ControlMessage.Stopped>();
        Assert.Equal(new WireU64(2), stopped.Epoch);
        Assert.Equal(new WireU64(4 * BlockUnits), stopped.Position);
        Assert.Equal("middleware", server.ExpectLog(line => line.Level == LogLevel.Debug && line.Message == "start of epoch 2").Component);

        // The output stays open for an epoch of the same format, and a Flush ends it
        server.PrepareEpoch(3, Pcm(48_000));
        server.Send(new ControlMessage.Flush { Session = s_session, Epoch = 3 });
        Assert.Equal(new WireU64(3), server.Expect<ControlMessage.Flushed>().Epoch);

        // What arrives for an epoch that ended is dropped; another rate reopens the output
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = 3 });
        prepared = server.PrepareEpoch(4, Pcm(44_100));
        Assert.Equal(44_100u, Assert.IsType<DeviceFormat.Pcm>(prepared.Output.Format).SampleRateHz);
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = 4 });
        stopped = server.Expect<ControlMessage.Stopped>();
        Assert.Equal(new WireU64(4), stopped.Epoch);
        Assert.Equal(new WireU64(0), stopped.Position);

        // The command line does not decode Opus
        server.Send(new ControlMessage.Prepare
        {
            Session = s_session, Epoch = 5, Format = new AudioFormat.Opus { SampleRateHz = 48_000, Channels = 2 }, StartPosition = 0,
            LatencyUnits = 0, Processing = 0, CodecDelayUnits = 312,
        });
        failed = server.Expect<ControlMessage.PrepareFailed>();
        Assert.Equal(new WireU64(5), failed.Epoch);
        Assert.Equal(ErrorCode.UnsupportedFormat, failed.Code);

        // A broken connection is reconnected, a duplicate player ID is retried, and another refusal ends the player
        server.Disconnect();
        again = server.AcceptHello();
        Assert.Equal(hello.PlayerId, again.PlayerId);
        server.Send(new ControlMessage.Reject { Code = RejectCode.DuplicatePlayerId, Message = "taken" });
        again = server.AcceptHello();
        Assert.Equal(hello.PlayerId, again.PlayerId);
        server.Send(new ControlMessage.Reject { Code = RejectCode.IdentityCollision, Message = "collides" });
        Assert.Equal(1, server.WaitForExit());
        Assert.Contains("middleware rejected player (DuplicatePlayerId): taken; retrying in", server.Errors);
        Assert.Contains("middleware rejected player (IdentityCollision): collides", server.Errors);
    }

    /// <summary>
    /// A lost link does not end the epoch: the player resumes the session from the next block it takes, with the
    /// credit it granted, declares the epoch again and plays the blocks sent again with no gap and no duplicate. After
    /// a resume the Stop of the epoch that closed gets its answer again, and a session the server does not resume ends
    /// for a new one
    /// </summary>
    [Fact]
    public void ALostLinkResumesTheSession()
    {
        using FakeServer server = FakeServer.Start(Stdout(48_000));
        ControlMessage.Hello hello;
        SessionResume resume;
        ulong next;
        ControlMessage.PlaybackStatus ended;

        server.Handshake();
        server.PrepareEpoch(2, Pcm(48_000));
        server.SetVolume(2, ProtocolLimits.UnityGainQ16_16);
        for (ulong block = 0; block < 4; block++)
            server.SendAudio(2, block, block * BlockUnits);

        server.Disconnect();
        hello = server.AcceptHello();
        resume = Assert.IsType<SessionResume>(hello.Resume);
        Assert.Equal(s_resumeToken, resume.Token);
        Assert.Equal(new WireU64(2), resume.Epoch);
        next = resume.NextSequence.Value;
        Assert.InRange(next, 0UL, 4UL);
        Assert.True(resume.TotalGrantedBytes.Value >= 4 * BlockBytes);
        server.Open(true);
        Assert.Equal(new WireU64(2), server.Expect<ControlMessage.Prepared>().Epoch);
        for (ulong block = next; block < 6; block++)
            server.SendAudio(2, block, block * BlockUnits);
        server.Send(new ControlMessage.EndOfStream { Session = s_session, Epoch = 2, NextSequence = 6, EndPosition = 6 * BlockUnits });
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 2 });
        ended = server.ExpectStatus(PlaybackState.Ended);
        Assert.Equal(new WireU64(6 * BlockUnits), ended.Position);
        Assert.Equal(new WireU64(6 * BlockBytes), ended.TotalConsumedBytes);
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = 2 });
        Assert.Equal(new WireU64(2), server.Expect<ControlMessage.Stopped>().Epoch);

        // The Stopped may not have reached the server: the resumed session asks again
        server.Disconnect();
        hello = server.AcceptHello();
        Assert.Null(Assert.IsType<SessionResume>(hello.Resume).Epoch);
        server.Open(true);
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = 2 });
        Assert.Equal(new WireU64(6 * BlockUnits), server.Expect<ControlMessage.Stopped>().Position);

        server.Disconnect();
        server.AcceptHello();
        server.Send(new ControlMessage.Welcome
        {
            Session = s_otherSession, AudioToken = s_token, HeartbeatIntervalMs = 250, TimeoutMs = 30_000,
            ProtocolVersion = ProtocolVersion.Current, ResumeToken = s_resumeToken, GraceMs = 60_000, Resumed = false,
        });
        server.Disconnect();
        Assert.Null(server.AcceptHello().Resume);
    }

    /// <summary>
    /// A player asked to stop closes its connection as one that leaves, so the server ends the session at once
    /// </summary>
    [Fact]
    public void AStoppedPlayerLeavesItsSession()
    {
        // On Windows the player stops only from its console
        if (OperatingSystem.IsWindows())
            return;
        using FakeServer server = FakeServer.Start(Stdout(48_000));

        server.Handshake();
        server.Terminate();
        Assert.Equal(PlayerClose.Leaving, server.ReadClose());
    }

    /// <summary>
    /// A pool that runs empty while the epoch plays holds the output and reports buffering at a still position; the
    /// output plays again only once the pool holds what the output takes to start, as at the start of the epoch, also
    /// after it closed for the idle time, and the epoch then plays every block once. The output may play the audio that
    /// refilled the pool before the player reports the resume
    /// </summary>
    [Theory]
    [InlineData("0", 600)]
    [InlineData("1", 1_600)]
    public void AnEmptiedPoolRefillsToTheStartNeedBeforePlaying(string idleSeconds, int heldMs)
    {
        using FakeServer server = FakeServer.Start(Stdout(48_000) with { OutputBufferKib = 256, IdleCloseSeconds = uint.Parse(idleSeconds) });
        ulong need = StdoutStartFrames / BlockUnits;
        ulong sent = need;
        ControlMessage.PlaybackStatus held;
        ControlMessage.PlaybackStatus playing;
        ControlMessage.PlaybackStatus ended;

        server.Handshake();
        server.PrepareEpoch(2, Pcm(48_000), out _);
        server.SetVolume(2, ProtocolLimits.UnityGainQ16_16);
        for (ulong block = 0; block < sent; block++)
            server.SendAudio(2, block, block * BlockUnits);
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 2 });
        server.ExpectStatus(PlaybackState.Playing);
        held = server.ExpectStatus(PlaybackState.Buffering);
        Assert.True(held.Position.Value <= sent * BlockUnits);

        for (; sent < 2 * need - 1; sent++)
            server.SendAudio(2, sent, sent * BlockUnits);
        Assert.All(server.StatusesDuring(TimeSpan.FromMilliseconds(heldMs)), status =>
        {
            Assert.Equal(PlaybackState.Buffering, status.State);
            Assert.InRange(status.Position.Value, held.Position.Value, need * BlockUnits);
        });
        server.SendAudio(2, sent, sent * BlockUnits);
        sent++;
        playing = server.ExpectStatus(PlaybackState.Playing);
        Assert.InRange(playing.Position.Value, held.Position.Value, sent * BlockUnits);
        server.Send(new ControlMessage.EndOfStream
        {
            Session = s_session, Epoch = 2, NextSequence = sent, EndPosition = sent * BlockUnits,
        });
        ended = server.ExpectStatus(PlaybackState.Ended);
        Assert.Equal(new WireU64(sent * BlockUnits), ended.Position);
        Assert.Equal(new WireU64(sent * BlockBytes), ended.TotalConsumedBytes);
    }

    /// <summary>
    /// A link lost until the pool ran empty comes back with the blocks, the volume and the end of the stream at once:
    /// the output held for the refill takes the volume, then resumes and plays every block
    /// </summary>
    [Fact]
    public void AVolumeThatComesWithTheRefillAppliesBeforeTheOutputResumes()
    {
        using FakeServer server = FakeServer.Start(Stdout(48_000) with { OutputBufferKib = 256 });
        ulong sent = StdoutStartFrames / BlockUnits;
        ulong blocks = sent + 2;
        ControlMessage.PlaybackStatus ended;

        server.Handshake();
        server.PrepareEpoch(2, Pcm(48_000));
        server.SetVolume(2, ProtocolLimits.UnityGainQ16_16);
        for (ulong block = 0; block < sent; block++)
            server.SendAudio(2, block, block * BlockUnits);
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 2 });
        server.ExpectStatus(PlaybackState.Playing);

        server.Disconnect();
        Assert.Equal(new WireU64(sent), Assert.IsType<SessionResume>(server.AcceptHello().Resume).NextSequence);
        server.Open(true);
        Assert.Equal(new WireU64(2), server.Expect<ControlMessage.Prepared>().Epoch);
        server.ExpectStatus(PlaybackState.Buffering);
        for (; sent < blocks; sent++)
            server.SendAudio(2, sent, sent * BlockUnits);
        server.AwaitPush();

        // One turn takes both: the volume is still in the command slot of the engine when the refill completes
        server.SendTogether(
            new ControlMessage.EndOfStream
            {
                Session = s_session, Epoch = 2, NextSequence = blocks, EndPosition = blocks * BlockUnits,
            },
            Volume(2, ProtocolLimits.UnityGainQ16_16));
        server.Expect<ControlMessage.VolumeApplied>();
        ended = server.ExpectStatus(PlaybackState.Ended);
        Assert.Equal(new WireU64(blocks * BlockUnits), ended.Position);
        Assert.Equal(new WireU64(blocks * BlockBytes), ended.TotalConsumedBytes);
    }

    /// <summary>
    /// A started stream holds the output until it has what the output needs to start, and one that ends with less
    /// plays to its end
    /// </summary>
    [Fact]
    public void AStreamShorterThanTheStartNeedPlaysToItsEnd()
    {
        using FakeServer server = FakeServer.Start(Stdout(48_000));
        ulong sent = StdoutStartFrames / BlockUnits / 2;
        ControlMessage.PlaybackStatus ended;

        server.Handshake();
        server.PrepareEpoch(2, Pcm(48_000), out _);
        server.SetVolume(2, ProtocolLimits.UnityGainQ16_16);
        for (ulong block = 0; block < sent; block++)
            server.SendAudio(2, block, block * BlockUnits);
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 2 });
        Assert.DoesNotContain(server.StatusesDuring(TimeSpan.FromMilliseconds(300)), status => status.State == PlaybackState.Playing);
        server.Send(new ControlMessage.EndOfStream
        {
            Session = s_session, Epoch = 2, NextSequence = sent, EndPosition = sent * BlockUnits,
        });
        ended = server.ExpectStatus(PlaybackState.Ended);
        Assert.Equal(new WireU64(sent * BlockUnits), ended.Position);
        Assert.Equal(new WireU64(sent * BlockBytes), ended.TotalConsumedBytes);
    }

    /// <summary>
    /// A link lost while a block waits for room in the full pool resumes at once, asking for the blocks after it; the
    /// block left on the lost lane still plays
    /// </summary>
    [Fact]
    public void ALinkLostWithAFullPoolResumesAtOnce()
    {
        using FakeServer server = FakeServer.Start(Stdout(48_000) with { OutputBufferKib = 256 });
        ulong window;
        ulong blocks;
        long lost;
        SessionResume resume;
        ControlMessage.PlaybackStatus ended;

        server.Handshake();
        server.PrepareEpoch(2, Pcm(48_000), out window);
        server.SetVolume(2, ProtocolLimits.UnityGainQ16_16);
        blocks = window / BlockBytes;
        for (ulong block = 0; block < blocks; block++)
            server.SendAudio(2, block, block * BlockUnits);
        server.AwaitPush();

        server.Disconnect();
        lost = Stopwatch.GetTimestamp();
        resume = Assert.IsType<SessionResume>(server.AcceptHello().Resume);
        Assert.True(Stopwatch.GetElapsedTime(lost) < TimeSpan.FromSeconds(1));
        Assert.Equal(new WireU64(blocks), resume.NextSequence);
        server.Open(true);
        Assert.Equal(new WireU64(2), server.Expect<ControlMessage.Prepared>().Epoch);
        server.Send(new ControlMessage.EndOfStream { Session = s_session, Epoch = 2, NextSequence = blocks, EndPosition = blocks * BlockUnits });
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 2 });
        ended = server.ExpectStatus(PlaybackState.Ended);
        Assert.Equal(new WireU64(blocks * BlockUnits), ended.Position);
        Assert.Equal(new WireU64(blocks * BlockBytes), ended.TotalConsumedBytes);
    }

    /// <summary>
    /// A player the server configures starts with no output and refuses every epoch until the server sends one. It
    /// lists its devices without stdout, refuses an output it cannot take and stays as it was, applies the first one in
    /// the same session and declares it, declares again the one it plays with, and for another output, between epochs
    /// or while one plays, connects again with a client built anew, whose volume starts at the minimum
    /// </summary>
    [Fact]
    public void TheServerConfiguresTheOutput()
    {
        using FakeServer server = FakeServer.Start(Stdout(48_000));
        ControlMessage.Hello hello = server.AcceptHello();
        ControlMessage.OutputConfigApplied refused;
        ControlMessage.Devices devices;

        Assert.Equal(ConfigSource.Server, hello.ConfigSource);
        Assert.Matches("^luxplayer-[0-9a-f]{16}$", hello.PlayerId);
        Assert.Null(hello.Name);
        Assert.Null(hello.Capabilities);
        Assert.Null(hello.Info.Options);
        Assert.Null(hello.Info.Device);
        server.Open(false);

        // No output yet: nothing plays
        server.Send(Prepare(s_session, 1, Pcm(48_000)));
        Assert.Equal(ErrorCode.UnsupportedFormat, server.Expect<ControlMessage.PrepareFailed>().Code);

        server.Send(new ControlMessage.ListDevices { Session = s_session, RequestId = 100 });
        devices = server.Expect<ControlMessage.Devices>();
        Assert.Equal(new WireU64(100), devices.RequestId);
        Assert.DoesNotContain(OutputBackend.Stdout, devices.Backends.AsSpan().ToArray());

        refused = server.SetOutput(Stdout(48_000) with { Dsd = DsdChoice.U8 });
        Assert.Equal(ConfigResult.Rejected, refused.Result);
        Assert.Equal(ConfigError.InvalidValue, refused.Code);
        refused = server.SetOutput(Stdout(48_000) with { Device = new DeviceRef { Backend = OutputBackend.CoreAudio } });
        Assert.Equal(ConfigResult.Rejected, refused.Result);
        Assert.Equal(ConfigError.BackendUnavailable, refused.Code);
        server.Send(Prepare(s_session, 2, Pcm(48_000)));
        Assert.Equal(ErrorCode.UnsupportedFormat, server.Expect<ControlMessage.PrepareFailed>().Code);

        server.Configure(Stdout(48_000));
        Assert.Equal([Pcm(48_000)], server.Capabilities!.Formats.AsSpan().ToArray());
        Assert.Equal(OutputBackend.Stdout, server.Info!.Device!.Backend);
        server.Configure(Stdout(48_000));

        // An epoch at unity gain is heard
        server.PrepareEpoch(3, Pcm(48_000));
        server.SetVolume(3, ProtocolLimits.UnityGainQ16_16);
        PlayToTheEnd(server, 3);
        Assert.True(server.Audible(4 * BlockBytes) > 0);

        // Another output: the player connects again, without resuming, and declares it in the new session
        Assert.Equal(ConfigResult.Applied, server.SetOutput(Stdout(44_100, 48_000)).Result);
        Assert.Null(server.AcceptHello().Resume);
        server.Open(false);
        server.Configure(Stdout(44_100, 48_000));
        Assert.Contains(Pcm(44_100), server.Capabilities!.Formats.AsSpan().ToArray());

        // The client built anew has no volume until the server sends one
        server.ResetOutput();
        server.PrepareEpoch(4, Pcm(48_000));
        PlayToTheEnd(server, 4);
        Assert.Equal(0, server.Audible(4 * BlockBytes));

        // Another output while an epoch plays closes it, and the player connects again
        server.PrepareEpoch(5, Pcm(48_000));
        for (ulong block = 0; block < 4; block++)
            server.SendAudio(5, block, block * BlockUnits);
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 5 });
        server.ExpectStatus(PlaybackState.Playing);
        Assert.Equal(ConfigResult.Applied, server.SetOutput(Stdout(48_000)).Result);
        Assert.Null(server.AcceptHello().Resume);
        server.Open(false);
        server.Configure(Stdout(48_000));
        Assert.Equal([Pcm(48_000)], server.Capabilities!.Formats.AsSpan().ToArray());
    }

    /// <summary>
    /// The saved configuration, which comes before the log level, is refused while its device does not read, as when
    /// another program holds it, and the player keeps it: it declares it on its own once the device reads. A change the
    /// user makes meanwhile is refused and dropped. The refusal and the wait are logged once
    /// </summary>
    [Fact]
    public void TheSavedOutputIsTriedAgainUntilItsDeviceReads()
    {
        FakeDevices devices = new FakeDevices();
        using FakeServer server = FakeServer.Start(FakeDevices.Output, devices);
        ControlMessage.OutputConfigApplied refused;

        server.AcceptHello();
        server.Open(false, UnhurriedMs);
        refused = server.SetOutput(FakeDevices.Output);
        Assert.Equal(ConfigResult.Rejected, refused.Result);
        Assert.Equal(ConfigError.DeviceUnreadable, refused.Code);
        server.SetLogLevel();
        Assert.Equal(ConfigError.DeviceUnreadable, server.SetOutput(FakeDevices.Output with { MaxRateHz = 44_100 }).Code);

        // The saved configuration, the change, then one more try while the device does not read
        devices.WaitForReads(3);
        devices.Current.Read = FakeDevices.Pcm(44_100, 48_000);
        server.ExpectDeclaration();
        Assert.Contains(Pcm(48_000), server.Capabilities!.Formats.AsSpan().ToArray());
        Assert.Equal(3, server.Errors.Split("the device is in use").Length);
        Assert.Equal(2, server.Errors.Split("trying it again").Length);
    }

    /// <summary>
    /// A saved configuration whose device reads and does not fit it is refused for good, and a change the user makes on
    /// a device that does not read is not tried again
    /// </summary>
    [Fact]
    public void ARefusedOutputIsNotTriedAgain()
    {
        FakeDevices devices = new FakeDevices { Current = { Read = FakeDevices.Pcm() } };
        using FakeServer server = FakeServer.Start(FakeDevices.Output, devices);

        server.AcceptHello();
        server.Open(false, UnhurriedMs);
        Assert.Equal(ConfigError.NoFormats, server.SetOutput(FakeDevices.Output).Code);
        server.SetLogLevel();
        devices.Current.Read = null;
        Assert.Equal(ConfigError.DeviceUnreadable, server.SetOutput(FakeDevices.Output).Code);

        // Past the 5 s between two tries
        Thread.Sleep(6000);
        Assert.Equal(2, devices.Current.Reads);
    }

    /// <summary>
    /// A server silent for two heartbeats has lost the link: the player resumes the session
    /// </summary>
    [Fact]
    public void ASilentServerIsLostAfterTwoHeartbeats()
    {
        using FakeServer server = FakeServer.Start(Stdout());
        long silent;
        ControlMessage.Hello hello;

        server.Handshake(2_000);
        silent = Stopwatch.GetTimestamp();
        hello = server.AcceptHello();
        Assert.NotNull(hello.Resume);
        Assert.InRange(Stopwatch.GetElapsedTime(silent), TimeSpan.FromSeconds(3.9), TimeSpan.FromSeconds(6));
    }

    /// <summary>
    /// A <c>Welcome</c> of another protocol version ends the player at its first handshake, without its audio lane
    /// </summary>
    [Fact]
    public void WelcomeOfAnotherProtocolVersionEndsThePlayer()
    {
        using FakeServer server = FakeServer.Start(Stdout());

        server.AcceptHello();
        server.Send(new ControlMessage.Welcome
        {
            Session = s_session, AudioToken = s_token, HeartbeatIntervalMs = 250, TimeoutMs = 30_000,
            ProtocolVersion = ProtocolVersion.Current + 1, ResumeToken = s_resumeToken, GraceMs = 60_000, Resumed = false,
        });
        Assert.Equal(1, server.WaitForExit());
        Assert.Contains(
            $"middleware protocol version {ProtocolVersion.Current + 1}, player protocol version {ProtocolVersion.Current}: update the player",
            server.Errors);
    }

    /// <summary>
    /// A refusal for the protocol version ends the player at its first handshake, with the reason of the server on
    /// stderr
    /// </summary>
    [Fact]
    public void ProtocolVersionRefusalEndsThePlayer()
    {
        using FakeServer server = FakeServer.Start(Stdout());
        const string reason = "Update LuxPlayer: LuxPlayer protocol 0, LuxDSP protocol 1";

        server.AcceptHello();
        server.Send(new ControlMessage.Reject { Code = RejectCode.ProtocolVersionMismatch, Message = reason });
        Assert.Equal(1, server.WaitForExit());
        Assert.Contains($"middleware rejected player (ProtocolVersionMismatch): {reason}", server.Errors);
    }

    /// <summary>
    /// A 401 at the upgrade of the control lane, or a 403 at the upgrade of the audio lane, ends the player: the server
    /// requires a session the player does not have
    /// </summary>
    [Fact]
    public void UpgradeRefusedForASessionEndsThePlayer()
    {
        using (FakeServer server = FakeServer.Start(Stdout()))
        {
            server.Refuse(PlayerPaths.Control, HttpStatusCode.Unauthorized);
            Assert.Equal(1, server.WaitForExit());
            Assert.Contains("server requires a session", server.Errors);
        }
        using (FakeServer server = FakeServer.Start(Stdout()))
        {
            server.AcceptHello();
            server.Send(new ControlMessage.Welcome
            {
                Session = s_session, AudioToken = s_token, HeartbeatIntervalMs = 250, TimeoutMs = 30_000,
                ProtocolVersion = ProtocolVersion.Current, ResumeToken = s_resumeToken, GraceMs = 60_000, Resumed = false,
            });
            server.Refuse(PlayerPaths.Audio, HttpStatusCode.Forbidden);
            Assert.Equal(1, server.WaitForExit());
            Assert.Contains("server requires a session", server.Errors);
        }
    }

    /// <summary>
    /// A 401 or 403 at the upgrade is a refusal of the session, which no other failure of the upgrade is
    /// </summary>
    /// <param name="status">The answer to the upgrade</param>
    /// <param name="refused">Whether the answer refuses the session</param>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task UpgradeRefusalIsTheRefusalOfTheSession(HttpStatusCode status, bool refused)
    {
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);

        listener.Start();
        try
        {
            Uri address = new Uri($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{PlayerPaths.Control}");
            Task<Connection> connecting = Task.Run(() => Connection.Connect(address, "control", 0, null));
            using (Socket socket = Lane.AcceptSocket(listener, () => string.Empty))
            {
                Lane.ReadUpgrade(socket, out _);
                socket.Send(Encoding.ASCII.GetBytes($"HTTP/1.1 {(int)status} {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            }
            Assert.Same(connecting, await Task.WhenAny(connecting, Task.Delay(10_000)));
            ClientException ended = await Assert.ThrowsAsync<ClientException>(() => connecting);
            Assert.Equal(refused ? ClientErrorKind.Rejected : ClientErrorKind.Network, ended.Kind);
            Assert.Equal(refused, ended.SessionRefused);
            Assert.Null(ended.Rejection);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// A lane stops receiving while its reader leaves it full, which holds the server back, and receives again as the
    /// reader takes the frames: every frame arrives, in order. The dispose ends a receive waiting for the reader
    /// </summary>
    [Fact]
    public async Task LaneHoldsTheServerBackWhileItsReaderLeavesItFull()
    {
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);

        listener.Start();
        try
        {
            Uri address = new Uri($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{PlayerPaths.Audio}");
            Task<Connection> connecting = Task.Run(() => Connection.Connect(address, "audio", 0, null));
            Socket socket = Lane.AcceptSocket(listener, () => string.Empty);
            Lane lane = Lane.Upgrade(socket, Lane.ReadUpgrade(socket, out _));
            Connection connection;
            Task sending;
            Task sendingAgain;
            Task disposing;
            long deadline;
            ulong expected = 0;

            Assert.Same(connecting, await Task.WhenAny(connecting, Task.Delay(10_000)));
            connection = await connecting;
            // 64 MiB of audio frames: far past the pause threshold of the lane and the buffers of the sockets
            sending = Task.Run(() =>
            {
                for (int message = 0; message < FloodMessages; message++)
                    lane.Send(AudioMessage((ulong)message * FloodFrames, FloodFrames));
            });
            Assert.NotSame(sending, await Task.WhenAny(sending, Task.Delay(1000)));

            deadline = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;
            while (expected < FloodMessages * FloodFrames)
            {
                if (connection.Next() is not { } frame)
                {
                    Assert.True(Stopwatch.GetTimestamp() < deadline, "the frames stopped coming");
                    await Task.Delay(1);
                    continue;
                }
                Assert.Equal(FrameKind.Audio, frame.Kind);
                Assert.Equal(new WireU64(expected), frame.AudioHeader.Sequence);
                expected++;
            }
            Assert.Same(sending, await Task.WhenAny(sending, Task.Delay(10_000)));
            await sending;

            sendingAgain = Task.Run(() =>
            {
                for (int message = 0; message < FloodMessages; message++)
                    lane.Send(AudioMessage((ulong)message * FloodFrames, FloodFrames));
            });
            Assert.NotSame(sendingAgain, await Task.WhenAny(sendingAgain, Task.Delay(1000)));
            disposing = Task.Run(connection.Dispose);
            Assert.Same(disposing, await Task.WhenAny(disposing, Task.Delay(10_000)));
            lane.Dispose();
            // The close of the lane drains what the server still sends, or breaks its send
            Assert.Same(sendingAgain, await Task.WhenAny(sendingAgain, Task.Delay(10_000)));
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// The cookie of the embedder goes with the upgrade, asked once for the connection
    /// </summary>
    [Fact]
    public async Task CookieOfTheEmbedderGoesWithTheUpgrade()
    {
        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        int calls = 0;

        listener.Start();
        try
        {
            Uri address = new Uri($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{PlayerPaths.Control}");
            Task<Connection> connecting = Task.Run(() => Connection.Connect(address, "control", 0, _ =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult<string?>("luxhpa_session=abc");
            }));
            Socket socket = Lane.AcceptSocket(listener, () => string.Empty);
            Dictionary<string, string> headers = Lane.ReadUpgrade(socket, out string path);
            Lane lane;

            Assert.Equal(PlayerPaths.Control, path);
            Assert.Equal("luxhpa_session=abc", headers["cookie"]);
            lane = Lane.Upgrade(socket, headers);
            Assert.Same(connecting, await Task.WhenAny(connecting, Task.Delay(10_000)));
            lane.Dispose();
            (await connecting).Dispose();
            Assert.Equal(1, calls);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// The finite controls of a playing epoch report their phases: a pause applies and completes, a repeated command ID
    /// is stale, a skip reports the units it advanced, and the controls queued behind a running pause are superseded
    /// by the Stop that ends the epoch, before its Stopped
    /// </summary>
    [Fact]
    public void FiniteControlsReportTheirPhasesUntilStopSupersedesThem()
    {
        using FakeServer server = FakeServer.Start(Stdout(48_000));
        ControlMessage.ControlResult result;
        ControlMessage.VolumeApplied volume;
        Dictionary<ulong, List<ControlPhase>> phases;

        server.Handshake();
        server.PrepareEpoch(1, Pcm(48_000));
        server.SetVolume(1, ProtocolLimits.UnityGainQ16_16);
        for (ulong block = 0; block < 16; block++)
            server.SendAudio(1, block, block * BlockUnits);
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 1 });
        server.ExpectStatus(PlaybackState.Playing);

        // A command ID of a control already seen is stale
        server.Send(PauseFor(1, 0));
        server.ExpectResult(1, ControlPhase.Applied);
        server.ExpectResult(1, ControlPhase.Completed);
        server.Send(PauseFor(1, 20));
        result = server.ExpectResult(1, ControlPhase.Rejected);
        Assert.Equal(ErrorCode.StaleCommand, result.Error);

        // A skip reports the units it advanced
        server.Send(new ControlMessage.Skip { Session = s_session, Epoch = 1, CommandId = 2, DurationMs = 0 });
        server.ExpectResult(2, ControlPhase.Applied);
        result = server.ExpectResult(2, ControlPhase.Completed);
        Assert.Equal(new WireU64(0), result.AdvancedUnits);

        // A pause runs while the output writes nothing; a volume waits behind the control queued after it
        server.Send(PauseFor(10, HourMs));
        server.ExpectResult(10, ControlPhase.Applied);
        server.HoldOutput();
        server.Send(new ControlMessage.Volume
        {
            Session = s_session, Epoch = 1, LeftGainQ16_16 = 32768, RightGainQ16_16 = 32768, NeutralVolume = 50, Fixed = false,
            Reported = false,
        });
        volume = server.Expect<ControlMessage.VolumeApplied>();
        // The neutral volume sets the gain on the software scale
        Assert.Equal(DeviceScale.Software.Gain(50), volume.LeftGainQ16_16);

        // A pause, a skip queued behind it and the Stop arrive together: the Stop supersedes the running pause, the
        // pause it replaces and the skip, before its Stopped
        server.SendTogether(
            PauseFor(11, HourMs), new ControlMessage.Skip { Session = s_session, Epoch = 1, CommandId = 12, DurationMs = 1000 },
            new ControlMessage.Stop { Session = s_session, Epoch = 1 });
        phases = new Dictionary<ulong, List<ControlPhase>>();
        for (int index = 0; index < 3; index++)
        {
            result = server.Expect<ControlMessage.ControlResult>();
            if (!phases.TryGetValue(result.CommandId.Value, out List<ControlPhase>? seen))
            {
                seen = new List<ControlPhase>();
                phases.Add(result.CommandId.Value, seen);
            }
            seen.Add(result.Phase);
        }
        Assert.Equal([ControlPhase.Superseded], phases[10]);
        Assert.Equal([ControlPhase.Superseded], phases[11]);
        Assert.Equal([ControlPhase.Superseded], phases[12]);
        server.ReleaseOutput();
        Assert.Equal(new WireU64(1), server.Expect<ControlMessage.Stopped>().Epoch);

        server.Disconnect();
        server.AcceptHello();
        server.Send(new ControlMessage.Reject { Code = RejectCode.IdentityCollision, Message = "collides" });
        Assert.Equal(1, server.WaitForExit());
    }

    /// <summary>
    /// A fault of the audio stream fails the track and keeps the session: the player reports a non-fatal error and
    /// the Failed status, answers the Stop or Flush of the failed epoch at the position it failed at, and opens the
    /// output again for the next epoch
    /// </summary>
    [Fact]
    public void FailedEpochAnswersItsStopAndTheNextEpochPlays()
    {
        using FakeServer server = FakeServer.Start(Stdout(48_000));
        ControlMessage.Error error;
        ControlMessage.PlaybackStatus failedStatus;
        ControlMessage.Stopped stopped;

        server.Handshake();

        // A block out of sequence fails the epoch; its Stop comes after the failure
        server.PrepareEpoch(1, Pcm(48_000));
        server.SendAudio(1, 0, 0);
        server.SendAudio(1, 2, 2 * BlockUnits);
        error = server.Expect<ControlMessage.Error>();
        Assert.Equal(new WireU64(1), error.Epoch);
        Assert.Equal(ErrorCode.DeviceIo, error.Code);
        Assert.False(error.Fatal);
        failedStatus = server.ExpectStatus(PlaybackState.Failed);
        Assert.Equal(new WireU64(1), failedStatus.Epoch);
        Assert.Equal(PositionQuality.Unavailable, failedStatus.PositionQuality);
        Assert.Equal(new WireU64(0), failedStatus.BufferedUnits);
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = 1 });
        stopped = server.Expect<ControlMessage.Stopped>();
        Assert.Equal(new WireU64(1), stopped.Epoch);
        Assert.Equal(failedStatus.Position, stopped.Position);

        // A failed epoch answers its Flush as well
        server.PrepareEpoch(2, Pcm(48_000));
        server.SendAudio(2, 1, BlockUnits);
        Assert.Equal(new WireU64(2), server.Expect<ControlMessage.Error>().Epoch);
        server.ExpectStatus(PlaybackState.Failed);
        server.Send(new ControlMessage.Flush { Session = s_session, Epoch = 2 });
        Assert.Equal(new WireU64(2), server.Expect<ControlMessage.Flushed>().Epoch);

        // The next epoch plays
        server.PrepareEpoch(3, Pcm(48_000));
        server.SetVolume(3, ProtocolLimits.UnityGainQ16_16);
        server.SendAudio(3, 0, 0);
        server.Send(new ControlMessage.EndOfStream { Session = s_session, Epoch = 3, NextSequence = 1, EndPosition = BlockUnits });
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 3 });
        Assert.Equal(new WireU64(BlockUnits), server.ExpectStatus(PlaybackState.Ended).Position);
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = 3 });
        Assert.Equal(new WireU64(BlockUnits), server.Expect<ControlMessage.Stopped>().Position);

        server.Disconnect();
        server.AcceptHello();
        server.Send(new ControlMessage.Reject { Code = RejectCode.IdentityCollision, Message = "collides" });
        Assert.Equal(1, server.WaitForExit());
    }

    /// <summary>
    /// The volumes that come while the output is blocked wait as one, the latest, and leave the queue to the other
    /// controls, which keep their order and their answers
    /// </summary>
    [Fact]
    public void ABlockedOutputKeepsTheLatestVolumeAndEveryOtherControl()
    {
        NativeOwnerTests.FakeDevice device = FakeDevices.Dac("dac", FakeDevices.Quiet);
        using FakeServer server = FakeServer.Start(FakeDevices.Output, new FakeDevices { Current = device });
        List<ControlMessage> controls = [Volume(1, 1, 1), PauseFor(1, 0)];

        for (int volume = 2; volume <= 90; volume++)
            controls.Add(Volume(1, 1, volume));
        controls.Add(PauseFor(2, 0));
        PlayBlocked(server, device);

        server.SendTogether([.. controls]);
        server.AwaitPush();
        device.Holds = false;
        server.ExpectSoftwareVolume(1);
        server.ExpectResult(1, ControlPhase.Applied);
        server.ExpectResult(1, ControlPhase.Completed);
        server.ExpectSoftwareVolume(90);
        server.ExpectResult(2, ControlPhase.Applied);
        server.ExpectResult(2, ControlPhase.Completed);
    }

    /// <summary>
    /// The player stops with an output that does not end its epoch in time: the output thread hands over its last events
    /// and ends
    /// </summary>
    [Fact]
    public void ABlockedOutputLetsThePlayerStop()
    {
        NativeOwnerTests.FakeDevice device = FakeDevices.Dac("dac", FakeDevices.Quiet);
        using FakeServer server = FakeServer.Start(FakeDevices.Output, new FakeDevices { Current = device });

        PlayBlocked(server, device);
        server.Disconnect();
        Assert.True(server.StopEmbedded(Client.OutputTimeout + TimeSpan.FromSeconds(10)), "the player did not stop");
        Assert.True(device.Last!.Disposed);
    }

    /// <summary>
    /// A full control queue answers the control it has no room for, plays those it holds, and still takes the latest
    /// volume
    /// </summary>
    [Fact]
    public void AFullControlQueueRejectsAControlAndKeepsTheVolume()
    {
        NativeOwnerTests.FakeDevice device = FakeDevices.Dac("dac", FakeDevices.Quiet);
        using FakeServer server = FakeServer.Start(FakeDevices.Output, new FakeDevices { Current = device });
        List<ControlMessage> controls = [Volume(1, 1, 1)];

        for (ulong command = 1; command <= Epoch.MaxDeferred + 1; command++)
            controls.Add(PauseFor(command, 0));
        controls.Add(Volume(1, 1, 2));
        PlayBlocked(server, device);

        server.SendTogether([.. controls]);
        Assert.Equal(ErrorCode.BufferOverflow, server.ExpectResult(Epoch.MaxDeferred + 1, ControlPhase.Rejected).Error);
        device.Holds = false;
        server.ExpectSoftwareVolume(1);
        for (ulong command = 1; command <= Epoch.MaxDeferred; command++)
        {
            server.ExpectResult(command, ControlPhase.Applied);
            server.ExpectResult(command, ControlPhase.Completed);
        }
        server.ExpectSoftwareVolume(2);
    }

    /// <summary>
    /// A configuration whose device is missing, checked behind the first one, leaves the output the player just took
    /// </summary>
    [Fact]
    public void AMissingDeviceLeavesTheOutputThePlayerHas()
    {
        FakeDevices devices = new FakeDevices { Current = FakeDevices.Dac("dac", 0) };
        using FakeServer server = FakeServer.Start(FakeDevices.Output, devices);

        server.AcceptHello();
        server.Open(false);
        server.SendTogether(
            new ControlMessage.SetOutputConfig { Session = s_session, RequestId = 1, Config = FakeDevices.Output },
            new ControlMessage.SetOutputConfig
            {
                Session = s_session, RequestId = 2,
                Config = FakeDevices.Output with { Device = FakeDevices.Output.Device with { Id = "unplugged" } },
            });
        Assert.Equal(ConfigResult.Applied, server.Expect<ControlMessage.OutputConfigApplied>().Result);
        server.ExpectDeclaration();
        Assert.NotEqual(ConfigResult.Applied, server.Expect<ControlMessage.OutputConfigApplied>().Result);
        OpenDevice(server, 1);
    }

    /// <summary>
    /// The default of the system moves while it plays: the new device is declared, and plays at volume 0 until the
    /// server sends a volume, also when it does not read at first
    /// </summary>
    /// <param name="reads">Whether the new device reads at once</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnotherDefaultPlaysFromVolumeZero(bool reads)
    {
        NativeOwnerTests.FakeDevice first = FakeDevices.Dac("first", 0);
        NativeOwnerTests.FakeDevice second = FakeDevices.Dac("second", ProtocolLimits.UnityGainQ16_16);
        DeviceQuery read = second.Read!;
        FakeDevices devices = new FakeDevices { Current = first };

        if (!FakeDevices.FollowsDefault)
            return;
        using FakeServer server = FakeServer.Start(FakeDevices.Default, devices);
        PlayOnDevice(server, first);

        if (!reads)
            second.Read = null;
        devices.Current = second;
        first.Last!.LostStatus = OutputStatus.Lost;
        if (!reads)
        {
            Assert.True(SpinWait.SpinUntil(() => second.Reads >= 2, 10_000), "the player did not read the new default");
            Thread.Sleep(100);
            Assert.Null(second.Heard);
            second.Read = read;
        }
        Assert.Equal("second", server.Expect<ControlMessage.PlayerInfoChanged>().Info.Device!.Id);
        Assert.True(SpinWait.SpinUntil(() => second.Heard is not null, 10_000), "the new default did not play");
        Assert.Equal(0, second.Heard);
        server.Send(Volume(1, FakeDevices.Quiet));
        Assert.Equal(FakeDevices.Quiet, server.Expect<ControlMessage.VolumeApplied>().LeftGainQ16_16);
        Assert.Equal(FakeDevices.Quiet, second.Level);
    }

    /// <summary>
    /// A device that comes back at a level of its own gets the volume before it plays: the last one applied, or the one
    /// the server sent while the device was gone
    /// </summary>
    /// <param name="gain">The volume the server sends meanwhile, null for none</param>
    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void ADeviceThatReturnsPlaysAtTheVolumeOfThePlayer(int? gain)
    {
        NativeOwnerTests.FakeDevice device = FakeDevices.Dac("dac", 0);
        NativeOwnerTests.FakeDevice returned = FakeDevices.Dac("dac", ProtocolLimits.UnityGainQ16_16);
        FakeDevices devices = new FakeDevices { Current = device };
        using FakeServer server = FakeServer.Start(FakeDevices.Output with { Volume = VolumeControl.Hardware }, devices);

        PlayOnDevice(server, device);
        returned.Refuses = true;
        devices.Current = returned;
        device.Last!.LostStatus = OutputStatus.Lost;
        Assert.True(SpinWait.SpinUntil(() => returned.Opens > 0, 10_000), "the player did not open the device again");
        if (gain is { } sent)
        {
            server.Send(Volume(1, sent));
            server.Expect<ControlMessage.VolumeApplied>();
        }
        returned.Refuses = false;
        Assert.True(SpinWait.SpinUntil(() => returned.Heard is not null, 10_000), "the device did not play again");
        Assert.Equal(gain ?? FakeDevices.Quiet, returned.Heard);
    }

    /// <summary>
    /// A device whose volume does not reach its control plays nothing at the level it holds: the epoch fails to
    /// prepare
    /// </summary>
    /// <param name="refuses">Whether the control rejects the level, or the write fails</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADeviceThatDoesNotTakeItsFirstVolumeStaysSilent(bool refuses)
    {
        NativeOwnerTests.FakeDevice device = FakeDevices.Dac("dac", ProtocolLimits.UnityGainQ16_16);
        FakeDevices devices = new FakeDevices { Current = device };

        device.Volume = refuses ? NativeOwnerTests.VolumeAnswer.Refuses : NativeOwnerTests.VolumeAnswer.Fails;
        using FakeServer server = FakeServer.Start(FakeDevices.Output with { Volume = VolumeControl.Hardware }, devices);
        server.Handshake();
        server.Send(Prepare(s_session, 1, Pcm(48_000)));
        Assert.Equal(ErrorCode.DeviceOpenFailed, server.Expect<ControlMessage.PrepareFailed>().Code);
        Assert.True(SpinWait.SpinUntil(() => device.Last!.Disposed, 10_000), "the output did not close");
        Assert.Null(device.Heard);
    }

    /// <summary>
    /// A device that comes back during an epoch and does not take the volume plays nothing at the level it holds: the
    /// epoch fails
    /// </summary>
    [Fact]
    public void ADeviceThatReturnsAndDoesNotTakeTheVolumeStaysSilent()
    {
        NativeOwnerTests.FakeDevice device = FakeDevices.Dac("dac", 0);
        NativeOwnerTests.FakeDevice returned = FakeDevices.Dac("dac", ProtocolLimits.UnityGainQ16_16);
        FakeDevices devices = new FakeDevices { Current = device };
        using FakeServer server = FakeServer.Start(FakeDevices.Output with { Volume = VolumeControl.Hardware }, devices);

        PlayOnDevice(server, device);
        returned.Volume = NativeOwnerTests.VolumeAnswer.Refuses;
        devices.Current = returned;
        device.Last!.LostStatus = OutputStatus.Lost;
        Assert.Equal(ErrorCode.DeviceIo, server.Expect<ControlMessage.Error>().Code);
        Assert.True(SpinWait.SpinUntil(() => returned.Last!.Disposed, 10_000), "the output did not close");
        Assert.Null(returned.Heard);
    }

    /// <summary>
    /// An output that took its volume plays on, and into the next epoch, when its control rejects a later one: the
    /// server gets the level the control holds
    /// </summary>
    [Fact]
    public void AVolumeRejectedAfterTheFirstLeavesTheOutputPlaying()
    {
        NativeOwnerTests.FakeDevice device = FakeDevices.Dac("dac", 0);
        using FakeServer server = FakeServer.Start(
            FakeDevices.Output with { Volume = VolumeControl.Hardware }, new FakeDevices { Current = device });

        PlayOnDevice(server, device);
        device.Volume = NativeOwnerTests.VolumeAnswer.Refuses;
        server.Send(Volume(1, FakeDevices.Quiet / 2));
        Assert.Equal(
            FakeDevices.Quiet, ((DeviceVolume.Steps)server.Expect<ControlMessage.VolumeApplied>().Device!).Left);
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = 1 });
        server.Expect<ControlMessage.Stopped>();
        server.PrepareEpoch(2, Pcm(48_000));
        Assert.Equal(1, device.Opens);
    }

    /// <summary>
    /// The default of the system moves between two epochs: the output that opens for the next one opens on a device
    /// the player read, at volume 0
    /// </summary>
    [Fact]
    public void TheNextEpochOpensAnotherDefaultAtVolumeZero()
    {
        NativeOwnerTests.FakeDevice first = FakeDevices.Dac("first", 0);
        NativeOwnerTests.FakeDevice second = FakeDevices.Dac("second", ProtocolLimits.UnityGainQ16_16);
        DeviceQuery read = second.Read!;
        FakeDevices devices = new FakeDevices { Current = first };

        if (!FakeDevices.FollowsDefault)
            return;
        using FakeServer server = FakeServer.Start(FakeDevices.Default, devices);
        PlayOnDevice(server, first);
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = 1 });
        server.Expect<ControlMessage.Stopped>();

        second.Read = null;
        devices.Current = second;
        server.Send(Prepare(s_session, 2, Pcm(44_100)));
        Assert.True(SpinWait.SpinUntil(() => second.Reads >= 2, 10_000), "the player did not read the new default");
        Thread.Sleep(100);
        Assert.Equal(0, second.Opens);
        second.Read = read;
        Assert.Equal("second", server.Expect<ControlMessage.PlayerInfoChanged>().Info.Device!.Id);
        server.Expect<ControlMessage.PlayerInfoChanged>();
        server.Expect<ControlMessage.Prepared>();
        Assert.Equal(0, second.Level);
    }

    /// <summary>
    /// The default of the system disappears while it plays: the epoch answers its Stop, the next one finds the device
    /// absent, and the default that comes back, another device, is declared and opens at volume 0
    /// </summary>
    [Fact]
    public void ADefaultThatDisappearsIsLookedForUntilOneReturns()
    {
        NativeOwnerTests.FakeDevice first = FakeDevices.Dac("first", 0);
        NativeOwnerTests.FakeDevice second = FakeDevices.Dac("second", ProtocolLimits.UnityGainQ16_16);
        FakeDevices devices = new FakeDevices { Current = first };

        if (!FakeDevices.FollowsDefault)
            return;
        using FakeServer server = FakeServer.Start(FakeDevices.Default, devices);
        PlayOnDevice(server, first);

        devices.Current = new NativeOwnerTests.FakeDevice(true);
        first.Last!.LostStatus = OutputStatus.Lost;
        devices.WaitForReads(1);
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = 1 });
        server.Expect<ControlMessage.Stopped>();
        server.Send(Prepare(s_session, 2, Pcm(48_000)));
        Assert.Null(server.Expect<ControlMessage.DeviceAbsent>().Device.Id);
        server.Expect<ControlMessage.PrepareFailed>();

        devices.Current = second;
        server.ExpectDeclaration();
        Assert.Equal("second", server.Info!.Device!.Id);
        OpenDevice(server, 3);
        Assert.Equal(0, second.Level);
    }

    /// <summary>
    /// A refusal of the server whose cleanup fails as well still tells the application why the server refused
    /// </summary>
    [Fact]
    public void ARefusalKeepsItsCauseWhenTheCleanupFails()
    {
        ClientException refused = new ClientException(ClientErrorKind.Rejected, "refused")
        {
            Rejection = RejectCode.IdentityCollision, SessionRefused = true,
        }.WithCleanup("the output did not close");

        Assert.Equal(ClientErrorKind.Rejected, refused.Kind);
        Assert.Equal(RejectCode.IdentityCollision, refused.Rejection);
        Assert.True(refused.SessionRefused);
        Assert.Equal("refused; cleanup: the output did not close", refused.Message);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Stereo 32-bit little-endian PCM at <paramref name="rate"/>
    /// </summary>
    /// <param name="rate">The sample rate</param>
    /// <returns>The format</returns>
    private static AudioFormat.Pcm Pcm(uint rate)
    {
        return new AudioFormat.Pcm
        {
            SampleType = PcmSampleType.SignedInteger, ValidBits = 32, SlotBits = 32, Endianness = Endianness.Little,
            SampleRateHz = rate, Channels = 2,
        };
    }

    /// <summary>
    /// Sends the whole stream of <paramref name="epoch"/>, prepared, and its end
    /// </summary>
    /// <param name="server">The server</param>
    /// <param name="epoch">The epoch</param>
    /// <param name="blocks">The blocks of the stream</param>
    private static void SendStream(FakeServer server, ulong epoch, ulong blocks)
    {
        for (ulong block = 0; block < blocks; block++)
            server.SendAudio(epoch, block, block * BlockUnits);
        server.Send(new ControlMessage.EndOfStream
        {
            Session = s_session, Epoch = epoch, NextSequence = blocks, EndPosition = blocks * BlockUnits,
        });
    }

    /// <summary>
    /// Plays the four blocks of <paramref name="epoch"/>, prepared, to its end, and stops it
    /// </summary>
    /// <param name="server">The server</param>
    /// <param name="epoch">The epoch</param>
    private static void PlayToTheEnd(FakeServer server, ulong epoch)
    {
        SendStream(server, epoch, 4);
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = epoch });
        server.ExpectStatus(PlaybackState.Ended);
        server.Send(new ControlMessage.Stop { Session = s_session, Epoch = epoch });
        Assert.Equal(new WireU64(epoch), server.Expect<ControlMessage.Stopped>().Epoch);
    }

    /// <summary>
    /// Prepares <paramref name="epoch"/> on a device just declared: the player declares the buffer it opens with, then
    /// answers
    /// </summary>
    /// <param name="server">The server</param>
    /// <param name="epoch">The epoch</param>
    private static void OpenDevice(FakeServer server, ulong epoch)
    {
        server.Send(Prepare(s_session, epoch, Pcm(48_000)));
        server.Expect<ControlMessage.PlayerInfoChanged>();
        server.Expect<ControlMessage.Prepared>();
    }

    /// <summary>
    /// Plays the epoch 1 on <paramref name="device"/>, which stops with content left to play
    /// </summary>
    /// <param name="server">The server</param>
    /// <param name="device">The device</param>
    private static void PlayOnDevice(FakeServer server, NativeOwnerTests.FakeDevice device)
    {
        server.Handshake();
        OpenDevice(server, 1);
        server.Send(Volume(1, FakeDevices.Quiet));
        server.Expect<ControlMessage.VolumeApplied>();
        for (ulong block = 0; block < 4; block++)
            server.SendAudio(1, block, block * BlockUnits);
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 1 });
        server.ExpectStatus(PlaybackState.Playing);
        Assert.True(SpinWait.SpinUntil(() => device.Heard is not null, 10_000), "the device did not play");
        device.Plays = false;
        // The device may have played all the blocks by now: these stay to play
        for (ulong block = 4; block < 8; block++)
            server.SendAudio(1, block, block * BlockUnits);
        Assert.Equal(FakeDevices.Quiet, device.Heard);
    }

    /// <summary>
    /// The output configuration of the server for the stdout output at <paramref name="rates"/>, with software volume
    /// </summary>
    /// <param name="rates">The rates, none for the default of stdout</param>
    /// <returns>The configuration</returns>
    private static OutputConfig Stdout(params uint[] rates)
    {
        return new OutputConfig
        {
            Device = new DeviceRef { Backend = OutputBackend.Stdout }, Volume = VolumeControl.Software, Access = DeviceAccess.Shared,
            RatesHz = rates.Length == 0 ? null : [.. rates], AlsaDoubleOpen = false, AlsaPcmBridge = false, RateChangeDelayMs = 0,
            DsdSwitchDelayMs = 0,
        };
    }

    /// <summary>
    /// The <c>Prepare</c> of <paramref name="epoch"/> in <paramref name="session"/>
    /// </summary>
    /// <param name="session">The session</param>
    /// <param name="epoch">The epoch</param>
    /// <param name="format">The format of the epoch</param>
    /// <returns>The message</returns>
    private static ControlMessage.Prepare Prepare(SessionId session, ulong epoch, AudioFormat format)
    {
        return new ControlMessage.Prepare
        {
            Session = session, Epoch = epoch, Format = format, StartPosition = 0, LatencyUnits = 0, Processing = 0,
        };
    }

    /// <summary>
    /// A pause of the epoch 1
    /// </summary>
    /// <param name="commandId">The command ID</param>
    /// <param name="durationMs">How long it lasts</param>
    /// <returns>The message</returns>
    private static ControlMessage.PauseFor PauseFor(ulong commandId, uint durationMs)
    {
        return new ControlMessage.PauseFor { Session = s_session, Epoch = 1, CommandId = commandId, DurationMs = durationMs };
    }

    /// <summary>
    /// Plays the epoch 1 on <paramref name="device"/> until it holds a batch, which makes every control wait. The whole
    /// stream comes before the start and stays to play, so the player has no action of its own under way
    /// </summary>
    /// <param name="server">The server</param>
    /// <param name="device">The device, which plays nothing yet</param>
    private static void PlayBlocked(FakeServer server, NativeOwnerTests.FakeDevice device)
    {
        device.Plays = false;
        server.Handshake();
        OpenDevice(server, 1);
        SendStream(server, 1, 32);
        server.Send(new ControlMessage.Start { Session = s_session, Epoch = 1 });
        server.ExpectStatus(PlaybackState.Playing);
        device.Holds = true;
        // The ring has room again, so the player writes the next batch
        device.Plays = true;
        Assert.True(SpinWait.SpinUntil(() => device.Last!.Blocked, 10_000), "the output did not block");
    }

    /// <summary>
    /// A volume of <paramref name="epoch"/>, with the same gain on both channels
    /// </summary>
    /// <param name="epoch">The epoch</param>
    /// <param name="gain">The gain in 16.16</param>
    /// <param name="neutral">The neutral volume</param>
    /// <returns>The message</returns>
    private static ControlMessage.Volume Volume(ulong epoch, int gain, int neutral = ProtocolLimits.MaxVolume)
    {
        return new ControlMessage.Volume
        {
            Session = s_session, Epoch = epoch, LeftGainQ16_16 = gain, RightGainQ16_16 = gain, NeutralVolume = neutral,
            Fixed = false, Reported = false,
        };
    }

    /// <summary>
    /// One message of <paramref name="frames"/> audio frames of the epoch 1, numbered from
    /// <paramref name="firstSequence"/>
    /// </summary>
    /// <param name="firstSequence">The sequence of the first frame</param>
    /// <param name="frames">The frames of the message</param>
    /// <returns>The message</returns>
    private static byte[] AudioMessage(ulong firstSequence, int frames)
    {
        ArrayBufferWriter<byte> message = new ArrayBufferWriter<byte>();
        byte[] data = new byte[BlockBytes];

        for (int index = 0; index < frames; index++)
        {
            ulong sequence = firstSequence + (ulong)index;

            FrameWriter.WriteAudio(new AudioHeader(s_session, 1, sequence, sequence * BlockUnits, BlockUnits), data, message);
        }
        return message.WrittenSpan.ToArray();
    }

    #endregion

    #region Nested types

    /// <summary>
    /// The server side of the protocol against a player process on the stdout output
    /// </summary>
    private sealed class FakeServer : IDisposable
    {
        #region Fields

        /// <summary>The listener of both lanes, as the HTTP port of the server</summary>
        private readonly TcpListener _listener;

        /// <summary>The player of its own process, null for the one that runs in the process of the tests</summary>
        private readonly Process? _player;

        /// <summary>The thread of the player that runs in the process of the tests, null for a player of its own process</summary>
        private readonly Thread? _embedded;

        /// <summary>What the player wrote to stderr, or the log of the player that runs in the process of the tests</summary>
        private readonly StringBuilder _errors = new StringBuilder();

        /// <summary>Encodes the frames sent</summary>
        private readonly FrameWriter _writer = new FrameWriter();

        /// <summary>Reads what the player writes to stdout, and drops it</summary>
        private readonly Task _drain;

        /// <summary>The devices of a player in the process of the tests</summary>
        private readonly FakeDevices? _devices;

        /// <summary>Set while the drain reads stdout</summary>
        private readonly ManualResetEventSlim _draining = new ManualResetEventSlim(true);

        /// <summary>The state directory of the player, where it keeps its id, removed with the server</summary>
        private readonly string _state = Directory.CreateTempSubdirectory("luxplayer-session-").FullName;

        /// <summary>The output configuration the server sends at each handshake</summary>
        private readonly OutputConfig _output;

        /// <summary>The bytes the player wrote to stdout</summary>
        private long _written;

        /// <summary>The bytes the player wrote to stdout that are not zero</summary>
        private long _audible;

        /// <summary>The last request of the server</summary>
        private ulong _request;

        /// <summary>The control lane</summary>
        private Lane? _control;

        /// <summary>The audio lane</summary>
        private Lane? _audio;

        /// <summary>The <see cref="Stopwatch"/> timestamp the message expected must come by</summary>
        private long _deadline;

        /// <summary>The log lines the player sent and no <see cref="ExpectLog"/> has passed, the oldest first</summary>
        private readonly List<LogLine> _logs = new List<LogLine>();

        #endregion

        #region Constructor

        /// <summary>
        /// Listens on loopback
        /// </summary>
        /// <param name="output">The output configuration the server sends at each handshake</param>
        private FakeServer(OutputConfig output)
        {
            this._output = output;
            this._listener = new TcpListener(IPAddress.Loopback, 0);
            this._listener.Start();
            this._drain = Task.CompletedTask;
        }

        /// <summary>
        /// Listens on loopback and starts a player in the process of the tests against it
        /// </summary>
        /// <param name="output">The output configuration the server sends at each handshake</param>
        /// <param name="devices">The devices of the player</param>
        private FakeServer(OutputConfig output, FakeDevices devices)
            : this(output)
        {
            AppConfig config = new AppConfig { Middleware = this.Address, PlayerId = "luxplayer-0123456789abcdef" };

            this._devices = devices;
            Shutdown.Clear();
            this._embedded = new Thread(() => Client.Run(config, record =>
            {
                lock (this._errors)
                    this._errors.AppendLine(record.Message);
            }, ConfigSource.Server, devices));
            // A player that does not stop fails its test and leaves the process of the tests free to end
            this._embedded.IsBackground = true;
            this._embedded.Start();
        }

        /// <summary>
        /// Listens on loopback and starts the player against it, on stdout and with a state directory of its own
        /// </summary>
        /// <param name="output">The output configuration the server sends at each handshake</param>
        /// <param name="options">The other options of the player</param>
        private FakeServer(OutputConfig output, string[] options)
            : this(output)
        {
            ProcessStartInfo start;

            start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "luxplayer.exe" : "luxplayer"))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            // The id of the player lives in the state directory of the user: in the Library of HOME on macOS
            start.Environment["HOME"] = this._state;
            start.Environment["XDG_STATE_HOME"] = this._state;
            foreach (string argument in (string[])["--middleware", this.Address, "--stdout"])
                start.ArgumentList.Add(argument);
            foreach (string option in options)
                start.ArgumentList.Add(option);
            this._player = Process.Start(start)!;
            this._player.ErrorDataReceived += (_, line) =>
            {
                lock (this._errors)
                    this._errors.AppendLine(line.Data);
            };
            this._player.BeginErrorReadLine();
            this._drain = Task.Run(this.Drain);
        }

        #endregion

        #region Public methods

        /// <summary>
        /// Starts a player against a new server
        /// </summary>
        /// <param name="output">The output configuration the server sends at each handshake</param>
        /// <param name="options">The other options of the player</param>
        /// <returns>The server</returns>
        public static FakeServer Start(OutputConfig output, params string[] options)
        {
            return new FakeServer(output, options);
        }

        /// <summary>
        /// Starts a player on <paramref name="devices"/> in the process of the tests against a new server
        /// </summary>
        /// <param name="output">The output configuration the server sends at each handshake</param>
        /// <param name="devices">The devices of the player</param>
        /// <returns>The server</returns>
        public static FakeServer Start(OutputConfig output, FakeDevices devices)
        {
            return new FakeServer(output, devices);
        }

        /// <summary>
        /// Accepts the control lane of the player and reads its <c>Hello</c>
        /// </summary>
        /// <returns>The <c>Hello</c></returns>
        public ControlMessage.Hello AcceptHello()
        {
            this._deadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
            this._control = this.Accept(PlayerPaths.Control);
            return Assert.IsType<ControlMessage.Hello>(this.Read());
        }

        /// <summary>
        /// Opens the session and configures the player: <c>Hello</c>, <c>Welcome</c>, the audio lane,
        /// <c>SessionReady</c> and the output configuration of the server
        /// </summary>
        /// <param name="heartbeatMs">The heartbeat interval of the session</param>
        /// <returns>The <c>Hello</c> of the player</returns>
        public ControlMessage.Hello Handshake(uint heartbeatMs = 250)
        {
            ControlMessage.Hello hello = this.AcceptHello();

            Assert.Equal(ConfigSource.Server, hello.ConfigSource);
            this.Open(false, heartbeatMs);
            this.Configure(this._output);
            return hello;
        }

        /// <summary>
        /// Sends <paramref name="output"/>, which the player must apply and declare: <c>output_config_applied</c>
        /// first, then its formats and its information
        /// </summary>
        /// <param name="output">The output configuration</param>
        public void Configure(OutputConfig output)
        {
            Assert.Equal(ConfigResult.Applied, this.SetOutput(output).Result);
            this.ExpectDeclaration();
        }

        /// <summary>
        /// Reads the formats and the information the player declares
        /// </summary>
        public void ExpectDeclaration()
        {
            this.Capabilities = this.Expect<ControlMessage.CapabilitiesChanged>().Capabilities;
            this.Info = this.Expect<ControlMessage.PlayerInfoChanged>().Info;
        }

        /// <summary>
        /// Sends <paramref name="output"/> and reads the answer
        /// </summary>
        /// <param name="output">The output configuration</param>
        /// <returns>The answer</returns>
        public ControlMessage.OutputConfigApplied SetOutput(OutputConfig output)
        {
            ControlMessage.OutputConfigApplied applied;

            this.Send(new ControlMessage.SetOutputConfig { Session = s_session, RequestId = ++this._request, Config = output });
            applied = this.Expect<ControlMessage.OutputConfigApplied>();
            Assert.Equal(new WireU64(this._request), applied.RequestId);
            return applied;
        }

        /// <summary>
        /// Sets the log level, as the server does once its saved configuration went
        /// </summary>
        public void SetLogLevel()
        {
            this.Send(new ControlMessage.SetLogLevel { Session = s_session, RequestId = ++this._request, Level = LogLevel.Info });
            this.Expect<ControlMessage.LogLevelApplied>();
        }

        /// <summary>
        /// Counts again from zero what the player writes to stdout
        /// </summary>
        public void ResetOutput()
        {
            Interlocked.Exchange(ref this._written, 0);
            Interlocked.Exchange(ref this._audible, 0);
        }

        /// <summary>
        /// Waits up to 10 s for the player to write <paramref name="bytes"/> to stdout since <see cref="ResetOutput"/>
        /// </summary>
        /// <param name="bytes">The bytes</param>
        /// <returns>The bytes of them that are not zero</returns>
        public long Audible(long bytes)
        {
            long deadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;

            while (Interlocked.Read(ref this._written) < bytes)
            {
                Assert.True(Stopwatch.GetTimestamp() < deadline, "the player did not write the audio");
                Thread.Sleep(10);
            }
            return Interlocked.Read(ref this._audible);
        }

        /// <summary>
        /// Opens the session the player said <c>Hello</c> to, or resumes it: <c>Welcome</c>, the audio lane and
        /// <c>SessionReady</c>
        /// </summary>
        /// <param name="resumed">Whether the session is resumed</param>
        /// <param name="heartbeatMs">The heartbeat interval of the session</param>
        public void Open(bool resumed, uint heartbeatMs = 250)
        {
            ControlMessage.AttachAudio attach;

            this.Send(new ControlMessage.Welcome
            {
                Session = s_session, AudioToken = s_token, HeartbeatIntervalMs = heartbeatMs, TimeoutMs = 30_000,
                ProtocolVersion = ProtocolVersion.Current, ResumeToken = s_resumeToken, GraceMs = 60_000, Resumed = resumed,
            });
            this._audio = this.Accept(PlayerPaths.Audio);
            attach = Assert.IsType<ControlMessage.AttachAudio>(this._audio.Read().Control);
            Assert.Equal(s_session, attach.Session);
            Assert.Equal(s_token, attach.AudioToken);
            this.Transmit(this._audio, new ControlMessage.AudioAttached { Session = s_session });
            this.Send(new ControlMessage.SessionReady { Session = s_session });
        }

        /// <summary>
        /// Answers the next upgrade, which must be for <paramref name="path"/>, with <paramref name="status"/>
        /// </summary>
        /// <param name="path">The path of the lane</param>
        /// <param name="status">The answer</param>
        public void Refuse(string path, HttpStatusCode status)
        {
            using Socket socket = Lane.AcceptSocket(this._listener, () => this.Errors);

            Lane.ReadUpgrade(socket, out string requested);
            Assert.Equal(path, requested);
            socket.Send(Encoding.ASCII.GetBytes($"HTTP/1.1 {(int)status} {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        }

        /// <summary>
        /// Prepares <paramref name="epoch"/>: its <c>Prepared</c> comes, then its initial credit
        /// </summary>
        /// <param name="epoch">The epoch</param>
        /// <param name="format">Its format</param>
        /// <returns>The <c>Prepared</c></returns>
        public ControlMessage.Prepared PrepareEpoch(ulong epoch, AudioFormat format)
        {
            return this.PrepareEpoch(epoch, format, out _);
        }

        /// <summary>
        /// Prepares <paramref name="epoch"/> and reads the <c>Prepared</c> and the initial credit
        /// </summary>
        /// <param name="epoch">The epoch</param>
        /// <param name="format">The format of the epoch</param>
        /// <param name="window">The initial credit</param>
        /// <returns>The <c>Prepared</c></returns>
        public ControlMessage.Prepared PrepareEpoch(ulong epoch, AudioFormat format, out ulong window)
        {
            ControlMessage.Prepared prepared;
            ControlMessage.Credit credit;

            this.Send(Prepare(s_session, epoch, format));
            prepared = this.Expect<ControlMessage.Prepared>();
            Assert.Equal(new WireU64(epoch), prepared.Epoch);
            credit = Assert.IsType<ControlMessage.Credit>(this.ReadAnswered());
            Assert.Equal(new WireU64(epoch), credit.Epoch);
            Assert.True(credit.TotalGrantedBytes.Value >= BlockBytes);
            window = credit.TotalGrantedBytes.Value;
            return prepared;
        }

        /// <summary>
        /// Sets the gain of <paramref name="epoch"/> and waits for it to apply
        /// </summary>
        /// <param name="epoch">The epoch</param>
        /// <param name="gain">The gain in 16.16</param>
        public void SetVolume(ulong epoch, int gain)
        {
            ControlMessage.VolumeApplied applied;

            this.Send(Volume(epoch, gain));
            applied = this.Expect<ControlMessage.VolumeApplied>();
            Assert.Equal(gain, applied.LeftGainQ16_16);
            Assert.Equal(gain, applied.RightGainQ16_16);
            Assert.Null(applied.Device);
            Assert.False(applied.PlayerSilence);
        }

        /// <summary>
        /// Sends a block of audio of <paramref name="epoch"/>
        /// </summary>
        /// <param name="epoch">The epoch</param>
        /// <param name="sequence">The sequence of the block</param>
        /// <param name="position">The content position of the block</param>
        public void SendAudio(ulong epoch, ulong sequence, ulong position)
        {
            ArrayBufferWriter<byte> frame = new ArrayBufferWriter<byte>();
            byte[] data = new byte[BlockBytes];

            for (int index = 0; index < data.Length; index++)
                data[index] = (byte)(index * 7 + 1);
            FrameWriter.WriteAudio(new AudioHeader(s_session, epoch, sequence, position, BlockUnits), data, frame);
            this._audio!.Send(frame.WrittenSpan);
        }

        /// <summary>
        /// Sends <paramref name="message"/> on the control lane
        /// </summary>
        /// <param name="message">The message</param>
        public void Send(ControlMessage message)
        {
            this.Transmit(this._control!, message);
        }

        /// <summary>
        /// The next message of the control lane that is not a status, a credit or a clock status, which must be a
        /// <typeparamref name="T"/>. The heartbeats of the player are answered and skipped
        /// </summary>
        /// <typeparam name="T">The type of the message</typeparam>
        /// <returns>The message</returns>
        public T Expect<T>() where T : ControlMessage
        {
            this._deadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
            while (true)
            {
                ControlMessage message = this.ReadAnswered();

                if (message is ControlMessage.PlaybackStatus || message is ControlMessage.Credit || message is ControlMessage.ClockStatus)
                    continue;
                return Assert.IsType<T>(message);
            }
        }

        /// <summary>
        /// The first log line the player sent that <paramref name="match"/> takes, past the lines an earlier call
        /// took, read while the player is between epochs: the heartbeats are answered, the statuses, the credits and
        /// the clock statuses skipped
        /// </summary>
        /// <param name="match">What the line must be</param>
        /// <returns>The line</returns>
        public LogLine ExpectLog(Predicate<LogLine> match)
        {
            this._deadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
            while (true)
            {
                int found = this._logs.FindIndex(match);
                ControlMessage message;

                if (found >= 0)
                {
                    LogLine line = this._logs[found];

                    this._logs.RemoveRange(0, found + 1);
                    return line;
                }
                message = this.Receive();
                if (message is ControlMessage.Heartbeat beat)
                {
                    this.Send(beat);
                    continue;
                }
                if (message is ControlMessage.LogLines || message is ControlMessage.PlaybackStatus || message is ControlMessage.Credit
                    || message is ControlMessage.ClockStatus)
                    continue;
                Assert.Fail($"{message} came while a log line was expected");
            }
        }

        /// <summary>
        /// The echo of the heartbeat <paramref name="nonce"/>, skipping the statuses, the credits, the clock statuses
        /// and the heartbeats of the player
        /// </summary>
        /// <param name="nonce">The nonce of the heartbeat the server sent</param>
        /// <returns>The echo</returns>
        public ControlMessage.Heartbeat ExpectEcho(ulong nonce)
        {
            this._deadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
            while (true)
            {
                ControlMessage message = this.Read();

                if (message is ControlMessage.PlaybackStatus || message is ControlMessage.Credit || message is ControlMessage.ClockStatus)
                    continue;
                if (Assert.IsType<ControlMessage.Heartbeat>(message).Nonce == new WireU64(nonce))
                    return (ControlMessage.Heartbeat)message;
            }
        }

        /// <summary>
        /// Waits for two turns of the player: the second comes after the first pushed what the audio lane held
        /// </summary>
        public void AwaitPush()
        {
            for (ulong nonce = 1; nonce <= 2; nonce++)
            {
                this.Send(new ControlMessage.Heartbeat { Session = s_session, Nonce = nonce });
                this.ExpectEcho(nonce);
            }
        }

        /// <summary>
        /// The next message, as <see cref="Expect{T}"/> takes it, which must be the result of
        /// <paramref name="commandId"/> in <paramref name="phase"/>
        /// </summary>
        /// <param name="commandId">The command ID</param>
        /// <param name="phase">The phase</param>
        /// <returns>The result</returns>
        public ControlMessage.ControlResult ExpectResult(ulong commandId, ControlPhase phase)
        {
            ControlMessage.ControlResult result = this.Expect<ControlMessage.ControlResult>();

            Assert.Equal(new WireU64(commandId), result.CommandId);
            Assert.Equal(phase, result.Phase);
            return result;
        }

        /// <summary>
        /// The next message, as <see cref="Expect{T}"/> takes it, which must apply <paramref name="neutral"/> as the
        /// software volume
        /// </summary>
        /// <param name="neutral">The neutral volume</param>
        public void ExpectSoftwareVolume(int neutral)
        {
            Assert.Equal(
                DeviceScale.Software.Gain(neutral),
                this.Expect<ControlMessage.VolumeApplied>().LeftGainQ16_16);
        }

        /// <summary>
        /// The next status in <paramref name="state"/>, skipping the other statuses, the credits and the clock
        /// statuses
        /// </summary>
        /// <param name="state">The state</param>
        /// <returns>The status</returns>
        public ControlMessage.PlaybackStatus ExpectStatus(PlaybackState state)
        {
            this._deadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
            while (true)
            {
                ControlMessage message = this.ReadAnswered();

                if (message is ControlMessage.Credit || message is ControlMessage.ClockStatus)
                    continue;
                if (Assert.IsType<ControlMessage.PlaybackStatus>(message).State == state)
                    return (ControlMessage.PlaybackStatus)message;
            }
        }

        /// <summary>
        /// The playback statuses the player reports during <paramref name="span"/>, its heartbeats answered
        /// </summary>
        /// <param name="span">How long to read</param>
        /// <returns>The statuses, in order</returns>
        public List<ControlMessage.PlaybackStatus> StatusesDuring(TimeSpan span)
        {
            long end = Stopwatch.GetTimestamp() + (long)(span.TotalSeconds * Stopwatch.Frequency);
            List<ControlMessage.PlaybackStatus> statuses = new List<ControlMessage.PlaybackStatus>();

            this._deadline = end + 10 * Stopwatch.Frequency;
            while (Stopwatch.GetTimestamp() < end)
            {
                if (this.ReadAnswered() is ControlMessage.PlaybackStatus status)
                    statuses.Add(status);
            }
            return statuses;
        }

        /// <summary>
        /// Sends <paramref name="messages"/> on the control lane in one write
        /// </summary>
        /// <param name="messages">The messages</param>
        public void SendTogether(params ControlMessage[] messages)
        {
            ArrayBufferWriter<byte> frames = new ArrayBufferWriter<byte>();

            foreach (ControlMessage message in messages)
                this._writer.WriteControl(message, frames);
            this._control!.Send(frames.WrittenSpan);
        }

        /// <summary>
        /// Stops reading stdout: once its pipe is full, the output writes nothing
        /// </summary>
        public void HoldOutput()
        {
            this._draining.Reset();
        }

        /// <summary>
        /// Reads stdout again
        /// </summary>
        public void ReleaseOutput()
        {
            this._draining.Set();
        }

        /// <summary>
        /// Closes both lanes
        /// </summary>
        public void Disconnect()
        {
            this._control?.Dispose();
            this._audio?.Dispose();
            this._control = null;
            this._audio = null;
        }

        /// <summary>
        /// Asks the player to stop with <c>SIGTERM</c>
        /// </summary>
        public void Terminate()
        {
            using Process signal = Process.Start("kill", ["-TERM", this._player!.Id.ToString()]);

            signal.WaitForExit();
        }

        /// <summary>
        /// Reads the control lane until the player closes it
        /// </summary>
        /// <returns>The status of the close</returns>
        public WebSocketCloseStatus? ReadClose()
        {
            return this._control!.ReadClose();
        }

        /// <summary>
        /// Waits for the player to exit
        /// </summary>
        /// <returns>Its exit code</returns>
        public int WaitForExit()
        {
            Assert.True(this._player!.WaitForExit(10_000), "the player did not exit");
            this._player.WaitForExit();
            return this._player.ExitCode;
        }

        /// <summary>
        /// Asks the player in the process of the tests to stop
        /// </summary>
        /// <param name="wait">How long it has</param>
        /// <returns>Whether it stopped</returns>
        public bool StopEmbedded(TimeSpan wait)
        {
            Shutdown.Request();
            return this._embedded!.Join(wait);
        }

        /// <summary>
        /// Stops the player and the listeners
        /// </summary>
        public void Dispose()
        {
            bool stopped = true;

            this.Disconnect();
            if (this._embedded is not null)
            {
                // The player stops once its output takes the batch it holds
                this._devices!.Current.Holds = false;
                stopped = this.StopEmbedded(TimeSpan.FromSeconds(10));
                Shutdown.Clear();
            }
            if (this._player is { HasExited: false })
            {
                if (OperatingSystem.IsWindows())
                {
                    this._player.Kill();
                }
                else
                {
                    this.Terminate();
                }
                if (!this._player.WaitForExit(10_000))
                    this._player.Kill();
            }
            this._draining.Set();
            this._drain.Wait(10_000);
            this._draining.Dispose();
            this._player?.Dispose();
            this._listener.Stop();
            Directory.Delete(this._state, true);
            Assert.True(stopped, "the player did not stop");
        }

        #endregion

        #region Private methods

        /// <summary>
        /// Reads stdout until it closes, while <see cref="_draining"/> is set
        /// </summary>
        private void Drain()
        {
            byte[] buffer = new byte[64 * 1024];
            Stream output = this._player!.StandardOutput.BaseStream;

            while (true)
            {
                int read;

                this._draining.Wait();
                read = output.Read(buffer, 0, buffer.Length);
                if (read == 0)
                    return;
                Interlocked.Add(ref this._audible, buffer.AsSpan(0, read).Length - buffer.AsSpan(0, read).Count((byte)0));
                Interlocked.Add(ref this._written, read);
            }
        }

        /// <summary>
        /// Accepts the upgrade of a lane within 10 s, which must be for <paramref name="path"/>
        /// </summary>
        /// <param name="path">The path of the lane</param>
        /// <returns>The lane</returns>
        private Lane Accept(string path)
        {
            Socket socket = Lane.AcceptSocket(this._listener, () => this.Errors);
            Dictionary<string, string> headers = Lane.ReadUpgrade(socket, out string requested);

            Assert.Equal(path, requested);
            Assert.False(headers.ContainsKey("cookie"));
            return Lane.Upgrade(socket, headers);
        }

        /// <summary>
        /// The next control message of the control lane
        /// </summary>
        /// <returns>The message</returns>
        private ControlMessage Read()
        {
            while (true)
            {
                ControlMessage message = this.Receive();

                if (message is not ControlMessage.LogLines)
                    return message;
            }
        }

        /// <summary>
        /// The next message of the control lane; the lines of a <c>LogLines</c> are kept for <see cref="ExpectLog"/>
        /// </summary>
        /// <returns>The message</returns>
        private ControlMessage Receive()
        {
            DecodedFrame frame;

            Assert.True(Stopwatch.GetTimestamp() < this._deadline, "the expected message did not come within 10 s");
            frame = this._control!.Read();

            Assert.Equal(FrameKind.Control, frame.Kind);
            if (frame.Control is ControlMessage.LogLines lines)
            {
                Assert.Equal(s_session, lines.Session);
                this._logs.AddRange(lines.Lines.AsSpan().ToArray());
            }
            return frame.Control!;
        }

        /// <summary>
        /// The next control message of the control lane, with the heartbeats of the player answered and skipped
        /// </summary>
        /// <returns>The message</returns>
        private ControlMessage ReadAnswered()
        {
            while (true)
            {
                ControlMessage message = this.Read();

                if (message is ControlMessage.Heartbeat beat)
                {
                    this.Send(beat);
                    continue;
                }
                return message;
            }
        }

        /// <summary>
        /// Writes <paramref name="message"/> on <paramref name="lane"/>
        /// </summary>
        /// <param name="lane">The lane</param>
        /// <param name="message">The message</param>
        private void Transmit(Lane lane, ControlMessage message)
        {
            ArrayBufferWriter<byte> frame = new ArrayBufferWriter<byte>();

            this._writer.WriteControl(message, frame);
            lane.Send(frame.WrittenSpan);
        }

        #endregion

        #region Properties

        /// <summary>
        /// Where the player connects, as <c>-w</c> takes it
        /// </summary>
        private string Address => $"127.0.0.1:{((IPEndPoint)this._listener.LocalEndpoint).Port}";

        /// <summary>
        /// The formats the player declared at the last configuration
        /// </summary>
        public Capabilities? Capabilities { get; private set; }

        /// <summary>
        /// The information the player declared at the last configuration
        /// </summary>
        public PlayerInfo? Info { get; private set; }

        /// <summary>
        /// What the player wrote to stderr, or the log of the player that runs in the process of the tests
        /// </summary>
        public string Errors
        {
            get
            {
                lock (this._errors)
                    return this._errors.ToString();
            }
        }

        #endregion
    }

    /// <summary>
    /// The devices of a backend of this system that follows its default: the listed one, which is
    /// <see cref="Current"/> whoever asks for it
    /// </summary>
    private sealed class FakeDevices : IOutputDevices, IOutputDevice
    {
        #region Public methods

        /// <summary>
        /// A read that finds PCM at <paramref name="rates"/>
        /// </summary>
        /// <param name="rates">The rates, none for a device that takes no PCM</param>
        /// <returns>The read</returns>
        public static DeviceQuery Pcm(params uint[] rates) => new DeviceQuery(
            null, null, rates.Length == 0 ? [] : [new Support(SupportKind.Pcm, (uint)PcmFormat.S32Le, Access.Any, rates, 0, 0)], false, null, null);

        /// <summary>
        /// A device that takes 44.1 kHz at 32 bits and 48 kHz at 16 and 32 bits, and has a volume control
        /// </summary>
        /// <param name="id">Its id</param>
        /// <param name="level">The gain its volume control holds</param>
        /// <returns>The device</returns>
        public static NativeOwnerTests.FakeDevice Dac(string id, int level) => new NativeOwnerTests.FakeDevice(false)
        {
            Read = new DeviceQuery(
                id, null,
                [
                    new Support(SupportKind.Pcm, (uint)PcmFormat.S32Le, Access.Any, [44_100, 48_000], 0, 0),
                    new Support(SupportKind.Pcm, (uint)PcmFormat.S16Le, Access.Any, [48_000], 0, 0),
                ], true, null, null),
            Level = level, Plays = true,
        };

        /// <inheritdoc/>
        public IReadOnlyList<Device> List() => [new Device(NativeOutput.Backends[0], "dac", "DAC", null)];

        /// <inheritdoc/>
        public IOutputDevice Device(LuxHPA.Output.OutputConfig config) => this;

        /// <inheritdoc/>
        public OutputFailure? Query(out DeviceQuery? query) => this.Current.Query(out query);

        /// <inheritdoc/>
        public OutputFailure? Open(OutputRequest request, out IAudioOutput? output) => this.Current.Open(request, out output);

        /// <summary>
        /// Waits up to 10 s for the player to read the device <paramref name="reads"/> times
        /// </summary>
        /// <param name="reads">The reads</param>
        public void WaitForReads(int reads)
        {
            Assert.True(SpinWait.SpinUntil(() => this.Current.Reads >= reads, 10_000), "the player did not read the device again");
        }

        #endregion

        #region Properties

        /// <summary>
        /// An output configuration on the listed device
        /// </summary>
        public static OutputConfig Output => Stdout() with
        {
            Device = new DeviceRef { Backend = DeviceService.Wire(NativeOutput.Backends[0])!, Id = "dac" },
        };

        /// <summary>
        /// An output configuration on the default of the system, with hardware volume
        /// </summary>
        public static OutputConfig Default => Output with
        {
            Device = new DeviceRef { Backend = Output.Device.Backend }, Volume = VolumeControl.Hardware,
        };

        /// <summary>
        /// Whether the backend follows the default of the system: Core Audio and WASAPI
        /// </summary>
        public static bool FollowsDefault => NativeOutput.Backends[0] is Backend.CoreAudio or Backend.Wasapi;

        /// <summary>
        /// A low gain
        /// </summary>
        public static int Quiet => ProtocolLimits.UnityGainQ16_16 / 1000;

        /// <summary>
        /// The device behind the listed one and behind the default of the system
        /// </summary>
        public NativeOwnerTests.FakeDevice Current { get; set; } = new NativeOwnerTests.FakeDevice(false);

        #endregion
    }

    /// <summary>
    /// The server side of a lane: a WebSocket on a connection accepted on loopback, whose frames are read within 10 s
    /// </summary>
    private sealed class Lane : IDisposable
    {
        #region Constants

        /// <summary>The GUID the server appends to the key of an upgrade to answer it</summary>
        private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

        #endregion

        #region Fields

        /// <summary>The connection of the lane</summary>
        private readonly Socket _socket;

        /// <summary>The WebSocket of the lane, one message for each write</summary>
        private readonly WebSocketStream _stream;

        /// <summary>Carries what the WebSocket received to the reader</summary>
        private readonly Pipe _pipe = new Pipe();

        /// <summary>Decodes the frames out of the pipe</summary>
        private readonly FrameReader _reader;

        #endregion

        #region Constructor

        /// <summary>
        /// The lane on <paramref name="socket"/>, upgraded
        /// </summary>
        /// <param name="socket">The connection</param>
        private Lane(Socket socket)
        {
            WebSocket webSocket = WebSocket.CreateFromStream(new NetworkStream(socket),
                new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });

            this._socket = socket;
            this._stream = WebSocketStream.Create(webSocket, WebSocketMessageType.Binary, ownsWebSocket: true);
            this._reader = new FrameReader(this._pipe.Reader);
        }

        #endregion

        #region Public methods

        /// <summary>
        /// Accepts a connection on <paramref name="listener"/> within 10 s
        /// </summary>
        /// <param name="listener">The listener</param>
        /// <param name="errors">What the player wrote to stderr, for a connection that does not come</param>
        /// <returns>The connection</returns>
        public static Socket AcceptSocket(TcpListener listener, Func<string> errors)
        {
            Task<Socket> accepted = listener.AcceptSocketAsync();

            Assert.True(accepted.Wait(10_000), $"the player did not connect: {errors()}");
            accepted.Result.ReceiveTimeout = 10_000;
            return accepted.Result;
        }

        /// <summary>
        /// Reads the upgrade request of <paramref name="socket"/>
        /// </summary>
        /// <param name="socket">The connection</param>
        /// <param name="path">The path requested</param>
        /// <returns>The headers, by lowercase name</returns>
        public static Dictionary<string, string> ReadUpgrade(Socket socket, out string path)
        {
            byte[] buffer = new byte[16 * 1024];
            int length = 0;
            string[] lines;
            Dictionary<string, string> headers = new Dictionary<string, string>();

            // The client sends nothing after the request until the answer
            while (!Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n"))
            {
                int received = socket.Receive(buffer, length, buffer.Length - length, SocketFlags.None);

                Assert.True(received > 0, "the player closed the connection during the upgrade");
                length += received;
            }
            lines = Encoding.ASCII.GetString(buffer, 0, length).Split("\r\n");
            path = lines[0].Split(' ')[1];
            foreach (string line in lines.Skip(1).TakeWhile(line => line.Length > 0))
            {
                int colon = line.IndexOf(':');

                headers[line.Substring(0, colon).Trim().ToLowerInvariant()] = line.Substring(colon + 1).Trim();
            }
            return headers;
        }

        /// <summary>
        /// Accepts the upgrade whose <paramref name="headers"/> were read on <paramref name="socket"/>
        /// </summary>
        /// <param name="socket">The connection</param>
        /// <param name="headers">The headers of the upgrade</param>
        /// <returns>The lane</returns>
        public static Lane Upgrade(Socket socket, Dictionary<string, string> headers)
        {
            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(headers["sec-websocket-key"] + WebSocketGuid)));

            socket.Send(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
            return new Lane(socket);
        }

        /// <summary>
        /// The next frame, within 10 s
        /// </summary>
        /// <returns>The frame</returns>
        public DecodedFrame Read()
        {
            while (true)
            {
                Task<int> receiving;

                if (this._reader.TryRead(out DecodedFrame? frame))
                {
                    Assert.True(frame.HasValue, "the player closed the lane");
                    return frame.Value;
                }
                receiving = this._stream.ReadAsync(this._pipe.Writer.GetMemory(64 * 1024)).AsTask();
                Assert.True(receiving.Wait(10_000), "nothing arrived on the lane within 10 s");
                if (receiving.Result == 0)
                {
                    this._pipe.Writer.Complete();
                    continue;
                }
                this._pipe.Writer.Advance(receiving.Result);
                this._pipe.Writer.FlushAsync().AsTask().Wait();
            }
        }

        /// <summary>
        /// Drops what is still to read until the player closes the lane, each read within 10 s
        /// </summary>
        /// <returns>The status of the close</returns>
        public WebSocketCloseStatus? ReadClose()
        {
            byte[] dropped = new byte[4096];
            Task<int> receiving;

            do
            {
                receiving = this._stream.ReadAsync(dropped).AsTask();
                Assert.True(receiving.Wait(10_000), "the player did not close the lane within 10 s");
            }
            while (receiving.Result > 0);
            return this._stream.WebSocket.CloseStatus;
        }

        /// <summary>
        /// Sends <paramref name="bytes"/> as one message
        /// </summary>
        /// <param name="bytes">The frames</param>
        public void Send(ReadOnlySpan<byte> bytes)
        {
            this._stream.Write(bytes);
        }

        /// <summary>
        /// Drops the connection without a close, as a connection that breaks
        /// </summary>
        public void Dispose()
        {
            this._socket.Dispose();
        }

        #endregion
    }

    #endregion
}
