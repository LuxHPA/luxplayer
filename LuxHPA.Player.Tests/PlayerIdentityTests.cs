// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Player.Platform;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The player id of the command line, kept in the state directory, and the state directory of Linux and FreeBSD
/// </summary>
public sealed class PlayerIdentityTests : IDisposable
{
    #region Fields

    /// <summary>
    /// The directory of the test, removed at its end
    /// </summary>
    private readonly string _root = Directory.CreateTempSubdirectory("luxplayer-identity-").FullName;

    #endregion

    #region Public methods

    /// <inheritdoc />
    public void Dispose() => Directory.Delete(this._root, true);

    /// <summary>
    /// The first start writes an id of the form of LuxDroid in a directory it creates, and every later start reads the
    /// same id
    /// </summary>
    [Fact]
    public void TheFirstIdIsTheOneOfEveryLaterStart()
    {
        string directory = Path.Combine(this._root, "state", "luxplayer");

        string first = PlayerIdentity.Load(directory);

        Assert.Matches("^luxplayer-[0-9a-f]{16}$", first);
        Assert.Equal(first + "\n", File.ReadAllText(Path.Combine(directory, "player-id")));
        Assert.Equal(first, PlayerIdentity.Load(directory));
        Assert.Equal(["player-id"], Directory.GetFiles(directory).Select(Path.GetFileName));
    }

    /// <summary>
    /// A file that does not hold a valid id stops the player and stays as it is
    /// </summary>
    [Fact]
    public void AnInvalidIdStopsThePlayerWithoutANewOne()
    {
        string path = Path.Combine(this._root, "player-id");
        File.WriteAllText(path, "living room\n");

        PlayerException error = Assert.Throws<PlayerException>(() => PlayerIdentity.Load(this._root));

        Assert.StartsWith($"player id {path} does not hold a valid id", error.Message);
        Assert.Equal("living room\n", File.ReadAllText(path));
        File.WriteAllText(path, "");
        Assert.Throws<PlayerException>(() => PlayerIdentity.Load(this._root));
    }

    /// <summary>
    /// The state directory of the system when the process can write it, as the service does; otherwise the one of
    /// the user, which a start by hand and the tests take
    /// </summary>
    [Fact]
    public void TheUserStateDirectoryReplacesASystemOneThatIsNotWritable()
    {
        string system = Path.Combine(this._root, "system");
        string stateHome = Path.Combine(this._root, "home");

        Assert.Equal(Path.Combine(stateHome, "luxplayer"), PlayerIdentity.UnixStateDirectory(system, stateHome));
        Directory.CreateDirectory(system);
        Assert.Equal(system, PlayerIdentity.UnixStateDirectory(system, stateHome));
        Assert.Empty(Directory.GetFileSystemEntries(system));
        Assert.EndsWith(Path.Combine(".local", "state", "luxplayer"), PlayerIdentity.UnixStateDirectory(Path.Combine(this._root, "none"), null));
    }

    #endregion
}
