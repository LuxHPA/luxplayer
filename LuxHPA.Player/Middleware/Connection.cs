// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Engine;
using LuxHPA.Player.Platform;
using LuxHPA.Protocol;
using LuxHPA.Protocol.Framing;
using LuxHPA.Protocol.Messages;
using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.WebSockets;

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
    /// <summary>
    /// The server changed the output of a configured player: the epoch closes, and the client is built again on the
    /// new configuration and connects again at once
    /// </summary>
    Reconfigure,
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

    /// <summary>
    /// The server answered the upgrade with 401 or 403, for <see cref="ClientErrorKind.Rejected"/>
    /// </summary>
    public bool SessionRefused { get; init; }

    #endregion
}

/// <summary>
/// One lane of the server, control or audio, on a binary WebSocket. A receive loop on the thread pool writes what
/// arrives into a pipe and wakes the control loop; the pipe goes into a <see cref="FrameReader"/> on the calling thread,
/// and a frame returned borrows the pipe's buffer until the next <see cref="Next"/>
/// </summary>
internal sealed class Connection : IDisposable
{
    #region Constants

    /// <summary>The most bytes one receive takes: a burst of audio after a credit arrives in few calls</summary>
    private const int ReceiveBytes = 64 * 1024;

    /// <summary>The largest frame the reader waits for: a header and the largest audio body</summary>
    private const int MaxFrameBytes = ProtocolLimits.HeaderLength + ProtocolLimits.MaxAudioBody;

    #endregion

    #region Static fields

    /// <summary>How long a blocking read or connect waits before checking for shutdown</summary>
    private static readonly TimeSpan s_stopPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>How long the cookie and the upgrade of a lane may take</summary>
    private static readonly TimeSpan s_connectTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a send waits for the WebSocket to take it</summary>
    private static readonly TimeSpan s_writeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long the close of the WebSocket waits for the server's answer before the lane is dropped</summary>
    private static readonly TimeSpan s_closeTimeout = TimeSpan.FromSeconds(2);

    #endregion

    #region Fields

    /// <summary>The WebSocket of the lane, one message for each write</summary>
    private readonly WebSocketStream _stream;

    /// <summary>The socket under <see cref="_stream"/>, aborted when the lane is given up</summary>
    private readonly ClientWebSocket _socket;

    /// <summary>
    /// Carries what the receive loop received to the reader. The loop stops receiving while the reader leaves the
    /// window and two whole frames unread, and receives again once less than the window and one frame is left: a
    /// frame left partial is always below that. Its flushes resume on the thread pool, not inside the reader's read.
    /// </summary>
    private readonly Pipe _pipe;

    /// <summary>Decodes the frames out of the pipe</summary>
    private readonly FrameReader _reader;

    /// <summary>Encodes the frames sent</summary>
    private readonly FrameWriter _writer = new FrameWriter();

    /// <summary>The encoded frame being sent</summary>
    private readonly ArrayBufferWriter<byte> _outgoing = new ArrayBufferWriter<byte>(ProtocolLimits.HeaderLength + ProtocolLimits.MaxControlBody);

    /// <summary>The receive loop: it owns the writing end of the pipe and completes it when the lane ends</summary>
    private readonly Task _receiving;

    /// <summary>Why the receive loop ended, null when the server closed the lane; set before the pipe completes</summary>
    private string? _error;

    /// <summary>Whether what arrives wakes the control loop</summary>
    private volatile bool _wakes = true;

    /// <summary>1 when data arrived while <see cref="_wakes"/> was off, until the next <see cref="Wakes"/> on</summary>
    private int _missed;

    /// <summary>When data last arrived, or the lane opened, as a <see cref="Stopwatch"/> timestamp</summary>
    private long _lastReceived = Stopwatch.GetTimestamp();

    #endregion

    #region Constructor

    /// <summary>
    /// A lane on the connected <paramref name="socket"/>, whose receive loop starts
    /// </summary>
    /// <param name="socket">The connected WebSocket</param>
    /// <param name="window">The bytes the lane takes unread before it stops receiving, short of two whole frames</param>
    private Connection(ClientWebSocket socket, ulong window)
    {
        this._socket = socket;
        this._stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, s_closeTimeout);
        this._pipe = new Pipe(new PipeOptions(
            readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.ThreadPool,
            pauseWriterThreshold: (long)window + 2 * MaxFrameBytes, resumeWriterThreshold: (long)window + MaxFrameBytes,
            useSynchronizationContext: false));
        this._reader = new FrameReader(this._pipe.Reader);
        this._receiving = this.ReceiveAsync();
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Upgrades to the WebSocket of <paramref name="address"/> within 10 s, cookie included, giving up at once when the
    /// player is asked to stop or <paramref name="abandon"/> is cancelled. A 401 or 403 at the upgrade is fatal, as a
    /// refusal
    /// </summary>
    /// <param name="address">The URL of the lane</param>
    /// <param name="lane">The name of the lane, for the errors</param>
    /// <param name="window">
    /// The bytes the lane takes unread before it stops receiving, short of two whole frames: at least the largest
    /// credit window of an epoch, so a server that keeps to its credit is held back only by the framing of its blocks
    /// </param>
    /// <param name="cookie">Gives the <c>Cookie</c> header of the upgrade, null for none</param>
    /// <param name="certificate">Checks the certificate of a <c>wss://</c> server; null keeps the checks of the
    /// system</param>
    /// <param name="abandon">Gives the upgrade up</param>
    /// <returns>The connected lane</returns>
    public static Connection Connect(
        Uri address, string lane, ulong window, Func<CancellationToken, ValueTask<string?>>? cookie,
        System.Net.Security.RemoteCertificateValidationCallback? certificate = null, CancellationToken abandon = default)
    {
        ClientWebSocket socket = new ClientWebSocket();
        long deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * s_connectTimeout.TotalSeconds);
        using CancellationTokenSource cancel = new CancellationTokenSource();
        Task opening;

        socket.Options.CollectHttpResponseDetails = true;
        // The player connects to the server directly
        socket.Options.Proxy = null;
        socket.Options.RemoteCertificateValidationCallback = certificate;
        opening = OpenAsync(socket, address, cookie, cancel.Token);
        try
        {
            while (!opening.Wait(s_stopPoll))
            {
                if (!Shutdown.Stopping && !abandon.IsCancellationRequested && Stopwatch.GetTimestamp() < deadline)
                    continue;
                // Cancelled before the source is disposed: the attempt still running sees the cancellation
                cancel.Cancel();
                socket.Abort();
                socket.Dispose();
                if (Shutdown.Stopping)
                    throw ClientException.Shutdown();
                throw ConnectFailed(address, lane, abandon.IsCancellationRequested ? "given up" : "connection timed out");
            }
        }
        catch (AggregateException failed)
        {
            HttpStatusCode status = socket.HttpStatusCode;

            socket.Dispose();
            if (status == HttpStatusCode.Unauthorized || status == HttpStatusCode.Forbidden)
                throw new ClientException(ClientErrorKind.Rejected, "server requires a session") { SessionRefused = true };
            throw ConnectFailed(address, lane, failed.InnerException?.Message ?? failed.Message);
        }
        return new Connection(socket, window);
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
                // The reader ends: cleanly between frames, truncated within one
                if (frame is not { } decoded)
                    throw ClientException.Network(this._error ?? "middleware connection closed");
                if (decoded.Kind == FrameKind.Audio && decoded.AudioData.Length > RawStream.BlockBytes)
                    throw ClientException.Network("audio exceeds negotiated 16 KiB payload");
                return decoded;
            }
            if (!wait)
                return null;
            // The receive loop wakes the wait when data arrives; a signal ends it early, and the caller looks at
            // Shutdown.Stopping
            Wakeup.Wait(s_stopPoll);
            wait = false;
        }
    }

    /// <summary>
    /// Sends <paramref name="message"/>, waiting up to 2 s for the WebSocket to take it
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
    /// Gives the lane up at once, without the close handshake: what was received stays readable, and a block read last
    /// stays valid until the next read or the dispose
    /// </summary>
    public void Abort()
    {
        this._socket.Abort();
    }

    /// <summary>
    /// Closes the lane as <see cref="Dispose"/> does, telling the server that the player gives its session up
    /// </summary>
    public void Leave()
    {
        using (CancellationTokenSource timeout = new CancellationTokenSource(s_writeTimeout))
            PlayerClose.SendAsync(this._socket, PlayerClose.Leaving, timeout.Token).GetAwaiter().GetResult();
        this.Dispose();
    }

    /// <summary>
    /// Closes the WebSocket, waiting up to 2 s for the server to answer the close, and ends the receive loop
    /// </summary>
    public void Dispose()
    {
        // Disposing the WebSocket ends the receive pending on it, completing the reading end ends a flush waiting for
        // the reader, and the loop then completes the writing end. The pipe returns its pooled segments once both of
        // its ends are complete
        this._stream.Dispose();
        this._pipe.Reader.Complete();
        this._receiving.GetAwaiter().GetResult();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Sets the <c>Cookie</c> header that <paramref name="cookie"/> gives, then upgrades to the WebSocket of
    /// <paramref name="address"/>
    /// </summary>
    /// <param name="socket">The WebSocket</param>
    /// <param name="address">The URL of the lane</param>
    /// <param name="cookie">Gives the <c>Cookie</c> header, null for none</param>
    /// <param name="cancellationToken">Ends the attempt at shutdown or at its timeout</param>
    /// <returns>The upgrade</returns>
    private static async Task OpenAsync(
        ClientWebSocket socket, Uri address, Func<CancellationToken, ValueTask<string?>>? cookie, CancellationToken cancellationToken)
    {
        if (cookie is not null)
        {
            string? value = await cookie(cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(value))
                socket.Options.SetRequestHeader("Cookie", value);
        }
        await socket.ConnectAsync(address, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Receives until the lane ends, into the pipe, waking the control loop for what arrives while
    /// <see cref="Wakes"/> is on, and waiting while the reader leaves the pipe full. The end, or why the lane broke,
    /// completes the pipe and wakes the loop
    /// </summary>
    /// <returns>The loop</returns>
    private async Task ReceiveAsync()
    {
        try
        {
            while (true)
            {
                int received = await this._stream.ReadAsync(this._pipe.Writer.GetMemory(ReceiveBytes)).ConfigureAwait(false);
                ValueTask<FlushResult> flushing;

                if (received == 0)
                    break;
                this._pipe.Writer.Advance(received);
                Volatile.Write(ref this._lastReceived, Stopwatch.GetTimestamp());
                // The flush hands the data to the reader at once, and completes only when the reader leaves the pipe
                // below its pause threshold: the wake goes before the wait, so the reader takes what filled the pipe
                flushing = this._pipe.Writer.FlushAsync();
                if (this._wakes)
                {
                    Wakeup.Set();
                }
                else
                {
                    // Recorded before the flag is read again: a Wakes on in between either sees the record or is seen
                    Interlocked.Exchange(ref this._missed, 1);
                    if (this._wakes)
                        Wakeup.Set();
                }
                // The reader completes at the dispose
                if ((await flushing.ConfigureAwait(false)).IsCompleted)
                    break;
            }
        }
        catch (Exception error)
        {
            // Every way the WebSocket fails, or ends at the dispose, ends the lane
            this._error = error.Message;
        }
        this._pipe.Writer.Complete();
        Wakeup.Set();
    }

    /// <summary>
    /// Writes the encoded frame as one WebSocket message, waiting up to 2 s for the WebSocket to take it
    /// </summary>
    private void Transmit()
    {
        using CancellationTokenSource timeout = new CancellationTokenSource(s_writeTimeout);
        ValueTask sending;

        try
        {
            sending = this._stream.WriteAsync(this._outgoing.WrittenMemory, timeout.Token);
            this.Congested = !sending.IsCompletedSuccessfully;
            if (this.Congested)
                sending.AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw ClientException.Network("middleware control write timeout");
        }
        catch (WebSocketException error)
        {
            throw ClientException.Network($"middleware connection closed while writing: {error.Message}");
        }
        catch (IOException error)
        {
            throw ClientException.Network($"middleware connection closed while writing: {error.Message}");
        }
        catch (NotSupportedException error)
        {
            // The stream takes no write once the server closed the WebSocket
            throw ClientException.Network($"middleware connection closed while writing: {error.Message}");
        }
    }

    /// <summary>
    /// The error of a connection to <paramref name="address"/> that failed
    /// </summary>
    /// <param name="address">The URL of the lane</param>
    /// <param name="lane">The name of the lane</param>
    /// <param name="error">Why it failed</param>
    /// <returns>The exception</returns>
    private static ClientException ConnectFailed(Uri address, string lane, string error)
    {
        return ClientException.Network($"connect middleware {lane} {address}: {error}");
    }

    #endregion

    #region Properties

    /// <summary>Whether the last write had to wait for the network to take it</summary>
    public bool Congested { get; private set; }

    /// <summary>When data last arrived, or the lane opened, as a <see cref="Stopwatch"/> timestamp: the server is
    /// heard as it sends, however busy the reader is</summary>
    public long LastReceived => Volatile.Read(ref this._lastReceived);

    /// <summary>
    /// Whether what arrives wakes the control loop. Turned on, it wakes the loop once if data arrived while it was off
    /// </summary>
    public bool Wakes
    {
        set
        {
            this._wakes = value;
            if (value && Interlocked.Exchange(ref this._missed, 0) == 1)
                Wakeup.Set();
        }
    }

    #endregion
}
