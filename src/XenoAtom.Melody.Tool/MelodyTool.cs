// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Server;
using XenoAtom.CommandLine;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Tool.Mcp;

namespace XenoAtom.Melody.Tool;

/// <summary>The commands. Each one calls <see cref="MelodyDevice"/> and writes its result, as text or with <c>--json</c> as data.</summary>
internal static class MelodyTool
{
    private const int MaxInputLength = 64 * 1024;

    private static readonly TimeSpan s_timeForStatus = TimeSpan.FromSeconds(3);

    /// <summary>Runs a command.</summary>
    /// <param name="arguments">The command with its options.</param>
    /// <param name="output">Gets the result.</param>
    /// <param name="error">Gets what a person has to know besides it, and the errors.</param>
    /// <param name="cancellationToken">Ends the command, as Ctrl+C does.</param>
    /// <param name="input">The standard input, or <see langword="null"/> for the one of the process.</param>
    /// <param name="isTerminal">Whether a person can answer a question there, or <see langword="null"/> to find it out.</param>
    /// <returns>0 when it has worked, otherwise 1.</returns>
    public static async Task<int> RunAsync(string[] arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken, TextReader? input = null, bool? isTerminal = null) =>
        // A question goes to the errors, so a person has to see them too.
        await CreateApp(output, error, input ?? Console.In, isTerminal ?? (input is null && !Console.IsInputRedirected && !Console.IsErrorRedirected), cancellationToken).RunAsync(arguments, new CommandRunConfig { Out = output, Error = error, ShowLicenseOnRun = false });

    private static CommandApp CreateApp(TextWriter output, TextWriter error, TextReader input, bool isTerminal, CancellationToken cancellationToken)
    {
        return new CommandApp("melody", "Work with a machine that runs Melody.")
        {
            new CommandUsage(),
            "",
            "Options:",
            new HelpOption(),
            new VersionOption(),
            "",
            "Commands:",
            Create("devices", "Show the machines that this PC knows, what does not work on them, and others in its network", ListDevicesAsync, Options.Json, static (command, values) => command.Add("msbuild", "Write one line for each machine that answers, for the SDK", value => values["msbuild"] = value)),
            Create("status", "Show whether a machine answers, what does not work on it, and the two copies of its system", ShowStatusAsync, Options.Device | Options.Json),
            Create("hardware", "Show the cards of a machine and its devices at USB, their drivers, and what does not work", ShowHardwareAsync, Options.Device | Options.Json),
            Create("usb", "Build the image of a stick that starts a real machine, and pair this machine with this PC. The current folder has to be in the sources of Melody", static (run, values) =>
                UsbCommand.RunAsync(run, Environment.CurrentDirectory, values["name"], values["replace"] is not null), Options.Json, static (command, values) =>
            {
                command.Add("name=", "Give the machine this {NAME}: letters from a to z, digits and hyphens", value => values["name"] = value);
                command.Add("replace", "Forget another machine with this name, and replace its image", value => values["replace"] = value);
            }),
            CreateGroup("pair", "Let other PCs use a machine too. Each of them then has full control of it",
                Create("show", "Show the key of this PC, for a PC that the machine lets in already", static (run, _) => PairCommand.ShowAsync(run), Options.Json),
                Create("add", "Let another PC in, and show what to type there", static (run, values) => PairCommand.AddAsync(run, values.Get("key"), values["name"]), Options.All, static (command, values) =>
                {
                    command.Add("name=", "Give the PC this {NAME}: letters from a to z, digits and hyphens", value => values["name"] = value);
                    command.Add("<key>", "The key of the other PC. 'melody pair show' shows it there", value => values["key"] = value);
                }),
                Create("join", "Get to know a machine that lets this PC in. 'melody pair add' shows the whole command", static (run, values) =>
                    PairCommand.JoinAsync(run, values.Get("key"), values["name"], values["address"], values["replace"] is not null), Options.Json, static (command, values) =>
                {
                    command.Add("name=", "The {NAME} of the machine on this PC", value => values["name"] = value);
                    command.Add("address=", "The {ADDRESS} of the machine, with or without a port. Without it, this PC asks the network", value => values["address"] = value);
                    command.Add("replace", "Forget another machine with this name", value => values["replace"] = value);
                    command.Add("<key>", "The key of the machine", value => values["key"] = value);
                }),
                Create("list", "Show the PCs that a machine lets in", static (run, _) => PairCommand.ListAsync(run), Options.Device | Options.Json),
                Create("remove", "Let a PC no longer in, and close its connections", static (run, values) => PairCommand.RemoveAsync(run, values.Get("name")), Options.All, static (command, values) =>
                    command.Add("<name>", "The name of the PC, from the list", value => values["name"] = value))),
            CreateGroup("vm", "Start and stop a virtual machine of this PC",
                Create("start", "Start it again, and wait until it answers", StartVmAsync, Options.Device | Options.Json),
                Create("stop", "Stop its services, and switch it off", StopVmAsync, Options.Device | Options.Force),
                Create("reset", "Start it again at once, as its reset button does, and wait until it answers", ResetVmAsync, Options.All),
                Create("console", "Show what it has written to its console", ShowConsoleAsync, Options.Device | Options.Json, AddFollow)),
            CreateServices(),
            CreateSettings(),
            Create("deploy", "Run the version of a service or of System that was just built, in place of the one that runs", DeployAsync, Options.All, static (command, values) =>
            {
                command.Add("system", "Build System with the services of the image, and deploy it. The current folder has to be in the sources of Melody", value => values["system"] = value);
                command.Add("<folder>?", "The output of the build of a service, such as bin/Debug/net11.0, or of the builder command 'generation'", value => values["folder"] = value);
            }),
            Create("undeploy", "Bring the installed version of a service back", UndeployAsync, Options.All, AddService),
            Create("run", "Deploy a service or an app and show its messages. Ctrl+C, or the end of the app, brings the installed version back", static (run, values) => ServiceRun.RunAsync(run, values.Get("assembly")), Options.All, static (command, values) =>
                command.Add("<assembly>", "The assembly of the service, such as bin/Debug/net11.0/Clock.Service.dll", value => values["assembly"] = value)),
            Create("packages", "Show the installed packages", ListPackagesAsync, Options.Device | Options.Json),
            Create("install", "Install a service for good, or another version of it", InstallAsync, Options.All, static (command, values) =>
            {
                command.Add("accept=", "Accept a {RIGHT} that the package asks for. It can be given several times. Without it, the command shows the rights and asks", value => values.Accepted.Add(value!));
                command.Add("<package>", "A .nupkg file, the folder of a project, or the id of a package with or without a version, such as Sample.Clock@1.2.0", value => values["package"] = value);
            }),
            Create("remove", "Remove an installed package. Its data stays", RemoveAsync, Options.All, static (command, values) =>
            {
                command.Add("delete-state", "Delete the data of the package too. Nothing brings it back", value => values["delete-state"] = value);
                command.Add("<package>", "The id of the package, such as sample.clock", value => values["package"] = value);
            }),
            Create("undo", "Take the last installation or removal back, and the next time the one before", UndoAsync, Options.All),
            Create("update", "Replace the whole system with another image, and restart the machine with it. When the new one does not work, the old one comes back", UpdateAsync, Options.All, static (command, values) =>
                command.Add("<folder>?", "The output folder of the builder, with image.json. Without it, the image is built, and the current folder has to be in the sources of Melody", value => values["folder"] = value)),
            Create("rollback", "Restart the machine with the system from before the last update", RollBackAsync, Options.All),
            Create("setup", "Install the system that runs from a stick on a disk of the machine. It asks for the disk, and erases it", static (run, _) => SetupCommand.RunAsync(run, run.ConnectAsync), Options.All),
            Create("diagnostics", "Open the diagnostic port of a service on this PC until Ctrl+C, for dotnet-trace, dotnet-counters and other tools of .NET", static (run, values) =>
                DiagnosticsCommand.RunAsync(run, values.Get("service"), values["restart"] is not null), Options.All, static (command, values) =>
            {
                command.Add("restart", "Start a service of the image again without a question. It has no diagnostics before that", value => values["restart"] = value);
                AddService(command, values);
            }),
            Create("logs", "Show the latest messages of all services, of System and of the kernel", ShowLogAsync, Options.Device | Options.Json, AddLog),
            Create("crashes", "Show the crashes of all services, of System and of the kernel, or the report of one", ShowCrashesAsync, Options.Device | Options.Json, static (command, values) =>
                command.Add("<crash>?", "The crash, from the list", value => values["crash"] = value)),
            Create("boot", "Show how the services have started: when, why, and how long it took", ShowBootAsync, Options.Device | Options.Json),
            Create("contracts", "Show the contracts of the machine, or the methods of one", ShowContractsAsync, Options.Device | Options.Json, static (command, values) =>
                command.Add("<contract>?", "The contract, such as melody.services", value => values["contract"] = value)),
            Create("call", "Call a method of any contract", CallAsync, Options.All, static (command, values) =>
            {
                command.Add("n|count=", "Read at most {COUNT} values of a stream. The default is 10", value => values["count"] = value);
                command.Add("time=", "Read a stream for at most {SECONDS}. The default is 10", value => values["time"] = value);
                command.Add("<method>", "The contract and the method, such as melody.services/explain", value => values["method"] = value);
                command.Add("<parameters>?", "A JSON object with the parameters, or - to read it from the standard input", value => values["parameters"] = value);
            }),
            Create("screenshot", "Take a picture of the screen, as a PNG file", TakeScreenshotAsync, Options.Device | Options.Json, static (command, values) =>
            {
                command.Add("surface=", "Take the one of the surface {NUMBER}, also when it is behind another one. 'melody call melody.display/listSurfaces' lists them", value => values["surface"] = value);
                command.Add("quiet=", "Wait until the screen has not changed for {MILLISECONDS}, for 10 seconds at most", value => values["quiet"] = value);
                command.Add("<file>?", "The file. Without it, its name has the machine and the time", value => values["file"] = value);
            }),
            Create("type", "Type a text, with the keys of a US keyboard. The app in front gets it", TypeAsync, Options.Device | Options.Force, static (command, values) =>
                command.Add("<text>", "The text, or - to read it from the standard input. The end of a line is the key Enter", value => values["text"] = value)),
            Create("press", "Press keys together, and release them", PressKeysAsync, Options.Device | Options.Force, static (command, values) =>
                command.Add("<keys>", "The keys with a plus between them, such as Ctrl+Shift+T, Alt+Tab or Enter", value => values["keys"] = value)),
            Create("click", "Move the pointer, and click", ClickAsync, Options.Device | Options.Force, static (command, values) =>
            {
                command.Add("button=", "Click with this {BUTTON}: left, right, middle, back or forward. The default is left", value => values["button"] = value);
                command.Add("double", "Click twice", value => values["double"] = value);
                command.Add("<x>", "The distance from the left, in pixels of the screen", value => values["x"] = value);
                command.Add("<y>", "The distance from the top", value => values["y"] = value);
            }),
            Create("release", "Let others change something on the machine. A command that changes something keeps it for you for 10 minutes", ReleaseAsync, Options.Device),
            Create("mcp", "Serve all this to an agent, over MCP on the standard input and output", static async (run, _) =>
            {
                await using var transport = new StdioServerTransport("melody");
                await MelodyMcpServer.RunAsync(transport, run.CancellationToken);
                return 0;
            }, default),
            CreateGroup("power", "Switch the machine off, or start it again",
                Create("off", "Stop all services, and switch it off", PowerOffAsync, Options.Device | Options.Force),
                Create("reboot", "Stop all services, start it again, and wait until it answers", RebootAsync, Options.All)),
        };

        Command CreateServices()
        {
            Command command = Create("services", "Show what all services do", ListServicesAsync, Options.Device | Options.Json);
            command.Add("");
            command.Add("Commands:");
            command.Add(Create("why", "Show why a service runs or does not run", ExplainServiceAsync, Options.Device | Options.Json, AddService));
            command.Add(Create("log", "Show the latest messages of a service", ShowLogAsync, Options.Device | Options.Json, static (command, values) =>
            {
                AddLog(command, values);
                AddService(command, values);
            }));
            command.Add(Create("settings", "Show the settings of a service, and where their values come from", ListSettingsAsync, Options.Device | Options.Json, AddGroup));
            command.Add(Create("set", "Change a setting on this machine. A service that runs starts again with it", ChangeSettingAsync, Options.All, static (command, values) =>
            {
                command.Add("reset", "Go back to the value of the image or of the service", value => values["reset"] = value);
                AddGroup(command, values);
                command.Add("<setting>", "The path of the setting, such as servers or cards/52:54:00:12:34:56/address", value => values["setting"] = value);
                command.Add("<value>?", "The value, in quotes when it has spaces. A list has commas", value => values["value"] = value);
            }));
            command.Add(Create("start", "Start a service, also one that has failed too often", (run, values) => ChangeServiceAsync(run, values, static (device, service, token) => device.StartServiceAsync(service, token)), Options.All, AddService));
            command.Add(Create("stop", "Stop a service. It starts again when somebody calls it", (run, values) => ChangeServiceAsync(run, values, static (device, service, token) => device.StopServiceAsync(service, token)), Options.All, AddService));
            command.Add(Create("restart", "Stop a service and start it", (run, values) => ChangeServiceAsync(run, values, static (device, service, token) => device.RestartServiceAsync(service, token)), Options.All, AddService));
            return command;
        }

        Command CreateSettings()
        {
            Command command = Create("settings", "Show the groups of settings of all services", static (run, _) => SettingsCommand.ListAsync(run), Options.Device | Options.Json);
            command.Add("");
            command.Add("Commands:");
            command.Add(Create("get", "Show the settings of a group: each value, where it comes from, and what does not count", static (run, values) => SettingsCommand.GetAsync(run, values.Get("group")), Options.Device | Options.Json, AddSettings));
            command.Add(Create("set", "Change settings on this machine. The service tries the new values first, and the old ones come back when they do not work", static (run, values) =>
                SettingsCommand.SetAsync(run, values.Get("group"), values.Items, values["reason"]), Options.All, static (command, values) =>
            {
                AddReason(command, values);
                AddSettings(command, values);
                command.Add("<change>+", "A setting, an equals sign and its value, such as nameServers=10.0.2.3,10.0.2.4 or cards/52:54:00:12:34:56/address=10.0.2.50/24. All changes count together", value => values.Items.Add(value!));
            }));
            command.Add(Create("remove", "Remove entries on this machine, also those of the image", static (run, values) =>
                SettingsCommand.EditAsync(run, values.Get("group"), SettingEditKind.Remove, values.Items, values["reason"]), Options.All, static (command, values) =>
            {
                AddReason(command, values);
                AddSettings(command, values);
                command.Add("<path>+", "The path of the entry, such as cards/52:54:00:12:34:56", value => values.Items.Add(value!));
            }));
            command.Add(Create("reset", "Go back to the values of the image or of the service", static (run, values) =>
                SettingsCommand.EditAsync(run, values.Get("group"), SettingEditKind.Reset, values.Items, values["reason"]), Options.All, static (command, values) =>
            {
                AddReason(command, values);
                AddSettings(command, values);
                command.Add("<path>+", "The path of a setting or of an entry, such as nameServers", value => values.Items.Add(value!));
            }));
            command.Add(Create("history", "Show the versions of what this machine sets for a group", static (run, values) => SettingsCommand.ShowHistoryAsync(run, values.Get("group")), Options.Device | Options.Json, AddSettings));
            command.Add(Create("undo", "Bring an earlier version back, as a new change", static (run, values) =>
                SettingsCommand.UndoAsync(run, values.Get("group"), values["version"] is null ? null : values.GetInt32("version", 0, 0, int.MaxValue), values["reason"]), Options.All, static (command, values) =>
            {
                AddReason(command, values);
                AddSettings(command, values);
                command.Add("<version>?", "The version, from the history. Without it, the one before the current one", value => values["version"] = value);
            }));
            command.Add(Create("proposals", "Show the changes that wait for the answer of a person", static (run, _) => SettingsCommand.ListProposalsAsync(run), Options.Device | Options.Json));
            command.Add(Create("allow", "Show a change that somebody asks for, and make it when you allow it. Another PC has to ask for it", static (run, values) =>
                SettingsCommand.AllowAsync(run, values.GetInt32("number", 0, 1, int.MaxValue)), Options.Device | Options.Force, AddNumber));
            command.Add(Create("refuse", "Refuse a change that somebody asks for", static (run, values) =>
                SettingsCommand.RefuseAsync(run, values.GetInt32("number", 0, 1, int.MaxValue)), Options.Device, AddNumber));
            return command;

            static void AddSettings(Command command, Values values) => command.Add("<group>", "The group of settings: the id of the service, such as melody.network, or this id and one more word", value => values["group"] = value);

            static void AddReason(Command command, Values values) => command.Add("reason=", "Tell {WHY}, for the history of the machine", value => values["reason"] = value);

            static void AddNumber(Command command, Values values) => command.Add("<number>", "The number of the question, from the list", value => values["number"] = value);
        }

        static Command CreateGroup(string name, string help, params ReadOnlySpan<Command> commands)
        {
            var group = new Command(name, help) { new CommandUsage(), "", "Options:", new HelpOption(), "", "Commands:" };
            foreach (Command command in commands) group.Add(command);
            return group;
        }

        Command Create(string name, string help, Func<ToolRun, Values, Task<int>> run, Options options, Action<Command, Values>? add = null)
        {
            var values = new Values(input);
            var toolOptions = new ToolOptions();
            var command = new Command(name, help) { new CommandUsage(), "", "Options:" };
            if (options.HasFlag(Options.Device)) command.Add("d|device=", "The {NAME} of the machine, when more than one runs", value => toolOptions.Device = value);
            if (options.HasFlag(Options.Json)) command.Add("json", "Write the data instead of a text", value => toolOptions.IsJson = value is not null);
            if (options.HasFlag(Options.Force)) command.Add("force", "Do it although somebody else has claimed the machine", value => toolOptions.IsForced = value is not null);
            add?.Invoke(command, values);
            command.Add(new HelpOption());
            command.Add(async (_, _) =>
            {
                await using var toolRun = new ToolRun(output, error, isTerminal ? input : null, toolOptions, cancellationToken);
                return await RunAsync(toolRun, values, run);
            });
            return command;
        }
    }

    private static async Task<int> RunAsync(ToolRun run, Values values, Func<ToolRun, Values, Task<int>> command)
    {
        try
        {
            return await command(run, values);
        }
        catch (OperationCanceledException) when (run.CancellationToken.IsCancellationRequested)
        {
            return 1;
        }
        catch (Exception exception) when (ToolError.Create(exception, run.Device) is { } failure)
        {
            run.WriteError(failure);
            return 1;
        }
    }

    private static async Task<int> ListDevicesAsync(ToolRun run, Values values)
    {
        var store = new DeviceStore();
        using PcKey key = PcKey.LoadOrCreate();
        // The SDK starts a program on one of them, so it only needs those that let this PC in.
        bool isForSdk = values["msbuild"] is not null;
        DeviceStatus[] devices = await (isForSdk ? MelodyDevice.ListAsync(store, key, s_timeForStatus, run.CancellationToken) : MelodyDevice.ListAllAsync(store, key, s_timeForStatus, run.CancellationToken));
        run.Write(devices, ToolJson.Indented.DeviceStatusArray, isForSdk ? ToolText.FormatForMSBuild : ToolText.Format);
        return 0;
    }

    private static async Task<int> ShowStatusAsync(ToolRun run, Values values)
    {
        DeviceStatus status = await run.Choose().GetFullStatusAsync(run.CancellationToken);
        run.Write(status, ToolJson.Indented.DeviceStatus, ToolText.Format);
        return status.IsOnline ? 0 : 1;
    }

    private static async Task<int> ShowHardwareAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        run.Write(await device.ListHardwareAsync(run.CancellationToken), ToolJson.Indented.HardwareDeviceArray, ToolText.Format);
        return 0;
    }

    private static async Task<int> StartVmAsync(ToolRun run, Values values)
    {
        MelodyDevice device = run.Choose((await MelodyDevice.StartVmAsync(new DeviceStore(), run.Options.Device, run.CancellationToken)).Name);
        return await WaitForStartAsync(run, device, device.WaitForStartAsync(cancellationToken: run.CancellationToken));
    }

    private static async Task<int> StopVmAsync(ToolRun run, Values values)
    {
        MelodyDevice device = run.Choose();
        await device.StopVmAsync(run.CancellationToken);
        run.Tell($"{device.Name} is off.");
        return 0;
    }

    private static async Task<int> ResetVmAsync(ToolRun run, Values values)
    {
        MelodyDevice device = run.Choose();
        return await WaitForStartAsync(run, device, device.ResetVmAsync(run.CancellationToken));
    }

    private static async Task<int> ShowConsoleAsync(ToolRun run, Values values)
    {
        MelodyDevice device = run.Choose();
        ConsoleText part = device.ReadConsole(-16 * 1024);
        while (true)
        {
            if (run.Options.IsJson) run.Write(part, ToolJson.Lines.ConsoleText, static _ => "");
            else run.WriteRaw(ToolText.Clean(part.Text));
            if (values["follow"] is null) return 0;
            do
            {
                if (!device.Device.IsPossible) return 0;
                await Task.Delay(200, run.CancellationToken);
                part = device.ReadConsole(part.Cursor);
            }
            while (part.Text.Length == 0);
        }
    }

    private static async Task<int> ListServicesAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        run.Write(await device.Open<IServices>().ListAsync(run.CancellationToken), ToolJson.Indented.ServiceStatusArray, ToolText.Format);
        return 0;
    }

    private static async Task<int> ExplainServiceAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        run.Write(await device.ExplainServiceAsync(values.Get("service"), run.CancellationToken), ToolJson.Indented.ServiceReport, ToolText.Format);
        return 0;
    }

    private static async Task<int> ChangeServiceAsync(ToolRun run, Values values, Func<MelodyDevice, string, CancellationToken, Task<ServiceChange>> change)
    {
        MelodyDevice device = await run.ConnectAsync();
        ServiceChange result = await change(device, values.Get("service"), run.CancellationToken);
        run.Write(result, ToolJson.Indented.ServiceChange, ToolText.Format);
        return result.Error is null ? 0 : 1;
    }

    private static async Task<int> ListSettingsAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        run.Write(await device.Open<IServices>().ListSettingsAsync(values.Get("service"), run.CancellationToken), ToolJson.Indented.ServiceSettingArray, ToolText.Format);
        return 0;
    }

    private static async Task<int> ChangeSettingAsync(ToolRun run, Values values)
    {
        if (values["value"] is null == values["reset"] is null) throw new MelodyDeviceException("It is not clear what to change.", "Give a value, or '--reset' to go back to the one of the image or of the service.");
        MelodyDevice device = await run.ConnectAsync();
        SettingChange result = await device.ChangeSettingAsync(values.Get("service"), values.Get("setting"), values["value"], run.CancellationToken);
        run.Write(result, ToolJson.Indented.SettingChange, ToolText.Format);
        return result.Service.Error is null ? 0 : 1;
    }

    private static async Task<int> DeployAsync(ToolRun run, Values values)
    {
        if (values["folder"] is null == values["system"] is null) throw new MelodyDeviceException("It is not clear what to deploy.", "Give the folder with the output of a build, or '--system' to build System and deploy it.");
        MelodyDevice device = await run.ConnectAsync(); // Before the build, which takes longer.
        string folder = values["folder"] ?? await SystemBuild.RunAsync(Environment.CurrentDirectory, device, run.Tell, run.CancellationToken);
        return WriteDeployment(run, await device.DeployAsync(folder, TellDeployment(run), run.CancellationToken));
    }

    private static async Task<int> UndeployAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        DeploymentState state = await device.UndeployAsync(values.Get("service"), TellSteps(run), run.CancellationToken);
        run.Write(state, ToolJson.Indented.DeploymentState, static state => state.Result == DeploymentResult.Done ? $"The installed version of {state.Target} is back." : ToolText.Format(state));
        return state.Result == DeploymentResult.Done ? 0 : 1;
    }

    /// <summary>Tells a person the steps of a deployment that begins now, and when the new version is ready.</summary>
    internal static Action<DeploymentState> TellDeployment(ToolRun run)
    {
        long start = Stopwatch.GetTimestamp();
        bool isReady = false;
        Action<DeploymentState> tellStep = TellSteps(run);
        return state =>
        {
            // System then watches it for some seconds, which nobody has to wait for.
            if (!isReady && state.ReadyAfter is not null) run.Tell($"{state.Target} was ready after {Stopwatch.GetElapsedTime(start).TotalSeconds:0.00} s.");
            isReady |= state.ReadyAfter is not null;
            tellStep(state);
        };
    }

    private static Action<DeploymentState> TellSteps(ToolRun run)
    {
        string? last = null;
        return state =>
        {
            if (state.Result == DeploymentResult.Running && state.Step != last) run.Tell($"  {ToolText.Clean(last = state.Step)}");
        };
    }

    /// <summary>Writes the end of a deployment.</summary>
    /// <returns>The exit code of the command.</returns>
    internal static int WriteDeployment(ToolRun run, DeploymentState state)
    {
        run.Write(state, ToolJson.Indented.DeploymentState, ToolText.Format);
        return state.Result == DeploymentResult.Done ? 0 : 1;
    }

    private static async Task<int> ListPackagesAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        run.Write(await device.ListPackagesAsync(run.CancellationToken), ToolJson.Indented.InstalledPackageArray, ToolText.Format);
        return 0;
    }

    private static async Task<int> InstallAsync(ToolRun run, Values values)
    {
        string package = values.Get("package");
        MelodyDevice device = await run.ConnectAsync(); // Before a build or a download, which take longer.
        using PackageFile file = await PackageFile.FindAsync(package, run.Tell, run.CancellationToken);
        PackageCandidate candidate = await device.CheckPackageAsync(file.FilePath, run.CancellationToken);
        run.Tell(ToolText.Format(candidate.Check));
        RequestedRight[] missing = PackageRights.FindMissing(candidate.Check, values.Accepted);
        if (missing.Length > 0)
        {
            if (!run.CanAsk)
            {
                string[] command = ["melody", "install", package, .. values.Accepted.Concat(missing.Select(static right => right.Name)).SelectMany(static right => (string[])["--accept", right]), .. run.Options.Device is { } name ? ["--device", name] : (string[])[]];
                throw new MelodyDeviceException(ToolText.FormatMissing(candidate.Check, missing), $"When you accept them, run: {string.Join(' ', command.Select(static word => word.Contains(' ') ? $"\"{word}\"" : word))}");
            }
            if (!await run.AskAsync($"Do you accept {string.Join(", ", missing.Select(static right => right.Name))}, and install it?"))
            {
                run.Tell("Nothing was installed.");
                return 1;
            }
        }
        return WriteChange(run, await device.InstallPackageAsync(candidate.Sha256, [.. values.Accepted, .. missing.Select(static right => right.Name)], TellProgress(run), run.CancellationToken));
    }

    private static async Task<int> RemoveAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        return WriteChange(run, await device.RemovePackageAsync(values.Get("package"), values["delete-state"] is not null, TellProgress(run), run.CancellationToken));
    }

    private static async Task<int> UndoAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        return WriteChange(run, await device.UndoPackagesAsync(TellProgress(run), run.CancellationToken));
    }

    private static async Task<int> UpdateAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        string folder = values["folder"] ?? await SystemBuild.BuildImageAsync(Environment.CurrentDirectory, device, run.Tell, run.CancellationToken);
        run.Write(await device.InstallImageAsync(folder, TellProgress(run), run.CancellationToken), ToolJson.Indented.ImageUpdate, ToolText.Format);
        return 0;
    }

    private static async Task<int> RollBackAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        run.Write(await device.RollBackImageAsync(TellProgress(run), run.CancellationToken), ToolJson.Indented.SystemVersions, ToolText.Format);
        return 0;
    }

    private static Action<UpdateProgress> TellProgress(ToolRun run) => ToolText.CreateProgress(text => run.Tell($"  {text}"));

    private static int WriteChange(ToolRun run, UpdateState state)
    {
        run.Write(state, ToolJson.Indented.UpdateState, ToolText.Format);
        return state.Result == DeploymentResult.Done ? 0 : 1;
    }

    private static async Task<int> ShowLogAsync(ToolRun run, Values values)
    {
        var query = new LogQuery(values.GetInt32("boot", 0, -1000, 0), ToolText.ParseLevel(values["level"]), values["service"], values.GetInt32("count", 200, 1, 1000));
        if (values["follow"] is not null && query.Boot != 0) throw new MelodyDeviceException("An earlier boot has no new messages.", "Leave out '--follow' or '--boot'.");
        MelodyDevice device = await run.ConnectAsync();
        if (values["follow"] is null)
        {
            run.Write(await device.ReadLogAsync(query, run.CancellationToken), ToolJson.Indented.LogEntryArray, static entries => entries.Length == 0 ? "There is no such message." : ToolText.Format(entries));
            return 0;
        }
        await foreach (LogEntry entry in device.FollowLogAsync(query, run.CancellationToken)) run.Write(entry, ToolJson.Lines.LogEntry, ToolText.Format);
        return 0;
    }

    private static async Task<int> ShowCrashesAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        if (values["crash"] is { } crash) run.Write(await device.ReadCrashReportAsync(crash, run.CancellationToken), ToolJson.Indented.CrashReport, ToolText.Format);
        else run.Write(await device.Open<ICrash>().ListAsync(run.CancellationToken), ToolJson.Indented.CrashInfoArray, ToolText.Format);
        return 0;
    }

    private static async Task<int> ShowBootAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        run.Write(await device.Open<IServices>().GetBootTraceAsync(run.CancellationToken), ToolJson.Indented.BootTrace, ToolText.Format);
        return 0;
    }

    private static async Task<int> ShowContractsAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        if (values["contract"] is not { } contract)
        {
            run.Write(await device.Open<IServices>().ListContractsAsync(run.CancellationToken), ToolJson.Indented.ContractInfoArray, ToolText.Format);
            return 0;
        }
        (string name, int version) = MelodyDevice.ParseContractName(contract);
        run.Write(await device.DescribeAsync(name, version, run.CancellationToken), ToolJson.Indented.ContractDescription, ToolText.Format);
        return 0;
    }

    private static async Task<int> CallAsync(ToolRun run, Values values)
    {
        JsonElement? parameters = ToolJson.ParseParameters(values["parameters"] == "-" ? await values.ReadInputAsync(MaxInputLength, run.CancellationToken) : values["parameters"]);
        TimeSpan time = TimeSpan.FromSeconds(values.GetInt32("time", 10, 1, 3600));
        int count = values.GetInt32("count", 10, 1, 10_000);
        MelodyDevice device = await run.ConnectAsync();
        ContractAnswer answer = await device.CallAsync(values.Get("method"), parameters, count, time, run.CancellationToken);
        run.Write(answer, ToolJson.Indented.ContractAnswer, ToolText.Format);
        if (answer.Messages.Length > 0) run.Tell(ToolText.Format(answer.Messages));
        return 0;
    }

    private static async Task<int> TakeScreenshotAsync(ToolRun run, Values values)
    {
        int? surface = values["surface"] is null ? null : values.GetInt32("surface", 0, 0, int.MaxValue);
        TimeSpan quiet = TimeSpan.FromMilliseconds(values.GetInt32("quiet", 0, 0, 10_000));
        MelodyDevice device = run.Choose();
        ScreenCapture capture = await device.CaptureScreenAsync(surface, quiet, run.CancellationToken);
        string path = Path.GetFullPath(values["file"] ?? string.Create(CultureInfo.InvariantCulture, $"{device.Name}-{DateTime.Now:yyyyMMdd-HHmmss}.png"));
        await File.WriteAllBytesAsync(path, capture.Png, run.CancellationToken);
        TellWhyQemu(run, capture.WhyQemu);
        if (capture.IsQuiet == false) run.Tell("The screen did not come to rest.");
        run.Write(new Screenshot(path, capture.Width, capture.Height, capture.IsQuiet, capture.WhyQemu), ToolJson.Indented.Screenshot, static shot => $"{shot.File} has {shot.Width} x {shot.Height} pixels.");
        return 0;
    }

    private static async Task<int> TypeAsync(ToolRun run, Values values)
    {
        string text = values.Get("text") == "-" ? await values.ReadInputAsync(MaxInputLength, run.CancellationToken) : values.Get("text");
        TellWhyQemu(run, await run.Choose().TypeAsync(text, run.CancellationToken));
        return 0;
    }

    private static async Task<int> PressKeysAsync(ToolRun run, Values values)
    {
        TellWhyQemu(run, await run.Choose().SendKeysAsync([values.Get("keys")], cancellationToken: run.CancellationToken));
        return 0;
    }

    private static async Task<int> ClickAsync(ToolRun run, Values values)
    {
        PointerButton button = default;
        if (values["button"] is { } name && !(Enum.TryParse(name, ignoreCase: true, out button) && Enum.IsDefined(button) && !char.IsAsciiDigit(name[0])))
            throw new MelodyDeviceException($"There is no button '{name}'.", $"Use one of these: {string.Join(", ", Enum.GetNames<PointerButton>()).ToLowerInvariant()}.");
        var input = new PointerInput(values["double"] is null ? PointerAction.Click : PointerAction.DoubleClick, values.GetInt32("x", 0, 0, int.MaxValue), values.GetInt32("y", 0, 0, int.MaxValue)) { Button = button };
        TellWhyQemu(run, await run.Choose().SendPointerAsync(input, run.CancellationToken));
        return 0;
    }

    private static void TellWhyQemu(ToolRun run, string? reason)
    {
        if (reason is not null) run.Tell($"QEMU has done it in place of Melody: {ToolText.Clean(reason)}");
    }

    private static async Task<int> ReleaseAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        await device.ReleaseAsync(run.CancellationToken);
        run.Tell($"You have no claim on {device.Name} anymore, so others can change something on it.");
        return 0;
    }

    private static async Task<int> PowerOffAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        await device.PowerOffAsync(run.CancellationToken);
        run.Tell($"{device.Name} switches itself off.");
        return 0;
    }

    private static async Task<int> RebootAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        return await WaitForStartAsync(run, device, device.RebootAsync(run.CancellationToken));
    }

    internal static async Task<int> WaitForStartAsync(ToolRun run, MelodyDevice device, Task<MachineStart> starting)
    {
        long start = Stopwatch.GetTimestamp();
        run.Tell($"{device.Name} starts.");
        MachineStart result = await starting;
        run.Tell($"It answers after {Stopwatch.GetElapsedTime(start).TotalSeconds:0.0} s.");
        run.Write(result, ToolJson.Indented.MachineStart, ToolText.Format);
        return result.Status.IsOnline ? 0 : 1;
    }

    private static void AddService(Command command, Values values) => command.Add("<service>", "The id of the service, such as melody.log", value => values["service"] = value);

    private static void AddGroup(Command command, Values values) => command.Add("<group>", "The group of settings: the id of the service, such as melody.network, or this id and one more word", value => values["service"] = value);

    private static void AddFollow(Command command, Values values) => command.Add("f|follow", "Go on with what is new, until Ctrl+C", value => values["follow"] = value);

    private static void AddLog(Command command, Values values)
    {
        AddFollow(command, values);
        command.Add("n|count=", "Show {COUNT} messages, 1000 at most. The default is 200", value => values["count"] = value);
        command.Add("level=", "Show only messages with at least this {LEVEL}: trace, debug, info, warning, error or fatal", value => values["level"] = value);
        command.Add("boot=", "Show the messages of an earlier {BOOT}: -1 is the one before this one", value => values["boot"] = value);
    }

    [Flags]
    private enum Options
    {
        Device = 1,
        Json = 2,
        Force = 4,
        All = Device | Json | Force,
    }

    /// <summary>What was written after the name of a command.</summary>
    private sealed class Values(TextReader input)
    {
        private readonly Dictionary<string, string?> _values = [];

        /// <summary>Gets the values of an argument that can come several times.</summary>
        public List<string> Items { get; } = [];

        /// <summary>Gets the rights that a person accepts, one for each option.</summary>
        public List<string> Accepted { get; } = [];

        /// <summary>Gets or sets an option or an argument. It is <see langword="null"/> when it was not given.</summary>
        public string? this[string name]
        {
            get => _values.GetValueOrDefault(name);
            set => _values[name] = value;
        }

        /// <summary>Gets an argument that the command needs.</summary>
        public string Get(string name) => _values[name]!;

        public int GetInt32(string name, int defaultValue, int minimum, int maximum) =>
            this[name] is not { } text ? defaultValue : int.TryParse(text, out int value) && value >= minimum && value <= maximum ? value
                : throw new MelodyDeviceException($"'{text}' is not possible for '{name}'.", $"Give a number from {minimum} to {maximum}.");

        public async Task<string> ReadInputAsync(int maxLength, CancellationToken cancellationToken)
        {
            char[] buffer = new char[maxLength + 1];
            int count = await input.ReadBlockAsync(buffer, cancellationToken);
            return count <= maxLength ? new string(buffer, 0, count) : throw new MelodyDeviceException($"The parameters have more than {maxLength} characters.", "A message has at most 64 KiB. Send large data as a file.");
        }
    }
}
