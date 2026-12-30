// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Player.Outputs;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The output coordinator between the engine and a native owner over a fake device: the power open and close, the
/// reopen of a lost output, the retry of an output that does not open and the clean shutdown
/// </summary>
[Collection(NativeOwnerTests.PlayingStreamCollection)]
public sealed class OutputCoordinatorTests
{
    #region Constants

    /// <summary>
    /// One millisecond, in nanoseconds
    /// </summary>
    private const ulong Millisecond = 1_000_000;

    /// <summary>
    /// The interval between two attempts to reopen the output, in nanoseconds
    /// </summary>
    private const ulong ReopenInterval = 5_000_000_000;

    #endregion

    #region Public methods

    /// <summary>
    /// A power open opens the device at the default binding and a power close closes it
    /// </summary>
    [Fact]
    public void PowerOpensAndClosesTheOutput()
    {
        WithHarness(false, harness =>
        {
            ulong now = Open(harness, Millisecond);

            Assert.Equal(1, harness.Device.Opens);
            Assert.Equal(Binding(), harness.Coordinator.Opened!.Binding);
            Assert.False(harness.Coordinator.OutputLost);
            Assert.False(harness.Coordinator.OutputWasLost);
            Assert.Null(harness.Coordinator.TakeNativeFailure());

            now = Close(harness, now);
            Assert.True(harness.Device.Last!.Disposed);
            Assert.Equal(1, harness.Device.Opens);
            Shutdown(harness, now);
        });
    }

    /// <summary>
    /// An output lost while it plays is reopened at once with the same binding, and stays marked as lost once
    /// </summary>
    [Fact]
    public void LostOutputReopensWithTheSameBinding()
    {
        WithHarness(false, harness =>
        {
            ulong now = Open(harness, Millisecond);
            NativeOwnerTests.FakeOutput first = harness.Device.Last!;

            first.LostStatus = OutputStatus.Lost;
            now = TurnUntil(harness, now, () => harness.Coordinator.OutputWasLost);
            EndpointError? failure = harness.Coordinator.TakeNativeFailure();
            Assert.True(failure is { Reopens: true });
            Assert.True(first.Disposed);

            now = TurnUntil(harness, now, () => harness.Coordinator.Opened is not null && !harness.Coordinator.OutputLost);
            Assert.Equal(2, harness.Device.Opens);
            Assert.NotSame(first, harness.Device.Last);
            Assert.Equal(Binding(), harness.Coordinator.Opened!.Binding);
            Assert.True(harness.Coordinator.OutputWasLost);
            Shutdown(harness, now);
        });
    }

    /// <summary>
    /// A lost output that waits for its volume reopens, and plays only once the volume is written
    /// </summary>
    [Fact]
    public void ReopenedOutputPlaysOnceItsVolumeIsWritten()
    {
        WithHarness(false, harness =>
        {
            ulong now = Open(harness, Millisecond);

            harness.Device.Last!.LostStatus = OutputStatus.Lost;
            now = TurnUntil(harness, now, () => harness.Coordinator.OutputLost);
            harness.Coordinator.AwaitVolume();
            now = TurnUntil(harness, now, () => harness.Coordinator.VolumeDue);
            for (int turn = 0; turn < 8; turn++)
            {
                now += Millisecond;
                Turn(harness, now);
            }
            Assert.Equal(2, harness.Device.Opens);
            Assert.Equal(0UL, harness.Device.Last!.Turns);

            harness.Coordinator.VolumeWritten();
            now = TurnUntil(harness, now + Millisecond, () => harness.Device.Last!.Turns != 0);
            Shutdown(harness, now);
        });
    }

    /// <summary>
    /// An output that does not open is retried with the same binding after the reopen interval, and not before
    /// </summary>
    [Fact]
    public void RefusedOpenIsRetriedAfterTheReopenInterval()
    {
        WithHarness(true, harness =>
        {
            ulong now = Millisecond;

            Assert.Null(harness.Model.Controller.QueueOffHoldTracked());
            now = TurnUntil(harness, now, () => harness.Coordinator.OutputLost);
            ulong refusedAt = now;
            Assert.Equal(1, harness.Device.Opens);
            Assert.Equal(EndpointErrorKind.Native, harness.Coordinator.TakeNativeFailure()?.Kind);
            Assert.True(harness.Coordinator.OutputWasLost);
            Assert.Null(harness.Coordinator.Opened);

            harness.Device.Refuses = false;
            for (int turn = 0; turn < 8; turn++)
            {
                now += Millisecond;
                Turn(harness, now);
            }
            Assert.Equal(1, harness.Device.Opens);
            Assert.True(harness.Coordinator.OutputLost);

            now = TurnUntil(harness, refusedAt + ReopenInterval, () => harness.Coordinator.Opened is not null);
            Assert.Equal(2, harness.Device.Opens);
            Assert.False(harness.Coordinator.OutputLost);
            Assert.Equal(Binding(), harness.Coordinator.Opened!.Binding);
            Shutdown(harness, now);
        });
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The PCM binding at 48 kHz of endpoint 2, the endpoint of the first power open
    /// </summary>
    /// <returns>The binding</returns>
    private static OutputBinding Binding()
    {
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        return OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(2), rate));
    }

    /// <summary>
    /// Runs <paramref name="test"/> on an engine powered off, a coordinator and a native owner over a fake device,
    /// which refuses every open when <paramref name="refuses"/>
    /// </summary>
    /// <param name="refuses">Whether the device refuses every open</param>
    /// <param name="test">The test</param>
    private static void WithHarness(bool refuses, Action<Harness> test)
    {
        Assert.Null(new PoolLayout(
            new SlotCount(2), new StorageBytes(32), new SegmentCount(1), new RecordCount(1), new RecordCount(4),
            new FactCount(1), new FactCount(1)).Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(32)), out RenderStorage? renderStorage));
        Assert.Null(ControlStorage.Create(new ControlLimits(new RecordCount(32), new RecordCount(8)), out ControlStorage? controlStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, parts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Software, out Renderer? renderer));
        Assert.Null(controlStorage.Split().Wrap(renderer, out ControlOwner? owner, out Parked parked));
        MonotonicTime start = new MonotonicTime(0);
        Assert.Null(parked.InitializePower(owner, new PowerConfig(InitialPower.Off, start, 0), out PowerInitialized token));
        Assert.Null(EngineController.WithOutput(parts.Ledger, new PlaybackEpoch(1), new CommandSeq(1), owner, out EngineController? controller));
        Assert.Null(controller.ConfigurePower(token, start, owner));

        NativeOwnerTests.FakeDevice device = new NativeOwnerTests.FakeDevice(refuses);
        NativeOwner native = new NativeOwner(
            device, new NativeRequests((uint)PcmFormat.S32Le, DsdFormat.DopS32LeftLe, Access.Shared, VolumeMode.Software, OutputTarget.Alsa),
            new NativeLimits(8, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(2)), () => { }, out EndpointPorts? ports);
        DeviceQuery query = new DeviceQuery(
            null, null, [new Support(SupportKind.Pcm, (uint)PcmFormat.S32Le, Access.Any, [48_000u], 0, 0)], false, null, null);
        Selection selection = Selection.Read(new AppConfig { Output = OutputTarget.CoreAudio }, query);
        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        OutputCoordinator coordinator = new OutputCoordinator(ports, parked, selection, new PcmBinding(new EndpointEpoch(1), rate));

        test(new Harness(coordinator, new RawPlayback(controller), owner, native, device));
    }

    /// <summary>
    /// Asks the engine to open the output and turns until it is open
    /// </summary>
    /// <param name="harness">The harness</param>
    /// <param name="now">The time of the first turn, in nanoseconds</param>
    /// <returns>The time of the last turn</returns>
    private static ulong Open(Harness harness, ulong now)
    {
        Assert.Null(harness.Model.Controller.QueueOffHoldTracked());
        return TurnUntil(harness, now, () => harness.Coordinator.Opened is not null && !harness.Model.Controller.PowerBusy);
    }

    /// <summary>
    /// Turns one millisecond apart from <paramref name="now"/> until <paramref name="done"/> holds
    /// </summary>
    /// <param name="harness">The harness</param>
    /// <param name="now">The time of the first turn, in nanoseconds</param>
    /// <param name="done">The condition that ends the turns</param>
    /// <returns>The time of the last turn</returns>
    private static ulong TurnUntil(Harness harness, ulong now, Func<bool> done)
    {
        for (int turn = 0; turn < 256; turn++)
        {
            Turn(harness, now);
            if (done())
                return now;
            now += Millisecond;
        }
        Assert.Fail("the condition never held");
        return now;
    }

    /// <summary>
    /// One turn of the control loop at <paramref name="now"/>, then turns of the owner
    /// </summary>
    /// <param name="harness">The harness</param>
    /// <param name="now">The time of the turn, in nanoseconds</param>
    private static void Turn(Harness harness, ulong now)
    {
        MonotonicTime time = new MonotonicTime(now);

        Assert.Null(harness.Coordinator.Service(harness.Model, harness.Owner, time));
        Assert.Null(harness.Model.Drive(time, harness.Owner, harness.Coordinator));
        for (int step = 0; step < 4; step++)
            Assert.Null(harness.Native.Step(time, out _));
    }

    /// <summary>
    /// Asks the engine to close the output and turns until its endpoint is closed
    /// </summary>
    /// <param name="harness">The harness</param>
    /// <param name="now">The time of the first turn, in nanoseconds</param>
    /// <returns>The time of the last turn</returns>
    private static ulong Close(Harness harness, ulong now)
    {
        Assert.Null(harness.Model.DisableOutput(new MonotonicTime(now), harness.Owner));
        return TurnUntil(harness, now, () => harness.Owner.Context.Binding is null);
    }

    /// <summary>
    /// Closes the output, shuts its owner down cleanly and checks that the executor comes back
    /// </summary>
    /// <param name="harness">The harness</param>
    /// <param name="now">The time of the first turn, in nanoseconds</param>
    private static void Shutdown(Harness harness, ulong now)
    {
        if (harness.Owner.Context.Binding is not null)
            now = Close(harness, now);
        for (int step = 0; step < 64 && !harness.Coordinator.Stopped; step++)
        {
            Assert.Null(harness.Coordinator.ShutdownStep());
            Assert.Null(harness.Native.Step(new MonotonicTime(now), out _));
        }
        Assert.True(harness.Coordinator.Stopped);
        Parked? parked = harness.Coordinator.IntoParked();
        Assert.NotNull(parked);
        parked.Value.Dispose();
    }

    #endregion

    #region Nested types

    /// <summary>
    /// The parts a test drives
    /// </summary>
    /// <param name="Coordinator">The coordinator under test</param>
    /// <param name="Model">The engine</param>
    /// <param name="Owner">The owner of the engine's controls</param>
    /// <param name="Native">The owner of the output thread, stepped by the test</param>
    /// <param name="Device">The fake device</param>
    private sealed record Harness(
        OutputCoordinator Coordinator, RawPlayback Model, ControlOwner Owner, NativeOwner Native, NativeOwnerTests.FakeDevice Device);

    #endregion
}
