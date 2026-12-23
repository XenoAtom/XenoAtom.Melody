// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.IO;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Builder.Alpine;

// Host staging directories must be private to the builder: these checks cannot
// prevent another process from swapping a directory after validation.
internal static class HostPathSafety
{
    internal static void RejectLinks(string path)
    {
        for (var current = HostPath.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException($"Host path traverses a symbolic link or reparse point: '{current}'.");
            }
        }
    }

    internal static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static void ValidatePortablePath(string relativePath)
    {
        foreach (var part in relativePath.Split('/'))
        {
            if (part.IndexOfAny([':', '\0', '\\', '\r', '\n']) >= 0 ||
                (OperatingSystem.IsWindows() &&
                 (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                  part.EndsWith('.') || part.EndsWith(' ') ||
                  IsWindowsDeviceName(part))))
            {
                throw new InvalidDataException($"Unsupported host archive path: '{relativePath}'.");
            }
        }
    }

    private static bool IsWindowsDeviceName(string name)
    {
        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" ||
               (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                     stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                stem[3] is >= '1' and <= '9');
    }
}
