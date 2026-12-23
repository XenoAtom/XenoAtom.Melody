// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace XenoAtom.Melody.Remote;

/// <summary>The folder of the user with the key of this PC and the machines that it knows.</summary>
/// <remarks>
/// Several programs use its files at the same time: a command, an MCP server, a build. A file is always replaced as a whole, so everybody can read it at any time. Whoever creates a file only once, or
/// decides about a change by what is there, does it with <see cref="Lock"/>.
/// </remarks>
public static class MelodyHome
{
    /// <summary>The environment variable that names another folder. Tests use it.</summary>
    public const string Variable = "MELODY_HOME";

    private const string LockFileName = ".lock";

    private static readonly TimeSpan s_lockTimeout = TimeSpan.FromSeconds(10), s_replaceTimeout = TimeSpan.FromSeconds(2);

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite, PrivateFolder = PrivateFile | UnixFileMode.UserExecute;

    /// <summary>Gets the folder: <see cref="Variable"/>, or <c>XenoAtom.Melody</c> in the local data of the user. It may not exist yet.</summary>
    public static string Folder => Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } folder
        ? Path.GetFullPath(folder)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "XenoAtom.Melody");

    /// <summary>Writes a file that only the user can read, such as a key, or replaces it. It is there completely or not at all. A folder that is missing is one of the user only too.</summary>
    /// <param name="path">The file.</param>
    /// <param name="content">Its content.</param>
    /// <exception cref="IOException">The file cannot be written.</exception>
    public static void WritePrivateFile(string path, ReadOnlySpan<byte> content)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        CreateFolder(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (FileStream file = CreatePrivateFile(temporary))
            {
                file.Write(content);
            }
            Replace(path, temporary);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>Creates a new read-write file that only the user can read, from its first moment on. The parent folder must exist.</summary>
    /// <param name="path">The new file.</param>
    internal static FileStream CreatePrivateFile(string path) => OperatingSystem.IsWindows()
        ? CreateOnWindows(path)
        : new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, UnixCreateMode = PrivateFile });

    /// <summary>
    /// Keeps the other programs from changing the files of a folder until the result is disposed. What was read before can be different now. It does not work twice in one program either.
    /// </summary>
    /// <param name="folder">The folder. It is created when it is missing.</param>
    /// <exception cref="MelodyDeviceException">Another program does not finish.</exception>
    internal static IDisposable Lock(string folder)
    {
        CreateFolder(folder);
        string path = Path.Combine(folder, LockFileName);
        for (long start = TimeProvider.System.GetTimestamp(); ; Thread.Sleep(5))
        {
            try
            {
                // The system closes it at the end of a program in any case. The file stays: without it, two programs could each lock another one.
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception)
            {
                if (TimeProvider.System.GetElapsedTime(start) < s_lockTimeout) continue;
                throw new MelodyDeviceException($"Another program has been changing the files in {folder} for more than {s_lockTimeout.TotalSeconds:0} seconds: {exception.Message}",
                    "Try it again. If that does not help, end the other programs that use Melody.", exception);
            }
        }
    }

    /// <summary>Reads a file that another program can replace or delete at this moment.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    internal static byte[] ReadFile(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] content = new byte[file.Length];
        file.ReadExactly(content);
        return content;
    }

    /// <summary>Reads a file of <see cref="WritePrivateFile"/>. When others can read it, for example because it was copied, they lose the right to do so.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file is not one of the user.</exception>
    internal static byte[] ReadPrivateFile(string path)
    {
        if (OperatingSystem.IsWindows()) ProtectOnWindows(path);
        else if ((File.GetUnixFileMode(path) & ~PrivateFile) != 0) File.SetUnixFileMode(path, PrivateFile);
        return ReadFile(path);
    }

    private static void Replace(string path, string temporary)
    {
        for (long start = TimeProvider.System.GetTimestamp(); ; Thread.Sleep(1))
        {
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception exception) when (OperatingSystem.IsWindows() && exception is (IOException or UnauthorizedAccessException) && TimeProvider.System.GetElapsedTime(start) < s_replaceTimeout)
            {
                // Windows does not replace a file that somebody reads at this moment.
            }
        }
    }

    private static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, PrivateFolder);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateOnWindows(string path)
    {
        using WindowsIdentity user = WindowsIdentity.GetCurrent();
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, CreateSecurity(user.User!));
    }

    [SupportedOSPlatform("windows")]
    private static void ProtectOnWindows(string path)
    {
        using WindowsIdentity user = WindowsIdentity.GetCurrent();
        var file = new FileInfo(path);
        AuthorizationRuleCollection rules = file.GetAccessControl(AccessControlSections.Access).GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        if (rules.Cast<FileSystemAccessRule>().Any(rule => !rule.IdentityReference.Equals(user.User))) file.SetAccessControl(CreateSecurity(user.User!));
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity CreateSecurity(SecurityIdentifier user)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false); // Nothing from the folder.
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
