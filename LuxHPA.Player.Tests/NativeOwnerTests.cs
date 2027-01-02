// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.App;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Player.Outputs;
using LuxHPA.Protocol;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The native output owner over a fake output: the PCM lifecycle without a device, the
/// open error of an invalid device, a lost output, a flush of the ring, the batches one turn writes and the
/// content that comes late
/// </summary>
[Collection(PlayingStreamCollection)]
public sealed class NativeOwnerTests
{
    #region Constants

    /// <summary>
    /// The collection of the tests that open outputs, which publish to the process-wide <see cref="PlayingStream"/>
    /// one at a time
    /// </summary>
    public const string PlayingStreamCollection = "PlayingStream";

    #endregion

    #region Public methods

    /// <summary>
    /// Open, start, stop, reopen, restart and shutdown of a PCM output run on a fake device, the executor coming back at each stop
    /// </summary>
    [Fact]
    public void FakeOutputRunsPcmLifecycleWithoutDevice()
    {
        WithFixture(false, (owner, ports, _, control, parked) =>
        {
            AssertOpened(OpenedEvent(owner, ports));
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));

            AudioPositionSnapshot snapshot = Accepted(owner, ports);
            Assert.Equal(TestSupport.PcmBinding(), snapshot.Committed.Binding);
            Assert.Equal(1UL, snapshot.Committed.Content.Count);
            Assert.True(snapshot.Committed.AcceptedTransport.Count >= 1);
            Assert.NotNull(snapshot.Clock);

            Assert.True(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Stop)));
            TestSupport.Step(owner);
            TestSupport.Step(owner);
            Parked returned = ParkedEvent(ports, false);
            Assert.Equal(1UL, returned.PositionSnapshot().Committed.AcceptedTransport.Count);
            TestSupport.Step(owner);
            Assert.Equal(EndpointEventKind.Closed, ports.Poll()?.Kind);

            AssertOpened(OpenedEvent(owner, ports));
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, returned))));
            TestSupport.Step(owner);

            Assert.True(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Shutdown)));
            TestSupport.Step(owner);
            TestSupport.Step(owner);
            TestSupport.Step(owner);
            ports.Abort();
            ParkedEvent(ports, false);
            TestSupport.Step(owner);
            Assert.Equal(EndpointEventKind.Closed, ports.Poll()?.Kind);
            TestSupport.Step(owner);
            Assert.Equal(EndpointEventKind.Stopped, ports.Poll()?.Kind);
            Assert.False(TestSupport.Step(owner));
            Assert.Null(ports.Poll());
        });
    }

    /// <summary>
    /// A device that refuses the open reports a failure that does not reopen, and the owner still shuts down
    /// </summary>
    [Fact]
    public void InvalidDeviceReportsOpenErrorWithoutRebindingConfig()
    {
        WithFixture(true, (owner, ports, _, _, _) =>
        {
            EndpointEvent opened = OpenedEvent(owner, ports);
            Assert.Equal(EndpointErrorKind.Native, opened.Failure?.Kind);
            Assert.False(opened.Failure!.Value.Reopens);
            Assert.True(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Shutdown)));
            TestSupport.Step(owner);
            TestSupport.Step(owner);
            Assert.Equal(EndpointEventKind.Closed, ports.Poll()?.Kind);
            TestSupport.Step(owner);
            Assert.Equal(EndpointEventKind.Stopped, ports.Poll()?.Kind);
            Assert.False(TestSupport.Step(owner));
        });
    }

    /// <summary>
    /// ASIO holds two driver buffers of content before starting: its periods, of a ring of several
    /// </summary>
    [Fact]
    public void AsioStartsOnTwoDriverBuffers()
    {
        WithFixture(false, (owner, ports, _, _, _) =>
        {
            EndpointEvent opened = OpenedEvent(owner, ports);
            Assert.Null(opened.Failure);
            Assert.Equal(OutputFrames.Pcm(new PcmFrames(2 * FakeOutput.PeriodFrames)), opened.Opened!.StartFrames);
        }, backend: OutputTarget.Asio);
    }

    /// <summary>
    /// Every backend but ASIO holds two device buffers of content before starting or resuming
    /// </summary>
    /// <param name="backend">The backend</param>
    [Theory]
    [InlineData(OutputTarget.Alsa)]
    [InlineData(OutputTarget.Android)]
    [InlineData(OutputTarget.Oss)]
    [InlineData(OutputTarget.Wasapi)]
    [InlineData(OutputTarget.CoreAudio)]
    public void OutputsStartOnTwoDeviceBuffers(OutputTarget backend)
    {
        WithFixture(false, (owner, ports, _, _, _) =>
        {
            EndpointEvent opened = OpenedEvent(owner, ports);
            Assert.Null(opened.Failure);
            Assert.Equal(OutputFrames.Pcm(new PcmFrames(2 * FakeOutput.BufferFrames)), opened.Opened!.StartFrames);
        }, backend: backend);
    }

    /// <summary>
    /// An output lost while it plays closes and returns the executor with a failure that reopens
    /// </summary>
    [Fact]
    public void LostOutputParksWithAFailureThatReopens()
    {
        WithFixture(false, (owner, ports, device, control, parked) =>
        {
            AssertOpened(OpenedEvent(owner, ports));
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            Accepted(owner, ports);

            device.Last!.LostStatus = OutputStatus.Lost;
            TestSupport.Step(owner);
            TestSupport.Step(owner);
            EndpointEvent? lost = ports.Poll();
            Assert.Equal(EndpointEventKind.Parked, lost?.Kind);
            Assert.True(lost!.Value.Failure!.Value.Reopens);
            Assert.Equal("the device is gone", lost.Value.Failure.Value.ToString());
            Assert.True(device.Last.Disposed);
            Assert.Equal(1UL, lost.Value.Executor.PositionSnapshot().Committed.AcceptedTransport.Count);
        });
    }

    /// <summary>
    /// Once warm, the playback turns allocate nothing
    /// </summary>
    [Fact]
    public void SteadyStateFeedAllocatesNothingOnceWarm()
    {
        WithFixture(false, (owner, ports, device, control, parked) =>
        {
            AssertOpened(OpenedEvent(owner, ports));
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            Accepted(owner, ports);
            FakeOutput output = device.Last!;
            ulong written = output.Written;
            Assert.True(written >= 1);

            ulong nanoseconds = 0UL;
            for (int index = 0; index < 8; index++)
            {
                output.Play(2);
                Assert.Null(owner.Step(new MonotonicTime(nanoseconds += 1_000_000), out _));
                ports.Position();
            }
            EndpointError? failure = null;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int index = 0; index < 64; index++)
            {
                output.Play(2);
                failure ??= owner.Step(new MonotonicTime(nanoseconds += 1_000_000), out _);
                ports.Position();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Null(failure);
            Assert.Equal(0, allocated);
            Assert.True(output.Written > written);
        });
    }

    /// <summary>
    /// A playback turn reads the status, the clock and the free frames once and writes once, in one turn of the ring
    /// </summary>
    [Fact]
    public void PlaybackTurnCallsTheLibraryOnceForStatusAndClock()
    {
        WithFixture(false, (owner, ports, device, control, parked) =>
        {
            AssertOpened(OpenedEvent(owner, ports));
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            Accepted(owner, ports);
            FakeOutput output = device.Last!;
            ulong nanoseconds = 0UL;
            for (int index = 0; index < 8; index++)
            {
                output.Play(2);
                Assert.Null(owner.Step(new MonotonicTime(nanoseconds += 1_000_000), out _));
                ports.Position();
            }
            // Each turn reads the status, the clock and the free frames once, and writes once, in one turn of the
            // ring
            ulong calls = output.Calls;
            ulong turns = output.Turns;
            for (int index = 0; index < 16; index++)
            {
                output.Play(2);
                Assert.Null(owner.Step(new MonotonicTime(nanoseconds += 1_000_000), out _));
                ports.Position();
            }
            Assert.Equal(16UL * 4, output.Calls - calls);
            Assert.Equal(16UL, output.Turns - turns);
        });
    }

    /// <summary>
    /// One playback turn writes every batch that fits in the free frames, in one turn of the ring
    /// </summary>
    [Fact]
    public void PlaybackTurnWritesEveryBatchThatFitsInOneTurnOfTheRing()
    {
        WithFixture(false, (owner, ports, device, control, parked) =>
        {
            AssertOpened(OpenedEvent(owner, ports));
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            FakeOutput output = device.Last!;
            // The renderer prepares one frame per batch: the four frames of content take four writes
            for (int index = 0; index < 16 && output.Writes == 0; index++)
            {
                ulong turns = output.Turns;
                TestSupport.Step(owner);
                if (output.Writes != 0)
                {
                    Assert.Equal(1UL, output.Turns - turns);
                    Assert.Equal(4UL, output.Writes);
                    Assert.Equal(4UL, output.Written);
                }
            }
            Assert.Equal(4UL, output.Writes);
        }, 4);
    }

    /// <summary>
    /// Content that comes late plays out of a ring that still holds two periods, as deep as the device buffer or
    /// deeper, with no silence and no gap
    /// </summary>
    /// <param name="ringFrames">The frames of the ring</param>
    [Theory]
    [InlineData(FakeOutput.BufferFrames)]
    [InlineData(2 * FakeOutput.BufferFrames)]
    public void LateContentPlaysOutOfTheRingWithoutSilenceOrGap(ulong ringFrames)
    {
        WithStream(false, (owner, ports, device, control, parked, source) =>
        {
            device.RingFrames = ringFrames;
            AssertOpened(OpenedEvent(owner, ports));
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            FakeOutput output = device.Last!;
            for (int index = 0; index < 16 && output.Written < 4; index++)
                TestSupport.Step(owner);
            Assert.Equal(4UL, output.Written);
            // The ring holds two periods: the turns wait for the content, with no silence
            for (int index = 0; index < 8; index++)
                TestSupport.Step(owner);
            Assert.Equal(4UL, output.Written);

            source.Publish(2);
            for (int index = 0; index < 16 && output.Written < 6; index++)
                TestSupport.Step(owner);
            Assert.Equal(6UL, output.Written);
            Assert.Equal(0UL, source.Storage.Underruns.Count);
        }, 4);
    }

    /// <summary>
    /// Silence fills a ring that holds less than two periods while the content is late, and counts one gap
    /// </summary>
    [Fact]
    public void SilenceFillsARingThatRunsLowAndCountsOneGap()
    {
        WithStream(false, (owner, ports, device, control, parked, source) =>
        {
            AssertOpened(OpenedEvent(owner, ports));
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            FakeOutput output = device.Last!;
            for (int index = 0; index < 16 && output.Written < 4; index++)
                TestSupport.Step(owner);
            Assert.Equal(4UL, output.Written);
            // Less than two periods left: silence goes in while the content is late
            output.Play(3);
            for (int index = 0; index < 4; index++)
                TestSupport.Step(owner);
            Assert.True(output.Written > 4);
            Assert.Equal(0UL, source.Storage.Underruns.Count);

            ulong silence = output.Written;
            output.Play(FakeOutput.BufferFrames);
            source.Publish(2);
            for (int index = 0; index < 16 && output.Written < silence + 2; index++)
                TestSupport.Step(owner);
            Assert.Equal(1UL, source.Storage.Underruns.Count);
        }, 4);
    }

    /// <summary>
    /// Before a change of format the output closes once the device has played what the ring held, with no underrun
    /// counted meanwhile, or reopens after 2 s
    /// </summary>
    /// <param name="plays">Whether the device plays the ring</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFormatChangeOnAlsaWaitsForTheRingToPlay(bool plays)
    {
        WithStream(false, (owner, ports, device, control, parked, source) =>
        {
            AssertOpened(OpenedEvent(owner, ports));
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            FakeOutput output = device.Last!;
            source.Next(44_100);
            for (int index = 0; index < 16 && output.Written < 4; index++)
                TestSupport.Step(owner);
            Assert.Equal(4UL, output.Written);
            Assert.True(output.Playing);
            for (int index = 0; index < 4; index++)
                TestSupport.Step(owner);
            Assert.False(output.Playing);
            Assert.False(output.Disposed);

            if (plays)
                output.Play(FakeOutput.BufferFrames);
            Assert.Null(owner.Step(new MonotonicTime(plays ? 0UL : 2_000_000_000UL), out _));
            EndpointEvent? change = null;
            for (int index = 0; index < 4 && change is null; index++)
            {
                TestSupport.Step(owner);
                change = ports.Poll();
            }
            Assert.Equal(EndpointEventKind.Parked, change?.Kind);
            Assert.True(output.Disposed);
            Assert.Equal(!plays, change!.Value.Failure is { Reopens: true });
        }, 4);
    }

    /// <summary>
    /// DoP content of the renderer goes into the ring in the DoP format of the output, left-aligned in 32 bits with its
    /// markers
    /// </summary>
    [Fact]
    public void DopContentGoesIntoTheRingInTheFormatOfTheOutput()
    {
        StdoutTests.WithRenderer(StdoutTests.DopLayout, StdoutTests.DopBinding(), true, false, (control, parked) =>
        {
            FakeDevice device = new FakeDevice(false);
            NativeOwner owner = Owner(device, OutputTarget.Alsa, out EndpointPorts ports);
            Assert.Null(TestSupport.OpenOutput(owner, ports, StdoutTests.DopBinding()).Failure);
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            FakeOutput output = device.Last!;
            for (int index = 0; index < 16 && output.Written < 2; index++)
                TestSupport.Step(owner);
            Assert.Equal(
                new byte[]
                {
                    0x00, 0x49, 0xd3, 0x05, 0x00, 0xb1, 0x2c, 0x05, 0x00, 0x69, 0x69, 0xfa, 0x00, 0x69, 0x69, 0xfa,
                },
                output.Start.AsSpan(0, 16).ToArray());
        });
    }

    /// <summary>
    /// The playing stream changes when the output opens, closes or counts new underruns, and only then
    /// </summary>
    [Fact]
    public void PlayingStreamChangesOnOpenCloseAndNewUnderrunsOnly()
    {
        List<PlayerStream?> changes = new List<PlayerStream?>();

        PlayingStream.Changed = changes.Add;
        try
        {
            WithFixture(false, (owner, ports, device, control, parked) =>
            {
                AssertOpened(OpenedEvent(owner, ports));
                Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
                Accepted(owner, ports);
                FakeOutput output = device.Last!;
                Assert.Single(changes);
                Assert.Equal(0UL, changes[0]!.Underruns);

                output.Underruns = 3;
                for (int index = 0; index < 4; index++)
                {
                    output.Play(2);
                    TestSupport.Step(owner);
                    ports.Position();
                }
                Assert.Equal(2, changes.Count);
                Assert.Equal(3UL, changes[1]!.Underruns);
                PlayerStream? stream = PlayingStream.Read();
                Assert.Same(changes[1], stream);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int index = 0; index < 64; index++)
                    stream = PlayingStream.Read();
                Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
                Assert.Same(changes[1], stream);

                Assert.True(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Stop)));
                TestSupport.Step(owner);
                TestSupport.Step(owner);
                ParkedEvent(ports, false);
                Assert.True(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Shutdown)));
                for (int index = 0; index < 4; index++)
                    TestSupport.Step(owner);
                Assert.Equal(3, changes.Count);
                Assert.Null(changes[2]);
                Assert.Null(PlayingStream.Read());
            });
        }
        finally
        {
            PlayingStream.Changed = null;
        }
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Runs <paramref name="test"/> on an owner over a fake device and a renderer that holds
    /// <paramref name="frames"/> frames of finished content
    /// </summary>
    /// <param name="refuses">Whether the device refuses every open</param>
    /// <param name="test">The test</param>
    /// <param name="frames">The frames of content</param>
    /// <param name="backend">The backend the owner drives</param>
    internal static void WithFixture(bool refuses, Fixture test, int frames = 1, OutputTarget backend = OutputTarget.Alsa) =>
        WithStream(refuses, (owner, ports, device, control, parked, _) => test(owner, ports, device, control, parked), frames, true, backend);

    /// <summary>
    /// Runs <paramref name="test"/> on an owner over a fake device and a renderer that holds
    /// <paramref name="frames"/> frames of content, finished before the test when <paramref name="finish"/>
    /// </summary>
    /// <param name="refuses">Whether the device refuses every open</param>
    /// <param name="test">The test</param>
    /// <param name="frames">The frames of content</param>
    /// <param name="finish">Whether the content is finished before the test</param>
    /// <param name="backend">The backend the owner drives</param>
    private static void WithStream(
        bool refuses, StreamFixture test, int frames, bool finish = false, OutputTarget backend = OutputTarget.Alsa)
    {
        Assert.Null(new PoolLayout(
            new SlotCount(2), new StorageBytes(32), new SegmentCount(2), new RecordCount(2), new RecordCount(8),
            new FactCount(2), new FactCount(2)).Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(32)), out RenderStorage? renderStorage));
        Assert.Null(ControlStorage.Create(new ControlLimits(new RecordCount(1), new RecordCount(8)), out ControlStorage? controlStorage));
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        Assert.Null(ValidBits.Create(32, out ValidBits bits));
        Assert.Null(ledger.TryAdmit(
            new SegmentDescriptor(
                new SegmentId(1), new PlaybackEpoch(1), new CanonicalPcmFormat(rate, bits)),
            out AdmissionTicket? ticket));
        Assert.Null(producer.Begin(ticket));
        PcmProducerLease lease = TestSupport.PcmLease(producer);
        CanonicalPcmFrame[] content = new CanonicalPcmFrame[frames];
        for (int index = 0; index < frames; index++)
            content[index] = new CanonicalPcmFrame(0x0102_0304 + index, -0x1122_3344 - index);
        Assert.True(lease.TryWriteFrames(new PcmFrames(0), content));
        Assert.Null(lease.Publish(new PcmFrames((ulong)frames)));
        if (finish)
            Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? renderer));
        Assert.Null(renderer.BindEndpoint(TestSupport.PcmBinding()));
        Assert.Null(controlStorage.Split().Wrap(renderer, out ControlOwner? control, out Parked parked));
        TestSupport.Release(control, parked);
        for (int index = 0; index < 4; index++)
        {
            if (parked.Service(out _) is not null)
                break;
        }
        FakeDevice device = new FakeDevice(refuses);
        NativeOwner owner = Owner(device, backend, out EndpointPorts ports);
        test(owner, ports, device, control, parked, new Source(ledger, producer, renderStorage));
        if (!finish)
            Assert.Null(producer.Finish(ProductionOutcome.Complete));
        // The renderer is dropped with the fixture, wherever its executor ended up
        parked.Dispose();
        Assert.Null(renderStorage.RecoverTimelineNonRt(parts.Receiver));
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// An owner over <paramref name="device"/> that writes at most 8 frames a batch
    /// </summary>
    /// <param name="device">The device to open</param>
    /// <param name="backend">The backend the owner drives</param>
    /// <param name="ports">The ports of the owner</param>
    /// <returns>The owner</returns>
    private static NativeOwner Owner(FakeDevice device, OutputTarget backend, out EndpointPorts ports) =>
        new NativeOwner(
            device, new NativeRequests((uint)PcmFormat.S32Le, DsdFormat.DopS32LeftLe, Access.Shared, VolumeMode.Software, backend),
            new NativeLimits(8, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(2)), () => { }, out ports);

    /// <summary>
    /// Opens the output of <paramref name="owner"/> at the binding of the tests
    /// </summary>
    /// <param name="owner">The owner</param>
    /// <param name="ports">The ports of the owner</param>
    /// <returns>The answer of the owner</returns>
    private static EndpointEvent OpenedEvent(NativeOwner owner, EndpointPorts ports) =>
        TestSupport.OpenOutput(owner, ports, TestSupport.PcmBinding());

    /// <summary>
    /// Takes the Parked event, with a failure when <paramref name="failed"/>
    /// </summary>
    /// <param name="ports">The ports of the owner</param>
    /// <param name="failed">Whether the event carries a failure</param>
    /// <returns>The returned executor</returns>
    private static Parked ParkedEvent(EndpointPorts ports, bool failed)
    {
        EndpointEvent? parked = ports.Poll();
        Assert.Equal(EndpointEventKind.Parked, parked?.Kind);
        Assert.Equal(failed, parked!.Value.Failure is not null);
        return parked.Value.Executor;
    }

    /// <summary>
    /// Checks that <paramref name="opened"/> reports the fake output opened at the binding of the tests
    /// </summary>
    /// <param name="opened">The Opened event</param>
    private static void AssertOpened(EndpointEvent opened)
    {
        Assert.Null(opened.Failure);
        Assert.Equal(TestSupport.PcmBinding(), opened.Opened!.Binding);
        Assert.Equal(OutputFrames.Pcm(new PcmFrames(2 * FakeOutput.BufferFrames)), opened.Opened.StartFrames);
        Assert.True(opened.Opened.Native!.BufferFrames >= opened.Opened.Native.PeriodFrames);
    }

    /// <summary>
    /// Turns until the owner publishes a position that accepted the first frame
    /// </summary>
    /// <param name="owner">The owner</param>
    /// <param name="ports">The ports of the owner</param>
    /// <returns>The position</returns>
    private static AudioPositionSnapshot Accepted(NativeOwner owner, EndpointPorts ports)
    {
        for (int index = 0; index < 16; index++)
        {
            TestSupport.Step(owner);
            if (ports.Position() is { } sample && sample.Position.Committed.AcceptedTransport.Count >= 1)
                return sample.Position;
        }
        Assert.Fail("the output must accept the known PCM prefix");
        return default;
    }

    #endregion

    #region Nested types

    /// <summary>
    /// An output with a ring of <see cref="FakeDevice.RingFrames"/> frames that plays when a test says so, or by itself
    /// with <see cref="FakeDevice.Plays"/>
    /// </summary>
    internal sealed class FakeOutput : IAudioOutput, IOutputRing
    {
        #region Constants

        /// <summary>
        /// The frames of the buffer of the device
        /// </summary>
        public const ulong BufferFrames = 8;

        /// <summary>
        /// The frames of a period
        /// </summary>
        public const ulong PeriodFrames = 2;

        #endregion

        #region Fields

        /// <summary>
        /// The device of the output
        /// </summary>
        private readonly FakeDevice _device;

        /// <summary>
        /// The frames in the ring
        /// </summary>
        private ulong _queued;

        /// <summary>
        /// The frames the device presented
        /// </summary>
        private ulong _presented;

        #endregion

        #region Constructor

        /// <summary>
        /// An output of <paramref name="device"/> open as <paramref name="request"/> asks
        /// </summary>
        public FakeOutput(FakeDevice device, OutputRequest request)
        {
            ulong width = request.Kind == SampleKind.Pcm
                ? ((PcmFormat)request.Format).SampleBytes.Value
                : ((DsdFormat)request.Format).SampleBytes;

            this._device = device;
            this.Opened = new OpenedOutput(
                1, BufferFrames, PeriodFrames, request.Kind, request.Format, (uint)width * 2, Access.Shared, false, 0,
                true, null, 0);
        }

        #endregion

        #region Public methods

        /// <inheritdoc/>
        public RingTurn Begin()
        {
            this.Turns++;
            return new RingTurn(this);
        }

        /// <inheritdoc/>
        public ulong Write(ReadOnlySpan<byte> frames)
        {
            this.Calls++;
            this.Writes++;
            if (this._device.Holds)
            {
                this.Blocked = true;
                return 0;
            }
            ulong taken = Math.Min((ulong)frames.Length / this.Opened.FrameBytes, this.Free);
            this._queued += taken;
            int start = (int)Math.Min(this.Written * this.Opened.FrameBytes, (ulong)this.Start.Length);
            int copied = Math.Min((int)(taken * this.Opened.FrameBytes), this.Start.Length - start);
            frames.Slice(0, copied).CopyTo(this.Start.AsSpan(start));
            if (frames.ContainsAnyExcept((byte)0))
                this._device.Hear();
            this.Written += taken;
            return taken;
        }

        /// <summary>
        /// The device takes and presents <paramref name="frames"/> queued frames
        /// </summary>
        public void Play(ulong frames)
        {
            ulong played = Math.Min(frames, this._queued);
            this._queued -= played;
            this._presented += played;
        }

        /// <inheritdoc/>
        public OutputFailure? Status(out OutputState state)
        {
            this.Calls++;
            if (this._device.Plays)
                this.Play(BufferFrames);
            state = new OutputState(this._presented, 0, 0, 0, 0, this.Underruns, this.LostStatus, false, null, 0);
            return null;
        }

        /// <inheritdoc/>
        public OutputFailure? Lost() =>
            this.LostStatus == OutputStatus.Ok ? null : new OutputFailure(this.LostStatus, "the device is gone");

        /// <inheritdoc/>
        public OutputFailure? Flush()
        {
            this._queued = 0;
            this._presented = 0;
            return null;
        }

        /// <inheritdoc/>
        public OutputFailure? Drained(out bool drained)
        {
            drained = this._queued == 0;
            return null;
        }

        /// <inheritdoc/>
        public OutputFailure? SetPlaying(bool playing)
        {
            this.Playing = playing;
            return null;
        }

        /// <inheritdoc/>
        public OutputFailure? SetVolume(int leftGain, int rightGain, out HardwareLevel level)
        {
            level = default;
            if (this._device.Level is not { } held)
                return new OutputFailure(OutputStatus.Volume, "no control");
            if (this._device.Volume == VolumeAnswer.Fails)
                return new OutputFailure(OutputStatus.Native, "the control does not answer");
            if (this._device.Volume == VolumeAnswer.Takes)
                this._device.Level = held = Math.Max(leftGain, rightGain);
            level = new HardwareLevel(LevelKind.Steps, held, held, 0, ProtocolLimits.UnityGainQ16_16, false)
            {
                Refused = this._device.Volume == VolumeAnswer.Refuses,
            };
            return null;
        }

        /// <inheritdoc/>
        public void Dispose() => this.Disposed = true;

        #endregion

        #region Properties

        /// <inheritdoc/>
        public OpenedOutput Opened { get; }

        /// <summary>
        /// The frames written into the ring
        /// </summary>
        public ulong Written { get; private set; }

        /// <summary>
        /// The first bytes written into the ring
        /// </summary>
        public byte[] Start { get; } = new byte[64];

        /// <summary>
        /// Calls of the library a playback turn makes: free frames, clock, writes and
        /// status
        /// </summary>
        public ulong Calls { get; private set; }

        /// <summary>
        /// Writes into the ring
        /// </summary>
        public ulong Writes { get; private set; }

        /// <summary>
        /// Whether a write found the device holding its outputs: the renderer keeps that batch, and every control behind
        /// it, until the device takes frames again
        /// </summary>
        public bool Blocked { get; private set; }

        /// <summary>
        /// Turns of the ring the owner opened
        /// </summary>
        public ulong Turns { get; private set; }

        /// <summary>
        /// Whether the owner last said that the player plays
        /// </summary>
        public bool Playing { get; private set; }

        /// <summary>
        /// Underruns the status reports
        /// </summary>
        public ulong Underruns { get; set; }

        /// <summary>
        /// What the status reports as lost
        /// </summary>
        public OutputStatus LostStatus { get; set; } = OutputStatus.Ok;

        /// <summary>
        /// Whether the output was closed
        /// </summary>
        public bool Disposed { get; private set; }

        /// <inheritdoc/>
        public ulong Capacity => this._device.RingFrames;

        /// <inheritdoc/>
        public ulong Free
        {
            get
            {
                this.Calls++;
                return this.Capacity - this._queued;
            }
        }

        /// <inheritdoc/>
        public ulong NowNs
        {
            get
            {
                this.Calls++;
                return 0;
            }
        }

        #endregion
    }

    /// <summary>
    /// A device that opens a new <see cref="FakeOutput"/>, or refuses every open while
    /// <see cref="Refuses"/> holds
    /// </summary>
    internal sealed class FakeDevice : IOutputDevice
    {
        /// <summary>
        /// A device that refuses every open when <paramref name="refuses"/>
        /// </summary>
        public FakeDevice(bool refuses)
        {
            this.Refuses = refuses;
        }

        /// <summary>
        /// The output of the last open that succeeded
        /// </summary>
        public FakeOutput? Last { get; private set; }

        /// <summary>
        /// Whether every open is refused
        /// </summary>
        public bool Refuses { get; set; }

        /// <summary>
        /// The frames of the ring of its outputs
        /// </summary>
        public ulong RingFrames { get; set; } = FakeOutput.BufferFrames;

        /// <summary>
        /// The opens asked for, refused ones included
        /// </summary>
        public int Opens { get; private set; }

        /// <summary>
        /// What a read of the device finds, null while it does not read
        /// </summary>
        public DeviceQuery? Read { get; set; }

        /// <summary>
        /// The reads of the device
        /// </summary>
        public int Reads { get; private set; }

        /// <summary>
        /// Whether its outputs play what they hold at each status
        /// </summary>
        public bool Plays { get; set; }

        /// <summary>
        /// Whether its outputs take none of the frames written, whatever room they report
        /// </summary>
        public bool Holds { get; set; }

        /// <summary>
        /// The gain its volume control holds, null without a control
        /// </summary>
        public int? Level { get; set; }

        /// <summary>
        /// How its volume control answers a write
        /// </summary>
        public VolumeAnswer Volume { get; set; }

        /// <summary>
        /// The highest <see cref="Level"/> content was written at, null while none was
        /// </summary>
        public int? Heard { get; private set; }

        /// <summary>
        /// Content is written into the ring of an output
        /// </summary>
        public void Hear() => this.Heard = Math.Max(this.Heard ?? 0, this.Level ?? 0);

        /// <inheritdoc/>
        public OutputFailure? Query(out DeviceQuery? query)
        {
            query = this.Read;
            this.Reads++;
            return query is null ? new OutputFailure(OutputStatus.Lost, "the device is in use") : null;
        }

        /// <inheritdoc/>
        public OutputFailure? Open(OutputRequest request, out IAudioOutput? output)
        {
            output = null;
            this.Opens++;
            if (this.Refuses)
                return new OutputFailure(OutputStatus.Native, "no such device");
            this.Last = new FakeOutput(this, request);
            output = this.Last;
            return null;
        }
    }

    /// <summary>
    /// How the volume control of a device answers a write
    /// </summary>
    internal enum VolumeAnswer
    {
        /// <summary>
        /// It takes the level
        /// </summary>
        Takes,

        /// <summary>
        /// It rejects the level and reads back the one it held
        /// </summary>
        Refuses,

        /// <summary>
        /// The write fails with nothing read back
        /// </summary>
        Fails,
    }

    /// <summary>
    /// The producer of the stream the renderer plays, and the storage that counts its gaps
    /// </summary>
    /// <param name="Ledger">The ledger that admits the segments of the pool</param>
    /// <param name="Producer">The producer of the pool</param>
    /// <param name="Storage">The storage of the renderer</param>
    private sealed record Source(AdmissionLedger Ledger, PoolProducer Producer, RenderStorage Storage)
    {
        /// <summary>
        /// Publishes <paramref name="frames"/> more frames of content in a slot the renderer gave back
        /// </summary>
        public void Publish(int frames)
        {
            // The slot and the descriptor the renderer played come back first
            while (true)
            {
                ReclaimProgress reclaimed = this.Producer.ReclaimOne();
                if (!reclaimed.Slot && !reclaimed.Descriptor)
                    break;
            }
            PcmProducerLease lease = TestSupport.PcmLease(this.Producer);
            CanonicalPcmFrame[] content = new CanonicalPcmFrame[frames];
            for (int index = 0; index < frames; index++)
                content[index] = new CanonicalPcmFrame(0x0506_0708 + index, -0x5566_7788 - index);
            Assert.True(lease.TryWriteFrames(new PcmFrames(0), content));
            Assert.Null(lease.Publish(new PcmFrames((ulong)frames)));
        }

        /// <summary>
        /// Finishes the segment and begins one at <paramref name="rate"/>, with a frame of content
        /// </summary>
        public void Next(uint rate)
        {
            Assert.Null(this.Producer.Finish(ProductionOutcome.Complete));
            Assert.Null(SampleRate.Create(rate, out SampleRate next));
            Assert.Null(ValidBits.Create(32, out ValidBits bits));
            Assert.Null(this.Ledger.TryAdmit(
                new SegmentDescriptor(new SegmentId(2), new PlaybackEpoch(1), new CanonicalPcmFormat(next, bits)),
                out AdmissionTicket? ticket));
            Assert.Null(this.Producer.Begin(ticket));
            this.Publish(1);
        }
    }

    /// <summary>
    /// A test on an owner, its ports, its fake device, the owner of the controls and the parked executor
    /// </summary>
    internal delegate void Fixture(
        NativeOwner owner, EndpointPorts ports, FakeDevice device, ControlOwner control, Parked parked);

    /// <summary>
    /// A test as <see cref="Fixture"/>, with the source of the content
    /// </summary>
    private delegate void StreamFixture(
        NativeOwner owner, EndpointPorts ports, FakeDevice device, ControlOwner control, Parked parked, Source source);

    #endregion
}
