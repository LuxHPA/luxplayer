// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Controller barriers: the target epochs, endpoint-only invalidations
/// after completion, and the rejection of playback from another epoch
/// </summary>
public sealed class ControllerBarriersTests
{
    #region Public methods

    /// <summary>
    /// A barrier refuses playback of another epoch before and after its completion
    /// </summary>
    [Fact]
    public void BarrierRejectsAlienPlaybackBeforeAndAfterCompletion()
    {
        AlienPlaybackWindow(false);
        AlienPlaybackWindow(true);
    }

    /// <summary>
    /// The completion of a barrier waits for the acknowledgement of a later endpoint-only invalidation
    /// </summary>
    [Fact]
    public void BarrierCompletionWaitsForTheLaterEndpointInvalidationAck()
    {
        ValidatedPoolLayout validated = Layout();
        PoolStorage pool = new PoolStorage(validated);
        PoolParts parts = pool.Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(32)), out RenderStorage? renderStorage));
        Assert.Null(ControlStorage.Create(new ControlLimits(new RecordCount(2), new RecordCount(1)), out ControlStorage? controlStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, parts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? renderer));
        Assert.Null(renderer.BindEndpoint(Binding(1)));
        ControlParts controlParts = controlStorage.Split();
        Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        Assert.Null(parked.Start(owner, out Running running));
        Assert.Null(EngineController.WithOutput(
            parts.Ledger, new PlaybackEpoch(1), new CommandSeq(0), owner, out EngineController? controller));

        InvalidationSeq barrierId = new InvalidationSeq(1);
        Assert.Null(controller.RequestBarrier(barrierId, owner, out InvalidationRequest target));
        Assert.Equal(new PlaybackEpoch(2), target.Playback);
        Assert.Equal(new EndpointEpoch(1), target.Endpoint);
        Assert.Null(controller.ProgressBarrier(owner, out BarrierProgress progress));
        Assert.Equal(BarrierProgress.Pending, progress);

        PumpUntilAck(running, owner, target, "barrier target ACK was not acquired");

        PumpUntilCompleted(controller, owner, running);
        InvalidationRequest endpointOnly = new InvalidationRequest(new InvalidationSeq(2), target.Playback, new EndpointEpoch(2), target.Cutoff);
        Assert.Null(owner.Invalidate(endpointOnly, out InvalidationAdmission admission));
        Assert.Equal(InvalidationAdmission.Published, admission);
        Assert.Equal(BarrierError.Of(BarrierErrorKind.Busy), controller.TakeBarrierCompletion(owner, out _));
        PumpUntilAck(running, owner, endpointOnly, "endpoint-only ACK was not acquired");
        Assert.Null(controller.TakeBarrierCompletion(owner, out BarrierCompleted? completion));
        Assert.Equal(target, completion!.Value.Target);
        Assert.Equal(new PlaybackEpoch(2), controller.PlaybackEpoch);
        running.Dispose();
        Assert.Null(renderStorage.RecoverTimelineNonRt(parts.Receiver));
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// A barrier keeps the endpoint of the pending invalidation as its target and allows a rebind once completed
    /// </summary>
    [Fact]
    public void BarrierKeepsThePendingEndpointTargetAndAllowsRebind()
    {
        ValidatedPoolLayout validated = Layout();
        PoolStorage pool = new PoolStorage(validated);
        PoolParts parts = pool.Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(1), new DsdBits(32)), out RenderStorage? renderStorage));
        Assert.Null(ControlStorage.Create(new ControlLimits(new RecordCount(1), new RecordCount(1)), out ControlStorage? controlStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, parts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? renderer));
        Assert.Null(renderer.BindEndpoint(Binding(1)));
        ControlParts controlParts = controlStorage.Split();
        Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        Assert.Null(parked.Start(owner, out Running running));
        Assert.Null(EngineController.WithOutput(
            parts.Ledger, new PlaybackEpoch(1), new CommandSeq(0), owner, out EngineController? controller));

        InvalidationRequest first = new InvalidationRequest(
            new InvalidationSeq(1), new PlaybackEpoch(1), new EndpointEpoch(2), new CommandSeq(100));
        Assert.Null(owner.Invalidate(first, out InvalidationAdmission admission));
        Assert.Equal(InvalidationAdmission.Published, admission);
        Assert.Null(controller.RequestBarrier(new InvalidationSeq(2), owner, out InvalidationRequest target));
        Assert.Equal(new PlaybackEpoch(2), target.Playback);
        Assert.Equal(new EndpointEpoch(2), target.Endpoint);
        Assert.Equal(new CommandSeq(100), target.Cutoff);

        bool firstAck = false;
        bool targetAck = false;
        for (int index = 0; index < 32; index++)
        {
            Assert.Null(running.Pump(out _));
            Assert.Null(owner.PollAck(out InvalidationAck? ack));
            if (ack is not { } acked)
                continue;
            if (acked.Request == first)
            {
                firstAck = true;
                Assert.Equal(new PlaybackEpoch(1), owner.Context.Playback);
                Assert.Equal(new EndpointEpoch(2), owner.Context.Endpoint);
                Assert.Null(owner.Context.Binding);
            }
            if (acked.Request == target)
            {
                targetAck = true;
                break;
            }
        }
        Assert.True(firstAck && targetAck);

        bool completed = false;
        for (int index = 0; index < 64; index++)
        {
            Assert.Null(running.Service(out _));
            Assert.Null(running.Pump(out _));
            Assert.Null(controller.ProgressBarrier(owner, out BarrierProgress progress));
            if (progress == BarrierProgress.Completed)
            {
                completed = true;
                break;
            }
        }
        Assert.True(completed, "barrier did not complete");
        Assert.Null(controller.ProgressBarrier(owner, out BarrierProgress idle));
        Assert.Equal(BarrierProgress.Idle, idle);
        Assert.Null(controller.TakeBarrierCompletion(owner, out BarrierCompleted? completion));
        Assert.Equal(target, completion!.Value.Target);

        OutputBinding binding2 = Binding(2);
        Parked parkedAgain = running.Park();
        Assert.Null(parkedAgain.Bind(owner, binding2));
        Assert.Equal(binding2, owner.Context.Binding);
        Assert.Null(parkedAgain.Start(owner, out Running restarted));
        restarted.Dispose();
        Assert.Null(renderStorage.RecoverTimelineNonRt(parts.Receiver));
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
    /// A 100 Hz PCM binding of <paramref name="endpoint"/>
    /// </summary>
    private static OutputBinding Binding(ulong endpoint)
    {
        Assert.Null(SampleRate.Create(100, out SampleRate rate));
        return OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(endpoint), rate));
    }

    /// <summary>
    /// Pumps the executor until the barrier completes, up to 16 pumps
    /// </summary>
    private static void PumpUntilCompleted(EngineController controller, ControlOwner owner, Running running)
    {
        for (int index = 0; index < 16; index++)
        {
            Assert.Null(running.Pump(out _));
            Assert.Null(controller.ProgressBarrier(owner, out BarrierProgress progress));
            if (progress == BarrierProgress.Completed)
                return;
        }
        Assert.Fail("barrier did not complete");
    }

    /// <summary>
    /// Pumps the executor until the owner acquires an acknowledgement, which must be for
    /// <paramref name="expected"/>; fails with <paramref name="failure"/> after 16 pumps
    /// </summary>
    private static void PumpUntilAck(Running running, ControlOwner owner, InvalidationRequest expected, string failure)
    {
        for (int index = 0; index < 16; index++)
        {
            Assert.Null(running.Pump(out _));
            Assert.Null(owner.PollAck(out InvalidationAck? ack));
            if (ack is { } acked)
            {
                Assert.Equal(expected, acked.Request);
                return;
            }
        }
        Assert.Fail(failure);
    }

    /// <summary>
    /// Publishes an invalidation of another playback epoch during a barrier, before or
    /// after its completion, and checks that the barrier refuses it
    /// </summary>
    private static void AlienPlaybackWindow(bool afterCompletion)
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
        Assert.Null(renderer.BindEndpoint(Binding(1)));
        ControlParts controlParts = controlStorage.Split();
        Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
        Assert.Null(parked.Start(owner, out Running running));
        Assert.Null(EngineController.WithOutput(
            ledger, new PlaybackEpoch(1), new CommandSeq(0), owner, out EngineController? controller));
        Assert.Null(controller.RequestBarrier(new InvalidationSeq(1), owner, out InvalidationRequest target));
        InvalidationRequest alien = new InvalidationRequest(
            new InvalidationSeq(2), new PlaybackEpoch(3), new EndpointEpoch(1), new CommandSeq(100));
        if (afterCompletion)
        {
            PumpUntilCompleted(controller, owner, running);
            Assert.Equal(target.Playback, owner.Context.Playback);
            Assert.Null(owner.Invalidate(alien, out InvalidationAdmission admission));
            Assert.Equal(InvalidationAdmission.Published, admission);
            Assert.Equal(
                BarrierError.FromControl(ControlErrorKind.PlaybackEpoch),
                controller.TakeBarrierCompletion(owner, out _));
            Assert.NotNull(controller.ProgressBarrier(owner, out _));
        }
        else
        {
            Assert.Null(owner.Invalidate(alien, out InvalidationAdmission admission));
            Assert.Equal(InvalidationAdmission.Pending, admission);
            Assert.Equal(
                BarrierError.FromControl(ControlErrorKind.PlaybackEpoch),
                controller.ProgressBarrier(owner, out _));
            Assert.Equal(
                BarrierError.Of(BarrierErrorKind.Busy),
                controller.RequestBarrier(new InvalidationSeq(3), owner, out _));
        }
        running.Dispose();
        Assert.True(parts.Recover().Complete);
    }

    #endregion
}
