// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.App;
using LuxHPA.Player.Diagnostics;

namespace LuxHPA.Player.Outputs;

/// <summary>
/// A failed call of the output library, as a value
/// </summary>
/// <param name="Status">The <c>LUX_ERR_*</c> code</param>
/// <param name="Message">What the library reported</param>
internal readonly record struct OutputFailure(OutputStatus Status, string Message)
{
    /// <summary>
    /// The failure an <see cref="OutputException"/> carries
    /// </summary>
    /// <param name="exception">The exception of the library</param>
    /// <returns>The failure</returns>
    public static OutputFailure From(OutputException exception) =>
        new OutputFailure(exception.Status, exception.Message);
}

/// <summary>
/// An output opened for playback: the ring the feeder fills and the calls of the open
/// output. Every method returns at once.
/// </summary>
internal interface IAudioOutput : IDisposable
{
    /// <summary>
    /// What the open applied
    /// </summary>
    OpenedOutput Opened { get; }

    /// <summary>
    /// Now, on the clock of <see cref="OutputState.TimeNs"/>
    /// </summary>
    ulong NowNs { get; }

    /// <summary>
    /// Opens a turn of writes on the ring, which stays open until the turn is disposed
    /// </summary>
    RingTurn Begin();

    /// <summary>
    /// The position and counters of the output
    /// </summary>
    OutputFailure? Status(out OutputState state);

    /// <summary>
    /// The failure that lost the output, once <see cref="OutputState.Lost"/> says it is
    /// lost
    /// </summary>
    OutputFailure? Lost();

    /// <summary>
    /// Drops the frames the device has not taken; the position starts again
    /// </summary>
    OutputFailure? Flush();

    /// <summary>
    /// Asks once whether what the ring held has left it as a format change needs: played,
    /// or handed to a device that closes without draining. A failure loses the output.
    /// </summary>
    OutputFailure? Drained(out bool drained);

    /// <summary>
    /// Whether the player plays: an empty ring counts as an underrun only then
    /// </summary>
    OutputFailure? SetPlaying(bool playing);

    /// <summary>
    /// Sets the hardware volume, gains in 16.16, and gives the level the control
    /// holds
    /// </summary>
    OutputFailure? SetVolume(int leftGain, int rightGain, out HardwareLevel level);
}

/// <summary>
/// A ring an output fills other than the ring of the output library
/// </summary>
internal interface IOutputRing
{
    /// <summary>
    /// Frames the ring holds when full
    /// </summary>
    ulong Capacity { get; }

    /// <summary>
    /// Frames the ring takes now
    /// </summary>
    ulong Free { get; }

    /// <summary>
    /// Copies the whole frames of <paramref name="frames"/> that fit into the ring and
    /// returns how many
    /// </summary>
    ulong Write(ReadOnlySpan<byte> frames);
}

/// <summary>
/// One turn of writes on the ring of an output: the ring of the output library, which the
/// writer of the turn holds open until it is disposed, or an <see cref="IOutputRing"/>
/// </summary>
internal ref struct RingTurn : IDisposable
{
    #region Fields

    /// <summary>
    /// The writer of the ring of the output library; the default one on another ring
    /// </summary>
    private OutputRing.Writer _writer;

    /// <summary>
    /// The other ring; null on the ring of the output library
    /// </summary>
    private readonly IOutputRing? _ring;

    #endregion

    #region Constructor

    /// <summary>
    /// A turn on the ring of the output library that <paramref name="writer"/> holds open
    /// </summary>
    /// <param name="writer">The writer that holds the ring open</param>
    public RingTurn(OutputRing.Writer writer)
    {
        this._writer = writer;
    }

    /// <summary>
    /// A turn on <paramref name="ring"/>
    /// </summary>
    /// <param name="ring">The ring</param>
    public RingTurn(IOutputRing ring)
    {
        this._ring = ring;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Copies the whole frames of <paramref name="frames"/> that fit into the ring and
    /// returns how many
    /// </summary>
    /// <param name="frames">The frames to copy</param>
    /// <returns>The frames copied</returns>
    public readonly ulong Write(ReadOnlySpan<byte> frames) =>
        this._ring is null ? this._writer.Write(frames) : this._ring.Write(frames);

    /// <summary>
    /// Ends the turn: the ring of the output library may close
    /// </summary>
    public void Dispose() => this._writer.Dispose();

    #endregion

    #region Properties

    /// <summary>
    /// Frames the ring holds when full
    /// </summary>
    public readonly ulong Capacity => this._ring is null ? this._writer.Capacity : this._ring.Capacity;

    /// <summary>
    /// Frames the ring takes now
    /// </summary>
    public readonly ulong Free => this._ring is null ? this._writer.Free : this._ring.Free;

    #endregion
}

/// <summary>
/// The device an output owner opens for playback
/// </summary>
internal interface IOutputDevice
{
    /// <summary>
    /// What the device takes, read without keeping it open
    /// </summary>
    /// <param name="query">What the device takes, null on a failure</param>
    /// <returns>The failure, null when the device was read</returns>
    OutputFailure? Query(out DeviceQuery? query);

    /// <summary>
    /// Opens the device as <paramref name="request"/> asks
    /// </summary>
    OutputFailure? Open(OutputRequest request, out IAudioOutput? output);
}

/// <summary>
/// The device of an output configuration through the output library
/// </summary>
internal sealed class NativeDevice : IOutputDevice
{
    #region Fields

    /// <summary>
    /// The configuration every query and open takes
    /// </summary>
    private readonly OutputConfig _config;

    #endregion

    #region Constructor

    /// <summary>
    /// The device of <paramref name="config"/>
    /// </summary>
    /// <param name="config">The configuration of the device</param>
    public NativeDevice(OutputConfig config)
    {
        this._config = config;
    }

    #endregion

    #region Public methods

    /// <inheritdoc/>
    public OutputFailure? Query(out DeviceQuery? query)
    {
        query = null;
        try
        {
            query = NativeOutput.Query(this._config);
            return null;
        }
        catch (OutputException e)
        {
            return OutputFailure.From(e);
        }
    }

    /// <inheritdoc/>
    public OutputFailure? Open(OutputRequest request, out IAudioOutput? output)
    {
        output = null;
        try
        {
            LuxHPA.Output.Output native = NativeOutput.Open(this._config, request);
            OpenedOutput opened = native.Opened;

            output = new NativeAudioOutput(native);
            Log.Write(LogComponent.Output, LogLevel.Info,
                $"output {opened.Id} opened: {this._config.Backend} {this._config.Device ?? "default"}, " +
                $"{(opened.Kind == SampleKind.Pcm ? ((PcmFormat)opened.Format).ToString() : ((DsdFormat)opened.Format).ToString())} at {request.Rate} Hz, " +
                $"buffer {opened.BufferFrames} frames, period {opened.PeriodFrames} frames, {opened.Access}, " +
                $"hardware rate {opened.PhysicalRate} Hz, hardware volume {opened.HardwareVolume}");
            return null;
        }
        catch (OutputException e)
        {
            Log.Write(LogComponent.Output, LogLevel.Debug,
                $"output {this._config.Backend} {this._config.Device ?? "default"} not opened for {request.Kind} {request.Format} at {request.Rate} Hz: {e.Message}");
            return OutputFailure.From(e);
        }
    }

    #endregion
}

/// <summary>
/// An <see cref="LuxHPA.Output.Output"/> of the library behind <see cref="IAudioOutput"/>
/// </summary>
internal sealed class NativeAudioOutput : IAudioOutput
{
    #region Fields

    /// <summary>
    /// The open output of the library
    /// </summary>
    private readonly LuxHPA.Output.Output _output;

    #endregion

    #region Constructor

    /// <summary>
    /// <paramref name="output"/> behind <see cref="IAudioOutput"/>
    /// </summary>
    /// <param name="output">The open output of the library</param>
    public NativeAudioOutput(LuxHPA.Output.Output output)
    {
        this._output = output;
    }

    #endregion

    #region Public methods

    /// <inheritdoc/>
    public RingTurn Begin() => new RingTurn(this._output.Ring.Begin());

    /// <inheritdoc/>
    public OutputFailure? Status(out OutputState state)
    {
        state = default;
        try
        {
            state = this._output.State;
            return null;
        }
        catch (OutputException e)
        {
            return OutputFailure.From(e);
        }
    }

    /// <inheritdoc/>
    public OutputFailure? Lost()
    {
        try
        {
            this._output.ThrowIfLost();
            return null;
        }
        catch (OutputException e)
        {
            return OutputFailure.From(e);
        }
    }

    /// <inheritdoc/>
    public OutputFailure? Flush()
    {
        try
        {
            this._output.Flush();
            return null;
        }
        catch (OutputException e)
        {
            return OutputFailure.From(e);
        }
    }

    /// <inheritdoc/>
    public OutputFailure? Drained(out bool drained)
    {
        drained = false;
        try
        {
            drained = this._output.Drained();
            return null;
        }
        catch (OutputException e)
        {
            return OutputFailure.From(e);
        }
    }

    /// <inheritdoc/>
    public OutputFailure? SetPlaying(bool playing)
    {
        try
        {
            this._output.SetPlaying(playing);
            return null;
        }
        catch (OutputException e)
        {
            return OutputFailure.From(e);
        }
    }

    /// <inheritdoc/>
    public OutputFailure? SetVolume(int leftGain, int rightGain, out HardwareLevel level)
    {
        level = default;
        try
        {
            level = this._output.SetVolume(leftGain, rightGain);
            return null;
        }
        catch (OutputException e)
        {
            return OutputFailure.From(e);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        this._output.Dispose();
        Log.Write(LogComponent.Output, LogLevel.Info, $"output {this._output.Opened.Id} closed");
    }

    #endregion

    #region Properties

    /// <inheritdoc/>
    public OpenedOutput Opened => this._output.Opened;

    /// <inheritdoc/>
    public ulong NowNs => NativeOutput.NowNs;

    #endregion
}

/// <summary>
/// The events of the output library, of every output of the process, kept for the
/// control loop: the latest level the hardware control took outside the player, and the
/// library's log lines. Each level also goes to <see cref="DeviceVolumeChanged"/>.
/// </summary>
internal static class NativeEvents
{
    #region Static fields

    /// <summary>
    /// Guards <see cref="s_followed"/>
    /// </summary>
    private static readonly Lock s_gate = new Lock();

    /// <summary>
    /// The latest level a hardware control took outside the player, until it is taken
    /// </summary>
    private static FollowedVolume? s_followed;

    #endregion

    #region Public methods

    /// <summary>
    /// Installs the handler of the library, with its log lines at
    /// <paramref name="level"/> handed to <paramref name="logLine"/>
    /// </summary>
    /// <param name="level">The level of the log lines handed over</param>
    /// <param name="logLine">Receives the log lines, null to drop them</param>
    public static void Install(LogLevel level, Action<LogLine>? logLine)
    {
        NativeOutput.SetEventHandler(outputEvent =>
        {
            switch (outputEvent)
            {
                case VolumeChanged changed:
                    lock (s_gate)
                        s_followed = changed.Volume;
                    DeviceVolumeChanged?.Invoke(changed.Volume);
                    break;
                case LogLine line:
                    logLine?.Invoke(line);
                    break;
            }
        }, level);
    }

    /// <summary>
    /// The latest level a hardware control took outside the player since the last
    /// call, if any: the device volume the control loop reports and adopts
    /// </summary>
    /// <returns>The latest level, null when none came since the last call</returns>
    public static FollowedVolume? TakeFollowedVolume()
    {
        lock (s_gate)
        {
            FollowedVolume? latest = s_followed;
            s_followed = null;
            return latest;
        }
    }

    #endregion

    #region Properties

    /// <summary>
    /// Receives every level a hardware control took outside the player, on the service
    /// thread of the library: <see cref="Configuration.AppConfig.DeviceVolumeChanged"/>
    /// </summary>
    public static Action<FollowedVolume>? DeviceVolumeChanged { get; set; }

    #endregion
}

/// <summary>
/// The output of the output library open in the process, as its owner thread publishes it:
/// what it plays with the underruns it counted, one instance read without allocating and
/// replaced only when it opens, closes or counts another underrun, each change handed to
/// <see cref="Changed"/>
/// </summary>
internal static class PlayingStream
{
    #region Static fields

    /// <summary>
    /// What the open output plays; null while none is open
    /// </summary>
    private static PlayerStream? s_current;

    /// <summary>
    /// The open output; null while none is open
    /// </summary>
    private static IAudioOutput? s_output;

    #endregion

    #region Public methods

    /// <summary>
    /// <paramref name="opened"/> opened to play <paramref name="stream"/>, with no underruns
    /// </summary>
    /// <param name="stream">What the output plays</param>
    /// <param name="opened">The output opened</param>
    public static void Opened(PlayerStream stream, IAudioOutput opened)
    {
        Volatile.Write(ref s_output, opened);
        Volatile.Write(ref s_current, stream);
        Changed?.Invoke(stream);
    }

    /// <summary>
    /// The open output closed; nothing changes when none was open
    /// </summary>
    public static void Closed()
    {
        if (s_current is null)
            return;
        Volatile.Write(ref s_current, null);
        Volatile.Write(ref s_output, null);
        Changed?.Invoke(null);
    }

    /// <summary>
    /// The open output; null while none is open. It may close while it is read.
    /// </summary>
    /// <returns>The open output, null while none is open</returns>
    public static IAudioOutput? Output() => Volatile.Read(ref s_output);

    /// <summary>
    /// The library counted <paramref name="count"/> underruns on the open output: the stream
    /// changes only when the count does
    /// </summary>
    /// <param name="count">The underruns the library counted</param>
    public static void Underruns(ulong count)
    {
        PlayerStream? current = s_current;

        if (current is null || current.Underruns == count)
            return;
        current = current with { Underruns = count };
        Volatile.Write(ref s_current, current);
        Changed?.Invoke(current);
    }

    /// <summary>
    /// What the open output plays, with its underruns; null while none is open
    /// </summary>
    /// <returns>The stream, null while no output is open</returns>
    public static PlayerStream? Read() => Volatile.Read(ref s_current);

    #endregion

    #region Properties

    /// <summary>
    /// Receives each change of <see cref="Read"/> on the owner thread of the output, which
    /// it must leave at once: <see cref="App.EmbeddedPlayer.StreamChanged"/>
    /// </summary>
    public static Action<PlayerStream?>? Changed { get; set; }

    #endregion
}
