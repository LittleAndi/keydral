using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Keydral.CLI.Config;

/// <summary>
/// Reads and writes files that only the current user may access.
/// </summary>
internal static class PrivateFile
{
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly TimeSpan StaleAge = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Replace the file in one step. The content goes to a temporary file in the same directory,
    /// which has restricted access from the moment it is created.
    /// </summary>
    public static async Task WriteAsync(string path, ReadOnlyMemory<byte> content)
    {
        var target = ResolveTarget(path);
        CreateDirectory(Path.GetDirectoryName(target)!);

        // Another CLI process may be writing right now, so leave recent files alone.
        DeleteTemporaryFiles(target, DateTime.UtcNow - StaleAge);

        var temporaryPath = $"{target}.keydral-{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = CreateNew(temporaryPath))
            {
                await stream.WriteAsync(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, target, overwrite: true);
        }
        catch
        {
            File.Delete(temporaryPath);
            throw;
        }
    }

    /// <summary>
    /// Remove access for other users from an existing file.
    /// </summary>
    public static void RestrictAccess(string path)
    {
        var target = ResolveTarget(path);
        if (!File.Exists(target))
            return;

        if (OperatingSystem.IsWindows())
            new FileInfo(target).SetAccessControl(CreateOwnerOnlySecurity());
        else
            File.SetUnixFileMode(target, File.GetUnixFileMode(target) & OwnerReadWrite);
    }

    /// <summary>
    /// Delete temporary files that an interrupted write left behind.
    /// </summary>
    public static void DeleteTemporaryFiles(string path) =>
        DeleteTemporaryFiles(ResolveTarget(path), DateTime.MaxValue);

    private static void DeleteTemporaryFiles(string target, DateTime writtenBeforeUtc)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(target)!);
        if (!directory.Exists)
            return;

        foreach (var file in directory.EnumerateFiles($"{Path.GetFileName(target)}.keydral-*.tmp"))
        {
            if (file.LastWriteTimeUtc < writtenBeforeUtc)
                file.Delete();
        }
    }

    /// <summary>
    /// Follow a symbolic link, so that the file it points to is updated and the link is kept.
    /// </summary>
    private static string ResolveTarget(string path)
    {
        var fullPath = Path.GetFullPath(path);
        try
        {
            return File.ResolveLinkTarget(fullPath, returnFinalTarget: true)?.FullName ?? fullPath;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return fullPath;
        }
    }

    private static void CreateDirectory(string directory)
    {
        if (Directory.Exists(directory))
            return;

        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, OwnerReadWrite | UnixFileMode.UserExecute);
    }

    private static FileStream CreateNew(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return new FileInfo(path).Create(
                FileMode.CreateNew,
                FileSystemRights.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.None,
                CreateOwnerOnlySecurity());
        }

        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = OwnerReadWrite
        });
    }

    /// <summary>
    /// The current user plus SYSTEM and Administrators, without entries inherited from the profile.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static FileSecurity CreateOwnerOnlySecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        SecurityIdentifier[] allowed =
        [
            identity.User!,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        ];
        foreach (var sid in allowed)
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        return security;
    }
}
