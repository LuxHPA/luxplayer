using LuxHPA.Output;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The middleware stream: wire PCM published into the pool as the engine's samples
/// </summary>
public sealed class RawStreamTests
{
    #region Public methods

    /// <summary>
    /// Wire PCM of each width fills the top bytes of the engine words, sample by sample
    /// </summary>
    /// <param name="bits">The width of a wire sample</param>
    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void WirePcmFillsTheTopBytesOfTheEngineWords(int bits)
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(2), new StorageBytes(16), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
            new FactCount(2), new FactCount(2));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(2), new RecordCount(2), new DsdBits(32)), out RenderStorage? renderStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, parts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? renderer));
        using Rig rig = Rig.Create(renderer);
        Assert.Null(EngineController.WithOutput(parts.Ledger, new PlaybackEpoch(1), new CommandSeq(0), rig.Owner, out EngineController? controller));
        AudioFormat.Pcm format = new AudioFormat.Pcm
        {
            SampleType = PcmSampleType.SignedInteger, ValidBits = (ushort)bits, SlotBits = (ushort)bits,
            Endianness = Endianness.Little, SampleRateHz = 48_000, Channels = RawStream.StreamChannels,
        };
        Assert.Null(RawStream.Prepare(controller, parts.Producer, format, WireLayout.Pcm, out RawStream? stream));

        // Two frames of little-endian samples, each byte distinct and the last one negative
        int sampleBytes = bits / 8;
        byte[] wire = Enumerable.Range(0, 4 * sampleBytes).Select(index => (byte)(0x81 + 7 * index)).ToArray();
        Assert.Null(stream.Push(parts.Producer, wire, out int copied));
        Assert.Equal(wire.Length, copied);
        Assert.Null(stream.TryFlush(parts.Producer));

        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        OutputBinding binding = OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(1), rate));
        Assert.Null(rig.BindEndpoint(binding));
        Assert.Null(rig.Prepare(new PrepareRequest(binding, PrepareMode.Content, binding.Frames(2)), out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.Equal(
            [
                new CanonicalPcmFrame(Word(wire, sampleBytes, 0), Word(wire, sampleBytes, 1)),
                new CanonicalPcmFrame(Word(wire, sampleBytes, 2), Word(wire, sampleBytes, 3)),
            ],
            result.Batch.Pcm.Samples.ToArray());
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The engine word of wire sample <paramref name="sample"/>: its bytes in the top of a 32-bit word
    /// </summary>
    /// <param name="wire">The wire bytes</param>
    /// <param name="sampleBytes">The bytes of one wire sample</param>
    /// <param name="sample">The index of the sample</param>
    /// <returns>The engine word</returns>
    private static int Word(byte[] wire, int sampleBytes, int sample)
    {
        int word = 0;
        for (int index = 0; index < sampleBytes; index++)
            word |= wire[sample * sampleBytes + index] << (8 * (4 - sampleBytes + index));
        return word;
    }

    #endregion
}
