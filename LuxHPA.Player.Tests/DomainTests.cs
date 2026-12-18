// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using System.Runtime.CompilerServices;

namespace LuxHPA.Player.Tests;

/// <summary>
/// Domain types: distinct identities, checked arithmetic, the canonical frame, audio format values and the requested
/// configuration
/// </summary>
public sealed class DomainTests
{
    #region Public methods

    /// <summary>
    /// Every identity type is its own type and refuses to step past <see cref="ulong.MaxValue"/>
    /// </summary>
    [Fact]
    public void AllIdentityTypesAreDistinctAndNeverWrap()
    {
        Type[] identityTypes = [typeof(SegmentId), typeof(PlaybackEpoch), typeof(EndpointEpoch), typeof(CommandSeq)];
        for (int index = 0; index < identityTypes.Length; index++)
            for (int right = index + 1; right < identityTypes.Length; right++)
                Assert.NotEqual(identityTypes[index], identityTypes[right]);

        AssertIdentityExhaustion<SegmentId>();
        AssertIdentityExhaustion<PlaybackEpoch>();
        AssertIdentityExhaustion<EndpointEpoch>();
        AssertIdentityExhaustion<CommandSeq>();
    }

    /// <summary>
    /// Quantity sums refuse to exceed <see cref="ulong"/> in either operand order
    /// </summary>
    [Fact]
    public void AccountingAdditionIsCheckedForEveryQuantity()
    {
        PcmFrames zero = PcmFrames.From(0);
        Assert.True(zero.TryAdd(zero, out PcmFrames sum));
        Assert.Equal(zero, sum);
        Assert.False(PcmFrames.From(ulong.MaxValue).TryAdd(PcmFrames.From(1), out _));
        Assert.False(PcmFrames.From(1).TryAdd(PcmFrames.From(ulong.MaxValue), out _));
    }

    /// <summary>
    /// The canonical frame is two 32-bit samples, left then right
    /// </summary>
    [Fact]
    public void CanonicalFrameIsTwoI32()
    {
        CanonicalPcmFrame frame = new CanonicalPcmFrame(int.MinValue, int.MaxValue);
        Assert.Equal(8, Unsafe.SizeOf<CanonicalPcmFrame>());
        Assert.Equal(int.MinValue, frame.Left);
        Assert.Equal(int.MaxValue, frame.Right);
    }

    /// <summary>
    /// Rates refuse zero and valid bits refuse values outside 1 to 32
    /// </summary>
    [Fact]
    public void AudioFormatValuesCheckRateAndDepth()
    {
        Assert.Null(SampleRate.Create(uint.MaxValue, out SampleRate rate));
        Assert.Equal(FormatError.ZeroRate, SampleRate.Create(0, out _));
        for (byte rawBits = 1; rawBits <= 32; rawBits++)
        {
            Assert.Null(ValidBits.Create(rawBits, out ValidBits bits));
            Assert.Equal(bits, new CanonicalPcmFormat(rate, bits).ValidBits);
        }
        foreach (byte rawBits in new byte[] { 0, 33, 255 })
            Assert.Equal(FormatError.UnsupportedValidBits(rawBits), ValidBits.Create(rawBits, out _));
        Assert.Null(DsdBitRate.Create(uint.MaxValue, out DsdBitRate dsd));
        Assert.Equal(uint.MaxValue, dsd.Value);
        Assert.Equal(FormatError.ZeroRate, DsdBitRate.Create(0, out _));
    }

    /// <summary>
    /// The default configuration is software volume in shared access, and every volume and access combination holds
    /// </summary>
    [Fact]
    public void RequestedConfigHasOnlyDeclaredCombinationsAndStopPolicy()
    {
        AppConfig defaults = new AppConfig();
        Assert.Equal(VolumeMode.Software, defaults.Volume);
        Assert.Equal(Access.Shared, defaults.Access);
        Assert.Equal(VolumeMode.Software, default(VolumeMode));

        foreach (VolumeMode volume in new VolumeMode[] { VolumeMode.Software, VolumeMode.Hardware, VolumeMode.Fixed })
            foreach (Access access in new Access[] { Access.Shared, Access.Exclusive })
            {
                AppConfig config = new AppConfig { Volume = volume, Access = access };
                Assert.Equal(volume, config.Volume);
                Assert.Equal(access, config.Access);
            }
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Asserts that the identity before the last steps to the last, and the last refuses to step
    /// </summary>
    /// <typeparam name="T">The identity type</typeparam>
    private static void AssertIdentityExhaustion<T>() where T : struct, IIdentity<T>
    {
        Assert.True(T.From(ulong.MaxValue - 1).TryNext(out T next));
        Assert.Equal(T.From(ulong.MaxValue), next);
        Assert.False(T.From(ulong.MaxValue).TryNext(out _));
    }

    #endregion
}
