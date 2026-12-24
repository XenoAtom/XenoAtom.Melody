// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;

namespace XenoAtom.Melody.Remote;

/// <summary>
/// Reads a PKCS #12 file on macOS and keeps its private key in the memory of this process. .NET 11 always puts it into a keychain, where another process signs: this takes 60 ms, one signature after
/// the other, and each connection needs one. Remove this class when .NET has <see cref="X509KeyStorageFlags.EphemeralKeySet"/> on macOS.
/// </summary>
[SupportedOSPlatform("macos15.0")]
internal static unsafe partial class MacOSKeyFile
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;

    /// <summary>Reads a file without a password.</summary>
    /// <param name="file">The content of the file.</param>
    /// <returns>The certificate with its private key, or <see langword="null"/> when macOS cannot read the file.</returns>
    internal static X509Certificate2? TryLoad(ReadOnlySpan<byte> file)
    {
        nint security = NativeLibrary.Load(Security), coreFoundation = NativeLibrary.Load(CoreFoundation);
        nint data = 0, password = 0, options = 0, items = 0;
        try
        {
            fixed (byte* bytes = file) data = CFDataCreate(0, bytes, file.Length);
            password = CFStringCreateWithCString(0, "", Utf8);
            nint* keys = stackalloc nint[] { GetConstant(security, "kSecImportExportPassphrase"), GetConstant(security, "kSecImportToMemoryOnly") };
            nint* values = stackalloc nint[] { password, GetConstant(coreFoundation, "kCFBooleanTrue") };
            options = CFDictionaryCreate(0, keys, values, 2, NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryKeyCallBacks"), NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryValueCallBacks"));
            if (data == 0 || password == 0 || options == 0) throw new OutOfMemoryException();

            if (SecPKCS12Import(data, options, out items) != 0 || CFArrayGetCount(items) == 0) return null;
            nint identity = CFDictionaryGetValue(CFArrayGetValueAtIndex(items, 0), GetConstant(security, "kSecImportItemIdentity"));
            return identity == 0 ? null : new X509Certificate2(identity); // It has a reference of its own.
        }
        finally
        {
            foreach (nint item in (ReadOnlySpan<nint>)[items, options, password, data])
            {
                if (item != 0) CFRelease(item);
            }
        }
    }

    private static nint GetConstant(nint library, string name) => *(nint*)NativeLibrary.GetExport(library, name);

    [LibraryImport(Security)]
    private static partial int SecPKCS12Import(nint data, nint options, out nint items);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDataCreate(nint allocator, byte* bytes, nint length);

    [LibraryImport(CoreFoundation, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint allocator, string text, uint encoding);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDictionaryCreate(nint allocator, nint* keys, nint* values, nint count, nint keyCallBacks, nint valueCallBacks);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDictionaryGetValue(nint dictionary, nint key);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFArrayGetCount(nint array);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFArrayGetValueAtIndex(nint array, nint index);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(nint item);
}
