// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Domain;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The monotonic clock and wire jiffies: replaceable clock port, conversions, wraparound, overflow checks and
/// deadline comparison
/// </summary>
public sealed class ClockTests
{
    #region Constants

    /// <summary>
    /// One millisecond, in nanoseconds
    /// </summary>
    private const ulong MILLISECOND = 1_000_000;

    #endregion

    #region Public methods

    /// <summary>
    /// A fixed clock stands in for the system clock and gives the same time on every read
    /// </summary>
    [Fact]
    public void DeterministicClockPortIsReplaceableWithoutSleeping()
    {
        MonotonicTime expected = new MonotonicTime(42_123_456_789);
        IClockPort clock = new DeterministicClock(expected);
        Assert.Equal(expected, clock.Now());
        Assert.Equal(expected, clock.Now());
    }

    /// <summary>
    /// Times keep their submillisecond part and range past the 32-bit wire
    /// </summary>
    [Fact]
    public void MonotonicDurationKeepsSubmillisecondsAndWideElapsedValues()
    {
        MonotonicTime submillisecond = new MonotonicTime(7_000_999_999);
        Assert.Equal(7_000_999_999UL, submillisecond.Nanoseconds);
        Assert.Equal(new WireJiffies(7_000), submillisecond.WireJiffies());

        MonotonicTime beyondU32Wire = new MonotonicTime(((1UL << 32) + 1) * MILLISECOND);
        Assert.Equal(((1UL << 32) + 1) * MILLISECOND, beyondU32Wire.Nanoseconds);
        Assert.Equal(new WireJiffies(1), beyondU32Wire.WireJiffies());

        MonotonicTime maxDuration = new MonotonicTime(ulong.MaxValue);
        Assert.Equal(ulong.MaxValue, maxDuration.Nanoseconds);
    }

    /// <summary>
    /// The wire time floors to milliseconds and wraps every 2^32 milliseconds
    /// </summary>
    [Fact]
    public void WireConversionFloorsAndWrapsAtEveryU32MillisecondCycle()
    {
        const ulong CYCLE = 1UL << 32;
        foreach (ulong cycles in new ulong[] { 1, 2, 3 })
        {
            ulong elapsed = (CYCLE * cycles + 17) * MILLISECOND + 999_999;
            Assert.Equal(new WireJiffies(17), new MonotonicTime(elapsed).WireJiffies());
        }
        Assert.Equal(new WireJiffies(0), new MonotonicTime(999_999).WireJiffies());
        Assert.Equal(new WireJiffies(1), new MonotonicTime(MILLISECOND + 999_999).WireJiffies());
    }

    /// <summary>
    /// Checked addition refuses overflow and checked duration refuses a later start
    /// </summary>
    [Fact]
    public void DurationArithmeticRejectsOverflowAndNegativeSubtraction()
    {
        MonotonicTime origin = new MonotonicTime(10 * MILLISECOND);
        Assert.Equal(0UL, origin.CheckedDurationSince(origin));
        Assert.Null(origin.CheckedDurationSince(new MonotonicTime(11 * MILLISECOND)));
        Assert.Null(new MonotonicTime(ulong.MaxValue).CheckedAdd(1));
        Assert.Equal(new MonotonicTime(15 * MILLISECOND), origin.CheckedAdd(5 * MILLISECOND));
    }

    /// <summary>
    /// Equal and earlier deadlines are due, later ones pending, across the wrap too
    /// </summary>
    [Fact]
    public void DeadlineComparisonHandlesEqualAdjacentAndWraparoundValues()
    {
        Assert.Equal(DeadlineState.Due, new WireJiffies(100).DeadlineState(new WireJiffies(100)));
        Assert.Equal(DeadlineState.Due, new WireJiffies(101).DeadlineState(new WireJiffies(100)));
        Assert.Equal(DeadlineState.Pending, new WireJiffies(100).DeadlineState(new WireJiffies(101)));

        Assert.Equal(DeadlineState.Due, new WireJiffies(0).DeadlineState(new WireJiffies(uint.MaxValue)));
        Assert.Equal(DeadlineState.Pending, new WireJiffies(uint.MaxValue).DeadlineState(new WireJiffies(0)));
        Assert.Equal(DeadlineState.Due, new WireJiffies(1).DeadlineState(new WireJiffies(0)));
        Assert.Equal(DeadlineState.Pending, new WireJiffies(0).DeadlineState(new WireJiffies(1)));
    }

    /// <summary>
    /// Exactly half the wire range is ambiguous, with due just below and pending just above
    /// </summary>
    [Fact]
    public void HalfRangeIsAmbiguousWithDueAndPendingOnEachSide()
    {
        const uint HALF_RANGE = 0x8000_0000;
        WireJiffies deadline = new WireJiffies(7);
        Assert.Equal(DeadlineState.Due, new WireJiffies(unchecked(7 + HALF_RANGE - 1)).DeadlineState(deadline));
        Assert.Equal(DeadlineState.Ambiguous, new WireJiffies(unchecked(7 + HALF_RANGE)).DeadlineState(deadline));
        Assert.Equal(DeadlineState.Pending, new WireJiffies(unchecked(7 + HALF_RANGE + 1)).DeadlineState(deadline));
    }

    #endregion

    #region Nested types

    /// <summary>
    /// Clock that always reads the time it was built with
    /// </summary>
    private sealed class DeterministicClock : IClockPort
    {
        #region Fields

        /// <summary>
        /// The time every read returns
        /// </summary>
        private readonly MonotonicTime _current;

        #endregion

        #region Constructor

        /// <summary>
        /// Clock fixed at <paramref name="current"/>
        /// </summary>
        /// <param name="current">The time every read returns</param>
        public DeterministicClock(MonotonicTime current)
        {
            this._current = current;
        }

        #endregion

        #region Public methods

        /// <inheritdoc/>
        public MonotonicTime Now() => this._current;

        #endregion
    }

    #endregion
}
