// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// The shared frameworks of generations that were added to this image. The folder of the runtime is read-only, so a small file system over it shows them beside those of the image.
/// </summary>
/// <param name="runtime">The folder in which the runtime looks for the versions of the framework.</param>
/// <param name="image">The same folder in the view of the image, which nothing covers.</param>
/// <param name="added">The folder with the versions that were added.</param>
internal sealed class AddedFrameworks(string runtime, string image, string added)
{
    private bool _isMounted;

    /// <summary>Shows exactly the versions that are there now.</summary>
    /// <exception cref="LinuxException">The kernel has refused it.</exception>
    /// <exception cref="IOException">The folders cannot be read or written.</exception>
    internal void Show()
    {
        string[] versions = Find(added, image);
        if (!_isMounted)
        {
            if (versions.Length == 0) return;
            Mount();
        }
        else
        {
            SetReadOnly(false);
        }

        try
        {
            // Without the version behind it, a link would still be the newest version for the runtime.
            foreach (string link in Directory.GetDirectories(runtime).Concat(Directory.GetFiles(runtime)).Where(static path => new FileInfo(path).LinkTarget is not null)) File.Delete(link);
            foreach (string version in versions) Directory.CreateSymbolicLink(Path.Combine(runtime, Path.GetFileName(version)), version);
        }
        finally
        {
            SetReadOnly(true);
        }
    }

    // A version of the image always wins over the same one that was added.
    internal static string[] Find(string added, string image) =>
        !Directory.Exists(added) ? [] : [.. Directory.EnumerateDirectories(added).Where(version =>
            !Path.GetFileName(version).Contains(".tmp.", StringComparison.Ordinal) &&
            !Directory.Exists(Path.Combine(image, Path.GetFileName(version))))];

    private void Mount()
    {
        MountStepResult mount = EarlySystemInit.MountVirtualFs(runtime, "tmpfs", MountAttrFlags.NoDev | MountAttrFlags.NoSuid | MountAttrFlags.NoExec, sizeOption: "size=1m");
        if (!mount.Succeeded) throw new LinuxException(mount.Error, $"mount the added frameworks on {runtime}");
        try
        {
            foreach (string version in Directory.GetDirectories(image)) LinuxBootstrapPlatform.BindImageDirectory(version, Path.Combine(runtime, Path.GetFileName(version)));
            _isMounted = true;
        }
        catch
        {
            LinuxFs.Umount2(Encoding.UTF8.GetBytes(runtime), UmountFlags.Detach).ThrowIfError("detach the added frameworks");
            throw;
        }
    }

    // Only this file system, and not the versions of the image in it, which are always read-only.
    private void SetReadOnly(bool isReadOnly)
    {
        var attributes = isReadOnly ? new MountAttr { AttrSet = MountAttrFlags.ReadOnly } : new MountAttr { AttrClr = MountAttrFlags.ReadOnly };
        LinuxFs.MountSetAttr(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(runtime), 0, in attributes).ThrowIfError(isReadOnly ? "seal the added frameworks" : "open the added frameworks");
    }
}
