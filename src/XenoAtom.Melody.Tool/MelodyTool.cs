// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text.Json;
using XenoAtom.CommandLine;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>The commands. Each one calls <see cref="MelodyDevice"/> and writes its result, as text or with <c>--json</c> as data.</summary>
internal static class MelodyTool
{
    private const int MaxInputLength = 64 * 1024;

    private static readonly TimeSpan s_timeForStatus = TimeSpan.FromSeconds(3), s_timeForStart = TimeSpan.FromSeconds(60);

    /// <summary>Runs a command.</summary>
    /// <returns>0 when it has worked, otherwise 1.</returns>
    public static async Task<int> RunAsync(string[] arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken, TextReader? input = null) =>
        await CreateApp(output, error, input ?? Console.In, cancellationToken).RunAsync(arguments, new CommandRunConfig { Out = output, Error = error, ShowLicenseOnRun = false });

    private static CommandApp CreateApp(TextWriter output, TextWriter error, TextReader input, CancellationToken cancellationToken)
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
            Create("devices", "Show the machines that this PC knows, and what does not work on them", ListDevicesAsync, Options.Json, static (command, values) => command.Add("msbuild", "Write one line for each machine, for the SDK", value => values["msbuild"] = value)),
            CreateGroup("vm", "Start and stop a virtual machine of this PC",
                Create("start", "Start it again, and wait until it answers", StartVmAsync, Options.Device),
                Create("stop", "Stop its services, and switch it off", StopVmAsync, Options.Device | Options.Force),
                Create("reset", "Start it again at once, as its reset button does", ResetVmAsync, Options.Device | Options.Force),
                Create("console", "Show what it has written to its console", ShowConsoleAsync, Options.Device | Options.Json, AddFollow)),
            CreateServices(),
            Create("deploy", "Run the version of a service that was just built, in place of the one that runs", DeployAsync, Options.All, static (command, values) =>
                command.Add("<folder>", "The output of its build, such as bin/Debug/net11.0", value => values["folder"] = value)),
            Create("undeploy", "Bring the installed version of a service back", UndeployAsync, Options.All, AddService),
            Create("run", "Deploy a service and show its messages. Ctrl+C brings the installed version back", RunServiceAsync, Options.All, static (command, values) =>
                command.Add("<assembly>", "The assembly of the service, such as bin/Debug/net11.0/Clock.Service.dll", value => values["assembly"] = value)),
            Create("logs", "Show the latest messages of all services, of System and of the kernel", ShowLogAsync, Options.Device | Options.Json, AddLog),
            Create("boot", "Show how the services have started: when, why, and how long it took", ShowBootAsync, Options.Device | Options.Json),
            Create("contracts", "Show the contracts of the machine, or the methods of one", ShowContractsAsync, Options.Device | Options.Json, static (command, values) =>
                command.Add("<contract>?", "The contract, such as melody.services", value => values["contract"] = value)),
            Create("call", "Call a method of any contract", CallAsync, Options.Device | Options.Json, static (command, values) =>
            {
                command.Add("n|count=", "Read at most {COUNT} values of a stream. The default is 10", value => values["count"] = value);
                command.Add("time=", "Read a stream for at most {SECONDS}. The default is 10", value => values["time"] = value);
                command.Add("<method>", "The contract and the method, such as melody.services/explain", value => values["method"] = value);
                command.Add("<parameters>?", "A JSON object with the parameters, or - to read it from the standard input", value => values["parameters"] = value);
            }),
            CreateGroup("power", "Switch the machine off, or start it again",
                Create("off", "Stop all services, and switch it off", static (run, _) => PowerAsync(run, startsAgain: false), Options.Device | Options.Force),
                Create("reboot", "Stop all services, and start it again", static (run, _) => PowerAsync(run, startsAgain: true), Options.Device | Options.Force)),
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
            command.Add(Create("start", "Start a service, also one that has failed too often", (run, values) => ChangeServiceAsync(run, values, static (device, service, token) => device.StartServiceAsync(service, token)), Options.All, AddService));
            command.Add(Create("stop", "Stop a service. It starts again when somebody calls it", (run, values) => ChangeServiceAsync(run, values, static (device, service, token) => device.StopServiceAsync(service, token)), Options.All, AddService));
            command.Add(Create("restart", "Stop a service and start it", (run, values) => ChangeServiceAsync(run, values, static (device, service, token) => device.RestartServiceAsync(service, token)), Options.All, AddService));
            return command;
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
                await using var toolRun = new ToolRun(output, error, toolOptions, cancellationToken);
                return await RunAsync(toolRun, values, run, error);
            });
            return command;
        }
    }

    private static async Task<int> RunAsync(ToolRun run, Values values, Func<ToolRun, Values, Task<int>> command, TextWriter error)
    {
        MelodyDeviceException failure;
        try
        {
            return await command(run, values);
        }
        catch (MelodyDeviceException exception)
        {
            failure = exception;
        }
        catch (JsonRpcException exception) when (run.Device is not null)
        {
            failure = run.Device.Explain(exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failure = new MelodyDeviceException(exception.Message, "Check the file and its access.", exception);
        }
        catch (OperationCanceledException) when (run.CancellationToken.IsCancellationRequested)
        {
            return 1;
        }
        error.WriteLine(run.Options.IsJson ? JsonSerializer.Serialize(new ToolError(failure.Message, failure.NextStep), ToolJson.Lines.ToolError) : ToolText.Clean($"{failure.Message}\n{failure.NextStep}"));
        return 1;
    }

    private static async Task<int> ListDevicesAsync(ToolRun run, Values values)
    {
        var store = new DeviceStore();
        DeviceStatus[] devices = [];
        if (store.List().Count > 0)
        {
            using PcKey key = PcKey.LoadOrCreate();
            devices = await MelodyDevice.ListAsync(store, key, s_timeForStatus, run.CancellationToken);
        }
        run.Write(devices, ToolJson.Indented.DeviceStatusArray, values["msbuild"] is null ? ToolText.Format : ToolText.FormatForMSBuild);
        return 0;
    }

    private static async Task<int> StartVmAsync(ToolRun run, Values values)
    {
        long start = Stopwatch.GetTimestamp();
        KnownDevice device = await MelodyDevice.StartVmAsync(new DeviceStore(), run.Options.Device, run.CancellationToken);
        run.Tell($"{device.Name} starts.");
        await run.ConnectAsync(device.Name, new MelodyDeviceOptions { Deadline = s_timeForStart });
        run.Tell($"{device.Name} answers after {Stopwatch.GetElapsedTime(start).TotalSeconds:0.0} s.");
        return 0;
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
        await device.ResetVmAsync(run.CancellationToken);
        run.Tell($"{device.Name} starts again.");
        return 0;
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

    private static async Task<int> DeployAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        return WriteDeployment(run, await DeployAsync(run, device, values.Get("folder")));
    }

    private static async Task<int> UndeployAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        DeploymentState state = await device.UndeployAsync(values.Get("service"), TellSteps(run), run.CancellationToken);
        run.Write(state, ToolJson.Indented.DeploymentState, static state => state.Result == DeploymentResult.Done ? $"The installed version of {state.Target} is back." : ToolText.Format(state));
        return state.Result == DeploymentResult.Done ? 0 : 1;
    }

    private static async Task<int> RunServiceAsync(ToolRun run, Values values)
    {
        MelodyDevice device = await run.ConnectAsync();
        LogPosition last = await device.GetLogPositionAsync(run.CancellationToken);
        DeploymentState state = await DeployAsync(run, device, Path.GetDirectoryName(Path.GetFullPath(values.Get("assembly")))!);
        if (state.Result != DeploymentResult.Done) return WriteDeployment(run, state);
        try
        {
            await foreach (LogEntry entry in device.FollowServiceAsync(state.Target, last, run.CancellationToken)) run.Write(entry, ToolJson.Lines.LogEntry, ToolText.Format);
        }
        catch (Exception exception) when (run.CancellationToken.IsCancellationRequested && exception is OperationCanceledException or JsonRpcException { Code: JsonRpcErrorCodes.Cancelled })
        {
            // Ctrl+C
        }
        await device.UndeployAsync(state.Target);
        run.Tell($"The installed version of {state.Target} is back.");
        return 0;
    }

    private static async Task<DeploymentState> DeployAsync(ToolRun run, MelodyDevice device, string folder)
    {
        long start = Stopwatch.GetTimestamp();
        DeploymentState state = await device.DeployAsync(folder, TellSteps(run), run.CancellationToken);
        if (state.Result == DeploymentResult.Done) run.Tell($"{state.Target} runs after {Stopwatch.GetElapsedTime(start).TotalSeconds:0.00} s.");
        return state;
    }

    private static Action<DeploymentState> TellSteps(ToolRun run)
    {
        string? last = null;
        return state =>
        {
            if (state.Result == DeploymentResult.Running && state.Step != last) run.Tell($"  {ToolText.Clean(last = state.Step)}");
        };
    }

    private static int WriteDeployment(ToolRun run, DeploymentState state)
    {
        run.Write(state, ToolJson.Indented.DeploymentState, ToolText.Format);
        return state.Result == DeploymentResult.Done ? 0 : 1;
    }

    private static async Task<int> ShowLogAsync(ToolRun run, Values values)
    {
        LogLevel level = values["level"] switch
        {
            null => LogLevel.Trace,
            "warning" => LogLevel.Warn,
            { } name when Enum.TryParse(name, ignoreCase: true, out LogLevel parsed) && Enum.IsDefined(parsed) => parsed,
            { } name => throw new MelodyDeviceException($"'{name}' is not a level.", "Use trace, debug, info, warning, error or fatal."),
        };
        var query = new LogQuery(values.GetInt32("boot", 0, -1000, 0), level, values["service"], values.GetInt32("count", 200, 1, 1000));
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
        string? text = values["parameters"] == "-" ? await values.ReadInputAsync(MaxInputLength, run.CancellationToken) : values["parameters"];
        JsonElement? parameters;
        try
        {
            parameters = string.IsNullOrWhiteSpace(text) ? null : JsonElement.Parse(text);
        }
        catch (JsonException exception)
        {
            throw new MelodyDeviceException($"The parameters are not JSON: {exception.Message}", """Give an object, such as '{ "service": "melody.log" }'. When the shell changes the quotes, give - and write the object to the standard input.""", exception);
        }
        TimeSpan time = TimeSpan.FromSeconds(values.GetInt32("time", 10, 1, 3600));
        int count = values.GetInt32("count", 10, 1, 10_000);
        MelodyDevice device = await run.ConnectAsync();
        run.Write(await device.CallAsync(values.Get("method"), parameters, count, time, run.CancellationToken), ToolJson.Indented.ContractAnswer, ToolText.Format);
        return 0;
    }

    private static async Task<int> PowerAsync(ToolRun run, bool startsAgain)
    {
        MelodyDevice device = await run.ConnectAsync();
        await device.StopMachineAsync(startsAgain, run.CancellationToken);
        run.Tell($"{device.Name} {(startsAgain ? "starts again" : "switches itself off")}.");
        return 0;
    }

    private static void AddService(Command command, Values values) => command.Add("<service>", "The id of the service, such as melody.log", value => values["service"] = value);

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
                : throw new MelodyDeviceException($"'{text}' is not possible for --{name}.", $"Give a number from {minimum} to {maximum}.");

        public async Task<string> ReadInputAsync(int maxLength, CancellationToken cancellationToken)
        {
            char[] buffer = new char[maxLength + 1];
            int count = await input.ReadBlockAsync(buffer, cancellationToken);
            return count <= maxLength ? new string(buffer, 0, count) : throw new MelodyDeviceException($"The parameters have more than {maxLength} characters.", "A message has at most 64 KiB. Send large data as a file.");
        }
    }
}
