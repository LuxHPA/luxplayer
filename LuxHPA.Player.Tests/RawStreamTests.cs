// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Protocol.Messages;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The middleware streams: wire PCM published into the pool as the engine's samples, and Opus packets decoded into it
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

    /// <summary>
    /// Wire PCM passes the frames the output took back: the staged bytes short of a frame are less than a unit, and
    /// the published frames count only once reclaimed
    /// </summary>
    [Fact]
    public void PcmPassedUnitsAreTheFramesTakenBack()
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
            SampleType = PcmSampleType.SignedInteger, ValidBits = 16, SlotBits = 16,
            Endianness = Endianness.Little, SampleRateHz = 48_000, Channels = RawStream.StreamChannels,
        };
        Assert.Null(RawStream.Prepare(controller, parts.Producer, format, WireLayout.Pcm, out RawStream? stream));

        // Two frames of 16-bit stereo and half a frame
        Assert.Null(stream.Push(parts.Producer, new byte[10], out int copied));
        Assert.Equal(10, copied);
        Assert.Equal(0ul, stream.PassedUnits);
        Assert.Null(stream.TryFlush(parts.Producer));
        Assert.Equal(0ul, stream.PassedUnits);

        Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
        OutputBinding binding = OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(1), rate));
        Assert.Null(rig.BindEndpoint(binding));
        Assert.Null(rig.Prepare(new PrepareRequest(binding, PrepareMode.Content, binding.Frames(2)), out PrepareResult result));
        Assert.Equal(PrepareOutcome.Batch, result.Outcome);
        Assert.Null(rig.Commit(result.Batch.Pcm.Plan.Id, binding, OutputFrames.Pcm(new PcmFrames(2)), out _));
        ulong reclaimed = 0;
        for (int turn = 0; turn < 64 && reclaimed == 0; turn++)
        {
            Assert.Null(rig.Service(out _));
            Assert.Null(stream.Reclaim(parts.Producer, out reclaimed));
        }
        Assert.Equal(8ul, reclaimed);
        Assert.Equal(2ul, stream.PassedUnits);
    }

    /// <summary>
    /// Wire DSD passes four units of each channel for every byte: the staged bytes short of an output frame count as
    /// passed until more audio makes a whole frame of them, or End publishes them
    /// </summary>
    [Fact]
    public void DsdPassedUnitsCountTheBytesHeldBack()
    {
        PoolLayout layout = new PoolLayout(
            new SlotCount(2), new StorageBytes(16 * 1024), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
            new FactCount(2), new FactCount(2));
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(32)), out RenderStorage? renderStorage));
        Assert.Null(Renderer.AttachHeld(
            renderStorage, parts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? renderer));
        using Rig rig = Rig.Create(renderer);
        Assert.Null(EngineController.WithOutput(parts.Ledger, new PlaybackEpoch(1), new CommandSeq(0), rig.Owner, out EngineController? controller));
        Assert.Null(DsdBitRate.Create(2_822_400, out DsdBitRate bitrate));
        AudioFormat.Dsd format = new AudioFormat.Dsd
        {
            Packing = DsdPacking.Raw, Layout = DsdLayout.Interleaved, BitRateHz = bitrate.Value,
            Channels = RawStream.StreamChannels, BitOrder = DsdBitOrder.MsbFirst,
        };
        // A native 32-bit output frame is four bytes of each channel
        Assert.Null(RawStream.Prepare(
            controller, parts.Producer, format, WireLayout.Dsd(BitstreamMode.Native32, bitrate), out RawStream? stream));

        Assert.Null(stream.Push(parts.Producer, new byte[6], out _));
        Assert.Equal(24ul, stream.PassedUnits);
        Assert.Null(stream.Push(parts.Producer, new byte[2], out _));
        Assert.Equal(0ul, stream.PassedUnits);
        Assert.Null(stream.TryFlush(parts.Producer));
        Assert.Equal(0ul, stream.PassedUnits);
        Assert.Null(stream.Push(parts.Producer, new byte[2], out _));
        Assert.Equal(8ul, stream.PassedUnits);
        Assert.Null(stream.TryFinish(parts.Producer, out FinishProgress progress));
        Assert.Equal(FinishProgress.Finished, progress);
        Assert.Equal(0ul, stream.PassedUnits);
    }

    /// <summary>
    /// A stream whose packets all decode to pre-skip publishes no block, and gives back their wire bytes at the first
    /// reclaim after it finished, with no slot out
    /// </summary>
    [Fact]
    public void OpusGivesBackTheBytesOfDroppedPacketsWithoutABlock()
    {
        // A CELT packet of 20 ms: 960 units, all of them pre-skip
        byte[] packet = [0x00, 0x02, 0xF8, 0x00];
        ScriptedDecoder decoder = new ScriptedDecoder(sample => 0);
        using OpusRig rig = OpusRig.Create(decoder, 960, out OpusStream stream);

        Assert.Null(stream.Declare(rig.Producer, 960));
        Assert.Null(stream.Push(rig.Producer, packet, out _));
        Assert.Null(stream.TryFinish(rig.Producer, out FinishProgress progress));
        Assert.Equal(FinishProgress.Finished, progress);
        Assert.False(stream.HoldsSlots);
        Assert.Equal(960ul, stream.PassedUnits);
        Assert.Null(stream.Reclaim(rig.Producer, out ulong bytes));
        Assert.Equal((ulong)packet.Length, bytes);
        Assert.Null(stream.Reclaim(rig.Producer, out bytes));
        Assert.Equal(0ul, bytes);
    }

    /// <summary>
    /// An Opus stream plays the declared units past the pre-skip: it drops the pre-skip and the padding of the last
    /// block, counts the pre-skip as played, and gives back as credit every wire byte it received
    /// </summary>
    [Fact]
    public void OpusDropsThePreSkipAndThePaddingAndGivesBackEveryWireByte()
    {
        // A CELT packet of 20 ms: 960 units
        byte[] packet = [0x00, 0x02, 0xF8, 0x00];
        byte[] first = [.. packet, .. packet, .. packet];
        byte[] last = [.. packet, .. packet];
        ScriptedDecoder decoder = new ScriptedDecoder(sample => (short)((sample % 2 == 0 ? 1 : -1) * (sample / 2)));
        using OpusRig rig = OpusRig.Create(decoder, 312, out OpusStream stream);

        Assert.Equal(1, decoder.Resets);
        Assert.Null(stream.Declare(rig.Producer, 2880));
        Assert.Null(stream.Push(rig.Producer, first, out int copied));
        Assert.Equal(first.Length, copied);
        // The last block declares fewer units than its packets decode to
        Assert.Null(stream.Declare(rig.Producer, 1000));
        Assert.Null(stream.Push(rig.Producer, last, out copied));
        Assert.Equal(last.Length, copied);
        Assert.Null(stream.TryFinish(rig.Producer, out FinishProgress progress));
        Assert.Equal(FinishProgress.Finished, progress);
        Assert.Equal(312ul, stream.DroppedUnits);
        Assert.Equal(312ul, stream.PassedUnits);

        CanonicalPcmFrame[] played = rig.Play();
        Assert.Equal(3880 - 312, played.Length);
        Assert.Equal(new CanonicalPcmFrame(312 << 16, -312 << 16), played[0]);
        Assert.Equal(new CanonicalPcmFrame(3879 << 16, -3879 << 16), played[played.Length - 1]);
        Assert.Equal((ulong)(first.Length + last.Length), rig.Reclaim(stream));
        Assert.Equal(3880ul, stream.PassedUnits);
        Assert.False(stream.HoldsSlots);
    }

    /// <summary>
    /// A decoded 16-bit sample fills the top of its engine word, the extremes included
    /// </summary>
    [Fact]
    public void OpusSamplesFillTheTopOfTheEngineWords()
    {
        // A CELT packet of 2.5 ms: 120 units
        byte[] packet = [0x00, 0x02, 0xE0, 0x00];
        short[] script = [short.MaxValue, short.MinValue, 1, -1, 0x4000, -0x2000];
        ScriptedDecoder decoder = new ScriptedDecoder(sample => sample < script.Length ? script[sample] : (short)0);
        using OpusRig rig = OpusRig.Create(decoder, 0, out OpusStream stream);

        Assert.Null(stream.Declare(rig.Producer, 120));
        Assert.Null(stream.Push(rig.Producer, packet, out _));
        Assert.Null(stream.TryFinish(rig.Producer, out FinishProgress progress));
        Assert.Equal(FinishProgress.Finished, progress);

        CanonicalPcmFrame[] played = rig.Play();
        Assert.Equal(120, played.Length);
        Assert.Equal(
            [
                new CanonicalPcmFrame(short.MaxValue << 16, int.MinValue),
                new CanonicalPcmFrame(1 << 16, -(1 << 16)),
                new CanonicalPcmFrame(1 << 30, -(1 << 29)),
            ],
            played.AsSpan(0, 3).ToArray());
        Assert.Equal(4ul, rig.Reclaim(stream));
    }

    /// <summary>
    /// A skip longer than the decoded audio in the pool advances through the packets the stream still queues: the
    /// player holds them, and they decode as the skip frees the slots
    /// </summary>
    [Fact]
    public void OpusSkipAdvancesThroughTheQueuedPackets()
    {
        // Twenty CELT packets of 20 ms: 19200 units, of which the pool decodes four blocks of 2048
        byte[] packet = [0x00, 0x02, 0xF8, 0x00];
        byte[] packets = Enumerable.Repeat(packet, 20).SelectMany(bytes => bytes).ToArray();
        ScriptedDecoder decoder = new ScriptedDecoder(sample => (short)(sample / 2));
        using OpusRig rig = OpusRig.Create(decoder, 0, out OpusStream stream);

        Assert.Null(stream.Declare(rig.Producer, 19_200));
        Assert.Null(stream.Push(rig.Producer, packets, out _));
        SkipResult skip = rig.Skip(stream, 15_000);
        Assert.Equal(new ControlFrames(15_000), skip.Advanced);
        Assert.Null(stream.TryFinish(rig.Producer, out FinishProgress progress));
        Assert.Equal(FinishProgress.Finished, progress);
        CanonicalPcmFrame[] played = rig.Play();
        Assert.Equal(19_200 - 15_000, played.Length);
        Assert.Equal(15_000 << 16, played[0].Left);
    }

    /// <summary>
    /// A packet that decodes to fewer units than its TOC declares fails the stream as a decode error: the positions of
    /// the epoch count the units of the TOC
    /// </summary>
    [Fact]
    public void OpusPacketShortOfItsTocUnitsIsADecodeError()
    {
        // A CELT packet of 20 ms: 960 units, of which the decoder trims 312
        byte[] packet = [0x00, 0x02, 0xF8, 0x00];
        ScriptedDecoder decoder = new ScriptedDecoder(sample => 0) { Trimmed = 312 };
        using OpusRig rig = OpusRig.Create(decoder, 312, out OpusStream stream);

        Assert.Null(stream.Declare(rig.Producer, 960));
        RawError? error = stream.Push(rig.Producer, packet, out _);
        Assert.Equal(RawErrorKind.Decode, error?.Kind);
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

    #region Nested types

    /// <summary>
    /// A decoder that decodes each packet to the units its TOC declares, the samples of the stream following a script
    /// </summary>
    private sealed class ScriptedDecoder : IOpusDecoder
    {
        #region Fields

        /// <summary>
        /// The value of each interleaved sample of the stream, by its index
        /// </summary>
        private readonly Func<int, short> _script;

        /// <summary>
        /// The index of the next sample
        /// </summary>
        private int _next;

        #endregion

        #region Constructor

        /// <summary>
        /// A decoder whose samples follow <paramref name="script"/>
        /// </summary>
        /// <param name="script">The value of each interleaved sample, by its index</param>
        public ScriptedDecoder(Func<int, short> script)
        {
            this._script = script;
        }

        #endregion

        #region Public methods

        /// <summary>
        /// Decodes a packet to the units of its TOC, less <see cref="Trimmed"/>
        /// </summary>
        /// <param name="packet">The packet</param>
        /// <param name="pcm">Receives the frames</param>
        /// <returns>The frames decoded</returns>
        public int Decode(ReadOnlySpan<byte> packet, Span<short> pcm)
        {
            int frames = (int)AudioFormat.Opus.PacketUnits(packet) - this.Trimmed;

            for (int index = 0; index < 2 * frames; index++)
                pcm[index] = this._script(this._next++);
            return frames;
        }

        /// <summary>
        /// Returns to the start of the stream
        /// </summary>
        public void Reset()
        {
            this.Resets++;
            this._next = 0;
        }

        /// <summary>
        /// Nothing to release
        /// </summary>
        public void Dispose()
        {
        }

        #endregion

        #region Properties

        /// <summary>
        /// The resets received
        /// </summary>
        public int Resets { get; private set; }

        /// <summary>
        /// The frames each packet decodes to short of its TOC units
        /// </summary>
        public int Trimmed { get; init; }

        #endregion
    }

    /// <summary>
    /// A pool of four blocks with its engine controller and a renderer at 48 kHz that plays what an Opus stream
    /// publishes
    /// </summary>
    private sealed class OpusRig : IDisposable
    {
        #region Fields

        /// <summary>
        /// The renderer
        /// </summary>
        private readonly Rig _renderer;

        /// <summary>
        /// The binding the renderer plays at
        /// </summary>
        private readonly OutputBinding _binding;

        #endregion

        #region Constructor

        /// <summary>
        /// A rig of <paramref name="renderer"/> on the pool of <paramref name="producer"/>
        /// </summary>
        /// <param name="renderer">The renderer</param>
        /// <param name="producer">The pool producer</param>
        /// <param name="binding">The binding the renderer plays at</param>
        private OpusRig(Rig renderer, PoolProducer producer, OutputBinding binding)
        {
            this._renderer = renderer;
            this.Producer = producer;
            this._binding = binding;
        }

        #endregion

        #region Public methods

        /// <summary>
        /// A rig with an Opus stream prepared on it
        /// </summary>
        /// <param name="decoder">The decoder of the stream</param>
        /// <param name="preSkip">The pre-skip of the epoch</param>
        /// <param name="stream">The stream</param>
        /// <returns>The rig</returns>
        public static OpusRig Create(IOpusDecoder decoder, uint preSkip, out OpusStream stream)
        {
            PoolLayout layout = new PoolLayout(
                new SlotCount(4), new StorageBytes(RawStream.BlockBytes), new SegmentCount(6), new RecordCount(4), new RecordCount(16),
                new FactCount(6), new FactCount(6));
            Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
            PoolParts parts = new PoolStorage(validated).Split();
            Assert.Null(RenderStorage.Create(
                validated, new RenderLimits(new PcmFrames(2048), new RecordCount(22), new DsdBits(32 * 2048)), out RenderStorage? storage));
            Assert.Null(Renderer.AttachHeld(
                storage, parts.Receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed, out Renderer? renderer));
            Rig rig = Rig.Create(renderer);
            Assert.Null(EngineController.WithOutput(parts.Ledger, new PlaybackEpoch(1), new CommandSeq(0), rig.Owner, out EngineController? controller));
            Assert.Null(OpusStream.Prepare(
                controller, parts.Producer, new AudioFormat.Opus { SampleRateHz = 48_000, Channels = 2 }, preSkip, decoder, out stream));
            Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
            OutputBinding binding = OutputBinding.Pcm(new PcmBinding(new EndpointEpoch(1), rate));
            Assert.Null(rig.BindEndpoint(binding));
            return new OpusRig(rig, parts.Producer, binding);
        }

        /// <summary>
        /// Plays every published frame, committing each batch in full
        /// </summary>
        /// <returns>The frames played</returns>
        public CanonicalPcmFrame[] Play()
        {
            List<CanonicalPcmFrame> played = new List<CanonicalPcmFrame>();

            while (true)
            {
                Assert.Null(this._renderer.Prepare(
                    new PrepareRequest(this._binding, PrepareMode.Content, this._binding.Frames(2048)), out PrepareResult result));
                if (result.Outcome != PrepareOutcome.Batch)
                    return played.ToArray();
                played.AddRange(result.Batch.Pcm.Samples.ToArray());
                Assert.Null(this._renderer.Commit(
                    result.Batch.Pcm.Plan.Id, this._binding, OutputFrames.Pcm(new PcmFrames((ulong)result.Batch.Pcm.Samples.Length)), out _));
            }
        }

        /// <summary>
        /// Skips <paramref name="frames"/> frames while the stream decodes into the slots the skip frees
        /// </summary>
        /// <param name="stream">The stream</param>
        /// <param name="frames">The frames to skip</param>
        /// <returns>The result of the skip</returns>
        public SkipResult Skip(OpusStream stream, ulong frames)
        {
            Assert.True(FrameControl.TryCreate(this._binding, this._binding.Frames(frames), out FrameControl control));
            Assert.Null(this._renderer.SubmitExecution(new ExecutionCommand(new PlaybackEpoch(1), new CommandSeq(1), ExecutionAction.Skip(control))));
            for (int turn = 0; turn < 256; turn++)
            {
                Assert.Null(this._renderer.Prepare(
                    new PrepareRequest(this._binding, PrepareMode.Content, this._binding.Frames(2048)), out PrepareResult result));
                Assert.Equal(PrepareOutcome.Deferred, result.Outcome);
                if (this._renderer.ExecutionSnapshot().LastSkip is { } skip)
                    return skip;
                Assert.Null(this._renderer.Service(out _));
                this.Reclaim(stream);
                Assert.Null(stream.TryFlush(this.Producer));
            }
            throw new InvalidOperationException("the skip did not end");
        }

        /// <summary>
        /// Reclaims every block the renderer gave back
        /// </summary>
        /// <param name="stream">The stream</param>
        /// <returns>The wire bytes the blocks stand for</returns>
        public ulong Reclaim(OpusStream stream)
        {
            ulong total = 0;

            for (int turn = 0; turn < 64; turn++)
            {
                Assert.Null(stream.Reclaim(this.Producer, out ulong bytes));
                total += bytes;
            }
            return total;
        }

        /// <summary>
        /// Disposes the renderer
        /// </summary>
        public void Dispose()
        {
            this._renderer.Dispose();
        }

        #endregion

        #region Properties

        /// <summary>
        /// The pool producer
        /// </summary>
        public PoolProducer Producer { get; }

        #endregion
    }

    #endregion
}
