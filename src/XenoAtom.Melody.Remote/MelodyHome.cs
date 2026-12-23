// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace XenoAtom.Melody.Remote;

/// <summary>The folder of the user with the key of this PC and the machines that it knows.</summary>
public static class MelodyHome
{
    /// <summary>The environment variable that names another folder. Tests use it.</summary>
    public const string Variable = "MELODY_HOME";

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite, PrivateFolder = PrivateFile | UnixFileMode.UserExecute;

    /// <summary>Gets the folder: <see cref="Variable"/>, or <c>XenoAtom.Melody</c> in the local data of the user. It may not exist yet.</summary>
    public static string Folder => Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } folder
        ? Path.GetFullPath(folder)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "XenoAtom.Melody");

    /// <summary>Writes a file that only the user can read, such as a key. It is there completely or not at all. A folder that is missing is one of the user only too.</summary>
    /// <param name="path">The file.</param>
    /// <param name="content">Its content.</param>
    /// <param name="overwrite">Whether it replaces an existing file.</param>
    /// <exception cref="IOException">The file cannot be written, or it exists already.</exception>
    public static void WritePrivateFile(string path, ReadOnlySpan<byte> content, bool overwrite)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, PrivateFolder);
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (FileStream file = OperatingSystem.IsWindows()
                ? CreateOnWindows(temporary)
                : new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = PrivateFile }))
            {
                file.Write(content);
            }
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>Reads such a file. When others can read it, for example because it was copied, they lose the right to do so.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file is not one of the user.</exception>
    internal static byte[] ReadPrivateFile(string path)
    {
        if (OperatingSystem.IsWindows()) ProtectOnWindows(path);
        else if ((File.GetUnixFileMode(path) & ~PrivateFile) != 0) File.SetUnixFileMode(path, PrivateFile);
        return File.ReadAllBytes(path);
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
