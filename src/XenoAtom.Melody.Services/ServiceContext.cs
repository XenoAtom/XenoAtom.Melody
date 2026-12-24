// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services;

/// <summary>What a service gets from its surroundings. It is a parameter of the constructor of the service.</summary>
public sealed class ServiceContext
{
    private readonly ServiceHost _host;
    private readonly StartInfo _info;

    internal ServiceContext(ServiceHost host, StartInfo info)
    {
        _host = host;
        _info = info;
    }

    /// <summary>Gets the id of the service.</summary>
    public string Id => _info.Id;

    /// <summary>Gets the version of the service.</summary>
    public string Version => _info.Version;

    /// <summary>Gets whether the machine runs a development image, or a test runs the service.</summary>
    public bool IsDevelopment => _info.IsDevelopment;

    /// <summary>Gets the time of the source of the image, such as the one of its last commit. A clock that shows an earlier time is wrong. It is 1970 when nobody knows it.</summary>
    public DateTimeOffset ImageTime => _info.ImageTime;

    /// <summary>Gets the path of the private directory of the service. The directory exists, and its files stay over restarts and updates.</summary>
    /// <exception cref="InvalidOperationException">The service has no <see cref="UseStateDirectoryAttribute"/>.</exception>
    public string StateDirectory => _info.StateDirectory
        ?? throw new InvalidOperationException($"The service '{Id}' has no state directory. Add [UseStateDirectory] to its class.");

    /// <summary>Gets the value of a setting. It does not change while the service runs: after a change, the service starts again.</summary>
    /// <param name="name">The name in the <see cref="UseSettingAttribute"/>.</param>
    /// <returns>The value, or <see langword="null"/> when nobody has set one and the attribute has no default.</returns>
    /// <remarks>A person has written it, so it can be wrong. A service should then say so in the log and go on, because it cannot be corrected on a machine that is not reachable.</remarks>
    /// <exception cref="InvalidOperationException">The service has no <see cref="UseSettingAttribute"/> with this name.</exception>
    public string? GetSetting(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!_host.Service.Settings.Any(setting => setting.Name == name)) throw new InvalidOperationException($"The service '{Id}' has no setting '{name}'. Add [UseSetting(\"{name}\", \"…\")] to its class.");
        return _info.Settings.GetValueOrDefault(name);
    }

    /// <summary>Gets a group of settings, as a parameter of the constructor does. It does not change while the service runs: after a change, the service starts again.</summary>
    /// <typeparam name="T">A record with a <see cref="MelodySettingsAttribute"/> that is a parameter of the constructor of the service.</typeparam>
    /// <returns>The record. What nobody has set has its default.</returns>
    /// <exception cref="InvalidOperationException">The constructor has no such parameter.</exception>
    public T GetSettings<T>() where T : class
    {
        MelodySettingsInfo<T> group = _host.Service.SettingsGroups.OfType<MelodySettingsInfo<T>>().FirstOrDefault()
            ?? throw new InvalidOperationException($"The service '{Id}' does not get the settings {typeof(T).Name}. Add them to the parameters of its constructor.");
        return group.Read(_info.Settings.GetValueOrDefault(group.Name, "{}"));
    }

    /// <summary>Gets the clock. Its timers fire on the <see cref="Loop"/>, and a test can replace it.</summary>
    public TimeProvider Time => _host.Time;

    /// <summary>Gets the access to the contracts of other services.</summary>
    public MelodyClient Melody => _host.Client;

    /// <summary>Gets the thread of the service, for example to watch a descriptor.</summary>
    public ServiceLoop Loop => _host.Loop;

    /// <summary>Gets the logger with the id of the service.</summary>
    public Logger Log => field ??= LogManager.GetLogger(Id);

    /// <summary>Gets a token that is cancelled when the service has to stop.</summary>
    public CancellationToken Stopping => _host.Stopping;

    /// <summary>
    /// Runs work beside the calls, for example to watch another service. It starts on the <see cref="Loop"/> after the code that runs now, and goes on there after each <c>await</c>.
    /// </summary>
    /// <param name="work">The work. It gets <see cref="Stopping"/>, and has two seconds to end after it is cancelled.</param>
    /// <remarks>When it throws an exception before the service stops, the service has failed: its process ends, and System starts it again.</remarks>
    public void RunInBackground(Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        _host.RunInBackground(work);
    }

    /// <summary>Sets a condition of the machine, for which other services can wait. When the process ends, all conditions of the service are <see langword="false"/> again.</summary>
    /// <param name="name">The condition, for example <c>clock.synchronized</c>.</param>
    /// <param name="value">The value.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A task that ends when the condition is set.</returns>
    /// <exception cref="InvalidOperationException">The service has no <see cref="SetsConditionAttribute"/> with this name.</exception>
    public Task SetConditionAsync(string name, bool value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!_host.Service.Sets.Contains(name)) throw new InvalidOperationException($"The service '{Id}' may not set the condition '{name}'. Add [SetsCondition(\"{name}\")] to its class.");
        return _host.System.SetConditionAsync(name, value, cancellationToken);
    }

    /// <summary>Gives System a copy of a descriptor. The next process of this service gets it with <see cref="TakeDescriptor"/>, also after a crash, and also when it is another version. When the service is stopped, System closes it.
    /// An installed version gets only devices and files in memory from one that a PC has sent.</summary>
    /// <param name="name">The name. A descriptor that was kept before with this name is replaced.</param>
    /// <param name="descriptor">The descriptor. It still belongs to the caller.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A task that ends when System has the copy.</returns>
    public Task KeepAsync(string name, OwnedFd descriptor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(descriptor);
        return _host.System.KeepAsync(name, descriptor, cancellationToken);
    }

    /// <summary>Takes a descriptor that the service got at its start: one that System opened for it, or one of <see cref="KeepAsync"/>.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The descriptor, which belongs to the caller from now on, or <see langword="null"/> if there is none with this name or it was already taken.</returns>
    public OwnedFd? TakeDescriptor(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _host.TakeDescriptor(name);
    }
}
