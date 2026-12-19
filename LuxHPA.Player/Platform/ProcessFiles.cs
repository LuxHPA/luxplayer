// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace LuxHPA.Player.Platform;

/// <summary>
/// The files of the command line process: the <c>-f</c> log file that takes stderr and the <c>-P</c> PID file
/// </summary>
internal static partial class ProcessFiles
{
    #region Constants

    /// <summary>
    /// <c>FILE_APPEND_DATA</c>: alone, it makes every write append
    /// </summary>
    private const uint FILE_APPEND_DATA = 0x4;

    /// <summary>
    /// <c>FILE_SHARE_READ</c>
    /// </summary>
    private const uint FILE_SHARE_READ = 0x1;

    /// <summary>
    /// <c>FILE_SHARE_WRITE</c>
    /// </summary>
    private const uint FILE_SHARE_WRITE = 0x2;

    /// <summary>
    /// <c>OPEN_ALWAYS</c>: opens the file, creating it when missing
    /// </summary>
    private const uint OPEN_ALWAYS = 4;

    /// <summary>
    /// <c>FILE_ATTRIBUTE_NORMAL</c>
    /// </summary>
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

    /// <summary>
    /// <c>INVALID_HANDLE_VALUE</c>
    /// </summary>
    private const nint INVALID_HANDLE_VALUE = -1;

    /// <summary>
    /// <c>STD_ERROR_HANDLE</c>
    /// </summary>
    private const int STD_ERROR_HANDLE = -12;

    /// <summary>
    /// <c>O_WRONLY</c>
    /// </summary>
    private const int O_WRONLY = 0x1;

    /// <summary>
    /// <c>O_APPEND</c> on Linux
    /// </summary>
    private const int O_APPEND_LINUX = 0x400;

    /// <summary>
    /// <c>O_CLOEXEC</c> on Linux
    /// </summary>
    private const int O_CLOEXEC_LINUX = 0x80000;

    /// <summary>
    /// <c>O_APPEND</c> on FreeBSD and macOS
    /// </summary>
    private const int O_APPEND_BSD = 0x8;

    /// <summary>
    /// <c>O_CLOEXEC</c> on FreeBSD
    /// </summary>
    private const int O_CLOEXEC_FREEBSD = 0x100000;

    /// <summary>
    /// <c>O_CLOEXEC</c> on macOS
    /// </summary>
    private const int O_CLOEXEC_MACOS = 0x1000000;

    /// <summary>
    /// The file descriptor of stderr
    /// </summary>
    private const int STDERR_FILENO = 2;

    #endregion

    #region Public methods

    /// <summary>
    /// Appends the process stderr to <paramref name="path"/>, created with its folder when missing: diagnostics,
    /// the fatal error and native library messages all go there. Every write goes to the end of the file, also
    /// when another process appends to it.
    /// </summary>
    /// <param name="path">The log file</param>
    /// <exception cref="IOException">The file does not open, or stderr does not move to it</exception>
    public static void RedirectStderr(string path)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } folder)
            Directory.CreateDirectory(folder);
        if (OperatingSystem.IsWindows())
        {
            nint handle = CreateFile(
                path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, 0);
            if (handle == INVALID_HANDLE_VALUE)
                throw new IOException(Marshal.GetLastPInvokeErrorMessage());
            // The handle stays open for the life of the process as its stderr
            if (!SetStdHandle(STD_ERROR_HANDLE, handle))
            {
                string message = Marshal.GetLastPInvokeErrorMessage();
                _ = CloseHandle(handle);
                throw new IOException(message);
            }
            return;
        }
        // The file is created first, since open(2) takes the mode of a new file as a variadic argument; it then
        // opens for append
        File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite).Dispose();
        int flags = O_WRONLY | (OperatingSystem.IsLinux() ? O_APPEND_LINUX | O_CLOEXEC_LINUX
            : OperatingSystem.IsFreeBSD() ? O_APPEND_BSD | O_CLOEXEC_FREEBSD
            : O_APPEND_BSD | O_CLOEXEC_MACOS);
        int descriptor = Open(path, flags);
        if (descriptor < 0)
            throw new IOException(Marshal.GetLastPInvokeErrorMessage());
        int redirected = Dup2(descriptor, STDERR_FILENO);
        string error = Marshal.GetLastPInvokeErrorMessage();
        _ = Close(descriptor);
        if (redirected < 0)
            throw new IOException(error);
    }

    /// <summary>
    /// Creates the <c>-P</c> file with the ID of this process; disposing the result removes it. A relative
    /// path is taken from the current directory at the call.
    /// </summary>
    /// <param name="path">The PID file</param>
    /// <returns>Removes the file when disposed</returns>
    /// <exception cref="PlayerException">The file cannot be written</exception>
    public static IDisposable WritePid(string path)
    {
        string absolute = Path.GetFullPath(path);
        try
        {
            File.WriteAllText(absolute, $"{Environment.ProcessId}\n");
        }
        catch (Exception e)
        {
            if (!(e is IOException || e is UnauthorizedAccessException))
                throw;
            throw new PlayerException($"PID file {absolute}: {e.Message}");
        }
        return new PidFile(absolute);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// <c>open(2)</c>
    /// </summary>
    /// <param name="path">The file</param>
    /// <param name="flags">The open flags</param>
    /// <returns>The file descriptor, or -1 on failure</returns>
    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);

    /// <summary>
    /// <c>dup2(2)</c>
    /// </summary>
    /// <param name="source">The descriptor to copy</param>
    /// <param name="destination">The descriptor that becomes a copy of <paramref name="source"/></param>
    /// <returns>The new descriptor, or -1 on failure</returns>
    [LibraryImport("libc", EntryPoint = "dup2", SetLastError = true)]
    private static partial int Dup2(int source, int destination);

    /// <summary>
    /// <c>close(2)</c>
    /// </summary>
    /// <param name="descriptor">The descriptor to close</param>
    /// <returns>0, or -1 on failure</returns>
    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);

    /// <summary>
    /// <c>CreateFileW</c>
    /// </summary>
    /// <param name="path">The file</param>
    /// <param name="access">The access rights</param>
    /// <param name="share">The sharing mode</param>
    /// <param name="security">The security attributes</param>
    /// <param name="disposition">What to do when the file exists or is missing</param>
    /// <param name="attributes">The file attributes</param>
    /// <param name="template">The template file</param>
    /// <returns>The handle, or <see cref="INVALID_HANDLE_VALUE"/> on failure</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateFile(
        string path, uint access, uint share, nint security, uint disposition, uint attributes, nint template);

    /// <summary>
    /// <c>CloseHandle</c>
    /// </summary>
    /// <param name="handle">The handle to close</param>
    /// <returns>Whether the handle closed</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    /// <summary>
    /// <c>SetStdHandle</c>
    /// </summary>
    /// <param name="standard">The standard device</param>
    /// <param name="handle">The handle it takes</param>
    /// <returns>Whether the standard device took the handle</returns>
    [LibraryImport("kernel32.dll", EntryPoint = "SetStdHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetStdHandle(int standard, nint handle);

    #endregion

    #region Nested types

    /// <summary>
    /// The <c>-P</c> file, removed on dispose
    /// </summary>
    private sealed class PidFile : IDisposable
    {
        #region Fields

        /// <summary>
        /// The absolute path of the file
        /// </summary>
        private readonly string _path;

        #endregion

        #region Constructor

        /// <summary>
        /// The PID file at <paramref name="path"/>
        /// </summary>
        /// <param name="path">The absolute path of the file</param>
        public PidFile(string path)
        {
            this._path = path;
        }

        #endregion

        #region Public methods

        /// <summary>
        /// Removes the file
        /// </summary>
        public void Dispose()
        {
            try
            {
                File.Delete(this._path);
            }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException))
                    throw;
                // The file stays: the process ends anyway, after its log
                Console.Error.Write($"error removing PID file {this._path}: {e.Message}\n");
            }
        }

        #endregion
    }

    #endregion
}
