using System.Text.RegularExpressions;

namespace BedrockSentry.Core.Security;

/// <summary>
/// What Windows reports about one folder that is a junction-tagged reparse point
/// (<c>IO_REPARSE_TAG_MOUNT_POINT</c>), read without following it.
/// </summary>
/// <param name="Folder">The folder, a full path without a trailing separator.</param>
/// <param name="Volume">
/// <c>GetVolumeNameForVolumeMountPointW</c> on it: <c>\\?\Volume{GUID}\</c> when a whole
/// volume is mounted there; null when it fails, as it does for a junction to a folder.
/// </param>
/// <param name="VolumePaths">
/// <c>GetVolumePathNamesForVolumeNameW</c> on <paramref name="Volume"/>: the drive letters
/// and folders the mount manager has that volume mounted at; empty when unread.
/// </param>
/// <param name="OwnerSid">The folder's own owner, read through a handle that does not follow it; null when unread.</param>
/// <param name="OwnerName">The account <paramref name="OwnerSid"/> names, for a refusal; null when it names none.</param>
public sealed record MountPointFacts(
    string Folder, string? Volume, IReadOnlyList<string> VolumePaths, string? OwnerSid, string? OwnerName = null);

/// <summary>
/// Which mount points a server's folder, a backups folder or a packages folder may be
/// reached through (<c>D128</c>): a whole volume an administrator mounted in a folder,
/// and nothing else that carries the junction tag.
/// </summary>
/// <remarks>
/// <para>A junction and a volume mount point carry the same tag, <c>0xA0000003</c>, so the
/// rule that refuses a junction refused every folder on a volume mounted in a folder
/// (<c>T430</c> clause 5). A junction can be made by anyone who can write the folder it
/// sits in, and can lead anywhere; a volume mount point leads only to a volume's root,
/// and only an administrator can register one with the mount manager.</para>
/// <para>All three facts must hold: the target is a whole volume, the mount manager lists
/// this folder among that volume's mount paths (a junction made by hand to
/// <c>\??\Volume{GUID}\</c> is not listed), and the folder is owned by Administrators or
/// SYSTEM. Only folders above the one acted on are judged here: a mount point at or
/// inside a server's folder is refused as every link there is, because what a server
/// writes is data to this service.</para>
/// </remarks>
public static partial class VolumeMountRules
{
    /// <summary>BUILTIN\Administrators.</summary>
    public const string AdministratorsSid = "S-1-5-32-544";

    /// <summary>NT AUTHORITY\SYSTEM.</summary>
    public const string SystemSid = "S-1-5-18";

    /// <summary>Whether <paramref name="volume"/> names a whole volume: <c>\\?\Volume{GUID}\</c>.</summary>
    public static bool IsWholeVolume(string? volume) => volume is not null && VolumeName().IsMatch(volume);

    /// <summary>
    /// Null when the mount point <paramref name="facts"/> describes may be passed through;
    /// otherwise what it is, for a refusal.
    /// </summary>
    public static string? Refuse(MountPointFacts facts)
    {
        if (!IsWholeVolume(facts.Volume))
        {
            return "a junction (reparse tag 0xA0000003), not a volume mounted in a folder";
        }

        var listed = facts.VolumePaths.Any(path => string.Equals(
            Trim(path), Trim(facts.Folder), StringComparison.OrdinalIgnoreCase));

        if (!listed)
        {
            return "a mount point (reparse tag 0xA0000003) that Windows does not list among its volume's mount folders";
        }

        if (facts.OwnerSid is not (AdministratorsSid or SystemSid))
        {
            return "a volume mount point (reparse tag 0xA0000003) owned by "
                   + (facts.OwnerSid is null ? "an owner that could not be read"
                       : facts.OwnerName is { } name ? $"{name} ({facts.OwnerSid})" : facts.OwnerSid)
                   + ", not by Administrators or SYSTEM";
        }

        return null;
    }

    /// <summary>
    /// The named path <paramref name="finalByVolume"/> stands for when it is reached
    /// through the volume mount point <paramref name="facts"/> describes; null when it is
    /// not on that volume.
    /// </summary>
    /// <param name="finalByVolume">
    /// <c>GetFinalPathNameByHandleW</c> with <c>VOLUME_NAME_GUID</c>:
    /// <c>\\?\Volume{GUID}\rest</c>.
    /// </param>
    public static string? NamedPath(MountPointFacts facts, string finalByVolume)
    {
        if (facts.Volume is not { } volume || !finalByVolume.StartsWith(volume, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = finalByVolume[volume.Length..].TrimStart('\\');

        return rest.Length == 0
            ? Trim(facts.Folder)
            : Trim(facts.Folder) + "\\" + rest;
    }

    /// <summary>Without a trailing separator; Windows paths are compared on every platform the suite runs on.</summary>
    private static string Trim(string path) => path.TrimEnd('\\', '/');

    [GeneratedRegex(@"^\\\\\?\\Volume\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}\\$")]
    private static partial Regex VolumeName();
}
