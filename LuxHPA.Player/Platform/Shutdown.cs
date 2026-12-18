// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace LuxHPA.Player.Platform;

/// <summary>
/// The stop of the run: a termination signal, or the request of an embedding application. The control loops
/// poll <see cref="Stopping"/>.
/// </summary>
internal static class Shutdown
{
    #region Static fields

    /// <summary>
    /// The number of the signal that stops the run, 0 without one
    /// </summary>
    private static int s_signal;

    /// <summary>
    /// The embedding application asked the player to stop
    /// </summary>
    private static bool s_requested;

    #endregion

    #region Public methods

    /// <summary>
    /// Asks the running player to stop, as a termination signal does
    /// </summary>
    public static void Request()
    {
        Volatile.Write(ref s_requested, true);
        Wakeup.Set();
    }

    /// <summary>
    /// Clears the stop request before a new run
    /// </summary>
    public static void Clear() => Volatile.Write(ref s_requested, false);

    #endregion

    #region Internal methods

    /// <summary>
    /// Records <paramref name="number"/> as the signal that stops the run
    /// </summary>
    /// <param name="number">The signal number</param>
    /// <returns>False when a signal was already recorded</returns>
    internal static bool Signal(int number)
    {
        bool first = Interlocked.CompareExchange(ref s_signal, number, 0) == 0;
        Wakeup.Set();
        return first;
    }

    /// <summary>
    /// Forgets a signal received before
    /// </summary>
    internal static void ClearSignal() => Volatile.Write(ref s_signal, 0);

    #endregion

    #region Properties

    /// <summary>
    /// Whether the run must end: a termination signal arrived since <see cref="Signals.Install"/>, or the
    /// embedding application asked the player to stop
    /// </summary>
    public static bool Stopping => Volatile.Read(ref s_signal) != 0 || Volatile.Read(ref s_requested);

    #endregion
}

/// <summary>
/// The termination signals the command line catches while alive: SIGINT, SIGTERM, SIGQUIT and SIGHUP, or
/// Ctrl+C and Ctrl+Break on Windows. The first one starts a clean stop; a second one gets the default action.
/// Dispose removes the handlers.
/// </summary>
internal sealed class Signals : IDisposable
{
    #region Fields

    /// <summary>
    /// The handlers installed
    /// </summary>
    private readonly PosixSignalRegistration[] _registrations;

    #endregion

    #region Constructor

    /// <summary>
    /// Holds the handlers installed
    /// </summary>
    /// <param name="registrations">The handlers installed</param>
    private Signals(PosixSignalRegistration[] registrations)
    {
        this._registrations = registrations;
    }

    #endregion

    #region Public methods

    /// <summary>
    /// Clears any signal received before and installs the handlers
    /// </summary>
    /// <returns>The handlers, removed on dispose</returns>
    public static Signals Install()
    {
        Shutdown.ClearSignal();
        // On Windows SIGINT is Ctrl+C and SIGQUIT is Ctrl+Break; the close, logoff and shutdown events keep the
        // default handler
        PosixSignal[] caught = OperatingSystem.IsWindows()
            ? [PosixSignal.SIGINT, PosixSignal.SIGQUIT]
            : [PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGQUIT, PosixSignal.SIGHUP];
        PosixSignalRegistration[] registrations = new PosixSignalRegistration[caught.Length];
        for (int i = 0; i < caught.Length; i++)
            registrations[i] = PosixSignalRegistration.Create(caught[i], context =>
                context.Cancel = Shutdown.Signal(context.Signal switch
                {
                    PosixSignal.SIGINT => 2,
                    PosixSignal.SIGTERM => 15,
                    PosixSignal.SIGHUP => 1,
                    _ => OperatingSystem.IsWindows() ? 21 : 3,
                }));
        return new Signals(registrations);
    }

    /// <summary>
    /// Removes the handlers
    /// </summary>
    public void Dispose()
    {
        foreach (PosixSignalRegistration registration in this._registrations)
            registration.Dispose();
    }

    #endregion
}
