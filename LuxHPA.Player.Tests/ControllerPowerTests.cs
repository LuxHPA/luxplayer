// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Output power control: failed opens, timed holds and flush
/// </summary>
public sealed class ControllerPowerTests
{
    #region Public methods

    /// <summary>
    /// A failed open resolves the power request without a positive acknowledgement or a retry,
    /// and refuses stale, closing and foreign receipts
    /// </summary>
    [Fact]
    public void DispatchedOpenFailureResolvesPowerWithoutPositiveAckOrRetry()
    {
        ValidatedPoolLayout validated = Layout();
        PoolStorage pool = new PoolStorage(validated);
        PoolParts parts = pool.Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(1), new DsdBits(32)), out RenderStorage? renderStorage));
        Assert.Null(ControlStorage.Create(new ControlLimits(new RecordCount(1), new RecordCount(1)), out ControlStorage? controlStorage));
        AdmissionLedger ledger = parts.Ledger;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Software,
            out Renderer? renderer));
        ControlParts controlParts = controlStorage.Split();
        Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        Assert.Null(EngineController.WithOutput(
            ledger, new PlaybackEpoch(1), new CommandSeq(0), owner, out EngineController? controller));
        MonotonicTime t0 = new MonotonicTime(0);
        Assert.Null(parked.InitializePower(owner, new PowerConfig(InitialPower.Off, t0, 0), out PowerInitialized token));
        Assert.Null(controller.ConfigurePower(token, t0, owner));

        PowerPort power = new PowerPort();
        Assert.Null(controller.QueueOffHoldTracked());
        Assert.Null(controller.ProgressPower(t0, new InvalidationSeq(1), owner, out IngressDispatch started));
        Assert.Equal(IngressDispatch.Accepted, started);
        Assert.Equal(IngressDispatch.Accepted, controller.DispatchPower(power));
        EndpointPowerRequest open = power.Take()!.Value;
        Assert.Equal(EndpointPowerAction.OpenSelected, open.Action);

        // The native invalidation has completed, but no endpoint was bound
        PowerAck(parked, owner, open.Target);
        EndpointPowerRequest stale = open with { Target = open.Target with { Endpoint = new EndpointEpoch(1) } };
        Assert.Equal(ControlError.Of(ControlErrorKind.Protocol), parked.RejectSelected(owner, stale, out _));
        Assert.Equal(
            ControlError.Of(ControlErrorKind.Protocol),
            parked.RejectSelected(owner, new EndpointPowerRequest(open.Target, EndpointPowerAction.Close), out _));

        PoolStorage alienPool = new PoolStorage(validated);
        PoolParts alienParts = alienPool.Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(1), new DsdBits(32)),
            out RenderStorage? alienRenderStorage));
        Assert.Null(ControlStorage.Create(
            new ControlLimits(new RecordCount(1), new RecordCount(1)), out ControlStorage? alienControlStorage));
        Assert.Null(Renderer.AttachHeld(
            alienRenderStorage, alienParts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1),
            VolumeMode.Software, out Renderer? alienRenderer));
        ControlParts alienControlParts = alienControlStorage.Split();
        Assert.Null(alienControlParts.Wrap(alienRenderer, out ControlOwner? alienOwner, out Parked alienParked));

        Assert.Equal(ControlError.Of(ControlErrorKind.WrongOwner), parked.RejectSelected(alienOwner, open, out _));
        Assert.Null(parked.RejectSelected(owner, open, out EndpointOpenFailed alienReceipt));
        Assert.Equal(PowerError.Of(PowerErrorKind.WrongPool), controller.AcceptOpenFailed(alienReceipt, alienOwner));
        alienParked.Dispose();
        Assert.Null(alienRenderStorage.RecoverTimelineNonRt(alienParts.Receiver));
        Assert.True(alienParts.Recover().Complete);

        Assert.Null(parked.RejectSelected(owner, open, out EndpointOpenFailed receipt));
        Assert.Null(controller.AcceptOpenFailed(receipt, owner));

        Assert.Null(owner.Context.Binding);
        Assert.Null(owner.Pending);
        Assert.Null(owner.InFlight);
        Assert.Equal(IngressDispatch.Idle, controller.DispatchPower(power));
        Assert.Null(power.Take());
        Assert.Null(controller.ProgressPower(t0, new InvalidationSeq(2), owner, out IngressDispatch dispatch));
        Assert.Equal(IngressDispatch.Idle, dispatch);
        Assert.Equal(IngressDispatch.Idle, controller.DispatchPower(power));
        Assert.Null(power.Take());

        Assert.Null(parked.RejectSelected(owner, open, out EndpointOpenFailed duplicate));
        Assert.Equal(PowerError.Of(PowerErrorKind.Phase), controller.AcceptOpenFailed(duplicate, owner));
        Assert.Equal(IngressDispatch.Idle, controller.DispatchPower(power));
        Assert.Null(power.Take());

        Assert.Null(controller.RequestBarrier(new InvalidationSeq(3), owner, out InvalidationRequest barrier));
        Assert.Equal(new PlaybackEpoch(2), barrier.Playback);
        PowerAck(parked, owner, barrier);
        Assert.Null(controller.ProgressBarrier(owner, out BarrierProgress progress));
        Assert.Equal(BarrierProgress.Completed, progress);
        Assert.Null(controller.TakeBarrierCompletion(owner, out BarrierCompleted? completion));
        Assert.Equal(barrier, completion!.Value.Target);
        Assert.Null(owner.Pending);
        Assert.Null(owner.InFlight);
        parked.Dispose();
        Assert.Null(renderStorage.RecoverTimelineNonRt(parts.Receiver));
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A timed hold needs the clock, and its accepted timestamp survives a flush to start the
    /// idle time
    /// </summary>
    [Fact]
    public void TimedHoldClockAndFlushPreserveAcceptedTimestampForIdle()
    {
        ValidatedPoolLayout validated = Layout();
        PoolStorage pool = new PoolStorage(validated);
        PoolParts parts = pool.Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(1), new DsdBits(32)), out RenderStorage? renderStorage));
        Assert.Null(ControlStorage.Create(new ControlLimits(new RecordCount(1), new RecordCount(1)), out ControlStorage? controlStorage));
        AdmissionLedger ledger = parts.Ledger;
        PoolReceiver receiver = parts.Receiver;
        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? renderer));
        Assert.Null(SampleRate.Create(100, out SampleRate bindingRate));
        Assert.Null(renderer.BindEndpoint(OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(1), bindingRate))));
        ControlParts controlParts = controlStorage.Split();
        Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        Assert.Null(EngineController.WithOutput(
            ledger, new PlaybackEpoch(1), new CommandSeq(0), owner, out EngineController? controller));
        MonotonicTime t0 = At(0);
        Assert.Null(parked.InitializePower(
            owner, new PowerConfig(InitialPower.Stopped, t0, 10_000_000), out PowerInitialized token));
        Assert.Null(controller.ConfigurePower(token, t0, owner));
        Assert.Null(parked.Start(owner, out Running running));

        Assert.Null(controller.QueueOutput(
            owner, OrderedAction.FromExecution(ExecutionAction.Hold), out CommandSeq hold0));
        Assert.Equal(new CommandSeq(0), hold0);
        Assert.Null(controller.ProgressOutput(owner, out IngressDispatch dispatch));
        Assert.Equal(IngressDispatch.Accepted, dispatch);
        running.Observe();
        Assert.Null(running.Pump(out PumpProgress pumped));
        Assert.True(pumped.Pending);
        Assert.Equal(ControlError.Of(ControlErrorKind.ClockRequired), running.Pump(out _));
        Assert.Null(running.ExecutionSnapshot().LastApplied);
        MonotonicTime t100 = At(100);
        Assert.Null(running.PumpAt(t100, out _));

        Assert.Null(controller.QueueOutput(
            owner, OrderedAction.FromExecution(ExecutionAction.Hold), out CommandSeq hold1));
        Assert.Equal(new CommandSeq(1), hold1);
        Assert.Null(controller.ProgressOutput(owner, out dispatch));
        Assert.Equal(IngressDispatch.Accepted, dispatch);
        running.Observe();
        Assert.Null(controller.RequestBarrier(new InvalidationSeq(1), owner, out InvalidationRequest flush));
        Assert.Equal(new PlaybackEpoch(2), flush.Playback);
        Assert.Equal(hold1, flush.Cutoff);
        for (int index = 0; index < 5; index++)
            Assert.Null(running.Pump(out _));
        Assert.Null(owner.PollAck(out InvalidationAck? ack));
        Assert.Equal(flush, ack!.Value.Request);
        Assert.Null(controller.ProgressBarrier(owner, out BarrierProgress progress));
        Assert.Equal(BarrierProgress.Completed, progress);
        Assert.Null(controller.TakeBarrierCompletion(owner, out BarrierCompleted? completion));
        Assert.NotNull(completion);
        Assert.NotEqual(hold1, running.ExecutionSnapshot().LastApplied);
        running.Observe();
        Assert.Null(controller.PollOutput(owner, out OutputObservation? observation));
        Assert.Equal(new TimedHoldResult(hold0, true, t100), observation!.Value.LastTimedHold);
        Assert.Null(controller.ProgressPower(t100, new InvalidationSeq(2), owner, out dispatch));
        Assert.Equal(IngressDispatch.Idle, dispatch);
        Assert.Null(controller.ProgressPower(At(110), new InvalidationSeq(3), owner, out dispatch));
        Assert.Equal(IngressDispatch.Idle, dispatch);
        Assert.Null(controller.ProgressPower(At(111), new InvalidationSeq(4), owner, out dispatch));
        Assert.Equal(IngressDispatch.Accepted, dispatch);
        running.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A PCM layout of two slots and two segments
    /// </summary>
    private static ValidatedPoolLayout Layout()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(2), new StorageBytes(16), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
            new FactCount(2), new FactCount(2));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        return validated;
    }

    /// <summary>
    /// Pumps the parked executor until the owner acquires an acknowledgement, which must be
    /// for <paramref name="target"/>, up to 16 pumps
    /// </summary>
    private static void PowerAck(Parked parked, ControlOwner owner, InvalidationRequest target)
    {
        for (int index = 0; index < 16; index++)
        {
            Assert.Null(parked.Pump(out _));
            Assert.Null(owner.PollAck(out InvalidationAck? ack));
            if (ack is { } acked)
            {
                Assert.Equal(target, acked.Request);
                return;
            }
        }
        Assert.Fail("power invalidation ACK was not acquired");
    }

    /// <summary>
    /// The monotonic time <paramref name="milliseconds"/> after zero
    /// </summary>
    private static MonotonicTime At(int milliseconds) => new MonotonicTime((ulong)milliseconds * 1_000_000);

    #endregion

    #region Nested types

    /// <summary>
    /// A power port holding one request at a time
    /// </summary>
    private sealed class PowerPort : IEndpointPowerPort
    {
        #region Fields

        /// <summary>
        /// The request sent and not yet taken
        /// </summary>
        private EndpointPowerRequest? _request;

        #endregion

        #region Public methods

        /// <summary>
        /// Takes the request sent, if any
        /// </summary>
        public EndpointPowerRequest? Take()
        {
            EndpointPowerRequest? taken = this._request;
            this._request = null;
            return taken;
        }

        /// <summary>
        /// Accepts <paramref name="request"/> unless one is already waiting
        /// </summary>
        public bool TrySend(EndpointPowerRequest request)
        {
            if (this._request is not null)
                return false;
            this._request = request;
            return true;
        }

        #endregion
    }

    #endregion
}
