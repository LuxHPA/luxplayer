// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Diagnostics;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using System.Runtime.InteropServices;

namespace LuxHPA.Player.Outputs;

/// <summary>
/// Formats the stdout sink accepts: the configured sample format at the declared rates,
/// and DSD when the configured mode fits that container
/// </summary>
internal sealed class StdoutSelection
{
    #region Fields

    /// <summary>
    /// The configured sample format
    /// </summary>
    private readonly PcmFormat _format;

    /// <summary>
    /// The configured DSD mode
    /// </summary>
    private readonly BitstreamMode _dsdMode;

    /// <summary>
    /// The declared rates, highest first
    /// </summary>
    private readonly uint[] _rates;

    #endregion

    #region Constructor

    /// <summary>
    /// The formats of <paramref name="format"/> and <paramref name="dsdMode"/> at <paramref name="rates"/>
    /// </summary>
    /// <param name="format">The configured sample format</param>
    /// <param name="dsdMode">The configured DSD mode</param>
    /// <param name="rates">The declared rates, highest first</param>
    private StdoutSelection(PcmFormat format, BitstreamMode dsdMode, uint[] rates)
    {
        this._format = format;
        this._dsdMode = dsdMode;
        this._rates = rates;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// The formats of <paramref name="settings"/> at <paramref name="rates"/>,
    /// deduplicated and highest first. Fails with <see cref="EndpointErrorKind.InvalidInput"/>
    /// when the sample format is not 16-bit, packed 24-bit or 32-bit little-endian, or
    /// <paramref name="rates"/> is empty, holds a zero or more than 64 rates.
    /// </summary>
    /// <param name="settings">The stdout settings</param>
    /// <param name="rates">The declared rates</param>
    /// <param name="selection">The formats, null on an error</param>
    /// <returns>The error, null when the formats are valid</returns>
    public static EndpointError? Create(StdoutSettings settings, IReadOnlyList<uint> rates, out StdoutSelection selection)
    {
        selection = null!;
        if ((settings.Format != PcmFormat.S16Le && settings.Format != PcmFormat.S24PackedLe && settings.Format != PcmFormat.S32Le)
            || rates.Count == 0 || rates.Count > 64 || rates.Contains(0u))
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        selection = new StdoutSelection(
            settings.Format, settings.DsdMode, rates.Distinct().OrderDescending().ToArray());
        return null;
    }

    /// <summary>
    /// The configured sample, at the PCM <paramref name="rate"/> when it is one of the
    /// rates
    /// </summary>
    /// <param name="rate">The PCM rate</param>
    /// <returns>The sample, null when the rate is not declared</returns>
    public PcmFormat? PcmSample(uint rate) => this._rates.Contains(rate) ? this._format : null;

    /// <summary>
    /// The binding for <paramref name="audioFormat"/>, if the sink accepts it
    /// </summary>
    /// <param name="audioFormat">The stream format</param>
    /// <param name="endpoint">The endpoint of the binding</param>
    /// <returns>The binding, null when the sink does not accept the format</returns>
    public OutputBinding? Binding(CanonicalAudioFormat audioFormat, EndpointEpoch endpoint)
    {
        OutputBinding binding;
        if (audioFormat.AsDsd is { } dsd)
        {
            ulong quantum = this._dsdMode.Quantum;
            if (!this.HasBitstream || dsd.Rate.Value % quantum != 0 || dsd.Rate.Value / quantum > uint.MaxValue
                || !BitstreamBinding.TryCreate(endpoint, this._dsdMode, dsd.Rate, (uint)(dsd.Rate.Value / quantum), out BitstreamBinding bitstream))
                return null;
            binding = OutputBinding.Bitstream(bitstream);
        }
        else
        {
            binding = OutputBinding.Pcm(new PcmBinding(endpoint, audioFormat.AsPcm!.Value.Rate));
        }
        return this.Open(binding, out _) is null ? binding : null;
    }

    /// <summary>
    /// Checks <paramref name="binding"/> against the configuration and gives the sink
    /// layout
    /// </summary>
    /// <param name="binding">The binding</param>
    /// <param name="representation">The layout of the sink</param>
    /// <returns>The error, null when the configuration takes the binding</returns>
    public EndpointError? Open(OutputBinding binding, out OutputRepresentation representation)
    {
        representation = default;
        if (!this._rates.Contains(binding.ClientRate))
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        if (!binding.IsBitstream)
        {
            representation = OutputRepresentation.Pcm(this._format);
            return null;
        }
        if (binding.AsBitstream!.Value.Mode != this._dsdMode || DsdFormat.ForRawLe(this._dsdMode, this._format.SampleBytes) is not { } dsd)
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        representation = this._dsdMode == BitstreamMode.Dop ? OutputRepresentation.Dop(dsd) : OutputRepresentation.NativeDsd(dsd);
        return null;
    }

    #endregion

    #region Properties

    /// <summary>
    /// Declared rates, highest first
    /// </summary>
    public IReadOnlyList<uint> PcmRates => this._rates;

    /// <summary>
    /// Whether the configured DSD mode fits the configured sample container
    /// </summary>
    private bool HasBitstream => DsdFormat.ForRawLe(this._dsdMode, this._format.SampleBytes) is not null;

    #endregion
}

/// <summary>
/// Outcome of one write of the stdout writer
/// </summary>
internal enum StdoutWrite
{
    /// <summary>
    /// Some bytes went out; the count tells how many
    /// </summary>
    Written,
    /// <summary>
    /// A signal interrupted the write before any byte went out
    /// </summary>
    Interrupted,
    /// <summary>
    /// The descriptor takes nothing now
    /// </summary>
    WouldBlock,
    /// <summary>
    /// The write failed
    /// </summary>
    Failed,
}

/// <summary>
/// Where the stdout owner writes: the process standard output in the application, a
/// writer of their own in tests
/// </summary>
internal interface IStdoutWriter
{
    /// <summary>
    /// Writes a prefix of <paramref name="bytes"/>; <paramref name="written"/> counts
    /// it for <see cref="StdoutWrite.Written"/>
    /// </summary>
    StdoutWrite Write(ReadOnlySpan<byte> bytes, out int written);
}

/// <summary>
/// The process standard output. On Unix a write goes to a duplicate of descriptor 1,
/// nonblocking on a pipe or a socket, so that a reader that stops reading holds up no turn of the
/// owner; terminals and other kinds stay blocking. A closed reader ends the process with SIGPIPE,
/// left to its default action. On Windows a write goes to a duplicate of
/// the standard output handle, in synchronous mode: a pipe is switched to PIPE_NOWAIT, files,
/// consoles and NUL stay blocking, and a broken pipe fails the write, whose block is dropped.
/// Disposing the writer makes the descriptor or the pipe blocking again.
/// </summary>
internal sealed partial class StdoutWriter : IStdoutWriter, IDisposable
{
    #region Constants

    /// <summary>
    /// <c>SIGPIPE</c>
    /// </summary>
    private const int Sigpipe = 13;

    /// <summary>
    /// <c>EPIPE</c>
    /// </summary>
    private const int Epipe = 32;

    /// <summary>
    /// <c>EINTR</c>
    /// </summary>
    private const int Eintr = 4;

    /// <summary>
    /// <c>F_GETFL</c>
    /// </summary>
    private const int GetFlags = 3;

    /// <summary>
    /// <c>STD_OUTPUT_HANDLE</c>
    /// </summary>
    private const int StdOutputHandle = -11;

    /// <summary>
    /// <c>GENERIC_WRITE</c>
    /// </summary>
    private const uint GenericWrite = 0x40000000;

    /// <summary>
    /// <c>FILE_READ_ATTRIBUTES</c>
    /// </summary>
    private const uint FileReadAttributes = 0x80;

    /// <summary>
    /// <c>FILE_TYPE_DISK</c>
    /// </summary>
    private const uint FileTypeDisk = 1;

    /// <summary>
    /// <c>FILE_TYPE_CHAR</c>
    /// </summary>
    private const uint FileTypeChar = 2;

    /// <summary>
    /// <c>FILE_TYPE_PIPE</c>
    /// </summary>
    private const uint FileTypePipe = 3;

    /// <summary>
    /// <c>PIPE_NOWAIT</c>
    /// </summary>
    private const uint PipeNowait = 1;

    /// <summary>
    /// <c>FILE_SYNCHRONOUS_IO_ALERT</c> and <c>FILE_SYNCHRONOUS_IO_NONALERT</c>
    /// </summary>
    private const uint FileSynchronousIo = 0x10 | 0x20;

    /// <summary>
    /// The FileModeInformation class of NtQueryInformationFile
    /// </summary>
    private const int FileModeInformation = 16;

    #endregion

    #region Fields

    /// <summary>
    /// The duplicate of descriptor 1, on Unix
    /// </summary>
    private readonly int _descriptor;

    /// <summary>
    /// The duplicate of the standard output handle, on Windows
    /// </summary>
    private readonly nint _handle;

    /// <summary>
    /// Whether the handle is a pipe, on Windows
    /// </summary>
    private readonly bool _pipe;

    /// <summary>
    /// Whether disposing makes the descriptor or the pipe blocking again
    /// </summary>
    private readonly bool _restoreBlocking;

    /// <summary>
    /// Whether the writer was disposed
    /// </summary>
    private bool _closed;

    #endregion

    #region Constructor

    /// <summary>
    /// A writer on the standard output of the process
    /// </summary>
    public StdoutWriter()
    {
        if (OperatingSystem.IsWindows())
            this._handle = DuplicateStdoutHandle(out this._pipe, out this._restoreBlocking);
        else
            this._descriptor = DuplicateStdoutDescriptor(out this._restoreBlocking);
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Makes the descriptor blocking again, if the writer made it nonblocking, and closes
    /// the duplicate
    /// </summary>
    public void Dispose()
    {
        if (this._closed)
            return;
        this._closed = true;
        if (OperatingSystem.IsWindows())
        {
            // Clear only PIPE_NOWAIT, keeping the read mode
            if (this._restoreBlocking && GetNamedPipeHandleState(this._handle, out uint state, 0, 0, 0, 0, 0))
            {
                uint blocking = state & ~PipeNowait;
                _ = SetNamedPipeHandleState(this._handle, ref blocking, 0, 0);
            }
            _ = CloseHandle(this._handle);
            return;
        }
        if (this._restoreBlocking)
        {
            try
            {
                _ = NativeOutput.SetNonBlocking(this._descriptor, false);
            }
            catch (OutputException error)
            {
                // A descriptor that cannot be restored is closed as it is
                Log.Write(LogComponent.Output, LogLevel.Warn, $"stdout not made blocking again: {error.Message}");
            }
        }
        _ = Close(this._descriptor);
    }

    /// <inheritdoc/>
    public StdoutWrite Write(ReadOnlySpan<byte> bytes, out int written)
    {
        written = 0;
        if (OperatingSystem.IsWindows())
        {
            if (!WriteFile(this._handle, ref MemoryMarshal.GetReference(bytes), (uint)bytes.Length, out uint taken, 0))
                return StdoutWrite.Failed;
            // A pipe in PIPE_NOWAIT that takes nothing is full
            if (this._pipe && taken == 0 && bytes.Length > 0)
                return StdoutWrite.WouldBlock;
            written = (int)taken;
            return StdoutWrite.Written;
        }
        nint count = WriteDescriptor(this._descriptor, ref MemoryMarshal.GetReference(bytes), bytes.Length);
        if (count >= 0)
        {
            written = (int)count;
            return StdoutWrite.Written;
        }
        int errno = Marshal.GetLastPInvokeError();
        if (errno == Epipe)
        {
            // The runtime ignores SIGPIPE: restore the default disposition and raise it
            _ = SetSignal(Sigpipe, 0);
            _ = Raise(Sigpipe);
        }
        if (errno == Eintr)
            return StdoutWrite.Interrupted;
        // EAGAIN is 11 on Linux, 35 on macOS and FreeBSD
        return errno == (OperatingSystem.IsLinux() ? 11 : 35) ? StdoutWrite.WouldBlock : StdoutWrite.Failed;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A duplicate of the standard output handle in synchronous mode; a pipe is made nonblocking, and
    /// <paramref name="restoreBlocking"/> tells whether it was blocking
    /// </summary>
    /// <param name="pipe">Whether the handle is a pipe</param>
    /// <param name="restoreBlocking">Whether disposing makes the pipe blocking again</param>
    /// <returns>The duplicate handle</returns>
    private static nint DuplicateStdoutHandle(out bool pipe, out bool restoreBlocking)
    {
        nint original = GetStdHandle(StdOutputHandle);
        nint process;
        nint handle;

        pipe = false;
        restoreBlocking = false;
        if (original == 0 || original == -1)
            throw new IOException("stdout has no handle");
        process = GetCurrentProcess();
        if (!DuplicateHandle(process, original, process, out handle, GenericWrite | FileReadAttributes, false, 0))
            throw new IOException($"stdout: DuplicateHandle failed with error {Marshal.GetLastPInvokeError()}");
        try
        {
            // A console is written synchronously. Any other handle must be in synchronous
            // mode: on an overlapped handle, WriteFile without an OVERLAPPED could still use
            // the buffer after returning. FileModeInformation reads that mode without any I/O.
            if (!GetConsoleMode(handle, out _))
            {
                // The I/O status block: a status or pointer, and the information
                Span<nint> io = stackalloc nint[2];
                int status = QueryInformationFile(handle, ref io[0], out uint mode, sizeof(uint), FileModeInformation);
                if (status != 0)
                    throw new IOException($"stdout: NtQueryInformationFile failed with status 0x{status:x8}");
                if ((mode & FileSynchronousIo) == 0)
                    throw new IOException("stdout requires a synchronous handle");
            }
            switch (GetFileType(handle))
            {
                case FileTypePipe:
                    pipe = true;
                    // These calls work on anonymous pipes too; a pipe that cannot be made
                    // nonblocking is refused
                    if (!GetNamedPipeHandleState(handle, out uint state, 0, 0, 0, 0, 0))
                        throw new IOException($"stdout: pipe state failed with error {Marshal.GetLastPInvokeError()}");
                    if ((state & PipeNowait) == 0)
                    {
                        uint nowait = state | PipeNowait;
                        if (!SetNamedPipeHandleState(handle, ref nowait, 0, 0))
                            throw new IOException($"stdout: PIPE_NOWAIT failed with error {Marshal.GetLastPInvokeError()}");
                        restoreBlocking = true;
                    }
                    break;
                case FileTypeDisk:
                case FileTypeChar:
                    break;
                default:
                    throw new IOException("unsupported stdout handle");
            }
        }
        catch (IOException)
        {
            _ = CloseHandle(handle);
            throw;
        }
        return handle;
    }

    /// <summary>
    /// A duplicate of descriptor 1, made nonblocking on a pipe or a socket
    /// </summary>
    /// <param name="restoreBlocking">Whether disposing makes the descriptor blocking again</param>
    /// <returns>The duplicate descriptor</returns>
    private static int DuplicateStdoutDescriptor(out bool restoreBlocking)
    {
        int descriptor;

        try
        {
            descriptor = NativeOutput.Duplicate(1);
        }
        catch (OutputException error)
        {
            throw new IOException($"stdout: {error.Message}");
        }
        try
        {
            int flags = Fcntl(descriptor, GetFlags);
            if (flags < 0)
                throw new IOException($"stdout: fcntl failed with errno {Marshal.GetLastPInvokeError()}");
            // O_ACCMODE and O_RDONLY
            if ((flags & 3) == 0)
                throw new IOException("stdout is not writable");
            // Other writable kinds, terminals and /dev/null included, stay blocking
            restoreBlocking = NativeOutput.IsPipeOrSocket(descriptor) && !NativeOutput.SetNonBlocking(descriptor, true);
        }
        catch (IOException)
        {
            _ = Close(descriptor);
            throw;
        }
        catch (OutputException error)
        {
            _ = Close(descriptor);
            throw new IOException($"stdout: {error.Message}");
        }
        return descriptor;
    }

    /// <summary>
    /// <c>GetStdHandle</c> of kernel32
    /// </summary>
    /// <param name="which">The standard handle</param>
    /// <returns>The handle</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "GetStdHandle")]
    private static partial nint GetStdHandle(int which);

    /// <summary>
    /// <c>GetCurrentProcess</c> of kernel32
    /// </summary>
    /// <returns>The pseudo handle of the process</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentProcess")]
    private static partial nint GetCurrentProcess();

    /// <summary>
    /// <c>DuplicateHandle</c> of kernel32
    /// </summary>
    /// <param name="sourceProcess">The process of the source</param>
    /// <param name="source">The handle to duplicate</param>
    /// <param name="targetProcess">The process of the duplicate</param>
    /// <param name="target">The duplicate</param>
    /// <param name="access">The access of the duplicate</param>
    /// <param name="inherit">Whether the duplicate is inherited</param>
    /// <param name="options">The options</param>
    /// <returns>Whether the call succeeded</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "DuplicateHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(
        nint sourceProcess, nint source, nint targetProcess, out nint target, uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    /// <summary>
    /// <c>CloseHandle</c> of kernel32
    /// </summary>
    /// <param name="handle">The handle</param>
    /// <returns>Whether the call succeeded</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    /// <summary>
    /// <c>GetConsoleMode</c> of kernel32
    /// </summary>
    /// <param name="handle">The handle</param>
    /// <param name="mode">The console mode</param>
    /// <returns>Whether the handle is a console</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "GetConsoleMode")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint handle, out uint mode);

    /// <summary>
    /// <c>NtQueryInformationFile</c> of ntdll; FILE_MODE_INFORMATION is one ULONG
    /// </summary>
    /// <param name="handle">The handle</param>
    /// <param name="io">The first word of the I/O status block</param>
    /// <param name="mode">The mode of the file</param>
    /// <param name="length">The bytes of <paramref name="mode"/></param>
    /// <param name="informationClass">The information class</param>
    /// <returns>The NTSTATUS</returns>
    [LibraryImport("ntdll.dll", EntryPoint = "NtQueryInformationFile")]
    private static partial int QueryInformationFile(nint handle, ref nint io, out uint mode, uint length, int informationClass);

    /// <summary>
    /// <c>GetFileType</c> of kernel32
    /// </summary>
    /// <param name="handle">The handle</param>
    /// <returns>The file type</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "GetFileType")]
    private static partial uint GetFileType(nint handle);

    /// <summary>
    /// <c>GetNamedPipeHandleStateW</c> of kernel32
    /// </summary>
    /// <param name="pipe">The pipe</param>
    /// <param name="state">The state of the pipe</param>
    /// <param name="instances">Unused, zero</param>
    /// <param name="maxCollectionCount">Unused, zero</param>
    /// <param name="collectDataTimeout">Unused, zero</param>
    /// <param name="userName">Unused, zero</param>
    /// <param name="userNameLength">Unused, zero</param>
    /// <returns>Whether the call succeeded</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "GetNamedPipeHandleStateW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeHandleState(
        nint pipe, out uint state, nint instances, nint maxCollectionCount, nint collectDataTimeout, nint userName,
        uint userNameLength);

    /// <summary>
    /// <c>SetNamedPipeHandleState</c> of kernel32
    /// </summary>
    /// <param name="pipe">The pipe</param>
    /// <param name="mode">The mode to set</param>
    /// <param name="maxCollectionCount">Unused, zero</param>
    /// <param name="collectDataTimeout">Unused, zero</param>
    /// <returns>Whether the call succeeded</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "SetNamedPipeHandleState", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetNamedPipeHandleState(nint pipe, ref uint mode, nint maxCollectionCount, nint collectDataTimeout);

    /// <summary>
    /// <c>WriteFile</c> of kernel32
    /// </summary>
    /// <param name="file">The handle</param>
    /// <param name="bytes">The first byte to write</param>
    /// <param name="count">The bytes to write</param>
    /// <param name="written">The bytes written</param>
    /// <param name="overlapped">Unused, zero</param>
    /// <returns>Whether the call succeeded</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "WriteFile", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(nint file, ref byte bytes, uint count, out uint written, nint overlapped);

    /// <summary>
    /// <c>close</c> of libc
    /// </summary>
    /// <param name="descriptor">The descriptor</param>
    /// <returns>0, or -1 on an error</returns>
    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);

    /// <summary>
    /// <c>fcntl</c> of libc
    /// </summary>
    /// <param name="descriptor">The descriptor</param>
    /// <param name="command">The command</param>
    /// <returns>The result of the command, or -1 on an error</returns>
    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int Fcntl(int descriptor, int command);

    /// <summary>
    /// <c>write</c> of libc
    /// </summary>
    /// <param name="descriptor">The descriptor</param>
    /// <param name="bytes">The first byte to write</param>
    /// <param name="count">The bytes to write</param>
    /// <returns>The bytes written, or -1 on an error</returns>
    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static partial nint WriteDescriptor(int descriptor, ref byte bytes, nint count);

    /// <summary>
    /// <c>signal</c> of libc
    /// </summary>
    /// <param name="signal">The signal</param>
    /// <param name="handler">The disposition, 0 for the default one</param>
    /// <returns>The previous disposition</returns>
    [LibraryImport("libc", EntryPoint = "signal")]
    private static partial nint SetSignal(int signal, nint handler);

    /// <summary>
    /// <c>raise</c> of libc
    /// </summary>
    /// <param name="signal">The signal</param>
    /// <returns>0, or nonzero on an error</returns>
    [LibraryImport("libc", EntryPoint = "raise")]
    private static partial int Raise(int signal);

    #endregion
}

/// <summary>
/// Stdout output: writes the rendered PCM or DSD bytes to a writer, the process standard
/// output in the application. Each batch is committed to the engine before it is written, then
/// kept until every byte is out, across short writes, flushes and Close/Open. With no device
/// clock, the position reported is what has been written. The writer never pauses:
/// without content it writes silence, in the last layout opened, and a failed write drops its
/// block and playback goes on.
/// </summary>
internal sealed class StdoutOwner
{
    #region Fields

    /// <summary>
    /// Where the bytes go
    /// </summary>
    private readonly IStdoutWriter _writer;

    /// <summary>
    /// The formats the sink accepts
    /// </summary>
    private readonly StdoutSelection _selection;

    /// <summary>
    /// Most frames in a batch
    /// </summary>
    private readonly uint _maximumFrames;

    /// <summary>
    /// Wait after a turn that did no work
    /// </summary>
    private readonly TimeSpan _ownerPoll;

    /// <summary>
    /// The lanes to the control loop
    /// </summary>
    private readonly EndpointPorts _ports;

    /// <summary>
    /// Wakes the control loop
    /// </summary>
    private readonly Action _reactor;

    /// <summary>
    /// Wakes the owner after a command or the abort
    /// </summary>
    private readonly AutoResetEvent _signal = new AutoResetEvent(false);

    /// <summary>
    /// The events waiting for the event lane
    /// </summary>
    private readonly Outbox _delivery = new Outbox(3);

    /// <summary>
    /// The packed bytes of the block being written
    /// </summary>
    private readonly byte[] _bytes;

    /// <summary>
    /// The sequence of the next position; null once it is exhausted
    /// </summary>
    private ObservationSeq? _sequence = new ObservationSeq(0);

    /// <summary>
    /// The running render executor, during playback
    /// </summary>
    private Running? _running;

    /// <summary>
    /// The open sink
    /// </summary>
    private OpenedEndpoint? _opened;

    /// <summary>
    /// The layout of the open sink
    /// </summary>
    private OutputRepresentation _openedRepresentation;

    /// <summary>
    /// The layout of the silence written without a running executor: that of the last sink opened, else the
    /// configured PCM format
    /// </summary>
    private OutputRepresentation _idle;

    /// <summary>
    /// The DoP marker of the next frame of that silence
    /// </summary>
    private DopPhase _idlePhase = DopPhase.Marker05;

    /// <summary>
    /// The first byte of the block not yet written
    /// </summary>
    private int _cursor;

    /// <summary>
    /// The end of the block
    /// </summary>
    private int _end;

    /// <summary>
    /// The blocks dropped by failed writes since a write last worked
    /// </summary>
    private long _dropped;

    /// <summary>
    /// Whether the owner loop has ended
    /// </summary>
    private bool _stopped;

    /// <summary>
    /// Whether the next batch is silence
    /// </summary>
    private bool _silence;

    /// <summary>
    /// Whether the drained position of the content was published
    /// </summary>
    private bool _drained;

    /// <summary>
    /// The position once the batch being written is out
    /// </summary>
    private PositionSample? _pendingSample;

    /// <summary>
    /// The content the batch being written starts from
    /// </summary>
    private ContentPosition _pendingStart;

    /// <summary>
    /// The frames of the batch being written
    /// </summary>
    private ulong _pendingFrames;

    /// <summary>
    /// The bytes of a frame of the batch being written
    /// </summary>
    private ulong _pendingStride;

    #endregion

    #region Constructor

    /// <summary>
    /// An owner over <paramref name="writer"/> with its ports, playing the formats of <paramref name="selection"/>,
    /// with silence in <paramref name="format"/> until a sink opens
    /// </summary>
    /// <param name="writer">Where the bytes go</param>
    /// <param name="selection">The formats the sink accepts</param>
    /// <param name="format">The configured sample format</param>
    /// <param name="maximumFrames">Most frames in a batch</param>
    /// <param name="ownerPoll">Wait after a turn that did no work</param>
    /// <param name="reactor">Wakes the control loop</param>
    private StdoutOwner(
        IStdoutWriter writer, StdoutSelection selection, PcmFormat format, uint maximumFrames, TimeSpan ownerPoll,
        Action reactor)
    {
        this._writer = writer;
        this._selection = selection;
        this._maximumFrames = maximumFrames;
        this._ownerPoll = ownerPoll;
        this._reactor = reactor;
        this._bytes = new byte[checked((int)(maximumFrames * 8UL))];
        this._idle = OutputRepresentation.Pcm(format);
        this._ports = EndpointPorts.Stdout(() => this._signal.Set());
    }

    #endregion

    #region Public methods

    /// <summary>
    /// An owner over <paramref name="writer"/> and its connected ports, playing
    /// <paramref name="settings"/> at <paramref name="rates"/>, at most
    /// <paramref name="maximumFrames"/> a batch, waiting <paramref name="ownerPoll"/> after a turn
    /// that did no work. <paramref name="reactor"/> wakes the control loop after an event or a
    /// position
    /// </summary>
    /// <param name="writer">Where the bytes go</param>
    /// <param name="settings">The stdout settings</param>
    /// <param name="rates">The declared rates</param>
    /// <param name="maximumFrames">Most frames in a batch</param>
    /// <param name="ownerPoll">Wait after a turn that did no work</param>
    /// <param name="reactor">Wakes the control loop</param>
    /// <param name="owner">The owner, null on an error</param>
    /// <param name="ports">The connected ports, null on an error</param>
    /// <returns>The error, null when the owner is created</returns>
    public static EndpointError? Create(
        IStdoutWriter writer, StdoutSettings settings, IReadOnlyList<uint> rates, uint maximumFrames,
        TimeSpan ownerPoll, Action reactor, out StdoutOwner owner, out EndpointPorts ports)
    {
        owner = null!;
        ports = null!;
        if (maximumFrames == 0 || ownerPoll <= TimeSpan.Zero)
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        if (StdoutSelection.Create(settings, rates, out StdoutSelection? selection) is { } error)
            return error;
        owner = new StdoutOwner(writer, selection, settings.Format, maximumFrames, ownerPoll, reactor);
        ports = owner._ports;
        return null;
    }

    /// <summary>
    /// Runs turns until <see cref="EndpointCommandKind.Shutdown"/> or the abort, and
    /// returns once the final events are delivered
    /// </summary>
    /// <param name="clock">The clock of the turns</param>
    /// <returns>The error that ended the loop, null after a clean end</returns>
    public EndpointError? Run(IClockPort clock)
    {
        Log.Write(LogComponent.Output, LogLevel.Info, $"init output stdout");
        try
        {
            while (!this._stopped || !this._delivery.IsEmpty)
            {
                if (this.Step(clock.Now(), out bool worked) is { } error)
                    return error;
                if (!worked)
                    this._signal.WaitOne(this._ownerPoll);
            }
            return null;
        }
        finally
        {
            // An owner that ends on an error releases the executor it holds
            this._running?.Dispose();
            this._running = null;
        }
    }

    /// <summary>
    /// One bounded turn at <paramref name="now"/>; <paramref name="worked"/> tells
    /// whether it did any work. A write to a file or a terminal may block.
    /// </summary>
    /// <param name="now">The time of the turn</param>
    /// <param name="worked">Whether the turn did any work</param>
    /// <returns>The error that ends the owner, null otherwise</returns>
    public EndpointError? Step(MonotonicTime now, out bool worked)
    {
        worked = true;
        if (!this._delivery.IsEmpty)
        {
            worked = this._delivery.Send(this._ports.Events);
            if (worked)
                this._reactor();
            return null;
        }
        if (this._stopped)
        {
            worked = false;
            return null;
        }
        if (this._cursor == this._end && this._pendingSample is { } pending)
        {
            // The position covers the whole block, which reached the descriptor only now: the
            // observation holds from this instant
            PositionSample sample = pending with { CapturedAt = pending.CapturedAt > now ? pending.CapturedAt : now };
            if (!this._ports.Written!.TryPush(sample))
            {
                this._pendingSample = sample;
                worked = false;
                return null;
            }
            this._pendingSample = null;
            this._reactor();
        }
        if (this._ports.Aborted)
            return this.Finish();
        if (this._ports.Commands.TryPop(out EndpointCommand command) && this.TakeCommand(command, out EndpointError? commandError))
            return commandError;
        if (this._running is { } held)
        {
            if (held.PumpAt(now, out _) is { } pumpError)
                return this.Park(null, EndpointError.FromControl(pumpError));
            if (this._opened is null || held.PositionSnapshot().Committed.Binding != this._opened.Binding)
                return this.Park(null, null);
            if (held.Service(out _) is { } serviceError)
                return this.Park(null, EndpointError.FromRender(serviceError));
            if (this._sequence is not { } next)
                return EndpointError.Of(EndpointErrorKind.InvalidInput);
            if (!this._ports.Positions.IsFull && this._ports.Positions.TryPush(PositionSample.Of(next, now, held.PositionSnapshot())))
            {
                this._sequence = next.TryNext(out ObservationSeq following) ? following : null;
                this._reactor();
            }
        }
        if (this._cursor != this._end)
        {
            this.WriteOnce(out worked);
            return null;
        }
        if (this._opened is not { } sink || this._running is not { } current)
        {
            ulong width = this._idle.Kind == RepresentationKind.Pcm ? this._idle.PcmFormat.SampleBytes.Value : this._idle.DsdFormat.SampleBytes;
            int silenceEnd = (int)(this._maximumFrames * 2 * width);
            if (Packing.PrefillSilence(
                    this._idle, this._idlePhase, PcmOutputLayout.Interleaved(this._bytes.AsSpan(0, silenceEnd), new PackedBytes(2 * width)),
                    this._maximumFrames) is { } prefillError)
                return EndpointError.FromPacking(prefillError);
            this._idlePhase = this._idlePhase.Advanced(this._maximumFrames);
            this._cursor = 0;
            this._end = silenceEnd;
            this.WriteOnce(out worked);
            return null;
        }
        OutputBinding binding = sink.Binding;
        PrepareMode mode = this._silence ? PrepareMode.Silence : PrepareMode.Content;
        this._silence = false;
        PrepareRequest request = new PrepareRequest(binding, mode, binding.Frames(this._maximumFrames));
        if (current.PrepareAt(request, now, out PrepareResult prepared) is { } renderError)
        {
            if (renderError == RenderError.NeedsPump)
            {
                worked = false;
                return null;
            }
            return this.Park(null, EndpointError.FromRender(renderError));
        }
        BatchId batch;
        OutputFrames frames;
        ulong stride;
        switch (prepared.Outcome)
        {
            case PrepareOutcome.Batch when !prepared.Batch.IsDsd:
            {
                if (this._openedRepresentation.Kind != RepresentationKind.Pcm)
                    return EndpointError.Of(EndpointErrorKind.InvalidInput);
                PreparedBatch pcm = prepared.Batch.Pcm;
                if (pcm.Plan.Frames.Value < pcm.Accepted.Value || binding.AsPcm is not { } pcmBinding)
                    return EndpointError.Of(EndpointErrorKind.InvalidInput);
                PcmFrames count = new PcmFrames(pcm.Plan.Frames.Value - pcm.Accepted.Value);
                stride = this._openedRepresentation.PcmFormat.SampleBytes.Value * 2;
                if (PcmPacker.Pack(
                        pcm,
                        new PcmDestination(pcmBinding, this._openedRepresentation.PcmFormat,
                            PcmOutputLayout.Interleaved(this._bytes, new PackedBytes(stride))),
                        new PcmFrames(0), count) is { } packingError)
                    return EndpointError.FromPacking(packingError);
                batch = pcm.Plan.Id;
                frames = binding.Frames(count.Value);
                break;
            }
            case PrepareOutcome.Batch:
            {
                if (this._openedRepresentation.Kind == RepresentationKind.Pcm)
                    return EndpointError.Of(EndpointErrorKind.InvalidInput);
                PreparedDsdBatch dsd = prepared.Batch.Dsd;
                if (dsd.Plan.Frames.Count < dsd.Accepted.Count)
                    return EndpointError.Of(EndpointErrorKind.InvalidInput);
                frames = binding.Frames(dsd.Plan.Frames.Count - dsd.Accepted.Count);
                stride = this._openedRepresentation.DsdFormat.SampleBytes * 2;
                if (DsdPacker.Pack(
                        dsd,
                        new DsdDestination(dsd.Plan.Binding, this._openedRepresentation.DsdFormat,
                            PcmOutputLayout.Interleaved(this._bytes, new PackedBytes(stride))),
                        binding.Frames(0), frames) is { } packingError)
                    return EndpointError.FromPacking(packingError);
                batch = dsd.Plan.Id;
                break;
            }
            case PrepareOutcome.FormatRequired:
                if (current.CheckedFormatNeed(prepared.Required, out FormatNeed? need) is { } controlError)
                    return EndpointError.FromControl(controlError);
                if (need is not null)
                    return this.Park(need, null);
                worked = false;
                return null;
            case PrepareOutcome.Unbound:
                return this.Park(null, null);
            case PrepareOutcome.Drained:
                if (!this._drained)
                {
                    if (this._sequence is not { } next)
                        return EndpointError.Of(EndpointErrorKind.InvalidInput);
                    if (!this._ports.Drains!.TryPush(PositionSample.Of(next, now, current.PositionSnapshot())))
                    {
                        worked = false;
                        return null;
                    }
                    this._sequence = next.TryNext(out ObservationSeq following) ? following : null;
                    this._drained = true;
                    this._reactor();
                }
                // The drained output goes on with silence
                this._silence = true;
                return null;
            default:
                // Without content the next turn writes silence at once; controls are
                // served in between
                this._silence = mode == PrepareMode.Content;
                worked = this._silence;
                return null;
        }
        if (frames.Count > (ulong)this._bytes.Length / stride || frames.Count == 0)
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        ContentPosition start = current.PositionSnapshot().Committed.Content;
        // Commit before writing: a failed commit writes nothing
        if (current.Commit(batch, binding, frames, out _) is { } commitError)
            return this.Park(null, EndpointError.FromCommit(commitError));
        if (this._sequence is not { } written)
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        this._pendingSample = PositionSample.Of(written, now, current.PositionSnapshot());
        this._pendingStart = start;
        this._pendingFrames = frames.Count;
        this._pendingStride = stride;
        this._sequence = written.TryNext(out ObservationSeq after) ? after : null;
        this._cursor = 0;
        this._end = (int)(frames.Count * stride);
        // Silence after the drain keeps it drained
        if (mode == PrepareMode.Content)
            this._drained = false;
        this.WriteOnce(out worked);
        return null;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Serves <paramref name="command"/> of the control loop; returns whether the turn ends with it, with its
    /// <paramref name="error"/>. A refused Start returns the executor and the turn goes on.
    /// </summary>
    /// <param name="command">The command</param>
    /// <param name="error">The error that ends the owner, null otherwise</param>
    /// <returns>Whether the turn ends with the command</returns>
    private bool TakeCommand(EndpointCommand command, out EndpointError? error)
    {
        error = null;
        switch (command.Kind)
        {
            case EndpointCommandKind.Shutdown:
                error = this.Finish();
                return true;
            case EndpointCommandKind.Stop:
                error = this.Park(null, null) ?? this.Emit(EndpointEvent.Of(EndpointEventKind.Closed));
                return true;
            case EndpointCommandKind.QualifySink:
                error = this.Emit(EndpointEvent.Of(EndpointEventKind.QualifiedSink));
                return true;
            case EndpointCommandKind.Open:
                EndpointError? refused;
                if (this._running is not null)
                    refused = EndpointError.Of(EndpointErrorKind.Busy);
                else
                    refused = this._selection.Open(command.Binding, out this._openedRepresentation);
                if (refused is { } openError)
                {
                    error = this.Emit(EndpointEvent.OpenFailed(openError));
                    return true;
                }
                this._opened = new OpenedEndpoint(command.Binding, command.Binding.Frames(4096), null);
                this._idle = this._openedRepresentation;
                // Answer at once, even with old bytes still pending: waiting on a full pipe
                // would block power and shutdown in the session
                error = this.Emit(EndpointEvent.OpenedOk(this._opened));
                return true;
            case EndpointCommandKind.Start:
                Running executor = command.Executor;
                if (this._running is not null || this._opened is null
                    || executor.PositionSnapshot().Committed.Binding != this._opened.Binding)
                {
                    error = this.Emit(EndpointEvent.ParkedExecutor(executor.Park(), null, EndpointError.Of(EndpointErrorKind.InvalidInput)));
                    return error is not null;
                }
                this._drained = false;
                this._running = executor;
                // The control loop may have served the executor after now: pump from the next
                // turn
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Writes once from the pending bytes; <paramref name="worked"/> tells whether the write made progress. A
    /// failed write drops the block: the first failure goes to the log, the blocks dropped are counted until a write
    /// works again or the output closes.
    /// </summary>
    /// <param name="worked">Whether the write made progress</param>
    private void WriteOnce(out bool worked)
    {
        StdoutWrite result = this._writer.Write(this._bytes.AsSpan(this._cursor, this._end - this._cursor), out int count);
        switch (result)
        {
            case StdoutWrite.Written when count > 0 && count <= this._end - this._cursor:
                this._cursor += count;
                worked = true;
                if (this._dropped > 0)
                {
                    Log.Write(LogComponent.Output, LogLevel.Debug, $"write works again after {this._dropped} blocks dropped");
                    this._dropped = 0;
                }
                return;
            case StdoutWrite.Interrupted:
                worked = true;
                return;
            case StdoutWrite.WouldBlock:
                worked = false;
                return;
            default:
                // The block is dropped and the output goes on
                if (this._dropped++ == 0)
                    Log.Write(LogComponent.Output, LogLevel.Debug, $"write: {result}; blocks dropped until a write works");
                this._cursor = this._end;
                worked = true;
                return;
        }
    }

    /// <summary>
    /// Queues <paramref name="endpointEvent"/> for the control loop and wakes it; fails when the outbox is full
    /// </summary>
    /// <param name="endpointEvent">The event</param>
    /// <returns>The error when the outbox is full, null otherwise</returns>
    private EndpointError? Emit(EndpointEvent endpointEvent)
    {
        // Events are queued during the abort too: the caller keeps polling until the owner
        // thread ends
        if (!this._delivery.Push(endpointEvent))
            return EndpointError.Of(EndpointErrorKind.InvalidInput);
        this._reactor();
        return null;
    }

    /// <summary>
    /// Closes the sink and returns the executor with <paramref name="format"/> and <paramref name="failure"/>;
    /// without an executor, reports the failure if any
    /// </summary>
    /// <param name="format">The format the engine needs next, if any</param>
    /// <param name="failure">The failure that stops playback, if any</param>
    /// <returns>The error when the outbox is full, null otherwise</returns>
    private EndpointError? Park(FormatNeed? format, EndpointError? failure)
    {
        this._opened = null;
        this._silence = false;
        if (this._running is { } current)
        {
            this._running = null;
            return this.Emit(EndpointEvent.ParkedExecutor(current.Park(), format, failure));
        }
        return failure is { } error ? this.Emit(EndpointEvent.FailedWith(error)) : null;
    }

    /// <summary>
    /// Ends the owner loop: discards the unwritten bytes, returns the executor and reports Closed and Stopped
    /// </summary>
    /// <returns>The error when the outbox is full, null otherwise</returns>
    private EndpointError? Finish()
    {
        if (this._dropped > 0)
            Log.Write(LogComponent.Output, LogLevel.Debug, $"{this._dropped} blocks dropped before the close");
        Log.Write(LogComponent.Output, LogLevel.Info, $"close output");
        // Unwritten bytes are discarded only here and on a write error. The written position
        // counts the whole frames of the discarded batch already out, with the content in
        // proportion; a batch that changes segment is not split.
        if (this._pendingSample is { } pending)
        {
            this._pendingSample = null;
            ulong whole = (ulong)this._cursor / this._pendingStride;
            ContentPosition content = pending.Position.Committed.Content;
            if (this._pendingStart.Unit == content.Unit && content.Unit != ContentUnit.Unannounced
                && content.Count >= this._pendingStart.Count)
            {
                ulong part = this._pendingStart.Count
                           + (ulong)((UInt128)(content.Count - this._pendingStart.Count) * whole / this._pendingFrames);
                AudioPositionSnapshot position = pending.Position with
                {
                    Committed = pending.Position.Committed with
                    {
                        Content = content.Unit == ContentUnit.Pcm
                            ? ContentPosition.Pcm(new PcmFrames(part))
                            : ContentPosition.Dsd(new DsdBits(part)),
                    },
                };
                this._ports.Written!.TryPush(pending with { Position = position });
            }
        }
        this._cursor = 0;
        this._end = 0;
        if (this.Park(null, null) is { } error)
            return error;
        // A Start still queued holds the executor: return it
        if (this._ports.Commands.TryPop(out EndpointCommand command) && command.Kind == EndpointCommandKind.Start
            && this.Emit(EndpointEvent.ParkedExecutor(command.Executor.Park(), null, null)) is { } parkedError)
            return parkedError;
        this._stopped = true;
        return this.Emit(EndpointEvent.Of(EndpointEventKind.Closed)) ?? this.Emit(EndpointEvent.Of(EndpointEventKind.Stopped));
    }

    #endregion
}
