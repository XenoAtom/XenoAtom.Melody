// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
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

    // Any thread can read it. A change replaces it as a whole.
    private volatile Dictionary<string, string> _settings;

    // System makes one change at a time. But the old values can come back while the service still tries the new ones, because it has needed too long.
    private readonly SemaphoreSlim _use = new(1);

    internal ServiceContext(ServiceHost host, StartInfo info)
    {
        _host = host;
        _info = info;
        _settings = info.Settings;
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

    /// <summary>
    /// Gets a group of settings, as a parameter of the constructor does. The service starts again after a change, so the values stay the same while it runs. Only a change of the service itself with
    /// <see cref="ChangeSettingsAsync"/> and a change of a live group with <see cref="IUseSettings{T}"/> give this process other values.
    /// </summary>
    /// <typeparam name="T">A record with a <see cref="MelodySettingsAttribute"/> that is a parameter of the constructor of the service.</typeparam>
    /// <returns>The record. What nobody has set has its default.</returns>
    /// <exception cref="InvalidOperationException">The constructor has no such parameter.</exception>
    public T GetSettings<T>() where T : class
    {
        MelodySettingsInfo<T> group = FindSettings<T>();
        return group.Read(_settings.GetValueOrDefault(group.Name, "{}"));
    }

    private MelodySettingsInfo<T> FindSettings<T>() where T : class => _host.Service.Settings.OfType<MelodySettingsInfo<T>>().FirstOrDefault()
        ?? throw new InvalidOperationException($"The service '{Id}' does not get the settings {typeof(T).Name}. Add them to the parameters of its constructor.");

    /// <summary>
    /// Changes settings of this service while it runs, for example because an app asks it to. System checks the change as one of a person, also with <see cref="ICheckSettings.Check"/>. Then the service uses the new
    /// values without a new start, and System saves them when the service still works with them after 3 seconds.
    /// </summary>
    /// <remarks>
    /// <para>The service has 10 seconds to use the values. When <paramref name="use"/> fails or needs longer, or when the trial fails before the values are saved, the old ones come back. A live group gets them
    /// with <see cref="IUseSettings{T}"/>, as soon as <paramref name="use"/> has ended. Any other service starts again with them, and so does one that has failed. <see cref="SettingsSaved"/> tells when the
    /// new ones are saved. The task of this method ends before that, as soon as the service uses them.</para>
    /// <para>A change that can cut the connection or the screen also needs a confirmation. The client that asks the service for the change chooses a <see cref="ServiceSettingsChange.Id"/>, follows the change with
    /// <c>melody.settings</c>, and confirms it there. It needs no permission for this. The service itself cannot confirm its change.</para>
    /// <para>A service cannot set a password, cannot change the settings of another service, and cannot make a change that needs a person. A version that was deployed from the PC cannot change its settings, because
    /// nothing of it is saved.</para>
    /// <para>A service can ask for 10 changes, and then for one more every 5 minutes. A change that System refuses counts too, because its check also takes time. So check what a person types before you ask for a change:
    /// typing errors can use up the 10 changes.</para>
    /// </remarks>
    /// <typeparam name="T">A record with a <see cref="MelodySettingsAttribute"/> that is a parameter of the constructor of the service.</typeparam>
    /// <param name="change">The change.</param>
    /// <param name="use">Uses the new values. It runs on the <see cref="Loop"/>, and gets <see cref="Stopping"/>. When it throws an exception, whoever follows the change sees the message, so it must not have a
    /// password. This method throws the same exception again. The log has its message only when your code lets it end a call.</param>
    /// <returns>What is wrong with the change. Then nothing has happened. Without a problem, the service uses the new values now. When they are the same as before, <paramref name="use"/> was not called.</returns>
    /// <exception cref="InvalidOperationException">The constructor has no such parameter.</exception>
    /// <exception cref="JsonRpcException">System cannot make this change now. Its <see cref="JsonRpcException.Code"/> is one of <c>melody.settings</c>, or <see cref="JsonRpcErrorCodes.Exhausted"/> after too many
    /// requests. Or the service has needed too long (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    public async Task<SettingProblem[]> ChangeSettingsAsync<T>(ServiceSettingsChange change, Func<T, CancellationToken, Task> use) where T : class
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(use);
        MelodySettingsInfo<T> group = FindSettings<T>();
        SettingProblem[] problems = [];
        await _host.Loop.InvokeAsync(async () => problems = await ChangeAsync(group, change, use)).ConfigureAwait(false);
        return problems;
    }

    private async Task<SettingProblem[]> ChangeAsync<T>(MelodySettingsInfo<T> group, ServiceSettingsChange change, Func<T, CancellationToken, Task> use) where T : class
    {
        // It cannot be cancelled: after a change that System has accepted, the service has to use the values.
        ServiceSettingsAnswer answer = await _host.System.ChangeSettingsAsync(new ServiceSettingsRequest(group.Name, [.. change.Edits], change.Id, change.Reason), CancellationToken.None);
        if (answer.Values is not { } marked) return answer.Problems;
        try
        {
            await UseSettingsAsync(group, marked, values => use(group.Read(values), Stopping), Stopping);
        }
        catch (Exception exception) when (!Stopping.IsCancellationRequested)
        {
            try
            {
                await _host.System.UseSettingsAsync(exception.Message, CancellationToken.None);
            }
            catch (JsonRpcException)
            {
                // It was too late, or System is gone. The old values come back in each case.
            }
            throw;
        }
        await _host.System.UseSettingsAsync(null, CancellationToken.None);
        return [];
    }

    /// <summary>Lets the service use values that System has sent while it runs. They are not saved yet. On the loop.</summary>
    /// <param name="group">The group.</param>
    /// <param name="marked">The values. For a password, there is only a mark.</param>
    /// <param name="use">Uses them.</param>
    /// <param name="cancellationToken">Stops to wait for the end of an earlier use.</param>
    internal async Task UseSettingsAsync(MelodySettingsInfo group, string marked, Func<string, Task> use, CancellationToken cancellationToken)
    {
        await _use.WaitAsync(cancellationToken);
        try
        {
            _host.TrySettings();

            // System sends no password again. Those that count now are the ones from before, at the same places.
            string values = SecretReference.RestoreTexts(JsonNode.Parse(marked), JsonNode.Parse(_settings.GetValueOrDefault(group.Name, "{}")))!.ToJsonString();
            _settings = new Dictionary<string, string>(_settings) { [group.Name] = values };
            await use(values);
        }
        finally
        {
            _use.Release();
        }
    }

    /// <summary>
    /// Gets a task that ends when the settings of this process are saved. At an ordinary start it has already ended. After a change, the service first tries the new values: until the task ends, they can go back.
    /// Then the process stops and the next one gets the old values, or this one gets them with <see cref="IUseSettings{T}"/>. Each time when the process gets other values, this is another task. The one of values
    /// that have gone back never ends.
    /// </summary>
    /// <remarks>
    /// Most services do not need it. It is for one whose settings leave something behind that outlives the process, such as the address of a network card. Such a service should not be ready before the new values
    /// really work, and should save nothing that comes from them before this task ends.
    /// </remarks>
    public Task SettingsSaved => _host.SettingsSaved;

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
