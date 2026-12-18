// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace LuxHPA.Player.Platform;

/// <summary>
/// The system the player runs on, as the player declares it to the LuxDSP server
/// </summary>
internal static partial class Host
{
    #region Constants

    /// <summary>
    /// Bytes of a field of <c>struct utsname</c> on Linux and Android
    /// </summary>
    private const int UTSNAME_FIELD_LINUX = 65;

    /// <summary>
    /// Bytes of a field of <c>struct utsname</c> on macOS and FreeBSD
    /// </summary>
    private const int UTSNAME_FIELD_BSD = 256;

    /// <summary>
    /// Fields the buffer for <c>struct utsname</c> holds, as many as the largest layout has
    /// </summary>
    private const int UTSNAME_FIELDS = 6;

    #endregion

    #region Public methods

    /// <summary>
    /// Name and release of the kernel, such as <c>Linux 6.12.0</c>, or the product name, display version and
    /// build of Windows; and the host name
    /// </summary>
    /// <returns>The release and the host name, each null when the system does not tell it</returns>
    public static HostSystem System()
    {
        if (OperatingSystem.IsWindows())
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            string? release = RegistryText(key, "ProductName") is { } product
                ? string.Join(" ", new string?[] { product, RegistryText(key, "DisplayVersion"), RegistryText(key, "CurrentBuild") }.OfType<string>())
                : null;
            return new HostSystem(release, Environment.GetEnvironmentVariable("COMPUTERNAME"));
        }
        // FreeBSD's uname(3) is an inline call of __xuname with the field size; its exported uname takes fields
        // of 32 bytes
        int field = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? UTSNAME_FIELD_LINUX : UTSNAME_FIELD_BSD;
        byte[] name = new byte[field * UTSNAME_FIELDS];
        if ((OperatingSystem.IsFreeBSD() ? XUname(field, name) : Uname(name)) < 0)
            return new HostSystem(null, null);
        string? system = UtsnameText(name, field, 0);
        string? kernel = UtsnameText(name, field, 2);
        return new HostSystem(system is not null && kernel is not null ? $"{system} {kernel}" : null, UtsnameText(name, field, 1));
    }

    #endregion

    #region Private methods

    /// <summary>
    /// A string value of a registry key
    /// </summary>
    /// <param name="key">The key, null when it does not open</param>
    /// <param name="name">The name of the value</param>
    /// <returns>The value, or null when it is missing, empty or not a string</returns>
    [SupportedOSPlatform("windows")]
    private static string? RegistryText(RegistryKey? key, string name) =>
        key?.GetValue(name) is string text && text.Length > 0 ? text : null;

    /// <summary>
    /// A field of <c>struct utsname</c>, as text up to its terminating zero
    /// </summary>
    /// <param name="name">The bytes of <c>struct utsname</c></param>
    /// <param name="field">Bytes of a field</param>
    /// <param name="index">The position of the field</param>
    /// <returns>The text of the field, or null when it is empty</returns>
    private static string? UtsnameText(byte[] name, int field, int index)
    {
        ReadOnlySpan<byte> bytes = name.AsSpan(index * field, field);
        int end = bytes.IndexOf((byte)0);
        string text = Encoding.UTF8.GetString(end < 0 ? bytes : bytes.Slice(0, end));
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// <c>uname(2)</c>
    /// </summary>
    /// <param name="name">Takes <c>struct utsname</c></param>
    /// <returns>0, or -1 on failure</returns>
    [LibraryImport("libc", EntryPoint = "uname")]
    private static partial int Uname(byte[] name);

    /// <summary>
    /// <c>__xuname</c> of FreeBSD, the call behind its <c>uname(3)</c>
    /// </summary>
    /// <param name="fieldSize">Bytes of a field of <c>struct utsname</c></param>
    /// <param name="name">Takes <c>struct utsname</c></param>
    /// <returns>0, or -1 on failure</returns>
    [LibraryImport("libc", EntryPoint = "__xuname")]
    private static partial int XUname(int fieldSize, byte[] name);

    #endregion

    #region Properties

    /// <summary>
    /// The operating system, by the name the LuxDSP protocol gives it
    /// </summary>
    public static string Os =>
        OperatingSystem.IsAndroid() ? "android"
        : OperatingSystem.IsLinux() ? "linux"
        : OperatingSystem.IsMacOS() ? "macos"
        : OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsFreeBSD() ? "freebsd"
        : RuntimeInformation.OSDescription.ToLowerInvariant();

    /// <summary>
    /// The processor architecture of the process, by the name the LuxDSP protocol gives it
    /// </summary>
    public static string Arch => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x86_64",
        Architecture.Arm64 => "aarch64",
        Architecture.X86 => "x86",
        Architecture.Arm => "arm",
        _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
    };

    #endregion
}

/// <summary>
/// The release of the system and the host name, as the player declares them to the LuxDSP server
/// </summary>
/// <param name="Release">Name and release of the kernel, or the product name, display version and build of
/// Windows; null when the system does not tell it</param>
/// <param name="HostName">The host name; null when the system does not tell it</param>
internal readonly record struct HostSystem(string? Release, string? HostName);
