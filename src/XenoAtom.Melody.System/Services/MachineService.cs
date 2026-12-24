// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The name and the time zone of the machine. It uses the values of the settings <c>melody.machine</c>, which <see cref="SettingsManager"/> gives to it, and offers the contract with the same name.
/// </summary>
/// <param name="pairedName">The name from the pairing, or <see langword="null"/>. It counts when no setting has a name, and when it can be the name of a machine.</param>
/// <param name="zonesFolder">The folder with the time zones of the image.</param>
/// <param name="setHostName">Gives the name to the kernel. Each process of a service starts with a copy of it.</param>
internal sealed class MachineService(string? pairedName, string zonesFolder, Action<string> setHostName) : IMachine
{
    /// <summary>The name of the group of settings, which is also the one of the contract.</summary>
    internal const string Group = "melody.machine";

    /// <summary>The setting with the name, which the kernel parameter <c>melody.name</c> sets too.</summary>
    internal const string NameSetting = "name";

    /// <summary>The folder with the time zones on a machine. .NET looks there too.</summary>
    internal const string ZonesFolder = "/usr/share/zoneinfo";

    // The first bytes of each file with a time zone. The folder also has a few others.
    private static readonly byte[] s_zoneStart = "TZif"u8.ToArray();
    private static readonly MelodySettingsInfo<MachineSettings> s_settings = new(Group, MachineSettingsJson.Default);

    private readonly Watched<MachineState> _state = new(new MachineState(GetDefaultName(pairedName), new MachineSettings().TimeZone));

    /// <summary>Gets the schema of the settings, by the name of the group. It is the one that is published, because the build of System sees no other.</summary>
    internal static IReadOnlyDictionary<string, JsonElement> Declared { get; } = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [Group] = ReadSchema() };

    /// <summary>Gets what counts now.</summary>
    internal MachineState State => _state.Value;

    /// <inheritdoc />
    public IAsyncEnumerable<MachineState> WatchStateAsync(CancellationToken cancellationToken = default) => _state.WatchAsync(cancellationToken);

    /// <summary>Checks what the schema cannot say. A service does this in its process.</summary>
    /// <param name="values">The values as a JSON object, which the schema allows.</param>
    /// <returns>What is wrong with them.</returns>
    internal SettingProblem[] Check(string values)
    {
        string zone = s_settings.Read(values).TimeZone;
        return HasZone(zone) ? [] : [new SettingProblem("timeZone", $"The image has no time zone '{zone}'. A name has the same upper and lower case as in the tz database, such as Europe/Paris.")];
    }

    /// <summary>Gives the name to the kernel. Whoever watches the state sees nothing of it before <see cref="Publish"/>.</summary>
    /// <param name="values">The values as a JSON object.</param>
    /// <returns>Why the kernel refuses the name, or <see langword="null"/>.</returns>
    internal string? TryUse(string values)
    {
        string name = CreateState(values).Name;
        try
        {
            setHostName(name);
            return null;
        }
        catch (LinuxException exception)
        {
            return $"The kernel refuses the name '{name}' of the machine: {exception.Message}";
        }
    }

    /// <summary>Tells everybody which values count. The next process of each service starts with them.</summary>
    /// <param name="values">The values as a JSON object.</param>
    internal void Publish(string values) => _state.Value = CreateState(values);

    /// <summary>Gives a name to the kernel of this machine.</summary>
    /// <exception cref="LinuxException">The kernel refuses it.</exception>
    internal static void SetHostName(string name) => LinuxProcess.SetHostName(Encoding.UTF8.GetBytes(name)).ThrowIfError("sethostname");

    private MachineState CreateState(string values)
    {
        MachineSettings settings = s_settings.Read(values);
        return new MachineState(settings.Name ?? GetDefaultName(pairedName), settings.TimeZone);
    }

    private static string GetDefaultName(string? pairedName) => BootConfig.IsMachineName(pairedName) ? pairedName! : BootConfig.DefaultMachineName;

    private bool HasZone(string zone)
    {
        try
        {
            using FileStream file = File.OpenRead(Path.Combine(zonesFolder, zone));
            Span<byte> start = stackalloc byte[s_zoneStart.Length];
            return file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length && start.SequenceEqual(s_zoneStart);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static JsonElement ReadSchema()
    {
        using Stream schema = typeof(MachineService).Assembly.GetManifestResourceStream($"{Group}.schema.json")!;
        using JsonDocument document = JsonDocument.Parse(schema);
        return document.RootElement.Clone();
    }
}
