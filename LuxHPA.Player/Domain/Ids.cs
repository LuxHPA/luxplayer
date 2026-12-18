// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

namespace LuxHPA.Player.Domain;

/// <summary>
/// A typed identity over a <see cref="ulong"/>: zero is an ordinary value, identities order by <see cref="Value"/>,
/// and <see cref="ulong.MaxValue"/> has no next one
/// </summary>
/// <typeparam name="TSelf">The identity type itself</typeparam>
internal interface IIdentity<TSelf> where TSelf : struct, IIdentity<TSelf>
{
    /// <summary>
    /// The value the identity was created with
    /// </summary>
    ulong Value { get; }

    /// <summary>
    /// The identity with this value
    /// </summary>
    /// <param name="value">Raw value of the identity</param>
    /// <returns>The identity</returns>
    static abstract TSelf From(ulong value);
}

/// <summary>
/// A counted quantity over a <see cref="ulong"/>: every value is valid, zero included, and a sum past
/// <see cref="ulong.MaxValue"/> fails
/// </summary>
/// <typeparam name="TSelf">The quantity type itself</typeparam>
internal interface IQuantity<TSelf> where TSelf : struct, IQuantity<TSelf>
{
    /// <summary>
    /// The count the quantity was created with
    /// </summary>
    ulong Value { get; }

    /// <summary>
    /// The quantity with this count
    /// </summary>
    /// <param name="value">Raw count of the quantity</param>
    /// <returns>The quantity</returns>
    static abstract TSelf From(ulong value);
}

/// <summary>
/// Checked arithmetic of identities and quantities: an exhausted counter or an overflowing sum is refused
/// </summary>
internal static class Counters
{
    #region Public methods

    /// <summary>
    /// The next identity
    /// </summary>
    /// <typeparam name="T">The identity type</typeparam>
    /// <param name="identity">The current identity</param>
    /// <param name="next">The identity that follows, or the default when the counter is exhausted</param>
    /// <returns>False when the counter is exhausted</returns>
    public static bool TryNext<T>(this T identity, out T next) where T : struct, IIdentity<T>
    {
        if (identity.Value == ulong.MaxValue)
        {
            next = default;
            return false;
        }
        next = T.From(identity.Value + 1);
        return true;
    }

    /// <summary>
    /// The sum of two counts in the same unit
    /// </summary>
    /// <typeparam name="T">The quantity type</typeparam>
    /// <param name="quantity">The first count</param>
    /// <param name="other">The count to add</param>
    /// <param name="sum">The sum, or the default when it exceeds <see cref="ulong"/></param>
    /// <returns>False when the sum exceeds <see cref="ulong"/></returns>
    public static bool TryAdd<T>(this T quantity, T other, out T sum) where T : struct, IQuantity<T>
    {
        if (quantity.Value > ulong.MaxValue - other.Value)
        {
            sum = default;
            return false;
        }
        sum = T.From(quantity.Value + other.Value);
        return true;
    }

    /// <summary>
    /// Orders two optional identities: null lies below every value
    /// </summary>
    /// <typeparam name="T">The identity type</typeparam>
    /// <param name="left">The first identity</param>
    /// <param name="right">The second identity</param>
    /// <returns>Negative, zero or positive as <paramref name="left"/> is below, equal to or above
    /// <paramref name="right"/></returns>
    public static int CompareOptional<T>(this T? left, T? right) where T : struct, IIdentity<T>
    {
        if (!left.HasValue)
            return right.HasValue ? -1 : 0;
        if (!right.HasValue)
            return 1;
        return left.Value.Value.CompareTo(right.Value.Value);
    }

    /// <summary>
    /// The greater of two optional identities, null lying below every value
    /// </summary>
    /// <typeparam name="T">The identity type</typeparam>
    /// <param name="left">The first identity</param>
    /// <param name="right">The second identity</param>
    /// <returns><paramref name="left"/> when it is not below <paramref name="right"/>, otherwise
    /// <paramref name="right"/></returns>
    public static T? MaxOptional<T>(this T? left, T? right) where T : struct, IIdentity<T> =>
        left.CompareOptional(right) >= 0 ? left : right;

    #endregion
}

/// <summary>
/// One decoded segment, a run of audio in a single canonical format
/// </summary>
/// <param name="Value">Raw value of the identity</param>
internal readonly record struct SegmentId(ulong Value) : IIdentity<SegmentId>
{
    /// <inheritdoc/>
    public static SegmentId From(ulong value) => new SegmentId(value);
}

/// <summary>
/// Playback generation. A barrier moves to the next one; segments, controls and positions
/// of an older epoch are stale.
/// </summary>
/// <param name="Value">Raw value of the identity</param>
internal readonly record struct PlaybackEpoch(ulong Value) : IIdentity<PlaybackEpoch>
{
    /// <inheritdoc/>
    public static PlaybackEpoch From(ulong value) => new PlaybackEpoch(value);
}

/// <summary>
/// Output endpoint generation. Opening, closing or reconfiguring the output moves to the next one; output frame
/// counts compare only within one epoch.
/// </summary>
/// <param name="Value">Raw value of the identity</param>
internal readonly record struct EndpointEpoch(ulong Value) : IIdentity<EndpointEpoch>
{
    /// <inheritdoc/>
    public static EndpointEpoch From(ulong value) => new EndpointEpoch(value);
}

/// <summary>
/// Order of the controls sent to the renderer: each execution command or ordered control carries a greater sequence
/// than the previous one
/// </summary>
/// <param name="Value">Raw value of the identity</param>
internal readonly record struct CommandSeq(ulong Value) : IIdentity<CommandSeq>
{
    /// <inheritdoc/>
    public static CommandSeq From(ulong value) => new CommandSeq(value);
}

/// <summary>
/// One invalidation: an <see cref="InvalidationRequest"/> to the renderer or a source stop. A newer request carries
/// a greater one.
/// </summary>
/// <param name="Value">Raw value of the identity</param>
internal readonly record struct InvalidationSeq(ulong Value) : IIdentity<InvalidationSeq>
{
    /// <inheritdoc/>
    public static InvalidationSeq From(ulong value) => new InvalidationSeq(value);
}

/// <summary>
/// Capture number of an output observation or a position report, in capture order
/// </summary>
/// <param name="Value">Raw value of the identity</param>
internal readonly record struct ObservationSeq(ulong Value) : IIdentity<ObservationSeq>
{
    /// <inheritdoc/>
    public static ObservationSeq From(ulong value) => new ObservationSeq(value);
}

/// <summary>
/// Stereo PCM frames, one sample per channel
/// </summary>
/// <param name="Value">Number of frames</param>
internal readonly record struct PcmFrames(ulong Value) : IQuantity<PcmFrames>
{
    /// <inheritdoc/>
    public static PcmFrames From(ulong value) => new PcmFrames(value);
}

/// <summary>
/// Storage slots of the audio pool
/// </summary>
/// <param name="Value">Number of slots</param>
internal readonly record struct SlotCount(ulong Value) : IQuantity<SlotCount>
{
    /// <inheritdoc/>
    public static SlotCount From(ulong value) => new SlotCount(value);
}

/// <summary>
/// Records of a bounded queue or table, or records handled in one step
/// </summary>
/// <param name="Value">Number of records</param>
internal readonly record struct RecordCount(ulong Value) : IQuantity<RecordCount>
{
    /// <inheritdoc/>
    public static RecordCount From(ulong value) => new RecordCount(value);
}

/// <summary>
/// Segments the audio pool tracks at once
/// </summary>
/// <param name="Value">Number of segments</param>
internal readonly record struct SegmentCount(ulong Value) : IQuantity<SegmentCount>
{
    /// <inheritdoc/>
    public static SegmentCount From(ulong value) => new SegmentCount(value);
}

/// <summary>
/// Fact records (segment boundaries, production ends) reserved in a fact queue
/// </summary>
/// <param name="Value">Number of fact records</param>
internal readonly record struct FactCount(ulong Value) : IQuantity<FactCount>
{
    /// <inheritdoc/>
    public static FactCount From(ulong value) => new FactCount(value);
}

/// <summary>
/// Bytes in a destination storage format
/// </summary>
/// <param name="Value">Number of bytes</param>
internal readonly record struct PackedBytes(ulong Value) : IQuantity<PackedBytes>
{
    /// <inheritdoc/>
    public static PackedBytes From(ulong value) => new PackedBytes(value);
}

/// <summary>
/// Bytes of audio pool storage
/// </summary>
/// <param name="Value">Number of bytes</param>
internal readonly record struct StorageBytes(ulong Value) : IQuantity<StorageBytes>
{
    /// <inheritdoc/>
    public static StorageBytes From(ulong value) => new StorageBytes(value);
}

/// <summary>
/// Stereo DSD byte pairs, one byte of eight bits per channel
/// </summary>
/// <param name="Value">Number of byte pairs</param>
internal readonly record struct DsdBytePairs(ulong Value) : IQuantity<DsdBytePairs>
{
    /// <inheritdoc/>
    public static DsdBytePairs From(ulong value) => new DsdBytePairs(value);
}

/// <summary>
/// DSD bits per channel
/// </summary>
/// <param name="Value">Number of bits per channel</param>
internal readonly record struct DsdBits(ulong Value) : IQuantity<DsdBits>
{
    /// <inheritdoc/>
    public static DsdBits From(ulong value) => new DsdBits(value);

    /// <summary>
    /// Stereo byte pairs needed to hold these bits, the last one possibly partial; <c>ulong.MaxValue / 8 + 1</c>
    /// still fits
    /// </summary>
    /// <returns>The byte pairs covering the bits</returns>
    public DsdBytePairs CoveredPairs() => new DsdBytePairs(this.Value / 8 + (this.Value % 8 == 0 ? 0UL : 1UL));
}

/// <summary>
/// Frames of a native DSD output binding, each holding the mode's quantum of bits per channel
/// </summary>
/// <param name="Value">Number of frames</param>
internal readonly record struct NativeDsdFrames(ulong Value) : IQuantity<NativeDsdFrames>
{
    /// <inheritdoc/>
    public static NativeDsdFrames From(ulong value) => new NativeDsdFrames(value);
}

/// <summary>
/// Frames of a DoP output binding: PCM carrier frames of 16 DSD bits per channel
/// </summary>
/// <param name="Value">Number of frames</param>
internal readonly record struct CarrierFrames(ulong Value) : IQuantity<CarrierFrames>
{
    /// <inheritdoc/>
    public static CarrierFrames From(ulong value) => new CarrierFrames(value);
}

/// <summary>
/// Frame count of a pause or skip, in the unit of the output binding it was computed for
/// </summary>
/// <param name="Value">Number of frames</param>
internal readonly record struct ControlFrames(ulong Value) : IQuantity<ControlFrames>
{
    /// <inheritdoc/>
    public static ControlFrames From(ulong value) => new ControlFrames(value);
}
