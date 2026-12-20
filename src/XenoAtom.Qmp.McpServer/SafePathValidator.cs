// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace XenoAtom.Qmp.McpServer;

/// <summary>
/// Validates host filesystem paths for runner-owned directories and dev-channel source sync,
/// rejecting path traversal, rooted paths, and symlink/reparse-point escapes.
/// </summary>
public static partial class SafePathValidator
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    /// <summary>
    /// Validates and resolves a relative source file path strictly inside <paramref name="rootDirectory"/>,
    /// rejecting rooted paths, traversal segments (<c>..</c>), NUL bytes, and any symlink or reparse point
    /// along the path or at the target file.
    /// </summary>
    /// <param name="rootDirectory">The canonical host root directory.</param>
    /// <param name="relativePath">The caller-supplied relative file path.</param>
    /// <param name="normalizedRelativePath">Receives the normalized forward-slash relative path for wire transmission.</param>
    /// <returns>The validated canonical absolute host file path.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="rootDirectory"/> or <paramref name="relativePath"/> is empty or syntactically invalid.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when <paramref name="relativePath"/> escapes <paramref name="rootDirectory"/> or traverses a symlink/reparse point.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the target file does not exist.</exception>
    public static string ResolveAndValidateRelativeFile(
        string rootDirectory,
        string relativePath,
        out string normalizedRelativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (relativePath.Contains('\0'))
        {
            throw new UnauthorizedAccessException("Relative path must not contain NUL characters.");
        }

        if (Path.IsPathRooted(relativePath) ||
            relativePath.StartsWith('/') ||
            relativePath.StartsWith('\\') ||
            (relativePath.Length >= 2 && relativePath[1] == ':'))
        {
            throw new UnauthorizedAccessException($"Path '{relativePath}' must be relative to the workspace root.");
        }

        string[] segments = relativePath.Split(['/', '\\'], StringSplitOptions.None);
        var cleanSegments = new List<string>(segments.Length);
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment == ".")
            {
                throw new UnauthorizedAccessException($"Path '{relativePath}' contains empty or current-directory segments.");
            }

            if (segment == "..")
            {
                throw new UnauthorizedAccessException($"Path traversal segment '..' is not allowed in '{relativePath}'.");
            }

            ValidateFileName(segment);
            cleanSegments.Add(segment);
        }

        string canonicalRoot = EnsureTrailingSeparator(Path.GetFullPath(rootDirectory));
        ValidateDirectoryPath(canonicalRoot);
        string candidateFullPath = Path.GetFullPath(Path.Combine([canonicalRoot, .. cleanSegments]));

        if (!candidateFullPath.StartsWith(canonicalRoot, PathComparison))
        {
            throw new UnauthorizedAccessException($"Resolved path for '{relativePath}' escapes workspace root.");
        }

        // Verify no directory component or the target file itself is a symlink or reparse point.
        string current = Path.TrimEndingDirectorySeparator(canonicalRoot);
        for (int i = 0; i < cleanSegments.Count; i++)
        {
            current = Path.Combine(current, cleanSegments[i]);
            FileSystemInfo entry = i == cleanSegments.Count - 1
                ? new FileInfo(current)
                : new DirectoryInfo(current);
            // Check links before Exists so dangling links are rejected as well.
            if (IsSymlinkOrReparsePoint(entry))
            {
                throw new UnauthorizedAccessException($"Symlink or reparse point detected in path '{relativePath}' at '{cleanSegments[i]}'.");
            }
            if (!entry.Exists)
            {
                throw new FileNotFoundException($"Path component for '{relativePath}' does not exist.", current);
            }
        }

        normalizedRelativePath = string.Join('/', cleanSegments);
        return candidateFullPath;
    }

    /// <summary>
    /// Ensures a generated file path remains strictly inside a runner-owned directory.
    /// </summary>
    /// <param name="ownedDirectory">The runner-owned base directory.</param>
    /// <param name="fileName">The leaf filename (must not contain directory separators).</param>
    /// <returns>The validated canonical file path inside <paramref name="ownedDirectory"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when an argument is empty.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown for invalid filenames or linked directories/files.</exception>
    public static string CombineOwnedFilePath(string ownedDirectory, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownedDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..") || fileName.Contains('\0'))
        {
            throw new UnauthorizedAccessException($"Invalid owned filename '{fileName}'.");
        }
        ValidateFileName(fileName);

        string canonicalDir = EnsureTrailingSeparator(Path.GetFullPath(ownedDirectory));
        ValidateDirectoryPath(canonicalDir);
        string combined = Path.GetFullPath(Path.Combine(canonicalDir, fileName));
        if (!combined.StartsWith(canonicalDir, PathComparison))
        {
            throw new UnauthorizedAccessException($"Target file '{fileName}' escapes runner-owned directory.");
        }

        if (IsSymlinkOrReparsePoint(new FileInfo(combined)))
        {
            throw new UnauthorizedAccessException("Owned file path must not be a symlink or reparse point.");
        }
        return combined;
    }

    private static bool IsSymlinkOrReparsePoint(FileSystemInfo info)
    {
        return info.LinkTarget is not null ||
            (info.Attributes != (FileAttributes)(-1) && info.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    internal static void ValidateDirectoryPath(string path)
    {
        for (DirectoryInfo? directory = new(Path.GetFullPath(path)); directory is not null; directory = directory.Parent)
        {
            if (IsSymlinkOrReparsePoint(directory))
                throw new UnauthorizedAccessException("Workspace and screenshot directory ancestors must not be symlinks or reparse points.");
            if (!directory.Exists)
                throw new DirectoryNotFoundException($"Directory '{directory.FullName}' does not exist.");
        }
    }

    internal static FileStream OpenValidatedRead(string rootDirectory, string relativePath)
    {
        string path = ResolveAndValidateRelativeFile(rootDirectory, relativePath, out _);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        try
        {
            // Validate the opened handle, not just a pathname checked before opening.
            // This closes the validation/open race if an ancestor is replaced by a link.
            string openedPath = GetOpenedPath(stream.SafeFileHandle);
            if (!string.Equals(Path.GetFullPath(openedPath), path, PathComparison))
                throw new UnauthorizedAccessException("The opened file does not match the validated workspace path.");
            _ = ResolveAndValidateRelativeFile(rootDirectory, relativePath, out _);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static unsafe string GetOpenedPath(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            char[] buffer = new char[512];
            uint length;
            fixed (char* pointer = buffer)
                length = GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, 0);
            if (length >= buffer.Length && length < 32768)
            {
                buffer = new char[length + 1];
                fixed (char* pointer = buffer)
                    length = GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, 0);
            }
            if (length == 0) throw new IOException("Unable to validate the opened file path.", new Win32Exception(Marshal.GetLastPInvokeError()));
            if (length >= buffer.Length) throw new IOException("Opened file path exceeds the supported length.");
            string path = new(buffer, 0, (int)length);
            return path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..]
                : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        }
        if (OperatingSystem.IsLinux())
        {
            return new FileInfo("/proc/self/fd/" + handle.DangerousGetHandle().ToInt64().ToString(CultureInfo.InvariantCulture)).LinkTarget
                ?? throw new IOException("Unable to validate the opened file via /proc/self/fd.");
        }
        throw new PlatformNotSupportedException("Secure guest_sync file reads currently require Windows or Linux.");
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle handle, char* path, uint length, uint flags);

    private static void ValidateFileName(string name)
    {
        if (name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(c => c < ' ' || c is ':' or '<' or '>' or '"' or '|' or '?' or '*'))
        {
            throw new UnauthorizedAccessException("File paths must use portable filenames without control characters or alternate data streams.");
        }
        string stem = name.Split('.')[0];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && stem[3] is >= '1' and <= '9' &&
             (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))))
        {
            throw new UnauthorizedAccessException("Reserved device filenames are not allowed.");
        }
    }

    private static string EnsureTrailingSeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }
}
