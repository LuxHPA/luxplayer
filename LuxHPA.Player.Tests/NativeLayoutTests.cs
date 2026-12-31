// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using LuxHPA.Output;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The structures of the binding of the output library against the ones of the library
/// </summary>
public sealed unsafe class NativeLayoutTests
{
    #region Public methods

    /// <summary>
    /// Each structure of the binding has the size of its structure in the library, in the order of the C header
    /// </summary>
    [Fact]
    public void TheStructuresOfTheBindingHaveTheSizesOfTheLibrary()
    {
        nuint count;
        uint* sizes = Native.LuxStructSizes(&count);
        uint[] binding =
        [
            Size<Native.Config>(), Size<Native.Request>(), Size<Native.Opened>(), Size<Native.RingInfo>(),
            Size<Native.State>(), Size<Native.Level>(), Size<Native.Volume>(), Size<Native.Support>(),
            Size<Native.Event>(), Size<AndroidCallbacks>(),
        ];

        Assert.Equal(new ReadOnlySpan<uint>(sizes, (int)count).ToArray(), binding);
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The size of <typeparamref name="T"/> in bytes
    /// </summary>
    /// <typeparam name="T">A structure of the binding</typeparam>
    /// <returns>The size</returns>
    private static uint Size<T>() where T : unmanaged => (uint)Unsafe.SizeOf<T>();

    #endregion
}
