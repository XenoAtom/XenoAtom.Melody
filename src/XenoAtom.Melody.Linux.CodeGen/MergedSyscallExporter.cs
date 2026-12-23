using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XenoAtom.Melody.Linux.CodeGen;

/// <summary>
/// Builds and serializes normalized multi-architecture JSON specs and generation summaries.
/// </summary>
public static class MergedSyscallExporter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Builds a normalized multi-architecture <see cref="MergedSyscallSpec"/> covering the union of
    /// filtered <c>x86_64</c> and <c>aarch64</c> Linux syscall tables.
    /// </summary>
    /// <param name="bundle">The loaded and validated UAPI specification and syscall tables.</param>
    /// <returns>The merged multi-architecture syscall specification.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="bundle"/> is <see langword="null"/>.</exception>
    public static MergedSyscallSpec BuildMergedSpec(LoadedUapiBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);

        var managedByName = bundle.Spec.Syscalls.ToDictionary(static s => s.Name, StringComparer.Ordinal);
        var nativeSet = new HashSet<string>(bundle.Spec.NativeShimSyscalls, StringComparer.Ordinal);

        var allNames = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in bundle.X86_64Table.Entries)
        {
            allNames.Add(entry.Name);
        }

        foreach (var entry in bundle.AArch64Table.Entries)
        {
            allNames.Add(entry.Name);
        }

        var mergedEntries = new List<MergedSyscallEntry>(allNames.Count);
        foreach (string name in allNames)
        {
            bundle.X86_64Table.TryGetByName(name, out var x64Entry);
            bundle.AArch64Table.TryGetByName(name, out var arm64Entry);
            managedByName.TryGetValue(name, out var managedSpec);

            mergedEntries.Add(new MergedSyscallEntry
            {
                Name = name,
                CSharpName = managedSpec?.CSharpName,
                Category = managedSpec?.Category,
                NativeShim = nativeSet.Contains(name),
                X86_64 = x64Entry?.Number,
                X86_64Abi = x64Entry?.Abi,
                AArch64 = arm64Entry?.Number,
                AArch64Abi = arm64Entry?.Abi,
            });
        }

        return new MergedSyscallSpec
        {
            SchemaVersion = 1,
            KernelVersion = bundle.Spec.Provenance.KernelVersion,
            KernelTag = bundle.Spec.Provenance.KernelTag,
            ArchitectureAbis = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["x86_64"] = bundle.X86_64Table.IncludedAbis,
                ["aarch64"] = bundle.AArch64Table.IncludedAbis,
            },
            Counts = new MergedSyscallCounts
            {
                TotalUnique = mergedEntries.Count,
                X86_64 = bundle.X86_64Table.Entries.Count,
                AArch64 = bundle.AArch64Table.Entries.Count,
                ManagedSpec = bundle.Spec.Syscalls.Count,
                NativeShimSpec = bundle.Spec.NativeShimSyscalls.Count,
            },
            Syscalls = mergedEntries,
        };
    }

    /// <summary>
    /// Serializes a <see cref="MergedSyscallSpec"/> to deterministic LF-normalized JSON.
    /// </summary>
    /// <param name="spec">The merged syscall spec.</param>
    /// <returns>Deterministic formatted JSON text ending with <c>\n</c>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="spec"/> is <see langword="null"/>.</exception>
    public static string SerializeMergedSpec(MergedSyscallSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        string raw = JsonSerializer.Serialize(spec, UapiJsonContext.Default.MergedSyscallSpec);
        return NormalizeLf(raw);
    }

    /// <summary>
    /// Builds a <see cref="UapiSummary"/> including deterministic SHA-256 digests of generated outputs.
    /// </summary>
    /// <param name="bundle">The loaded UAPI bundle.</param>
    /// <param name="generatedFiles">Map of generated file names to their UTF-8 text content.</param>
    /// <returns>The populated <see cref="UapiSummary"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when any argument is <see langword="null"/>.</exception>
    public static UapiSummary BuildSummary(LoadedUapiBundle bundle, IReadOnlyDictionary<string, string> generatedFiles)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(generatedFiles);

        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fileName in generatedFiles.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            byte[] bytes = Utf8NoBom.GetBytes(NormalizeLf(generatedFiles[fileName]));
            digests[fileName] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        }

        return new UapiSummary
        {
            SchemaVersion = 1,
            KernelVersion = bundle.Spec.Provenance.KernelVersion,
            KernelTag = bundle.Spec.Provenance.KernelTag,
            X86_64SyscallTableCount = bundle.X86_64Table.Entries.Count,
            AArch64SyscallTableCount = bundle.AArch64Table.Entries.Count,
            ManagedSyscallCount = bundle.Spec.Syscalls.Count,
            NativeShimSyscallCount = bundle.Spec.NativeShimSyscalls.Count,
            OpenFlagCount = bundle.Spec.OpenFlags.Count,
            IoctlCount = bundle.Spec.Ioctls.Count,
            StructCount = bundle.Spec.Structs.Count,
            GeneratedFilesSha256 = digests,
        };
    }

    /// <summary>
    /// Serializes a <see cref="UapiSummary"/> to deterministic LF-normalized JSON.
    /// </summary>
    /// <param name="summary">The generation summary.</param>
    /// <returns>Deterministic formatted JSON text ending with <c>\n</c>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="summary"/> is <see langword="null"/>.</exception>
    public static string SerializeSummary(UapiSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        string raw = JsonSerializer.Serialize(summary, UapiJsonContext.Default.UapiSummary);
        return NormalizeLf(raw);
    }

    /// <summary>
    /// Writes LF-normalized UTF-8 (without BOM) text, with a final newline, to <paramref name="path"/>.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    /// <param name="content">Text content to write.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="path"/> is empty.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="content"/> is <see langword="null"/>.</exception>
    public static void WriteDeterministicUtf8(string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        string? parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllText(path, NormalizeLf(content), Utf8NoBom);
    }

    private static string NormalizeLf(string text)
    {
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return normalized.EndsWith('\n') ? normalized : normalized + "\n";
    }
}
