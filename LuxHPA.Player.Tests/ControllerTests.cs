// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The engine controller's constructor: a ledger that ever admitted a ticket is
/// refused, before and after the abandoned ticket is polled
/// </summary>
public sealed class ControllerTests
{
    #region Public methods

    /// <summary>
    /// A ledger that admitted a ticket is refused as used, whether its abandoned ticket was polled before or after
    /// </summary>
    [Fact]
    public void WithOutputRefusesALedgerAlreadyUsed()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(2), new StorageBytes(64), new SegmentCount(1), new RecordCount(1), new RecordCount(3),
            new FactCount(1), new FactCount(1));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        foreach (bool polledFirst in new[] { false, true })
        {
            PoolParts parts = new PoolStorage(validated).Split();
            Assert.Null(RenderStorage.Create(
                validated, new RenderLimits(new PcmFrames(1), new RecordCount(1), new DsdBits(32)), out RenderStorage? renderStorage));
            Assert.Null(ControlStorage.Create(new ControlLimits(new RecordCount(1), new RecordCount(1)), out ControlStorage? controlStorage));
            AdmissionLedger ledger = parts.Ledger;
            Assert.Null(Renderer.AttachHeld(
                renderStorage, parts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Software,
                out Renderer? renderer));
            ControlParts controlParts = controlStorage.Split();
            Assert.Null(controlParts.Wrap(renderer, out ControlOwner? owner, out Parked parked));
            Assert.Null(ledger.TryAdmit(TestSupport.PcmDescriptor(polledFirst ? 91UL : 90UL), out AdmissionTicket? ticket));
            ticket.Dispose();
            if (polledFirst)
            {
                LedgerPoll poll = ledger.PollOne();
                Assert.NotNull(poll.Abandoned);
                Assert.NotNull(poll.Released);
            }
            Assert.Equal(
                OutputError.FromIngress(IngressError.LedgerUsed),
                EngineController.WithOutput(ledger, new PlaybackEpoch(1), new CommandSeq(0), owner, out _));
            if (!polledFirst)
                Assert.NotNull(ledger.PollOne().Abandoned);
            parked.Dispose();
            Assert.Null(renderStorage.RecoverTimelineNonRt(parts.Receiver));
            Assert.True(parts.Recover().Complete);
        }
    }

    #endregion
}
