// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>A contract with descriptors.</summary>
[MelodyContract("test.files", 1, Json = typeof(FilesJson), MaxAttachments = 16)]
public interface IFiles
{
    Task<string> EchoAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Tells what the descriptor points to.</summary>
    Task<string> GetNameAsync(string text, OwnedFd file, CancellationToken cancellationToken = default);

    Task<OwnedFd> OpenAsync(string name, bool isClosed, CancellationToken cancellationToken = default);
}

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
public sealed partial class FilesJson : JsonSerializerContext;

internal sealed class Files : IFiles
{
    internal List<string> Names { get; } = [];

    public Task<string> EchoAsync(string text, CancellationToken cancellationToken) => Task.FromResult(text);

    public Task<string> GetNameAsync(string text, OwnedFd file, CancellationToken cancellationToken)
    {
        using (file) Names.Add(GetName(file));
        return Task.FromResult(Names[^1]);
    }

    public Task<OwnedFd> OpenAsync(string name, bool isClosed, CancellationToken cancellationToken)
    {
        OwnedFd file = Create(name);
        if (isClosed) file.Dispose();
        return Task.FromResult(file);
    }

    internal static OwnedFd Create(string name) => Linux.IO.MemFd.Create(System.Text.Encoding.UTF8.GetBytes(name)).ThrowIfError("memfd_create");

    internal static string GetName(OwnedFd file) => File.ResolveLinkTarget($"/proc/self/fd/{file.DangerousGetRawFd()}", returnFinalTarget: false)!.Name;
}
