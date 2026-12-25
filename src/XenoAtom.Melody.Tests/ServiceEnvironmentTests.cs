// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests;

/// <summary>The variables of a service, for each way to start it. A change here changes what development opens, so it has to be wanted.</summary>
[TestClass]
public sealed class ServiceEnvironmentTests
{
    private const string Image = """
        DOTNET_CrashReportRootPath=/run/melody/crash
        DOTNET_CrashReportTimeoutSeconds=5
        DOTNET_EnableCrashReportOnly=1
        DOTNET_EnableDiagnostics=0
        DOTNET_EnableWriteXorExecute=1
        DOTNET_ROOT=/usr/dotnet
        HOME=/tmp
        MELODY_COMPONENT=sample.hello
        MELODY_GENERATION=gen-1
        TMPDIR=/tmp
        """;

    private const string Development = """
        DOTNET_CrashReportRootPath=/run/melody/crash
        DOTNET_CrashReportTimeoutSeconds=5
        DOTNET_EnableCrashReportOnly=1
        DOTNET_EnableDiagnostics=1
        DOTNET_EnableDiagnostics_Debugger=0
        DOTNET_EnableWriteXorExecute=1
        DOTNET_ROOT=/usr/dotnet
        HOME=/tmp
        MELODY_COMPONENT=sample.hello
        MELODY_GENERATION=gen-1
        TMPDIR=/run/melody/diagnostics/sample.hello
        """;

    private const string HotReload = """
        DOTNET_CrashReportRootPath=/run/melody/crash
        DOTNET_CrashReportTimeoutSeconds=5
        DOTNET_EnableCrashReportOnly=1
        DOTNET_EnableDiagnostics=1
        DOTNET_EnableDiagnostics_Debugger=0
        DOTNET_EnableWriteXorExecute=1
        DOTNET_MODIFIABLE_ASSEMBLIES=debug
        DOTNET_ROOT=/usr/dotnet
        DOTNET_STARTUP_HOOKS=/melody/services/sample.hello/hot-reload/Agent.dll
        DOTNET_WATCH_HOTRELOAD_WEBSOCKET_ENDPOINT=ws://127.0.0.1:40123
        DOTNET_WATCH_HOTRELOAD_WEBSOCKET_KEY=MIIB+/==
        HOME=/tmp
        MELODY_COMPONENT=sample.hello
        MELODY_GENERATION=gen-1
        TMPDIR=/run/melody/diagnostics/sample.hello
        """;

    [TestMethod]
    public void Each_launch_has_exactly_its_variables()
    {
        AssertVariables(Image, null);
        AssertVariables(Development, new DevelopmentLaunch());
        AssertVariables(HotReload, new DevelopmentLaunch(HotReload: new("hot-reload/Agent.dll", "MIIB+/==")));

        static void AssertVariables(string expected, DevelopmentLaunch? development) =>
            Assert.AreEqual(expected.ReplaceLineEndings("\n"), string.Join('\n', ComponentSupervisor.BuildServiceEnvironment(CreateSpec(development), hotReloadPort: 40123)));
    }

    [TestMethod]
    public void The_time_zone_reaches_each_service_sandbox()
    {
        foreach (DevelopmentLaunch? development in new[] { null, new DevelopmentLaunch(), new DevelopmentLaunch(HotReload: new("hot-reload/Agent.dll", "MIIB+/==")) })
        {
            ServiceLaunchSpec spec = CreateSpec(development, ("TZ", "Europe/Paris"));
            Assert.Contains("TZ=Europe/Paris", ComponentSupervisor.BuildServiceEnvironment(spec, hotReloadPort: 40123));
        }
    }

    [TestMethod]
    public void Nobody_else_can_set_a_variable_of_development()
    {
        foreach (string variable in HotReload.ReplaceLineEndings("\n").Split('\n').Except(Image.ReplaceLineEndings("\n").Split('\n')).Select(static line => line.Split('=')[0]).Where(static name => name != "TMPDIR"))
        {
            Assert.IsTrue(EnvironmentAllowlist.IsForbidden(variable), variable);
            foreach (DevelopmentLaunch? development in new[] { null, new DevelopmentLaunch() })
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => ComponentSupervisor.BuildServiceEnvironment(CreateSpec(development, (variable, "1")), 0), variable);
        }
    }

    [TestMethod]
    [DataRow("/melody/agent.dll", "key")]
    [DataRow("../agent.dll", "key")]
    [DataRow("a.dll:b.dll", "key")]
    [DataRow("agent", "key")]
    [DataRow("", "key")]
    [DataRow("agent.dll", "")]
    [DataRow("agent.dll", "key\nLD_PRELOAD=/tmp/a.so")]
    [DataRow("agent.dll", "key\0")]
    public void Settings_for_Hot_Reload_cannot_name_anything_else(string agent, string key) =>
        Assert.ThrowsExactly<ArgumentException>(() => ComponentSupervisor.BuildServiceEnvironment(CreateSpec(new(HotReload: new(agent, key))), 1));

    private static ServiceLaunchSpec CreateSpec(DevelopmentLaunch? development, params (string Name, string Value)[] variables) => new()
    {
        Id = "sample.hello", Folder = "/run/melody/dev/sample.hello/1", Entry = "Sample.Hello.dll", Group = "system/sample.hello", Rights = null!, Control = null!,
        Environment = variables.Append(("MELODY_GENERATION", "gen-1")).ToDictionary(static variable => variable.Item1, static variable => variable.Item2), Development = development,
    };
}
