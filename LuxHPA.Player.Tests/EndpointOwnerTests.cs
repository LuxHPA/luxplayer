// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Player.Outputs;
using System.Collections.Concurrent;

namespace LuxHPA.Player.Tests;

/// <summary>
/// What the owners of the native output and of stdout do alike: the commands, the executor handed over and back, the
/// failures, the positions, and the run of the output thread
/// </summary>
[Collection(nameof(LogCollection))]
public sealed class EndpointOwnerTests
{
    #region Public methods

    /// <summary>
    /// A Start before any open returns the executor with a failure, and the owner then opens and plays
    /// </summary>
    /// <param name="stdout">Whether the output is stdout</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStartWithoutAnOpenOutputReturnsTheExecutor(bool stdout)
    {
        WithOwner(stdout, (owner, ports, control, parked) =>
        {
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            EndpointEvent refused = Assert.Single(Events(owner, ports));
            Assert.Equal(EndpointEventKind.Parked, refused.Kind);
            Assert.Equal(EndpointErrorKind.InvalidInput, refused.Failure?.Kind);

            Play(owner, ports, control, refused.Executor);
        });
    }

    /// <summary>
    /// An open while the output plays is refused as busy, and playback goes on
    /// </summary>
    /// <param name="stdout">Whether the output is stdout</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOpenWhileTheOutputPlaysIsBusy(bool stdout)
    {
        WithOwner(stdout, (owner, ports, control, parked) =>
        {
            Play(owner, ports, control, parked);
            EndpointEvent refused = TestSupport.OpenOutput(owner, ports, TestSupport.PcmBinding());
            Assert.Equal(EndpointErrorKind.Busy, refused.Failure?.Kind);
            TestSupport.Step(owner);
            Assert.NotNull(ports.Position());
        });
    }

    /// <summary>
    /// A Stop of an output that opened and never started reports Closed alone, and the output opens and plays again
    /// </summary>
    /// <param name="stdout">Whether the output is stdout</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStopWithoutAnExecutorReportsClosedAlone(bool stdout)
    {
        WithOwner(stdout, (owner, ports, control, parked) =>
        {
            Open(owner, ports);
            Assert.True(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Stop)));
            Assert.Equal(EndpointEventKind.Closed, Assert.Single(Events(owner, ports)).Kind);

            Play(owner, ports, control, parked);
        });
    }

    /// <summary>
    /// The abort returns the executor of a Start still queued, then reports Closed and Stopped, and the owner does
    /// nothing more
    /// </summary>
    /// <param name="stdout">Whether the output is stdout</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAbortReturnsTheExecutorOfAQueuedStart(bool stdout)
    {
        WithOwner(stdout, (owner, ports, control, parked) =>
        {
            Open(owner, ports);
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            ports.Abort();
            List<EndpointEvent> events = Events(owner, ports);
            Assert.Equal(
                [EndpointEventKind.Parked, EndpointEventKind.Closed, EndpointEventKind.Stopped],
                events.Select(sent => sent.Kind));
            Assert.All(events, sent => Assert.Null(sent.Failure));
            Assert.False(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Stop)));
            Assert.False(TestSupport.Step(owner));
        });
    }

    /// <summary>
    /// A shutdown with more events than the outbox holds ends the owner as busy
    /// </summary>
    /// <param name="stdout">Whether the output is stdout</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFullOutboxEndsTheOwnerAsBusy(bool stdout)
    {
        WithOwner(stdout, (owner, ports, control, parked) =>
        {
            Play(owner, ports, control, parked);
            // The executor that plays, the one queued, Closed and Stopped: one more than the outbox holds
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            ports.Abort();
            Assert.Equal(EndpointErrorKind.Busy, owner.Step(default, out _)?.Kind);
        });
    }

    /// <summary>
    /// A new endpoint epoch, which unbinds the engine, returns the executor without a failure
    /// </summary>
    /// <param name="stdout">Whether the output is stdout</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewEndpointEpochReturnsTheExecutorWithoutAFailure(bool stdout)
    {
        WithOwner(stdout, (owner, ports, control, parked) =>
        {
            Play(owner, ports, control, parked);
            Assert.Null(control.Invalidate(
                new InvalidationRequest(
                    new InvalidationSeq(1), new PlaybackEpoch(2), new EndpointEpoch(2), new CommandSeq(1)), out _));
            EndpointEvent returned = Assert.Single(Events(owner, ports));
            Assert.Equal(EndpointEventKind.Parked, returned.Kind);
            Assert.Null(returned.Failure);
            Assert.Null(returned.Format);
        });
    }

    /// <summary>
    /// A failure of the engine returns the executor with it, once
    /// </summary>
    /// <param name="stdout">Whether the output is stdout</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailureOfTheEngineReturnsTheExecutorWithIt(bool stdout)
    {
        WithOwner(stdout, (owner, ports, control, parked) =>
        {
            Play(owner, ports, control, parked);
            TestSupport.Step(owner, new MonotonicTime(2));
            // The engine refuses a time before the last
            TestSupport.Step(owner, new MonotonicTime(1));
            EndpointEvent returned = Assert.Single(Events(owner, ports));
            Assert.Equal(EndpointEventKind.Parked, returned.Kind);
            Assert.Equal(EndpointErrorKind.Control, returned.Failure?.Kind);
        });
    }

    /// <summary>
    /// The positions of every lane carry one sequence with no gap, and one that finds its lane full takes no number
    /// </summary>
    /// <param name="stdout">Whether the output is stdout</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePositionsCarryOneSequenceWithoutGaps(bool stdout)
    {
        WithOwner(stdout, (owner, ports, control, parked) =>
        {
            List<ulong> sequences = new List<ulong>();
            Open(owner, ports);
            Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
            for (int index = 0; index < 24; index++)
            {
                TestSupport.Step(owner);
                // Two turns of three of the native output find the position before unread; the written lane of stdout
                // gives its latest alone, so it is read at each turn
                if (!stdout && index % 3 != 0)
                    continue;
                PositionSample?[] samples = [ports.WrittenPosition(), ports.DrainedPosition(), ports.Position()];
                foreach (PositionSample? sample in samples)
                {
                    if (sample is { } taken)
                        sequences.Add(taken.Sequence.Value);
                }
            }
            sequences.Sort();
            Assert.NotEmpty(sequences);
            Assert.Equal(Enumerable.Range(0, sequences.Count).Select(value => (ulong)value), sequences);
        });
    }

    /// <summary>
    /// The run ends once the final events of a shutdown are taken, with the lines of its start and its end
    /// </summary>
    /// <param name="stdout">Whether the output is stdout</param>
    /// <param name="first">The line of the start</param>
    [Theory]
    [InlineData(false, "init output")]
    [InlineData(true, "init output stdout")]
    public void TheRunEndsOnceTheFinalEventsAreTaken(bool stdout, string first)
    {
        BlockingCollection<LogRecord> lines = new BlockingCollection<LogRecord>();

        Log.Install(new LogFilters(), lines);
        try
        {
            WithOwner(stdout, (owner, ports, _, _) =>
            {
                List<EndpointEventKind> kinds = new List<EndpointEventKind>();
                Task<EndpointError?> run = Task.Run(() => owner.Run(new MonotonicClock()));
                Assert.True(ports.TrySend(EndpointCommand.Of(EndpointCommandKind.Shutdown)));
                Assert.True(SpinWait.SpinUntil(
                    () =>
                    {
                        if (ports.Poll() is { } sent)
                            kinds.Add(sent.Kind);
                        return run.IsCompleted;
                    }, TimeSpan.FromSeconds(10)));
                if (ports.Poll() is { } last)
                    kinds.Add(last.Kind);
                Assert.Null(run.Result);
                Assert.Equal([EndpointEventKind.Closed, EndpointEventKind.Stopped], kinds);
            });
        }
        finally
        {
            Log.Uninstall();
        }
        Assert.Equal([first, "close output"], lines.Select(line => line.Message));
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Runs <paramref name="test"/> on an owner of the native output or of stdout, whose output plays all it is given,
    /// and a renderer that holds one PCM frame
    /// </summary>
    /// <param name="stdout">Whether the output is stdout</param>
    /// <param name="test">The test</param>
    private static void WithOwner(bool stdout, Fixture test)
    {
        if (stdout)
        {
            StdoutTests.WithFixture(new Sink(), (owner, ports, control, parked) => test(owner, ports, control, parked));
            return;
        }
        NativeOwnerTests.WithFixture(false, (owner, ports, device, control, parked) =>
        {
            device.Plays = true;
            test(owner, ports, control, parked);
        });
    }

    /// <summary>
    /// Opens the output of <paramref name="owner"/> at the binding of the tests, which must succeed
    /// </summary>
    /// <param name="owner">The owner</param>
    /// <param name="ports">The ports of the owner</param>
    private static void Open(EndpointOwner owner, EndpointPorts ports)
    {
        EndpointEvent opened = TestSupport.OpenOutput(owner, ports, TestSupport.PcmBinding());
        Assert.Equal(TestSupport.PcmBinding(), opened.Opened?.Binding);
    }

    /// <summary>
    /// Opens the output, starts <paramref name="parked"/> and turns until the output took its frame
    /// </summary>
    /// <param name="owner">The owner</param>
    /// <param name="ports">The ports of the owner</param>
    /// <param name="control">The owner of the controls</param>
    /// <param name="parked">The parked executor</param>
    private static void Play(EndpointOwner owner, EndpointPorts ports, ControlOwner control, Parked parked)
    {
        ulong accepted = 0;

        Open(owner, ports);
        Assert.True(ports.TrySend(EndpointCommand.Start(TestSupport.StartParked(control, parked))));
        for (int index = 0; index < 16 && accepted == 0; index++)
        {
            TestSupport.Step(owner);
            accepted = ports.Position()?.Position.Committed.Content.Count ?? 0;
        }
        Assert.Equal(1UL, accepted);
    }

    /// <summary>
    /// The events <paramref name="owner"/> sends in eight turns
    /// </summary>
    /// <param name="owner">The owner</param>
    /// <param name="ports">The ports of the owner</param>
    /// <returns>The events, oldest first</returns>
    private static List<EndpointEvent> Events(EndpointOwner owner, EndpointPorts ports)
    {
        List<EndpointEvent> events = new List<EndpointEvent>();
        for (int index = 0; index < 8; index++)
        {
            TestSupport.Step(owner);
            if (ports.Poll() is { } sent)
                events.Add(sent);
        }
        return events;
    }

    #endregion

    #region Nested types

    /// <summary>
    /// A writer that takes every byte
    /// </summary>
    private sealed class Sink : IStdoutWriter
    {
        /// <inheritdoc/>
        public StdoutWrite Write(ReadOnlySpan<byte> bytes, out int written)
        {
            written = bytes.Length;
            return StdoutWrite.Written;
        }
    }

    /// <summary>
    /// A test on an owner, its ports, the owner of the controls and the parked executor
    /// </summary>
    private delegate void Fixture(EndpointOwner owner, EndpointPorts ports, ControlOwner control, Parked parked);

    #endregion
}
