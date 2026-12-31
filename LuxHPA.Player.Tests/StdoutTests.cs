// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Player.Outputs;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The stdout output: PCM committed before writing, short writes, would-block recovery,
/// zero-byte writes and DoP phase markers
/// </summary>
public sealed class StdoutTests
{
    #region Static properties

    /// <summary>
    /// The layout of the pool of the DoP content
    /// </summary>
    internal static PoolLayout DopLayout { get; } = new PoolLayout(
        new SlotCount(2), new StorageBytes(32), new SegmentCount(2), new RecordCount(2), new RecordCount(6),
        new FactCount(2), new FactCount(2));

    #endregion

    #region Public methods

    /// <summary>
    /// A PCM batch is committed before it is written, a turn that would block allocates nothing, and the rest of a
    /// short write goes out after the sink is stopped and reopened
    /// </summary>
    [Fact]
    public void PcmPayloadIsCommittedBeforeWriteAndShortWritesSurviveReopen()
    {
        TestWriter writer = new TestWriter(
            new ScriptedWrite(WriteAction.Prefix, 3), new ScriptedWrite(WriteAction.WouldBlock, 0),
            new ScriptedWrite(WriteAction.WouldBlock, 0), new ScriptedWrite(WriteAction.All, 0));
        WithFixture(writer, (owner, ports, control, parked) =>
        {
            OpenBinding(owner, ports, TestSupport.PcmBinding());
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));

            for (int index = 0; index < 8 && writer.Calls < 1; index++)
                TestSupport.Step(owner);
            Assert.Equal(1, writer.Calls);
            Assert.Equal(3, writer.Lengths[0]);
            Assert.Equal(new byte[] { 0x04, 0x03, 0x02 }, writer.Bytes[0].AsSpan(0, 3).ToArray());

            long before = GC.GetAllocatedBytesForCurrentThread();
            bool worked = TestSupport.Step(owner);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.False(worked);
            Assert.Equal(0, allocated);
            Assert.Equal(2, writer.Calls);
            Assert.NotNull(ports.Position());

            InvalidationRequest invalidation = new InvalidationRequest(
                new InvalidationSeq(1), new PlaybackEpoch(2), new EndpointEpoch(1), new CommandSeq(1));
            Assert.Null(control.Invalidate(invalidation, out InvalidationAdmission admission));
            Assert.Equal(InvalidationAdmission.Published, admission);
            TestSupport.Step(owner);
            Assert.Equal(3, writer.Calls);

            Assert.True(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Stop)));
            TestSupport.Step(owner);
            TestSupport.Step(owner);
            EndpointEvent? stopped = ports.Poll();
            Assert.Equal(EndpointEventKind.Parked, stopped?.Kind);
            Assert.Null(stopped!.Value.Failure);
            Parked returned = stopped.Value.Executor;
            AudioPositionSnapshot snapshot = returned.PositionSnapshot();
            Assert.Equal(new PlaybackEpoch(2), snapshot.Committed.Playback);
            // Playback invalidation changes the content identity, while accepted_transport counts
            // per endpoint and stays at the committed frame
            Assert.Equal(OutputFrames.Pcm(new PcmFrames(1)), snapshot.Committed.AcceptedTransport);
            Assert.Equal(TestSupport.PcmBinding(), snapshot.Committed.Binding);
            Assert.Null(control.PollAck(out InvalidationAck? ack));
            Assert.Equal(invalidation, ack?.Request);
            TestSupport.Step(owner);
            Assert.Equal(EndpointEventKind.Closed, ports.Poll()?.Kind);

            OpenBinding(owner, ports, TestSupport.PcmBinding());
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, returned))));
            bool measuredSuffix = false;
            for (int index = 0; index < 8; index++)
            {
                before = GC.GetAllocatedBytesForCurrentThread();
                TestSupport.Step(owner);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (writer.Calls >= 4)
                {
                    Assert.Equal(0, allocated);
                    measuredSuffix = true;
                    break;
                }
            }
            Assert.True(measuredSuffix);
            Assert.Equal(4, writer.Calls);
            Assert.Equal(0, writer.Lengths[1]);
            Assert.Equal(0, writer.Lengths[2]);
            Assert.Equal(5, writer.Lengths[3]);
            Assert.Equal(new byte[] { 0x01, 0xbc, 0xcc, 0xdd, 0xee }, writer.Bytes[3].AsSpan(0, 5).ToArray());
        });
    }

    /// <summary>
    /// A writer that always blocks still lets the sink stop, reopen, start and shut down, and the final events
    /// reach the control loop after the abort
    /// </summary>
    [Fact]
    public void PermanentWouldBlockStopOpenStartShutdownRecoversTerminalDeliveryWhileAbortedFull()
    {
        TestWriter writer = new TestWriter([.. Enumerable.Repeat(new ScriptedWrite(WriteAction.WouldBlock, 0), 8)]);
        WithFixture(writer, (owner, ports, control, parked) =>
        {
            OpenBinding(owner, ports, TestSupport.PcmBinding());
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            for (int index = 0; index < 8 && writer.Calls != 1; index++)
                TestSupport.Step(owner);
            Assert.Equal(1, writer.Calls);

            Assert.True(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Stop)));
            TestSupport.Step(owner);
            TestSupport.Step(owner);
            EndpointEvent? stopped = ports.Poll();
            Assert.Equal(EndpointEventKind.Parked, stopped?.Kind);
            Assert.Null(stopped!.Value.Failure);
            Parked returned = stopped.Value.Executor;
            TestSupport.Step(owner);
            Assert.Equal(EndpointEventKind.Closed, ports.Poll()?.Kind);

            OpenBinding(owner, ports, TestSupport.PcmBinding());
            Assert.Equal(1, writer.Calls);
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, returned))));
            for (int index = 0; index < 8 && writer.Calls != 2; index++)
                TestSupport.Step(owner);
            Assert.Equal(2, writer.Calls);

            Assert.True(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Shutdown)));
            TestSupport.Step(owner);
            TestSupport.Step(owner);
            Assert.False(TestSupport.Step(owner));
            ports.Abort();
            EndpointEvent? terminal = ports.Poll();
            Assert.Equal(EndpointEventKind.Parked, terminal?.Kind);
            Assert.Null(terminal!.Value.Failure);
            TestSupport.Step(owner);
            Assert.Equal(EndpointEventKind.Closed, ports.Poll()?.Kind);
            TestSupport.Step(owner);
            Assert.Equal(EndpointEventKind.Stopped, ports.Poll()?.Kind);
            Assert.False(TestSupport.Step(owner));
            Assert.Equal(2, writer.Calls);
        });
    }

    /// <summary>
    /// A write that takes nothing drops its block and the next turn writes again
    /// </summary>
    [Fact]
    public void WriteZeroDropsTheBlockAndKeepsWriting()
    {
        TestWriter writer = new TestWriter(new ScriptedWrite(WriteAction.Zero, 0));
        WithFixture(writer, (owner, ports, control, parked) =>
        {
            OpenBinding(owner, ports, TestSupport.PcmBinding());
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            for (int index = 0; index < 8 && writer.Calls != 2; index++)
                TestSupport.Step(owner);
            Assert.Equal(2, writer.Calls);
            Assert.Null(ports.Poll());
        });
    }

    /// <summary>
    /// DoP content from the real renderer keeps its phase markers across a short write
    /// </summary>
    [Fact]
    public void DopPayloadUsesTheRealRendererAndPreservesPhaseMarkers()
    {
        TestWriter writer = new TestWriter(
            new ScriptedWrite(WriteAction.Prefix, 1), new ScriptedWrite(WriteAction.WouldBlock, 0), new ScriptedWrite(WriteAction.All, 0),
            new ScriptedWrite(WriteAction.All, 0), new ScriptedWrite(WriteAction.All, 0), new ScriptedWrite(WriteAction.All, 0));
        Run(
            DopLayout,
            new StdoutSettings { Format = PcmFormat.S24PackedLe, DsdMode = BitstreamMode.Dop }, DopBinding(), true,
            false, writer, (owner, ports, control, parked) =>
        {
            OpenBinding(owner, ports, DopBinding());
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            for (int index = 0; index < 8 && writer.Calls < 5; index++)
                TestSupport.Step(owner);
            Assert.Equal(1, writer.Lengths[0]);
            Assert.Equal(0, writer.Lengths[1]);
            byte[] combined = new byte[18];
            int offset = 0;
            for (int index = 0; index < writer.Calls; index++)
            {
                int length = writer.Lengths[index];
                writer.Bytes[index].AsSpan(0, length).CopyTo(combined.AsSpan(offset));
                offset += length;
            }
            Assert.Equal(combined.Length, offset);
            Assert.Equal(
                new byte[]
                {
                    0x49, 0xd3, 0x05, 0xb1, 0x2c, 0x05, 0x69, 0x69, 0xfa, 0x69, 0x69, 0xfa, 0x69, 0x69, 0x05, 0x69,
                    0x69, 0x05,
                },
                combined);
        });
    }

    /// <summary>
    /// A refused open leaves the sink open before it as it was: the content goes out in its layout
    /// </summary>
    [Fact]
    public void ARefusedOpenKeepsTheLayoutOfTheOpenSink()
    {
        TestWriter writer = new TestWriter();
        WithFixture(writer, (owner, ports, control, parked) =>
        {
            OpenBinding(owner, ports, TestSupport.PcmBinding());
            EndpointEvent refused = TestSupport.OpenOutput(owner, ports, TestSupport.PcmBinding(rate: 44_100));
            Assert.Equal(EndpointErrorKind.InvalidInput, refused.Failure?.Kind);

            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            for (int index = 0; index < 8 && writer.Calls < 1; index++)
                TestSupport.Step(owner);
            Assert.Equal(
                new byte[] { 0x04, 0x03, 0x02, 0x01, 0xbc, 0xcc, 0xdd, 0xee },
                writer.Bytes[0].AsSpan(0, writer.Lengths[0]).ToArray());
        });
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The DoP binding at the 48 kHz client rate of endpoint 1
    /// </summary>
    /// <returns>The binding</returns>
    internal static OutputBinding DopBinding()
    {
        Assert.Null(DsdBitRate.Create(48_000 * (uint)BitstreamMode.Dop.Quantum, out DsdBitRate bitrate));
        Assert.True(BitstreamBinding.TryCreate(new EndpointEpoch(1), BitstreamMode.Dop, bitrate, 48_000, out BitstreamBinding binding));
        return OutputBinding.Bitstream(binding);
    }

    /// <summary>
    /// Runs <paramref name="test"/> on a stdout owner over <paramref name="writer"/> and the renderer of
    /// <see cref="WithRenderer"/>
    /// </summary>
    /// <param name="layout">The layout of the pool</param>
    /// <param name="settings">The stdout settings</param>
    /// <param name="binding">The binding of the renderer</param>
    /// <param name="dsd">Whether the content is DSD</param>
    /// <param name="serviceParked">Whether the parked executor is serviced before the test</param>
    /// <param name="writer">The writer of the owner</param>
    /// <param name="test">The test</param>
    private static void Run(
        PoolLayout layout, StdoutSettings settings, OutputBinding binding, bool dsd, bool serviceParked,
        IStdoutWriter writer, Fixture test) =>
        WithRenderer(layout, binding, dsd, serviceParked, (control, parked) =>
        {
            Assert.Null(StdoutOwner.Create(
                writer, settings, [48_000], 1, TimeSpan.FromMilliseconds(1), () => { }, out StdoutOwner? owner,
                out EndpointPorts? ports));
            test(owner, ports, control, parked);
        });

    /// <summary>
    /// Runs <paramref name="test"/> on a renderer bound to <paramref name="binding"/> that holds one PCM frame, or 13
    /// DSD bits when <paramref name="dsd"/>
    /// </summary>
    /// <param name="layout">The layout of the pool</param>
    /// <param name="binding">The binding of the renderer</param>
    /// <param name="dsd">Whether the content is DSD</param>
    /// <param name="serviceParked">Whether the parked executor is serviced before the test</param>
    /// <param name="test">The test</param>
    internal static void WithRenderer(
        PoolLayout layout, OutputBinding binding, bool dsd, bool serviceParked, Action<ControlOwner, Parked> test)
    {
        Assert.Null(layout.Validate(out ValidatedPoolLayout validated));
        PoolParts parts = new PoolStorage(validated).Split();
        Assert.Null(RenderStorage.Create(
            validated, new RenderLimits(new PcmFrames(1), new RecordCount(2), new DsdBits(32)), out RenderStorage? renderStorage));
        Assert.Null(ControlStorage.Create(new ControlLimits(new RecordCount(1), new RecordCount(8)), out ControlStorage? controlStorage));
        AdmissionLedger ledger = parts.Ledger;
        PoolProducer producer = parts.Producer;
        PoolReceiver receiver = parts.Receiver;
        if (dsd)
        {
            Assert.Null(ledger.TryAdmitDsd(
                new DsdSegmentDescriptor(new SegmentId(1), new PlaybackEpoch(1), new CanonicalDsdFormat(DopBinding().AsBitstream!.Value.Bitrate)),
                out AdmissionTicket? ticket));
            Assert.Null(producer.Begin(ticket));
            DsdProducerLease lease = TestSupport.DsdLease(producer);
            byte[] pairs = [0xd3, 0x2c, 0x4a, 0xb1];
            pairs.CopyTo(lease.Pairs);
            Assert.Null(lease.Publish(new DsdBits(13)));
        }
        else
        {
            Assert.Null(SampleRate.Create(48_000, out SampleRate rate));
            Assert.Null(ValidBits.Create(32, out ValidBits bits));
            Assert.Null(ledger.TryAdmit(
                new SegmentDescriptor(new SegmentId(1), new PlaybackEpoch(1), new CanonicalPcmFormat(rate, bits)),
                out AdmissionTicket? ticket));
            Assert.Null(producer.Begin(ticket));
            PcmProducerLease lease = TestSupport.PcmLease(producer);
            Assert.True(lease.TryWriteFrames(new PcmFrames(0), [new CanonicalPcmFrame(0x0102_0304, -0x1122_3344)]));
            Assert.Null(lease.Publish(new PcmFrames(1)));
        }
        Assert.Null(producer.Finish(ProductionOutcome.Complete));

        Assert.Null(Renderer.AttachHeld(
            renderStorage, receiver, new PlaybackEpoch(1), new EndpointEpoch(1), VolumeMode.Fixed,
            out Renderer? renderer));
        Assert.Null(renderer.BindEndpoint(binding));
        Assert.Null(controlStorage.Split().Wrap(renderer, out ControlOwner? control, out Parked parked));
        TestSupport.Release(control, parked);
        for (int index = 0; serviceParked && index < 8; index++)
        {
            if (parked.Service(out _) is not null)
                break;
        }
        test(control, parked);
        // The renderer is dropped with the fixture, wherever its executor ended up
        parked.Dispose();
        Assert.Null(renderStorage.RecoverTimelineNonRt(parts.Receiver));
        Assert.True(parts.Recover().Complete);
    }

    /// <summary>
    /// Runs <paramref name="test"/> on a PCM owner over <paramref name="writer"/> with the default settings
    /// </summary>
    /// <param name="writer">The writer of the owner</param>
    /// <param name="test">The test</param>
    internal static void WithFixture(IStdoutWriter writer, Fixture test) =>
        Run(
            new PoolLayout(
                new SlotCount(2), new StorageBytes(32), new SegmentCount(1), new RecordCount(1), new RecordCount(4),
                new FactCount(1), new FactCount(1)),
            new StdoutSettings(), TestSupport.PcmBinding(), false, true, writer, test);

    /// <summary>
    /// Opens the sink of <paramref name="owner"/> at <paramref name="target"/>, which must succeed
    /// </summary>
    /// <param name="owner">The owner</param>
    /// <param name="ports">The ports of the owner</param>
    /// <param name="target">The binding to open</param>
    private static void OpenBinding(StdoutOwner owner, EndpointPorts ports, OutputBinding target) =>
        Assert.Null(TestSupport.OpenOutput(owner, ports, target).Failure);

    #endregion

    #region Nested types

    /// <summary>
    /// What a scripted write does
    /// </summary>
    private enum WriteAction
    {
        /// <summary>
        /// Takes every byte
        /// </summary>
        All,
        /// <summary>
        /// Takes the length of the script
        /// </summary>
        Prefix,
        /// <summary>
        /// Takes nothing and would block
        /// </summary>
        WouldBlock,
        /// <summary>
        /// Reports a write of no byte
        /// </summary>
        Zero,
    }

    /// <summary>
    /// One write of the script of a <see cref="TestWriter"/>
    /// </summary>
    /// <param name="Action">What the write does</param>
    /// <param name="Length">The bytes a <see cref="WriteAction.Prefix"/> takes</param>
    private readonly record struct ScriptedWrite(WriteAction Action, int Length);

    /// <summary>
    /// A writer that plays a script of outcomes, one per call, and records what it
    /// took; past the script every write takes all
    /// </summary>
    private sealed class TestWriter : IStdoutWriter
    {
        #region Fields

        /// <summary>
        /// The script, one write per call; the default write takes every byte
        /// </summary>
        private readonly ScriptedWrite[] _actions = new ScriptedWrite[8];

        #endregion

        #region Constructor

        /// <summary>
        /// A writer that plays <paramref name="script"/>
        /// </summary>
        public TestWriter(params ScriptedWrite[] script) => script.CopyTo(this._actions, 0);

        #endregion

        #region Public methods

        /// <inheritdoc/>
        public StdoutWrite Write(ReadOnlySpan<byte> bytes, out int written)
        {
            ScriptedWrite scripted = this._actions[this.Calls];
            int call = this.Calls++;
            written = 0;
            switch (scripted.Action)
            {
                case WriteAction.All:
                    this.Lengths[call] = bytes.Length;
                    bytes.CopyTo(this.Bytes[call]);
                    written = bytes.Length;
                    return StdoutWrite.Written;
                case WriteAction.Prefix:
                    if (scripted.Length > bytes.Length)
                        throw new InvalidOperationException("prefix longer than the write");
                    this.Lengths[call] = scripted.Length;
                    bytes.Slice(0, scripted.Length).CopyTo(this.Bytes[call]);
                    written = scripted.Length;
                    return StdoutWrite.Written;
                case WriteAction.WouldBlock:
                    return StdoutWrite.WouldBlock;
                default:
                    return StdoutWrite.Written;
            }
        }

        #endregion

        #region Properties

        /// <summary>
        /// The writes made
        /// </summary>
        public int Calls { get; private set; }

        /// <summary>
        /// The bytes each write took
        /// </summary>
        public int[] Lengths { get; } = new int[8];

        /// <summary>
        /// The bytes each write took, from the start of its buffer
        /// </summary>
        public byte[][] Bytes { get; } = [.. Enumerable.Range(0, 8).Select(_ => new byte[16])];

        #endregion
    }

    /// <summary>
    /// A test on a stdout owner, its ports, the owner of the controls and the parked executor
    /// </summary>
    internal delegate void Fixture(StdoutOwner owner, EndpointPorts ports, ControlOwner control, Parked parked);

    #endregion
}
