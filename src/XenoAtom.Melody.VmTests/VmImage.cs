// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Native;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// An image of Melody, built once for all tests of a run.
/// </summary>
public sealed class VmImage
{
    private static readonly SemaphoreSlim BuildLock = new(1);
    private static readonly ConcurrentDictionary<string, Lazy<Task<VmImage>>> Images = new(StringComparer.Ordinal);
    private static readonly Lazy<Task<VmImage>> DefaultImage = new(static () =>
        Environment.GetEnvironmentVariable("MELODY_VM_IMAGE") is { Length: > 0 } folder ? Task.Run(() => Open(folder)) : Task.Run(() => BuildCoreAsync(null)));

    internal VmImage(MelodyDevImage files, string? generationId)
    {
        Files = files;
        GenerationId = generationId;
    }

    /// <summary>
    /// Gets the image of the current sources, or the one in the folder that <c>MELODY_VM_IMAGE</c> names.
    /// </summary>
    public static Task<VmImage> Default => DefaultImage.Value;

    /// <summary>
    /// Gets the id of the generation in the image, or <see langword="null"/> when this run did not build it.
    /// </summary>
    public string? GenerationId { get; }

    internal MelodyDevImage Files { get; }

    /// <summary>
    /// Builds an image of the current sources with another generation, for tests of updates.
    /// </summary>
    /// <param name="label">Letters, digits and dashes. Each label gives another generation.</param>
    /// <returns>The image. A second call with the same label returns the same one.</returns>
    public static Task<VmImage> BuildAsync(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (label.Any(static c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new ArgumentException($"'{label}' is not a label.", nameof(label));
        return Images.GetOrAdd(label, static label => new Lazy<Task<VmImage>>(() => Task.Run(() => BuildCoreAsync(label)))).Value;
    }

    private static VmImage Open(string folder)
        => new(MelodyDevOrchestrator.ResolveImage(VmRun.Current.CreateOptions(Path.GetFullPath(folder))), generationId: null);

    private static async Task<VmImage> BuildCoreAsync(string? label)
    {
        var options = VmRun.Current.CreateOptions(Path.Combine(VmRun.Current.Folder, "images", label is null ? "default" : $"label-{label}"));
        options.GenerationLabel = label;
        await BuildLock.WaitAsync();
        try
        {
            var result = await MelodyDevOrchestrator.BuildDevImageAsync(options, ZigProvisioner.EnsureCachedZigAsync, VmRun.Log);
            return new VmImage(MelodyDevOrchestrator.ResolveImage(options), result.GenerationId);
        }
        finally
        {
            BuildLock.Release();
        }
    }
}
