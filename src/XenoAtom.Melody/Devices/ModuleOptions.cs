// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Frozen;
using System.Text;
using Microsoft.Win32.SafeHandles;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Devices;

/// <summary>
/// The options for kernel modules on the command line of the kernel, such as <c>usbcore.autosuspend=-1</c>. The kernel itself uses only those of the drivers that are built into it, so whoever
/// loads a module has to pass its options on.
/// </summary>
internal sealed class ModuleOptions
{
    /// <summary>The name of the descriptor with the command line, for a service that may load modules. It does not see <see cref="Path"/>.</summary>
    internal const string DescriptorName = "kernel-command-line";

    /// <summary>The file with the command line of the running kernel.</summary>
    internal const string Path = "/proc/cmdline";

    private readonly FrozenDictionary<string, string> _options;

    private ModuleOptions(Dictionary<string, string> options) => _options = options.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Gets the options of no module.</summary>
    internal static ModuleOptions None { get; } = new([]);

    /// <summary>Reads the command line of the running kernel. Without it, no module has options.</summary>
    internal static ModuleOptions Load()
    {
        try
        {
            return File.Exists(Path) ? Parse(File.ReadAllText(Path)) : None;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return None;
        }
    }

    /// <summary>Reads the command line of the running kernel from a descriptor.</summary>
    /// <param name="commandLine">The descriptor. It is closed.</param>
    /// <exception cref="IOException">It cannot be read.</exception>
    internal static ModuleOptions Read(OwnedFd commandLine)
    {
        using var reader = new StreamReader(new FileStream(new SafeFileHandle((nint)commandLine.Detach(), ownsHandle: true), FileAccess.Read), Encoding.UTF8);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>Finds the options in a command line. What follows <c>--</c> is for PID 1.</summary>
    internal static ModuleOptions Parse(string commandLine)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string token in BootConfig.Tokenize(commandLine))
        {
            if (token == "--") break;

            // The kernel also accepts quotes around the whole word: "module.option=two words". It reads what a module gets in the same way, so they stay.
            string quote = token[0] == '"' ? "\"" : "", word = token[quote.Length..];
            int end = word.IndexOf('='), dot = word.IndexOf('.');
            if (dot <= 0 || (end >= 0 && dot > end) || dot + 1 == (end < 0 ? word.Length : end)) continue;
            string module = word[..dot].Replace('-', '_'), option = quote + word[(dot + 1)..];
            options[module] = options.TryGetValue(module, out string? others) ? $"{others} {option}" : option;
        }

        return options.Count == 0 ? None : new ModuleOptions(options);
    }

    /// <summary>Gets the options of a module, as the kernel takes them: separated by spaces, in their order.</summary>
    /// <param name="moduleNameOrPath">The name or the file of the module.</param>
    /// <returns>The options, or an empty text.</returns>
    internal string Get(string moduleNameOrPath) => _options.GetValueOrDefault(ModuleLoader.NormalizeModuleName(moduleNameOrPath), "");
}
