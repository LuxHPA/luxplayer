// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Protocol.Identity;
using System.Security.Cryptography;

namespace LuxHPA.Player.Platform;

/// <summary>
/// The player id kept in the file <c>player-id</c> of a state directory, the one of the command line or the one of an
/// application: generated at the first start and read at every other, so that LMS and Roon keep seeing the same player
/// </summary>
public static class PlayerIdentity
{
    #region Constants

    /// <summary>
    /// The name of the file that holds the id
    /// </summary>
    private const string FILE_NAME = "player-id";

    /// <summary>
    /// The name of the state directory inside the directory of the user's state
    /// </summary>
    private const string USER_DIRECTORY = "luxplayer";

    #endregion

    #region Public methods

    /// <summary>
    /// The state directory of this platform: on Linux <c>$STATE_DIRECTORY</c> when systemd gives it, on Linux and
    /// FreeBSD the directory of the system when the process can write it, otherwise the one of the user; on macOS the
    /// application support of the user; on Windows the program data of the system
    /// </summary>
    /// <returns>The directory</returns>
    public static string StateDirectory()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LuxPlayer");
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "LuxPlayer");
        // systemd lists the directories of StateDirectory= separated by colons, the first one being the player's
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("STATE_DIRECTORY") is { Length: > 0 } service)
            return service.Split(':')[0];
        return UnixStateDirectory(OperatingSystem.IsLinux() ? "/var/lib/luxplayer" : "/var/db/luxplayer",
            Environment.GetEnvironmentVariable("XDG_STATE_HOME"));
    }

    /// <summary>
    /// The state directory of Linux and FreeBSD without <c>$STATE_DIRECTORY</c>: <paramref name="system"/> when the
    /// process can write it, as the service does, otherwise <c>luxplayer</c> in <paramref name="stateHome"/> or, without
    /// it, in <c>~/.local/state</c>, so that a start by hand of a user is another player than the service
    /// </summary>
    /// <param name="system">The state directory of the system</param>
    /// <param name="stateHome">The value of <c>$XDG_STATE_HOME</c></param>
    /// <returns>The directory</returns>
    public static string UnixStateDirectory(string system, string? stateHome)
    {
        if (Writable(system))
            return system;
        string home = string.IsNullOrEmpty(stateHome)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state")
            : stateHome;
        return Path.Combine(home, USER_DIRECTORY);
    }

    /// <summary>
    /// The id kept in <paramref name="directory"/>. Without the file, generates <c>luxplayer-</c> and 16 hex digits of 8
    /// random bytes and writes it in one rename, so that a crash never leaves half a file
    /// </summary>
    /// <param name="directory">The state directory</param>
    /// <returns>The player id</returns>
    /// <exception cref="PlayerException">
    /// The file cannot be read or written, or it does not hold a valid id: a new id would be a new player for LMS and
    /// Roon, so the player stops instead
    /// </exception>
    public static string Load(string directory)
    {
        string path = Path.Combine(directory, FILE_NAME);
        string text;

        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
        {
            return Create(directory, path);
        }
        catch (Exception unreadable) when (unreadable is IOException or UnauthorizedAccessException)
        {
            throw new PlayerException($"player id {path}: {unreadable.Message}");
        }
        string id = text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text.EndsWith('\n') ? text[..^1] : text;
        if (PlayerId.Validate(id) is not null)
        {
            throw new PlayerException(
                $"player id {path} does not hold a valid id; LMS and Roon know the player by it: restore it, or remove it " +
                "and the player starts as a new player");
        }
        return id;
    }

    #endregion

    #region Private methods

    /// <summary>
    /// Generates an id and writes it to <paramref name="path"/>, through a temporary file of the same directory
    /// </summary>
    /// <param name="directory">The state directory, created when missing</param>
    /// <param name="path">The file of the id</param>
    /// <returns>The id</returns>
    /// <exception cref="PlayerException">The directory or the file cannot be written</exception>
    private static string Create(string directory, string path)
    {
        string id = $"luxplayer-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}";
        string temporary = Path.Combine(directory, $"{FILE_NAME}.{Environment.ProcessId}.tmp");

        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, id + "\n");
            File.Move(temporary, path);
        }
        catch (Exception unwritable) when (unwritable is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
            throw new PlayerException($"player id {path}: {unwritable.Message}");
        }
        return id;
    }

    /// <summary>
    /// Whether the process can create files in <paramref name="directory"/>, tried with a file that the system
    /// deletes as it closes
    /// </summary>
    /// <param name="directory">The directory</param>
    /// <returns>Whether it is writable</returns>
    private static bool Writable(string directory)
    {
        try
        {
            using FileStream probe = new FileStream(Path.Combine(directory, $".probe.{Environment.ProcessId}"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    #endregion
}
