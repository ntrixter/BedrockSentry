using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using BedrockSentry.Core.Security;
using Microsoft.Win32.SafeHandles;

namespace BedrockSentry.Services.Security;

/// <summary>
/// Reads, on Windows, what <see cref="VolumeMountRules"/> judges about a mount point
/// above a folder (<c>D128</c>).
/// </summary>
/// <remarks>
/// Every read is of the mount point itself, never followed: its tag and owner through a
/// handle opened with <c>FILE_FLAG_OPEN_REPARSE_POINT</c>, and its volume and that
/// volume's mount folders from the mount manager.
/// </remarks>
public static class VolumeMountPoints
{
    /// <summary>
    /// Whether <paramref name="folder"/> is a volume mount point a folder beneath it may be
    /// reached through. False off Windows, and for every other kind of reparse point.
    /// </summary>
    public static bool Accepts(string folder) => Refuse(folder) is null;

    /// <summary>
    /// Null when <see cref="Accepts"/>; otherwise what <paramref name="folder"/> is, naming
    /// its tag and, for a volume mount point, why it is not passed.
    /// </summary>
    public static string? Refuse(string folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "a symbolic link";
        }

        try
        {
            return Facts(folder) is { } facts
                ? VolumeMountRules.Refuse(facts)
                : ReparseTags.Describe(ReparseTags.TagOf(folder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "a reparse point that could not be read: " + ex.Message;
        }
    }

    /// <summary>
    /// What Windows reports about <paramref name="folder"/> as a mount point; null when it
    /// is not a reparse point with the junction tag.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static MountPointFacts? Facts(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

        if (ReparseTags.TagOf(full) != ReparseTags.MountPoint)
        {
            return null;
        }

        var volume = VolumeAt(full);
        var owner = OwnerOf(full);
        return new MountPointFacts(full, volume, volume is null ? [] : PathsOf(volume), owner, NameOf(owner));
    }

    /// <summary>
    /// The path <paramref name="full"/> was named by, when the object behind
    /// <paramref name="handle"/> is reached from it through one or more volume mount points
    /// <see cref="VolumeMountRules"/> accepts and through nothing else; null otherwise,
    /// and when no folder above it is a reparse point.
    /// </summary>
    /// <remarks>
    /// The handle's own path, by volume GUID, is mapped back through the deepest mount
    /// point, so a junction beneath that mount point, a short name or anything else that
    /// leads elsewhere answers with another path and is refused.
    /// </remarks>
    [SupportedOSPlatform("windows")]
    internal static string? Reached(string full, SafeFileHandle handle)
    {
        MountPointFacts? deepest = null;

        try
        {
            for (var folder = Path.GetDirectoryName(full); folder is not null; folder = Path.GetDirectoryName(folder))
            {
                if (!File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                if (Facts(folder) is not { } facts || VolumeMountRules.Refuse(facts) is not null)
                {
                    return null;
                }

                deepest ??= facts;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (deepest is null || FinalPathByVolume(handle) is not { } byVolume
            || VolumeMountRules.NamedPath(deepest, byVolume) is not { } named)
        {
            return null;
        }

        return string.Equals(
            Path.TrimEndingDirectorySeparator(named), Path.TrimEndingDirectorySeparator(full), StringComparison.OrdinalIgnoreCase)
            ? named
            : null;
    }

    [SupportedOSPlatform("windows")]
    private static string? VolumeAt(string folder)
    {
        var buffer = new char[64];
        return GetVolumeNameForVolumeMountPointW(folder + "\\", buffer, (uint)buffer.Length)
            ? new string(buffer, 0, Array.IndexOf(buffer, '\0'))
            : null;
    }

    [SupportedOSPlatform("windows")]
    private static string[] PathsOf(string volume)
    {
        var buffer = new char[1024];

        if (!GetVolumePathNamesForVolumeNameW(volume, buffer, (uint)buffer.Length, out var needed))
        {
            if (Marshal.GetLastWin32Error() != ErrorMoreData || needed == 0)
            {
                return [];
            }

            buffer = new char[needed];

            if (!GetVolumePathNamesForVolumeNameW(volume, buffer, (uint)buffer.Length, out _))
            {
                return [];
            }
        }

        // A list of strings each ended by a null, the list ended by a second null.
        return new string(buffer).Split('\0').TakeWhile(path => path.Length > 0).ToArray();
    }

    [SupportedOSPlatform("windows")]
    private static string? OwnerOf(string folder)
    {
        using var handle = CreateFile(
            folder, ReadControl, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);

        if (handle.IsInvalid
            || GetSecurityInfo(handle, SeFileObject, OwnerSecurityInformation, out var owner, out _, out _, out _, out var descriptor) != 0)
        {
            return null;
        }

        try
        {
            return new SecurityIdentifier(owner).Value;
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    /// <summary>The account <paramref name="sid"/> names, or null when it names none here.</summary>
    [SupportedOSPlatform("windows")]
    private static string? NameOf(string? sid)
    {
        try
        {
            return sid is null ? null : new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return null;
        }
    }

    /// <summary>The handle's path as <c>\\?\Volume{GUID}\rest</c>, or null.</summary>
    [SupportedOSPlatform("windows")]
    private static string? FinalPathByVolume(SafeFileHandle handle)
    {
        var buffer = new char[32_768];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, VolumeNameGuid);
        return length == 0 || length >= buffer.Length ? null : new string(buffer, 0, (int)length);
    }

    private const int ErrorMoreData = 234;
    private const uint ReadControl = 0x0002_0000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint FileShareDelete = 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x0200_0000;
    private const uint FileFlagOpenReparsePoint = 0x0020_0000;
    private const uint VolumeNameGuid = 0x1;
    private const int SeFileObject = 1;
    private const uint OwnerSecurityInformation = 0x1;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] volumeName, uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string volumeName, [Out] char[] paths, uint length, out uint needed);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(
        SafeFileHandle handle, int objectType, uint securityInfo, out IntPtr owner, out IntPtr group,
        out IntPtr dacl, out IntPtr sacl, out IntPtr securityDescriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
