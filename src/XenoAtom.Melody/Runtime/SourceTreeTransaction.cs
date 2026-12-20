// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Runtime;

internal static class SourceTreeTransaction
{
    // A whole-tree replacement avoids publishing only the first files of a batch.
    // Linux exchanges directory entries atomically. Windows has no equivalent:
    // retain the old tree and roll it back if publishing the new tree fails.
    internal static void Commit(string root, IReadOnlyList<(string NormalizedRelPath, string Sha256, byte[] Content)> entries,
        CancellationToken cancellationToken)
    {
        string parentPath = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root))
            ?? throw new UnauthorizedAccessException("Cannot replace a filesystem root.");
        using var parent = new SecureDirectory(parentPath);
        string stageName = ".melody-sync-stage-" + Guid.NewGuid().ToString("N");
        string stagePath = Path.Combine(parent.AccessPath, stageName);
        string rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        string oldPath = Path.Combine(parent.AccessPath, stageName + ".old");
        bool retainBackup = false;
        try
        {
            if (OperatingSystem.IsLinux())
                Directory.CreateDirectory(stagePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else Directory.CreateDirectory(stagePath);

            using (var source = parent.OpenDirectory(rootName))
            {
                CopyTree(source, stagePath, cancellationToken);
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string destination = Path.Combine(stagePath, entry.NormalizedRelPath.Replace('/', Path.DirectorySeparatorChar));
                    if (Directory.Exists(destination)) throw new InvalidDataException("A sync file conflicts with an existing directory.");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    using var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
                    file.Write(entry.Content);
                    file.Flush(flushToDisk: true);
                }
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(stagePath, File.GetUnixFileMode(source.AccessPath));
            }
            cancellationToken.ThrowIfCancellationRequested();
            using (var staged = parent.OpenDirectory(stageName)) staged.FlushTree();

            if (OperatingSystem.IsLinux())
            {
                parent.Exchange(stageName, rootName);
            }
            else
            {
                string destination = Path.Combine(parent.AccessPath, rootName);
                Directory.Move(destination, oldPath);
                try { Directory.Move(stagePath, destination); }
                catch
                {
                    // Never remove the only copy of the old source on failed rollback.
                    retainBackup = true;
                    Directory.Move(oldPath, destination);
                    retainBackup = false;
                    throw;
                }
            }
        }
        finally
        {
            TryDelete(stagePath);
            if (!retainBackup) TryDelete(oldPath);
        }
    }

    private static void CopyTree(SecureDirectory source, string destination, CancellationToken token)
    {
        foreach (var (name, isDirectory) in source.Entries())
        {
            token.ThrowIfCancellationRequested();
            string path = Path.Combine(destination, name);
            if (isDirectory)
            {
                using var child = source.OpenDirectory(name);
                Directory.CreateDirectory(path);
                CopyTree(child, path, token);
            }
            else
            {
                using var input = source.OpenRead(name);
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
                if (OperatingSystem.IsLinux()) File.SetUnixFileMode(path, File.GetUnixFileMode(input.SafeFileHandle));
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
