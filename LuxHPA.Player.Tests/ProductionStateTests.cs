// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Production states of pool cells and the cancellation revision of the pool: ordered promotions, cancellation
/// dominance under concurrency, and the sticky poison flag
/// </summary>
public sealed class ProductionStateTests
{
    #region Public methods

    /// <summary>
    /// A cell moves only forward, from active to superseded to cancelled, and resets to active only while quiescent
    /// </summary>
    [Fact]
    public void ProductionStatePromotionsAreOrderedAndResetIsQuiescentOnly()
    {
        SegmentCell cell = new SegmentCell();

        Assert.Equal(ProductionState.Active, cell.ProductionState);
        Assert.Equal(ProductionState.Superseded, cell.PromoteProductionState(ProductionState.Superseded));
        Assert.Equal(ProductionState.Superseded, cell.ProductionState);
        Assert.Equal(ProductionState.Cancelled, cell.PromoteProductionState(ProductionState.Cancelled));
        Assert.Equal(ProductionState.Cancelled, cell.ProductionState);
        Assert.Equal(ProductionState.Cancelled, cell.PromoteProductionState(ProductionState.Superseded));
        Assert.Equal(ProductionState.Cancelled, cell.ProductionState);

        cell.Promised = 960;
        cell.ResetProductionStateQuiescent();
        Assert.Equal(ProductionState.Active, cell.ProductionState);
        Assert.Equal(0UL, cell.Promised);
    }

    /// <summary>
    /// A writer that only cancels is never read as superseded
    /// </summary>
    [Fact]
    public void ACancelOnlyWriterCanNeverBeReadAsSuperseded()
    {
        SegmentCell cell = new SegmentCell();
        bool writerFailed = false;
        Thread writer = new Thread(() =>
        {
            for (int i = 0; i < 256; i++)
                writerFailed |= cell.PromoteProductionState(ProductionState.Cancelled) != ProductionState.Cancelled;
        });

        writer.Start();
        for (int i = 0; i < 256; i++)
            Assert.NotEqual(ProductionState.Superseded, cell.ProductionState);
        writer.Join();
        Assert.False(writerFailed);
        Assert.Equal(ProductionState.Cancelled, cell.ProductionState);
    }

    /// <summary>
    /// A cancel and a supersede at the same time leave the cell cancelled
    /// </summary>
    [Fact]
    public void ConcurrentCancelAndSupersedeLeaveCancellationDominant()
    {
        SegmentCell cell = new SegmentCell();
        using Barrier barrier = new Barrier(3);
        Thread superseder = new Thread(() =>
        {
            barrier.SignalAndWait();
            cell.PromoteProductionState(ProductionState.Superseded);
        });
        Thread canceller = new Thread(() =>
        {
            barrier.SignalAndWait();
            cell.PromoteProductionState(ProductionState.Cancelled);
        });

        superseder.Start();
        canceller.Start();
        barrier.SignalAndWait();
        superseder.Join();
        canceller.Join();
        Assert.Equal(ProductionState.Cancelled, cell.ProductionState);
    }

    /// <summary>
    /// Writers that cancel at the same time poison the revision once, and it stays poisoned for the next cancel
    /// </summary>
    [Fact]
    public void CancellationPoisonIsAtomicAndStickyAcrossWriters()
    {
        PoolIdentity pool = new PoolIdentity { CancelRevision = (1UL << 63) - 4 };
        ProductionState[] results = new ProductionState[3];

        Assert.Null(DsdBitRate.Create(1, out DsdBitRate rate));
        StreamSegmentDescriptor descriptor = StreamSegmentDescriptor.Dsd(
            new DsdSegmentDescriptor(new SegmentId(1), new PlaybackEpoch(1), new CanonicalDsdFormat(rate)));
        CancelWriterSet writers = pool.CancelWriters();
        CancelWriter first = writers.Ledger;
        CancelWriter second = writers.Producer;
        CancelWriter third = writers.Receiver;

        SegmentHandle firstHandle = new SegmentHandle(first.Pool, new SegmentCell(), 0, 0, descriptor);
        SegmentHandle secondHandle = new SegmentHandle(second.Pool, new SegmentCell(), 1, 0, descriptor);
        SegmentHandle thirdHandle = new SegmentHandle(third.Pool, new SegmentCell(), 2, 0, descriptor);
        SegmentHandle recoveryHandle = new SegmentHandle(first.Pool, new SegmentCell(), 3, 0, descriptor);
        Assert.True(first.Pool.CancellationStamp().Quiet);
        Assert.Equal((1UL << 63) - 4, first.Pool.CancellationStamp().Value);
        Assert.NotEqual(firstHandle, secondHandle);
        Assert.NotEqual(firstHandle, thirdHandle);
        Assert.NotEqual(secondHandle, thirdHandle);

        // The barrier releases all workers together; the scheduler decides which of the two begins before the poison
        // runs first
        using Barrier barrier = new Barrier(3);
        Thread[] threads =
        [
            new Thread(() => { barrier.SignalAndWait(); results[0] = first.Cancel(firstHandle); }),
            new Thread(() => { barrier.SignalAndWait(); results[1] = second.Cancel(secondHandle); }),
            new Thread(() => { barrier.SignalAndWait(); results[2] = third.Cancel(thirdHandle); }),
        ];
        foreach (Thread thread in threads)
            thread.Start();
        foreach (Thread thread in threads)
            thread.Join();

        Assert.All(results, result => Assert.Equal(ProductionState.Cancelled, result));
        Assert.Equal(ProductionState.Cancelled, firstHandle.ProductionState);
        Assert.Equal(ProductionState.Cancelled, secondHandle.ProductionState);
        Assert.Equal(ProductionState.Cancelled, thirdHandle.ProductionState);
        CancellationStamp poisoned = first.Pool.CancellationStamp();
        Assert.True(poisoned.Poisoned);
        Assert.False(poisoned.Quiet);
        Assert.Equal(0UL, poisoned.Value & 3);

        Assert.Equal(ProductionState.Cancelled, first.Cancel(recoveryHandle));
        Assert.Equal(ProductionState.Cancelled, recoveryHandle.ProductionState);
        Assert.Equal(poisoned, first.Pool.CancellationStamp());
        Assert.Equal(0UL, first.Pool.CancellationStamp().Value & 3);
    }

    #endregion
}
