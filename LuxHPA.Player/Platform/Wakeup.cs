// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace LuxHPA.Player.Platform;

/// <summary>
/// Wakes the control loop of the player from the other threads: the lanes of the LuxDSP server, the output owner, the
/// embedding application and the termination signals. A wake is one datagram on a loopback UDP socket connected to
/// itself, the only thing the loop waits on; wakes that arrive before the loop takes the first one cost no further
/// datagram. The socket is opened once per process, as the player is
/// </summary>
internal static class Wakeup
{
    #region Static fields

    /// <summary>The datagram of a wake</summary>
    private static readonly byte[] s_datagram = new byte[1];

    /// <summary>Receives the datagrams waiting on the socket</summary>
    private static readonly byte[] s_drain = new byte[64];

    /// <summary>The loopback socket, null until <see cref="Open"/></summary>
    private static Socket? s_socket;

    /// <summary>1 from the first wake until the loop takes it</summary>
    private static int s_signaled;

    /// <summary>Whether the events and positions of the output owner wake the loop</summary>
    private static volatile bool s_outputEvents = true;

    #endregion

    #region Public methods

    /// <summary>
    /// Opens the socket of the wakes, once per process
    /// </summary>
    public static void Open()
    {
        Socket socket;

        if (Volatile.Read(ref s_socket) is not null)
            return;
        socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Connect(socket.LocalEndPoint!);
        socket.Blocking = false;
        Volatile.Write(ref s_socket, socket);
    }

    /// <summary>
    /// Wakes the loop. Safe from any thread, and never throws: before <see cref="Open"/> it does nothing
    /// </summary>
    public static void Set()
    {
        Socket? socket = Volatile.Read(ref s_socket);

        if (socket is null || Interlocked.Exchange(ref s_signaled, 1) != 0)
            return;
        // A full socket buffer already holds a wake: the error is not looked at
        socket.Send(s_datagram, SocketFlags.None, out _);
    }

    /// <summary>
    /// Wakes the loop for an event or a position of the output owner, while the loop follows them
    /// </summary>
    public static void Output()
    {
        if (s_outputEvents)
            Set();
    }

    /// <summary>
    /// Sets whether the events and positions of the output owner wake the loop: the loop turns them off while it
    /// waits with nothing pending in the output
    /// </summary>
    /// <param name="follow">True when they wake the loop</param>
    public static void FollowOutput(bool follow) => s_outputEvents = follow;

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for a wake, with the output owner's events and positions followed. A
    /// signal that interrupts the wait ends it early, as a wake does
    /// </summary>
    /// <param name="timeout">The longest wait</param>
    public static void Wait(TimeSpan timeout)
    {
        Socket socket = s_socket!;
        bool readable;

        s_outputEvents = true;
        try
        {
            readable = socket.Poll(Microseconds(timeout), SelectMode.SelectRead);
        }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.Interrupted)
        {
            // The termination signals arrive this way; the caller looks at Shutdown.Stopping
            return;
        }
        if (readable)
            Reset();
    }

    /// <summary>
    /// Waits until <paramref name="deadline"/> for a wake, and takes the wakes received. The output owner's events and
    /// positions wake it as <see cref="FollowOutput"/> set them; a signal that interrupts the wait ends it early
    /// </summary>
    /// <param name="deadline">The <see cref="Stopwatch"/> timestamp the wait ends at</param>
    public static void Wait(long deadline)
    {
        Socket socket = s_socket!;
        bool readable;

        try
        {
            readable = socket.Poll(Microseconds(Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline)), SelectMode.SelectRead);
        }
        catch (SocketException error)
        {
            if (error.SocketErrorCode != SocketError.Interrupted)
                throw;
            // The termination signals arrive this way; the caller looks at Shutdown.Stopping
            return;
        }
        if (readable)
            Reset();
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Takes the wakes received, once a wait found the socket readable and before the loop looks at what woke it
    /// </summary>
    private static void Reset()
    {
        Socket socket = s_socket!;
        int received;

        // Drained before the flag is cleared: a wake after the clear sends a datagram of its own
        do
        {
            received = socket.Receive(s_drain, SocketFlags.None, out _);
        }
        while (received > 0);
        Volatile.Write(ref s_signaled, 0);
    }

    /// <summary>
    /// <paramref name="timeout"/> in whole milliseconds rounded up, as microseconds: a poll counts milliseconds and
    /// would turn a shorter wait into none
    /// </summary>
    /// <param name="timeout">The wait; a negative one waits for nothing</param>
    /// <returns>The microseconds of the wait</returns>
    private static int Microseconds(TimeSpan timeout)
    {
        long milliseconds;

        if (timeout <= TimeSpan.Zero)
            return 0;
        milliseconds = (timeout.Ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
        return (int)Math.Min(milliseconds * 1000, int.MaxValue / 1000 * 1000);
    }

    #endregion
}
