// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Runtime;

/// <summary>Changes the sources on the machine, all or nothing: a copy of the folder is changed and then takes its place. Only one can exist for a folder at a time.</summary>
internal sealed class SourceTreeTransaction : IDisposable
{
    // Linux exchanges two folders at once. Windows cannot, so the old one needs a name of its own meanwhile.
    private const string NewSuffix = ".new", OldSuffix = ".old";

    private readonly SecureDirectory _parent;
    private readonly string _name;
    private bool _retainsOld;

    /// <summary>Copies the folder. One that does not exist is empty.</summary>
    /// <param name="root">The folder of the sources.</param>
    /// <param name="cancellationToken">Stops copying before the transaction is published.</param>
    /// <exception cref="UnauthorizedAccessException">The folder contains a link.</exception>
    /// <exception cref="IOException">The folder cannot be copied.</exception>
    /// <exception cref="OperationCanceledException">Copying was canceled.</exception>
    internal SourceTreeTransaction(string root, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _parent = new SecureDirectory(Path.GetDirectoryName(root) ?? throw new ArgumentException("The root of a file system cannot be replaced.", nameof(root)));
        _name = Path.GetFileName(root);
        try
        {
            if (!OperatingSystem.IsLinux() && Directory.Exists(root + OldSuffix))
            {
                // Windows may have stopped between the two renames. Never discard the only complete tree.
                _retainsOld = true;
                if (!Directory.Exists(root)) Directory.Move(root + OldSuffix, root);
                else Directory.Delete(root + OldSuffix, recursive: true);
                _retainsOld = false;
            }
            // The power was cut during an earlier one.
            if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
            Directory.CreateDirectory(Folder);
            if (Directory.Exists(root))
            {
                using SecureDirectory source = _parent.OpenDirectory(_name);
                CopyTree(source, Folder, cancellationToken);
            }
            else if (OperatingSystem.IsLinux())
            {
                // The worker that compiles is another user, and has to read it whatever mask this process has.
                File.SetUnixFileMode(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Gets the copy, which has no links. Whoever has created this object changes it.</summary>
    internal string Folder => Path.Combine(_parent.AccessPath, _name + NewSuffix);

    /// <summary>Gives the copy the place of the folder. After a power cut, the machine has the old or the new one.</summary>
    /// <exception cref="UnauthorizedAccessException">The copy contains a link.</exception>
    /// <exception cref="IOException">The folder cannot be replaced, so it is as before.</exception>
    internal void Commit()
    {
        GenerationStore.FlushDirectoryTree(Path.Combine(_parent.PathName, _name + NewSuffix));
        string root = Path.Combine(_parent.AccessPath, _name);
        if (!Directory.Exists(root))
        {
            Directory.Move(Folder, root);
            _parent.Flush();
        }
        else if (OperatingSystem.IsLinux())
        {
            _parent.Exchange(_name + NewSuffix, _name);
        }
        else
        {
            string old = root + OldSuffix;
            Directory.Move(root, old);
            _retainsOld = true;
            try
            {
                Directory.Move(Folder, root);
            }
            catch
            {
                Directory.Move(old, root);
                throw;
            }
            _retainsOld = false;
        }
    }

    /// <summary>Deletes what is left: the changed copy, or the old folder.</summary>
    public void Dispose()
    {
        TryDelete(Folder);
        if (!OperatingSystem.IsLinux() && !_retainsOld) TryDelete(Path.Combine(_parent.AccessPath, _name + OldSuffix));
        _parent.Dispose();
    }

    private static void CopyTree(SecureDirectory source, string destination, CancellationToken cancellationToken)
    {
        foreach (var (name, isDirectory) in source.Entries())
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.Combine(destination, name);
            if (isDirectory)
            {
                using SecureDirectory child = source.OpenDirectory(name);
                Directory.CreateDirectory(path);
                CopyTree(child, path, cancellationToken);
            }
            else
            {
                using FileStream input = source.OpenRead(name);
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
                if (OperatingSystem.IsLinux()) File.SetUnixFileMode(output.SafeFileHandle, File.GetUnixFileMode(input.SafeFileHandle));
            }
        }
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(destination, File.GetUnixFileMode(source.AccessPath));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next one deletes it.
        }
    }
}
