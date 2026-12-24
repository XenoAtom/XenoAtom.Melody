// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The settings of the services. The last one of these wins: the default of the service, the value of the image, the value of this machine, and the one of the kernel command line.
/// </summary>
/// <remarks>Everything runs on the loop of the manager, after <see cref="Load"/>.</remarks>
internal sealed class ServiceSettings
{
    /// <summary>The file with the values of this machine. Only System writes it, and no service sees it.</summary>
    internal const string FilePath = "/melody/state/settings.json";

    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly Func<BootPlan> _getPlan;
    private readonly string _path;
    private readonly Dictionary<(string Service, string Name), string> _commandLine = [];
    private readonly SemaphoreSlim _writing = new(1);
    private SettingsFile _machine = new();
    private bool _isFileBad;

    private ServiceSettings(Func<BootPlan> getPlan, string path)
    {
        _getPlan = getPlan;
        _path = path;
    }

    /// <summary>Reads the values. What cannot be used is only a message in the log, because the machine has to start.</summary>
    /// <param name="getPlan">Gets the services of the machine at this moment, with the values of the image. See <see cref="ServiceManager.Plan"/>.</param>
    /// <param name="commandLine">The values of the kernel command line.</param>
    /// <param name="path">The file with the values of this machine. It does not have to exist.</param>
    internal static ServiceSettings Load(Func<BootPlan> getPlan, IEnumerable<BootSetting> commandLine, string path)
    {
        var settings = new ServiceSettings(getPlan, path);
        BootPlan plan = getPlan();
        foreach (BootSetting setting in commandLine)
        {
            // The SettingsManager has these.
            if (Array.Exists(plan.Services, service => service.Manifest.Settings.ContainsKey(setting.Group))) continue;
            string? problem = plan.Find(setting.Group) is { } service ? service.FindSettingProblem(setting.Path, setting.Text) : $"The image has no service '{setting.Group}'.";
            if (problem is null) settings._commandLine[(setting.Group, setting.Path)] = setting.Text;
            else Log.Warn($"The kernel parameter melody.set={setting.Group}:{setting.Path} has no effect. {problem}");
        }

        try
        {
            if (File.Exists(path)) settings._machine = SettingsFile.Parse(File.ReadAllBytes(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            settings._isFileBad = true;
            Log.Error(exception, $"The settings of this machine cannot be read from {path}. The services start without them.");
        }
        return settings;
    }

    /// <summary>Gets what a process of a service gets at its start.</summary>
    /// <param name="service">The id of the service.</param>
    /// <returns>The settings that have a value.</returns>
    /// <exception cref="JsonRpcException">The image has no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal Dictionary<string, string> Get(string service)
    {
        ServiceEntry entry = Find(service);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (SettingDefinition setting in entry.Manifest.OldSettings)
        {
            if (Find(entry, setting).Value is { } value) values.Add(setting.Name, value);
        }
        return values;
    }

    /// <summary>Gets all settings of a service, also those without a value.</summary>
    /// <param name="service">The id of the service.</param>
    /// <exception cref="JsonRpcException">The image has no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal ServiceSetting[] List(string service)
    {
        ServiceEntry entry = Find(service);
        return Array.ConvertAll(entry.Manifest.OldSettings, setting =>
        {
            (string? value, string source) = Find(entry, setting);
            return new ServiceSetting(setting.Name, value, source, setting.Description);
        });
    }

    /// <summary>Changes the value of this machine, and saves it before it counts.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="name">The name of the setting.</param>
    /// <param name="value">The value, or <see langword="null"/> to go back to the one of the image or of the service.</param>
    /// <param name="by">Who changes it.</param>
    /// <param name="cancellationToken">Stops to wait for another change. The change itself cannot be cancelled.</param>
    /// <returns><see langword="true"/> if the service has to start again to get another value. It has not when the command line decides.</returns>
    /// <exception cref="JsonRpcException">The service or the setting does not exist (<see cref="JsonRpcErrorCodes.NotFound"/>), no setting can have the value
    /// (<see cref="JsonRpcErrorCodes.InvalidParams"/>), or it cannot be saved (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    internal async Task<bool> ChangeAsync(string service, string name, string? value, string by, CancellationToken cancellationToken)
    {
        ServiceEntry entry = Find(service);
        SettingDefinition setting = Array.Find(entry.Manifest.OldSettings, setting => setting.Name == name) ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, entry.FindSettingProblem(name, value)!);
        if (value is not null && entry.FindSettingProblem(name, value) is { } problem) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, problem);

        await _writing.WaitAsync(cancellationToken);
        try
        {
            if (_machine.Find(service, name) == value) return false;
            SettingsFile changed = _machine.With(service, name, value);
            try
            {
                // A disk can need longer than the loop may stand still.
                await Task.Run(() => Write(changed), CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LinuxException)
            {
                Log.Error(exception, $"The settings of this machine cannot be written to {_path}.");
                throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The setting was not saved: {exception.Message}");
            }

            string? before = Find(entry, setting).Value;
            _machine = changed;

            // Without the value: whoever reads the log may not have the right to read the settings.
            Log.Info(value is null ? $"{by} removes the value of this machine for the setting '{name}' of {service}." : $"{by} sets '{name}' of {service}.");
            return Find(entry, setting).Value != before;
        }
        finally
        {
            _writing.Release();
        }
    }

    private (string? Value, string Source) Find(ServiceEntry service, SettingDefinition setting)
    {
        if (_commandLine.TryGetValue((service.Id, setting.Name), out string? value)) return (value, "command-line");
        if (_machine.Find(service.Id, setting.Name) is { } own) return (own, "machine");
        return service.OldSettings.TryGetValue(setting.Name, out value) ? (value, "image") : (setting.Default, "default");
    }

    private ServiceEntry Find(string service) => _getPlan().Find(service) ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The image has no service '{service}'.");

    private void Write(SettingsFile file)
    {
        string folder = Path.GetDirectoryName(_path)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        // A newer version of the system can have written it, and may come back.
        if (_isFileBad) File.Move(_path, _path + ".bad", overwrite: true);
        _isFileBad = false;
        using var directory = new SecureDirectory(folder);
        directory.WriteAtomically(Path.GetFileName(_path), JsonSerializer.SerializeToUtf8Bytes(file, SettingsJson.Default.SettingsFile));
    }
}

/// <summary>The content of <c>settings.json</c>. A value stays in it when the image does not have the service or the setting: the other copy of the system can have them.</summary>
internal sealed record SettingsFile
{
    private const int KnownFormat = 1;

    public int Format { get; init; } = KnownFormat;

    /// <summary>Gets the values by the id of the service and the name of the setting.</summary>
    public Dictionary<string, Dictionary<string, string>> Services { get; init; } = [];

    /// <exception cref="InvalidDataException">The content cannot be used.</exception>
    internal static SettingsFile Parse(ReadOnlySpan<byte> json)
    {
        SettingsFile? file;
        try
        {
            file = JsonSerializer.Deserialize(json, SettingsJson.Default.SettingsFile);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(exception.Message, exception);
        }
        if (file?.Format != KnownFormat) throw new InvalidDataException($"It has the format {file?.Format}. This version of Melody reads the format {KnownFormat}.");
        if (file.Services is null || file.Services.Values.Any(static values => values is null || values.Values.Any(static value => value is null || SettingDefinition.FindValueProblem(value) is not null)))
            throw new InvalidDataException("It has a value that no setting can have.");
        return file;
    }

    internal string? Find(string service, string name) => Services.GetValueOrDefault(service)?.GetValueOrDefault(name);

    /// <summary>Creates a copy with another value, or without one.</summary>
    internal SettingsFile With(string service, string name, string? value)
    {
        var values = new Dictionary<string, string>(Services.GetValueOrDefault(service) ?? []);
        if (value is null) values.Remove(name);
        else values[name] = value;

        var services = new Dictionary<string, Dictionary<string, string>>(Services);
        if (values.Count == 0) services.Remove(service);
        else services[service] = values;
        return this with { Services = services };
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(SettingsFile))]
internal sealed partial class SettingsJson : JsonSerializerContext;
