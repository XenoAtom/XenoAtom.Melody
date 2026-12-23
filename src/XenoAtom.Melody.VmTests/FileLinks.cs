// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Hard links, so that a test does not copy the hundreds of megabytes of an image.
/// </summary>
internal static partial class FileLinks
{
    /// <summary>
    /// Gives a file a second name, or copies it when the file system cannot.
    /// </summary>
    /// <param name="existing">The file.</param>
    /// <param name="path">The new name. Both names have the same content: replace the file there, never change it.</param>
    public static void LinkOrCopy(string existing, string path)
    {
        bool isLinked = OperatingSystem.IsWindows() ? CreateHardLink(path, existing, 0) : Link(existing, path) == 0;
        if (!isLinked) File.Copy(existing, path);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string path, string existing, nint securityAttributes);

    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Link(string existing, string path);
}
