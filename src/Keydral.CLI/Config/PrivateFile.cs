using System.Runtime.InteropServices;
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
    private const int MaxLinks = 40;
    private static readonly TimeSpan StaleAge = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Replace the file in one step. The content goes to a temporary file in the same directory,
    /// which has restricted access from the moment it is created. When the file can't be replaced,
    /// for example because it is a mount point, the existing file is updated in place. Tokens are only written
    /// in place to a file that the current user owns. Root is the exception: a file of another user stays with
    /// its owner, so the tokens go into that user's file. Without tokens, removing the old content matters most,
    /// so that is done in place after any failure, also when the disk is full.
    /// </summary>
    public static async Task WriteAsync(string path, ReadOnlyMemory<byte> content, bool containsTokens)
    {
        var target = ResolvePath(path);
        CreateDirectory(Path.GetDirectoryName(target)!);

        // Another CLI process may be writing right now, so leave recent files alone.
        DeleteTemporaryFiles(target, DateTime.UtcNow - StaleAge);

        var exists = File.Exists(target);
        if (!exists || !MustKeepOwner(target))
        {
            try
            {
                await ReplaceAsync(target, content);
                return;
            }
            catch (Exception ex) when (exists && ex is (IOException or UnauthorizedAccessException))
            {
                if (containsTokens && (!IsReplacingBlocked(ex) || IsOwnedByAnotherUser(target)))
                    throw;
            }
        }

        await UpdateInPlaceAsync(target, content);
    }

    /// <summary>
    /// Whether the directory or a mount prevents replacing the file, while updating it in place can work.
    /// Unix only. Other problems, such as a full disk, are not included.
    /// </summary>
    internal static bool IsReplacingBlocked(Exception exception)
    {
        const int Busy = 16; // EBUSY, a mount point
        const int CrossDevice = 18; // EXDEV
        const int ReadOnlyFileSystem = 30; // EROFS

        if (OperatingSystem.IsWindows())
            return false;

        return exception is UnauthorizedAccessException
            || exception.HResult is Busy or CrossDevice or ReadOnlyFileSystem;
    }

    /// <summary>
    /// Remove access for other users from an existing file.
    /// </summary>
    public static void RestrictAccess(string path)
    {
        var target = ResolvePath(path);
        if (!File.Exists(target))
            return;

        if (OperatingSystem.IsWindows())
            new FileInfo(target).SetAccessControl(CreateOwnerOnlySecurity());
        else
            File.SetUnixFileMode(target, OwnerReadWrite);
    }

    /// <summary>
    /// Restrict access if the file system supports it and the user may do so.
    /// </summary>
    public static void TryRestrictAccess(string path)
    {
        try
        {
            RestrictAccess(path);
        }
        catch (Exception)
        {
            // The exception type depends on the file system. IsPrivate tells whether it worked.
        }
    }

    /// <summary>
    /// Whether the file system reports that other users have no access.
    /// </summary>
    public static bool IsPrivate(string path)
    {
        try
        {
            var target = ResolvePath(path);
            if (!OperatingSystem.IsWindows())
                return (File.GetUnixFileMode(target) & ~OwnerReadWrite) == 0;

            var allowed = GetAllowedIdentities();
            var rules = new FileInfo(target).GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType == AccessControlType.Allow && !allowed.Contains(rule.IdentityReference))
                    return false;
            }

            // Without any rules there is no access control, or no access at all.
            return rules.Count > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Delete temporary files that an interrupted write left behind.
    /// Tries every file, and returns the first failure.
    /// </summary>
    public static Exception? DeleteTemporaryFiles(string path) =>
        DeleteTemporaryFiles(ResolvePath(path), DateTime.MaxValue);

    /// <summary>
    /// Keep other CLI processes from changing the file until the result is disposed.
    /// The lock file is next to the given path, also when that path is a link to another directory.
    /// The operating system releases the lock when a process ends. Returns null without a lock when
    /// one can't be created, or when another process holds it for too long.
    /// </summary>
    public static async Task<IDisposable?> TryLockAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                var target = ResolvePath(path);

                // Do not leave a lock file that the owner of the configuration can't open.
                var mayCreate = !File.Exists(target) || !MustKeepOwner(target);
                var options = new FileStreamOptions
                {
                    Mode = mayCreate ? FileMode.OpenOrCreate : FileMode.Open,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None
                };
                if (mayCreate && !OperatingSystem.IsWindows())
                    options.UnixCreateMode = OwnerReadWrite;

                return new FileStream($"{path}.lock", options);
            }
            catch (IOException ex) when (IsLockedByOther(ex) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Follow every symbolic link in the path, also in its directories, to the file that opening it reaches.
    /// </summary>
    internal static string ResolvePath(string path)
    {
        var current = SplitRoot(Path.GetFullPath(path), out var remaining);
        var links = 0;

        while (remaining.TryPop(out var name))
        {
            if (name == ".")
                continue;

            if (name == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var next = Path.Combine(current, name);
            var link = GetLinkTarget(next);
            if (link is null)
            {
                current = next;
                continue;
            }

            if (++links > MaxLinks)
                throw new IOException($"Too many symbolic links: {path}");

            if (OperatingSystem.IsWindows())
                link = Path.GetFullPath(link, current);

            if (Path.IsPathRooted(link))
                current = SplitRoot(link, out _, remaining);
            else
                PushParts(remaining, link);
        }

        return current;
    }

    private static string SplitRoot(string path, out Stack<string> parts, Stack<string>? remaining = null)
    {
        var root = Path.GetPathRoot(path)!;
        parts = remaining ?? new Stack<string>();
        PushParts(parts, path[root.Length..]);
        return root;
    }

    private static void PushParts(Stack<string> stack, string path)
    {
        var parts = path.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts.Reverse())
        {
            stack.Push(part);
        }
    }

    private static string? GetLinkTarget(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A parent directory may be closed for reading. Opening the file then shows whether it matters.
            return null;
        }
    }

    /// <summary>
    /// The existing file stays intact when this fails.
    /// </summary>
    private static async Task ReplaceAsync(string target, ReadOnlyMemory<byte> content)
    {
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
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    /// <summary>
    /// The old content is cut off first. An interruption can lose the content,
    /// but it can't leave a part of the old content behind.
    /// </summary>
    private static async Task UpdateInPlaceAsync(string target, ReadOnlyMemory<byte> content)
    {
        TryRestrictAccess(target);

        await using var stream = new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.SetLength(0);
        await stream.WriteAsync(content);
        stream.Flush(flushToDisk: true);
    }

    private static Exception? DeleteTemporaryFiles(string target, DateTime writtenBeforeUtc)
    {
        Exception? firstFailure = null;
        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(target)!);
            if (!directory.Exists)
                return null;

            foreach (var file in directory.GetFiles($"{Path.GetFileName(target)}.keydral-*.tmp"))
            {
                if (file.LastWriteTimeUtc >= writtenBeforeUtc)
                    continue;

                var failure = TryDelete(file.FullName);
                firstFailure ??= failure;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            firstFailure ??= ex;
        }

        return firstFailure;
    }

    private static Exception? TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex;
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
            try
            {
                return new FileInfo(path).Create(
                    FileMode.CreateNew,
                    FileSystemRights.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.None,
                    CreateOwnerOnlySecurity());
            }
            catch (Exception)
            {
                // The file system may not support access control. Any other problem shows up again below.
                return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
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
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in GetAllowedIdentities())
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        return security;
    }

    [SupportedOSPlatform("windows")]
    private static IdentityReference[] GetAllowedIdentities()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return
        [
            identity.User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        ];
    }

    private static bool IsLockedByOther(IOException exception)
    {
        const int SharingViolation = 32; // Windows
        const int WouldBlockLinux = 11;
        const int WouldBlockMacOS = 35;

        var code = exception.HResult & 0xFFFF;
        if (OperatingSystem.IsWindows())
            return code == SharingViolation;

        return code == (OperatingSystem.IsMacOS() ? WouldBlockMacOS : WouldBlockLinux);
    }

    /// <summary>
    /// Replacing a file gives it to the current user. When the CLI runs as root, for example through sudo,
    /// the file has to stay with its owner.
    /// </summary>
    private static bool MustKeepOwner(string path) =>
        Environment.IsPrivilegedProcess && IsOwnedByAnotherUser(path);

    /// <summary>
    /// Always false on Windows. When the owner can't be read, only root assumes that it is another user.
    /// </summary>
    private static bool IsOwnedByAnotherUser(string path)
    {
        if (OperatingSystem.IsWindows())
            return false;

        const int CurrentDirectory = -100; // AT_FDCWD
        const uint OwnerMask = 0x8; // STATX_UID
        const int OwnerOffset = 20; // stx_uid, at the same place on every architecture
        try
        {
            var buffer = new byte[256];
            if (statx(CurrentDirectory, path, 0, OwnerMask, buffer) == 0)
                return BitConverter.ToUInt32(buffer, OwnerOffset) != geteuid();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Only Linux has statx.
        }

        return Environment.IsPrivilegedProcess;
    }

    [DllImport("libc")]
    private static extern int statx(
        int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);

    [DllImport("libc")]
    private static extern uint geteuid();
}
