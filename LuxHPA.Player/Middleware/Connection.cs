using LuxHPA.Player.Engine;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Framing;
using LuxHPA.Protocol.Messages;
using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;

namespace LuxHPA.Player.Middleware;

/// <summary>
/// How a middleware connection, or the epoch running on it, ended
/// </summary>
internal enum ClientErrorKind
{
    /// <summary>The connection to the server broke: the player reconnects</summary>
    Network,
    /// <summary>A termination signal arrived: the epoch closes its output and the player exits</summary>
    Shutdown,
    /// <summary>
    /// The server refused the player, or speaks another protocol version: the player exits with the message, or
    /// retries a <see cref="RejectCode.DuplicatePlayerId"/>
    /// </summary>
    Rejected,
    /// <summary>The output does not open for this epoch: <c>PrepareFailed</c> is sent and the player stays</summary>
    Prepare,
    /// <summary>Output or engine fault during the epoch: the track fails and the player stays</summary>
    Playback,
}

/// <summary>
/// The end of a middleware connection or of the epoch running on it, raised through the client's call chain up to the
/// loop that handles its <see cref="Kind"/>
/// </summary>
internal sealed class ClientException : Exception
{
    #region Constructor

    /// <summary>
    /// An end of <paramref name="kind"/>
    /// </summary>
    /// <param name="kind">How the connection or the epoch ended</param>
    /// <param name="message">What happened</param>
    public ClientException(ClientErrorKind kind, string message) : base(message)
    {
        this.Kind = kind;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// A broken connection
    /// </summary>
    /// <param name="message">What broke it</param>
    /// <returns>The exception</returns>
    public static ClientException Network(string message)
    {
        return new ClientException(ClientErrorKind.Network, message);
    }

    /// <summary>
    /// A termination signal
    /// </summary>
    /// <returns>The exception</returns>
    public static ClientException Shutdown()
    {
        return new ClientException(ClientErrorKind.Shutdown, "shutdown");
    }

    /// <summary>
    /// An output that does not open for the epoch
    /// </summary>
    /// <param name="message">Why it does not open</param>
    /// <returns>The exception</returns>
    public static ClientException Prepare(string message)
    {
        return new ClientException(ClientErrorKind.Prepare, message);
    }

    /// <summary>
    /// An output or engine fault during the epoch
    /// </summary>
    /// <param name="message">The fault</param>
    /// <returns>The exception</returns>
    public static ClientException Playback(string message)
    {
        return new ClientException(ClientErrorKind.Playback, message);
    }

    #endregion

    #region Properties

    /// <summary>
    /// How the connection or the epoch ended
    /// </summary>
    public ClientErrorKind Kind { get; }

    /// <summary>
    /// Why the server refused the player, for <see cref="ClientErrorKind.Rejected"/>
    /// </summary>
    public RejectCode? Rejection { get; init; }

    #endregion
}

/// <summary>
/// One lane of the server, control or audio, on a nonblocking socket. What arrives goes through a pipe into a
/// <see cref="FrameReader"/> on the calling thread; a frame returned borrows the pipe's buffer until the next
/// <see cref="Next"/>
/// </summary>
internal sealed class Connection : IDisposable
{
    #region Constants

    /// <summary>The most bytes one receive takes: a burst of audio after a credit arrives in few calls</summary>
    private const int ReceiveBytes = 64 * 1024;

    #endregion

    #region Static fields

    /// <summary>How long a blocking read or connect waits before checking for shutdown</summary>
    private static readonly TimeSpan s_stopPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>How long a send waits for room on the socket</summary>
    private static readonly TimeSpan s_writeTimeout = TimeSpan.FromSeconds(2);

    #endregion

    #region Fields

    /// <summary>The socket of the lane</summary>
    private readonly Socket _socket;

    /// <summary>Carries what the socket received to the reader</summary>
    private readonly Pipe _pipe = new Pipe(new PipeOptions(
        readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.Inline,
        pauseWriterThreshold: 0, useSynchronizationContext: false));

    /// <summary>Decodes the frames out of the pipe</summary>
    private readonly FrameReader _reader;

    /// <summary>Encodes the frames sent</summary>
    private readonly FrameWriter _writer = new FrameWriter();

    /// <summary>The encoded frame being sent</summary>
    private readonly ArrayBufferWriter<byte> _outgoing = new ArrayBufferWriter<byte>(ProtocolLimits.HeaderLength + ProtocolLimits.MaxControlBody);

    /// <summary>Whether the writing end of the pipe is complete</summary>
    private bool _ended;

    #endregion

    #region Constructor

    /// <summary>
    /// A lane on the connected <paramref name="socket"/>
    /// </summary>
    /// <param name="socket">The connected socket</param>
    private Connection(Socket socket)
    {
        this._socket = socket;
        this._reader = new FrameReader(this._pipe.Reader);
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Connects to the <paramref name="lane"/> port of the server within 10 s, giving up at once when the player is
    /// asked to stop
    /// </summary>
    /// <param name="address">The address of the port</param>
    /// <param name="lane">The name of the lane, for the errors</param>
    /// <returns>The connected lane</returns>
    public static Connection Connect(IPEndPoint address, string lane)
    {
        // The socket connects and receives synchronously and nonblocking: an asynchronous operation registers it on
        // the event loop of the runtime, which wakes a thread pool worker for every segment that arrives
        Socket socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { Blocking = false };
        long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;

        try
        {
            try
            {
                socket.Connect(address);
            }
            catch (SocketException error)
            {
                SocketError status;

                if (error.SocketErrorCode != SocketError.WouldBlock && error.SocketErrorCode != SocketError.InProgress)
                    throw;
                while (!socket.Poll(s_stopPoll, SelectMode.SelectWrite) && !socket.Poll(0, SelectMode.SelectError))
                {
                    if (Shutdown.Stopping)
                        throw ClientException.Shutdown();
                    if (Stopwatch.GetTimestamp() >= deadline)
                        throw ConnectFailed(address, lane, "connection timed out");
                }
                status = (SocketError)(int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)!;
                if (status != SocketError.Success)
                    throw ConnectFailed(address, lane, new SocketException((int)status).Message);
            }
            socket.NoDelay = true;
        }
        catch (ClientException)
        {
            socket.Dispose();
            throw;
        }
        catch (SocketException error)
        {
            socket.Dispose();
            throw ConnectFailed(address, lane, error.Message);
        }
        return new Connection(socket);
    }

    /// <summary>
    /// The next complete frame. An audio block borrows the pipe until the next call
    /// </summary>
    /// <param name="wait">Whether to wait up to 100 ms for data, as a blocking read with a timeout</param>
    /// <returns>The frame, or null when none is there yet</returns>
    public DecodedFrame? Next(bool wait)
    {
        while (true)
        {
            bool complete;
            DecodedFrame? frame;
            int received;
            SocketError status;

            // Reading releases the frame returned last
            try
            {
                complete = this._reader.TryRead(out frame);
            }
            catch (ProtocolException error)
            {
                throw ClientException.Network($"{error.Error}: {error.Message}");
            }
            if (complete)
            {
                if (frame is not { } decoded)
                    throw ClientException.Network("middleware connection closed");
                if (decoded.Kind == FrameKind.Audio && decoded.AudioData.Length > RawStream.BlockBytes)
                    throw ClientException.Network("audio exceeds negotiated 16 KiB payload");
                return decoded;
            }
            if (wait)
            {
                try
                {
                    if (!this._socket.Poll(s_stopPoll, SelectMode.SelectRead))
                        return null;
                }
                catch (SocketException error) when (error.SocketErrorCode == SocketError.Interrupted)
                {
                    // A signal ends the wait early, with no data, and the caller looks at Shutdown.Stopping
                    return null;
                }
            }
            received = this._socket.Receive(this._pipe.Writer.GetSpan(ReceiveBytes), SocketFlags.None, out status);
            if (status == SocketError.WouldBlock || status == SocketError.TimedOut)
                return null;
            if (status != SocketError.Success)
                throw ClientException.Network(status.ToString());
            if (received == 0)
            {
                // The reader ends: cleanly between frames, truncated within one
                this._ended = true;
                this._pipe.Writer.Complete();
                continue;
            }
            this._pipe.Writer.Advance(received);
            // The pipe has no pause threshold, so the flush completes synchronously
            this._pipe.Writer.FlushAsync().GetAwaiter().GetResult();
            wait = false;
        }
    }

    /// <summary>
    /// Sends <paramref name="message"/>, waiting up to 2 s for room on the socket
    /// </summary>
    /// <param name="message">The message to send</param>
    public void Send(ControlMessage message)
    {
        this._outgoing.ResetWrittenCount();
        try
        {
            this._writer.WriteControl(message, this._outgoing);
        }
        catch (ProtocolException error)
        {
            throw ClientException.Network($"{error.Error}: {error.Message}");
        }
        this.Transmit();
    }

    /// <summary>
    /// Sends the credit of <paramref name="epoch"/> as <see cref="Send"/> does, encoded from its fields
    /// </summary>
    /// <param name="session">The session of the epoch</param>
    /// <param name="epoch">The epoch the credit is for</param>
    /// <param name="totalGrantedBytes">The bytes granted in the epoch so far</param>
    public void SendCredit(SessionId session, WireU64 epoch, WireU64 totalGrantedBytes)
    {
        this._outgoing.ResetWrittenCount();
        try
        {
            this._writer.WriteCredit(session, epoch, totalGrantedBytes, this._outgoing);
        }
        catch (ProtocolException error)
        {
            throw ClientException.Network($"{error.Error}: {error.Message}");
        }
        this.Transmit();
    }

    /// <summary>
    /// Closes the socket
    /// </summary>
    public void Dispose()
    {
        this._socket.Dispose();
        if (!this._ended)
            this._pipe.Writer.Complete();
        this._ended = true;
        // The pipe returns its pooled segments once both of its ends are complete
        this._pipe.Reader.Complete();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Writes the encoded frame, waiting up to 2 s for room on the socket
    /// </summary>
    private void Transmit()
    {
        ReadOnlySpan<byte> bytes = this._outgoing.WrittenSpan;
        long deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * s_writeTimeout.TotalSeconds);

        while (!bytes.IsEmpty)
        {
            int sent = this._socket.Send(bytes, SocketFlags.None, out SocketError status);

            switch (status)
            {
                case SocketError.Success when sent == 0:
                    throw ClientException.Network("middleware connection closed while writing");
                case SocketError.Success:
                    bytes = bytes.Slice(sent);
                    break;
                case SocketError.Interrupted:
                    break;
                case SocketError.WouldBlock:
                {
                    TimeSpan remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);

                    if (remaining <= TimeSpan.Zero)
                        throw ClientException.Network("middleware control write timeout");
                    try
                    {
                        this._socket.Poll(remaining, SelectMode.SelectWrite);
                    }
                    catch (SocketException error) when (error.SocketErrorCode == SocketError.Interrupted)
                    {
                        // A signal ends the wait early; the write tries again until the deadline
                    }
                    break;
                }
                default:
                    throw ClientException.Network(status.ToString());
            }
        }
    }

    /// <summary>
    /// The error of a connection to <paramref name="address"/> that failed
    /// </summary>
    /// <param name="address">The address of the port</param>
    /// <param name="lane">The name of the lane</param>
    /// <param name="error">Why it failed</param>
    /// <returns>The exception</returns>
    private static ClientException ConnectFailed(IPEndPoint address, string lane, string error)
    {
        return ClientException.Network($"connect middleware {lane} {address}: {error}");
    }

    #endregion

    #region Properties

    /// <summary>
    /// The socket, for a wait on its data
    /// </summary>
    public Socket Socket { get { return this._socket; } }

    #endregion
}
