// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Build;

namespace XenoAtom.Melody.Sdk.Tests;

/// <summary>Compiles services and reads them as the build does.</summary>
[TestClass]
public sealed class ManifestReaderTests
{
    private const string Usings = """
        global using System;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using XenoAtom.JsonRpc;
        global using XenoAtom.JsonRpc.Generated;
        global using XenoAtom.Melody.Services;

        """;

    /// <summary>What the generator of XenoAtom.JsonRpc would add is written by hand here.</summary>
    private const string Contracts = """
        [assembly: JsonRpcGeneratedFile("sample.clock.openrpc.json", "{}", Hash = "sha256:c1")]
        [assembly: JsonRpcGeneratedFile("sample.clock.v2.openrpc.json", "{}", Hash = "sha256:c2")]
        [assembly: JsonRpcGeneratedFile("sample.network.openrpc.json", "{}", Hash = "sha256:n1")]
        [assembly: JsonRpcGeneratedFile("sample.names.openrpc.json", "{}", Hash = "sha256:m1")]
        [assembly: JsonRpcGeneratedFile("sample.levels.openrpc.json", "{}", Hash = "sha256:l1")]
        [assembly: JsonRpcGeneratedFile("sample.files.openrpc.json", "{}", Hash = "sha256:f1")]

        namespace Contracts;

        [MelodyContract("sample.clock", 1, Minor = 3)]
        public interface IClock
        {
            Task GetAsync();
            [RequiresPermission("set", PermissionLevel.Restricted)] Task SetAsync();
            [RequiresPermission("set", PermissionLevel.Restricted)] Task SetZoneAsync();
            [RequiresPermission("read", PermissionLevel.Sensitive)] Task ReadAsync();
        }

        [MelodyContract("sample.clock", 2)] public interface IClock2 { Task GetAsync(); }

        [MelodyContract("sample.network", 1)]
        public interface INetwork
        {
            Task GetAsync();
            [RequiresPermission("connect", PermissionLevel.Normal)] Task ConnectAsync();
            [RequiresPermission("reset", PermissionLevel.Restricted)] Task ResetAsync();
        }

        [MelodyContract("sample.names", 1)] public interface INames { Task GetAsync(); }

        [MelodyContract("sample.silent", 1)] public interface ISilent { Task GetAsync(); }

        [MelodyContract("sample.levels", 1)]
        public interface ILevels
        {
            [RequiresPermission("set", PermissionLevel.Restricted)] Task SetAsync();
            [RequiresPermission("set", PermissionLevel.Normal)] Task ResetAsync();
        }

        [MelodyContract("sample.files", 1, MaxAttachments = 1)]
        public interface IFiles
        {
            Task<IOpenFile> OpenAsync();
            [RequiresPermission("list", PermissionLevel.Normal)] Task ListAsync();
        }

        [MelodyObject]
        public interface IOpenFile : IAsyncDisposable
        {
            Task ReadAsync();
            [RequiresPermission("write", PermissionLevel.Sensitive)] Task WriteAsync();
            ValueTask<IOpenFile?> OpenCopyAsync();
            Task<Outer.ILock> LockAsync();
        }

        public interface IOther { Task ResetAsync(); }

        public abstract class Outer { [MelodyContract("sample.inner", 1)] public interface IInner { Task GetAsync(); } [MelodyObject] public interface ILock : IAsyncDisposable { [RequiresPermission("break", PermissionLevel.Restricted)] Task BreakAsync(); } }
        """;

    private static readonly MetadataReference[] s_references =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(static path => Path.GetFileName(path) is var name && (name.StartsWith("System.", StringComparison.Ordinal) || name is "XenoAtom.JsonRpc.dll" or "XenoAtom.Melody.dll" or "XenoAtom.Melody.Services.dll"))
            .Select(static path => MetadataReference.CreateFromFile(path)),
    ];

    private string _folder = "";
    private string _contracts = "";

    [TestInitialize]
    public void Initialize()
    {
        _folder = Directory.CreateTempSubdirectory("melody-sdk-").FullName;
        _contracts = Compile("Contracts", Contracts);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public void Service_WithEverything()
    {
        ServiceManifest manifest = Read("""
            [MelodyService("sample.all", Start = ServiceStart.Boot)]
            [UseDevice("input", ReadWrite = true)]
            [UseDevice("gpu")]
            [UseKernelRight(KernelRight.SetTime)]
            [UseKernelRight(KernelRight.ReadKernelLog)]
            [UseProgram("mke2fs")]
            [UseProgram("mkfs.fat")]
            [UseNetwork(Listen = new[] { 80, 443 })]
            [UseStateDirectory]
            [UseAllContracts]
            [WaitFor("network.online")]
            [SetsCondition("time.synchronized")]
            [SetsCondition("time.zone-known")]
            [UseSetting("servers", "Time servers, separated by commas")]
            [UseSetting("zone", "The time zone", Default = "UTC")]
            [ServiceLimits(MemoryMiB = 64, CpuPercent = 150)]
            internal sealed class AllService(ServiceContext context, TimeProvider time, MelodyClient melody, INetwork network, INames? names) : IClock, IClock2, IAsyncDisposable
            {
                public object[] All => [context, time, melody, names!];
                Task IClock.GetAsync() => network.ConnectAsync();
                Task IClock2.GetAsync() => network.GetAsync();
                public Task SetAsync() => Task.CompletedTask;
                public Task SetZoneAsync() => Task.CompletedTask;
                public Task ReadAsync() => Task.CompletedTask;
                public ValueTask DisposeAsync() => default;
            }
            """);

        Assert.AreEqual("""
            {
              "format": 1,
              "id": "sample.all",
              "version": "1.2.3",
              "entry": "Service.dll",
              "start": "boot",
              "provides": [
                {
                  "contract": "sample.clock",
                  "version": "1.3",
                  "hash": "sha256:c1",
                  "permissions": {
                    "read": "sensitive",
                    "set": "restricted"
                  }
                },
                {
                  "contract": "sample.clock",
                  "version": "2.0",
                  "hash": "sha256:c2"
                }
              ],
              "use": {
                "contracts": [
                  {
                    "contract": "sample.names",
                    "version": "1.0",
                    "optional": true
                  },
                  {
                    "contract": "sample.network",
                    "version": "1.0",
                    "permissions": [
                      "connect"
                    ]
                  }
                ],
                "allContracts": true,
                "devices": [
                  {
                    "class": "input",
                    "readWrite": true
                  },
                  {
                    "class": "gpu"
                  }
                ],
                "kernel": [
                  "set-time",
                  "read-kernel-log"
                ],
                "programs": [
                  "mke2fs",
                  "mkfs.fat"
                ],
                "network": {
                  "listen": [
                    80,
                    443
                  ]
                },
                "state": true
              },
              "waitFor": [
                "network.online"
              ],
              "sets": [
                "time.synchronized",
                "time.zone-known"
              ],
              "oldSettings": [
                {
                  "name": "servers",
                  "description": "Time servers, separated by commas"
                },
                {
                  "name": "zone",
                  "description": "The time zone",
                  "default": "UTC"
                }
              ],
              "limits": {
                "memoryMiB": 64,
                "cpuPercent": 150
              }
            }

            """.ReplaceLineEndings("\n"), manifest.ToJson());
    }

    [TestMethod]
    public void SmallestService() => Assert.AreEqual("""
        {
          "format": 1,
          "id": "sample.small",
          "version": "1.2.3",
          "entry": "Service.dll",
          "start": "demand"
        }

        """.ReplaceLineEndings("\n"), Read("""[MelodyService("sample.small")] class Small;""").ToJson());

    [TestMethod]
    public void App_HasItsAttributesOnTheAssembly()
    {
        ServiceManifest manifest = Read("""
            [assembly: MelodyApp("sample.app")]
            [assembly: UseDevice("gpu", ReadWrite = true)]
            [assembly: UseKernelRight(KernelRight.ReadKernelLog)]
            [assembly: UseProgram("mke2fs")]
            [assembly: UseNetwork]
            [assembly: UseStateDirectory]
            [assembly: WaitFor("network.online")]
            [assembly: ServiceLimits(MemoryMiB = 128)]

            static class Program
            {
                static async Task Main()
                {
                    await using MelodyClient melody = await MelodyClient.ConnectAsync();
                    await melody.Open<INetwork>().ConnectAsync();
                    INames? names = melody.OpenIfAvailable<INames>();
                    if (names is not null) await names.GetAsync();
                }
            }
            """);

        Assert.AreEqual("""
            {
              "format": 1,
              "kind": "app",
              "id": "sample.app",
              "version": "1.2.3",
              "entry": "Service.dll",
              "start": "boot",
              "use": {
                "contracts": [
                  {
                    "contract": "sample.names",
                    "version": "1.0",
                    "optional": true
                  },
                  {
                    "contract": "sample.network",
                    "version": "1.0",
                    "permissions": [
                      "connect"
                    ]
                  }
                ],
                "devices": [
                  {
                    "class": "gpu",
                    "readWrite": true
                  }
                ],
                "kernel": [
                  "read-kernel-log"
                ],
                "programs": [
                  "mke2fs"
                ],
                "network": {},
                "state": true
              },
              "waitFor": [
                "network.online"
              ],
              "limits": {
                "memoryMiB": 128
              }
            }

            """.ReplaceLineEndings("\n"), manifest.ToJson());
    }

    [TestMethod]
    [DataRow("melody.Open<INames>();", "sample.names")]
    [DataRow("melody.OpenIfAvailable<INames>();", "sample.names?")]
    [DataRow("melody.OpenIfAvailable<INames>(); melody.Open<INames>();", "sample.names")]
    [DataRow("melody.Open<INames>(); melody.OpenIfAvailable<INames>();", "sample.names")]
    [DataRow("melody.Open<IClock2>(); melody.Open<IClock>(); melody.Open<IClock>();", "sample.clock sample.clock.2", DisplayName = "Two versions")]
    [DataRow("Func<INames> open = melody.Open<INames>; open();", "sample.names", DisplayName = "As a delegate")]
    [DataRow("new Other().Open<INames>(); Other.Get<INames>();", "", DisplayName = "Methods of others")]
    [DataRow("Library.OpenNetwork(melody);", "sample.network", DisplayName = "In a library")]
    public void App_UsesTheContractsThatItOpens(string code, string contracts)
    {
        string library = Compile("Library", """
            public static class Library
            {
                public static T Open<T>(MelodyClient melody) where T : class => melody.Open<T>();
                public static INetwork OpenNetwork(MelodyClient melody) => melody.Open<INetwork>();
            }
            """, _contracts);
        string native = Path.Combine(_folder, "native.dll");
        File.WriteAllText(native, "This is not an assembly.");
        ServiceManifest manifest = Read($$"""
            [assembly: MelodyApp("a.b")]
            class Other { public T? Open<T>() where T : class => null; public static T? Get<T>() where T : class => null; }
            static class Program { static void Run(MelodyClient melody) { {{code}} } }
            """, code.StartsWith("Library", StringComparison.Ordinal) ? [library, native] : []);
        Assert.AreEqual(contracts, string.Join(" ", manifest.Use.Contracts.Select(static contract => $"{contract.Contract}{(contract.Version.Major == 1 ? "" : $".{contract.Version.Major}")}{(contract.IsOptional ? "?" : "")}")));
    }

    [TestMethod]
    [DataRow("INames? names", true, DisplayName = "Alone")]
    [DataRow("INames names", false)]
    [DataRow("INames? names, INetwork? network", true)]
    [DataRow("INames? names, INetwork network", true)]
    [DataRow("INames names, INetwork? network", false)]
    [DataRow("ServiceContext context, TimeProvider time, INames? names", true)]
    [DataRow("INames? names, INames other", false, DisplayName = "Twice, and needed once")]
    [DataRow("\n#nullable disable\nINames names\n#nullable restore\n", false, DisplayName = "Without annotations")]
    public void OptionalContract_HasAQuestionMark(string parameters, bool isOptional)
    {
        foreach (string code in new[]
                 {
                     $$"""[MelodyService("a.b")] class S { public S({{parameters}}) { } }""",
                     $$"""[MelodyService("a.b")] class S({{parameters}}) { string? _a, _b, _c; public string? M(string? a, string? b) => _a + _b + _c + a + b; }""",
                     $$"""[MelodyService("a.b")] class S({{parameters}}) { string _a = "", _b = ""; public string M(string a, string b) => _a + _b + a + b; }""",
                     $$"""class Outer { string? _a, _b; public string? M(string? a) => _a + _b + a; [MelodyService("a.b")] internal class S { internal S({{parameters}}) { } } }""",
                 })
        {
            Assert.AreEqual(isOptional, Read(code).Use.Contracts.Single(static contract => contract.Contract == "sample.names").IsOptional, code);
        }
    }

    [TestMethod]
    [DataRow("network.GetAsync()", "")]
    [DataRow("network.ConnectAsync()", "connect")]
    [DataRow("Task.WhenAll(network.ResetAsync(), network.ConnectAsync())", "connect reset")]
    [DataRow("Task.Run(async () => { await Task.Yield(); await network.ResetAsync(); })", "reset", DisplayName = "In a lambda")]
    [DataRow("((Func<Task>)network.ResetAsync)()", "reset", DisplayName = "As a delegate")]
    [DataRow("((IOther)new object()).ResetAsync()", "", DisplayName = "A method of another interface with the same name")]
    public void Permissions_AreThoseOfTheCalls(string call, string permissions)
    {
        ServiceManifest manifest = Read($$"""[MelodyService("a.b")] class S(INetwork network) { public object M() => network; public Task RunAsync() => {{call}}; }""");
        Assert.AreEqual(permissions, string.Join(" ", manifest.Use.Contracts[0].Permissions));
    }

    [TestMethod]
    [DataRow("files.OpenAsync()", "")]
    [DataRow("Task.Run(async () => await (await files.OpenAsync()).ReadAsync())", "")]
    [DataRow("Task.Run(async () => { await using IOpenFile file = await files.OpenAsync(); await file.WriteAsync(); })", "write")]
    [DataRow("Task.Run(async () => { await files.ListAsync(); await (await (await files.OpenAsync()).LockAsync()).BreakAsync(); })", "break list", DisplayName = "Of an object that an object returns")]
    public void Permissions_OfObjects(string call, string permissions)
    {
        ServiceManifest manifest = Read($$"""[MelodyService("a.b")] class S(IFiles files, INetwork network) { public object M() => network; public Task RunAsync() => {{call}}; }""");
        Assert.AreEqual(permissions, string.Join(" ", manifest.Use.Contracts[0].Permissions));
        Assert.IsEmpty(manifest.Use.Contracts[1].Permissions);
    }

    [TestMethod]
    public void ProvidedContract_HasThePermissionsOfItsObjects()
    {
        ServiceManifest manifest = Read("""[MelodyService("a.b")] class S : IFiles { public Task<IOpenFile> OpenAsync() => null!; public Task ListAsync() => null!; }""");
        Assert.AreEqual("[break, Restricted] [list, Normal] [write, Sensitive]", string.Join(" ", Assert.ContainsSingle(manifest.Provides).Permissions));
    }

    [TestMethod]
    public void Permissions_OfALibraryThatTheServiceBringsAlong()
    {
        string library = Compile("Library", """public static class Network { public static Task ResetAsync(INetwork network, IClock clock) => Task.WhenAll(network.ResetAsync(), clock.SetAsync()); }""", _contracts);
        string native = Path.Combine(_folder, "native.dll");
        File.WriteAllText(native, "This is not an assembly.");
        ServiceManifest manifest = Read("""[MelodyService("a.b")] class S(INetwork network) { public Task M() => Network.ResetAsync(network, null!); }""", library, native);

        // The service cannot get a clock, so it needs nothing of it.
        Assert.AreEqual("reset", string.Join(" ", Assert.ContainsSingle(manifest.Use.Contracts).Permissions));
    }

    [TestMethod]
    [DataRow("class Base : INames { public Task GetAsync() => null!; } [MelodyService(\"a.b\")] class S : Base;", DisplayName = "Of a base class")]
    [DataRow("class Base<T> : INames { public Task GetAsync() => null!; } [MelodyService(\"a.b\")] class S : Base<int>;", DisplayName = "Of a generic base class")]
    [DataRow("class Base<T> : INames { public Task GetAsync() => null!; } class Middle<T> : Base<T[]>; [MelodyService(\"a.b\")] class S : Middle<int>;", DisplayName = "Through generic base classes")]
    [DataRow("interface IMore : INames; [MelodyService(\"a.b\")] class S : IMore { public Task GetAsync() => null!; }", DisplayName = "Of another interface")]
    [DataRow("abstract class Base<T> : INames { public Task GetAsync() => null!; } class Middle : INames { public Task GetAsync() => null!; } [MelodyService(\"a.b\")] class S : Middle, INames;", DisplayName = "Twice")]
    public void ProvidedContract_IsFound(string code) => Assert.AreEqual("sample.names", Assert.ContainsSingle(Read(code).Provides).Contract);

    [TestMethod]
    public void ProvidedContract_OfABaseClassInALibrary()
    {
        string library = Compile("Library", "public class Base : INames { public Task GetAsync() => null!; }", _contracts);
        Assert.AreEqual("sample.names", Assert.ContainsSingle(Read("""[MelodyService("a.b")] class S : Base;""", library).Provides).Contract);
    }

    [TestMethod]
    public void ProvidedContract_OfAGenericBaseClassInALibrary()
    {
        string library = Compile("Library", "public class Base<T> : INames { public Task GetAsync() => null!; }", _contracts);
        Assert.AreEqual("sample.names", Assert.ContainsSingle(Read("""[MelodyService("a.b")] class S : Base<string>;""", library).Provides).Contract);
    }

    [TestMethod]
    public void PrivateProtectedConstructor_IsNotUsed()
    {
        ServiceManifest manifest = Read("""
            [MelodyService("a.b")] class S
            {
                public S(INames names) { }
                private protected S(INetwork network) { }
            }
            """);
        Assert.AreEqual("sample.names", Assert.ContainsSingle(manifest.Use.Contracts).Contract);
    }

    [TestMethod]
    [DataRow("MEL101", "class S;", "The project has no class with a [MelodyService], and no [assembly: MelodyApp(\"…\")].")]
    [DataRow("MEL001", "[MelodyService(\"a.b\")] class S; [MelodyService(\"a.c\")] class T;", "The project has more than one [MelodyService] or [assembly: MelodyApp].")]
    [DataRow("MEL001", "[assembly: MelodyApp(\"a.b\")] [MelodyService(\"a.c\")] class T;", "The project has more than one [MelodyService] or [assembly: MelodyApp].")]
    [DataRow("MEL103", "[MelodyService(\"a.b\")] class S(ISilent silent) { public object M() => silent; }", "The contract sample.silent in Contracts has no description.")]
    [DataRow("MEL103", "[MelodyService(\"a.b\")] class S : Outer.IInner { public Task GetAsync() => null!; }", "The contract sample.inner in Contracts has no description.")]
    [DataRow("MEL104", "[MelodyService(\"a.b\")] class S : ILevels { public Task SetAsync() => null!; public Task ResetAsync() => null!; }", "The contract sample.levels has the permission 'set' with the levels Restricted and Normal.")]
    [DataRow("MEL105", "[assembly: JsonRpcGeneratedFile(\"sample.mine.openrpc.json\", \"{}\", Hash = \"sha256:x\")] [MelodyContract(\"sample.mine\", 1)] interface IMine { Task GetAsync(); } [MelodyService(\"a.b\")] class S(IMine mine) { public object M() => mine; }",
        "The program uses the contract sample.mine, which is a part of its own project.")]
    public void Mistake_IsAnError(string code, string source, string message)
    {
        ManifestException exception = Assert.ThrowsExactly<ManifestException>(() => Read(source));
        Assert.AreEqual(code, exception.Code);
        StringAssert.StartsWith(exception.Message, message);
    }

    [TestMethod]
    [DataRow("[UseNetwork(Listen = new[] { 0 })]", "0 is not a port.")]
    [DataRow("[ServiceLimits(MemoryMiB = 0)]", "The limit for memory is 0.")]
    [DataRow("[UseDevice(\"Input\")]", "'Input' is not the name of a permission or of a class of devices.")]
    [DataRow("[UseSetting(\"time servers\", \"…\")]", "'time servers' is not the name of a setting.")]
    [DataRow("[UseSetting(\"servers\", \"\")]", "The setting 'servers' has no description.")]
    [DataRow("[UseSetting(\"servers\", \"…\", Default = \"a\\nb\")]", "The setting 'servers' has a default value that has a line break or another control character.")]
    [DataRow("[UseSetting(\"servers\", \"…\")] [UseSetting(\"servers\", \"…\")]", "The service has the setting 'servers' twice.")]
    [DataRow("[UseProgram(\"/sbin/mke2fs\")]", "'/sbin/mke2fs' is not the name of a program.")]
    public void ValueThatIsNotPossible_IsAnError(string attribute, string message) =>
        StringAssert.StartsWith(Assert.ThrowsExactly<InvalidDataException>(() => Read($"""{attribute} [MelodyService("a.b")] class S;""").ToJson()).Message, message);

    /// <summary>What the generator writes for a group with one setting.</summary>
    private static string Schema(string name, string description = "The servers.") => $$$"""
        {"$schema":"http://json-schema.org/draft-07/schema#","title":"{{{name}}}","x-jsonrpc-schema":true,"description":"The clock.","type":"object","properties":{"servers":{"description":"{{{description}}}","type":"string","default":""}},"additionalProperties":false}
        """;

    private static string Generated(string name, string schema) => $"[assembly: JsonRpcGeneratedFile(\"{name}.schema.json\", {SymbolDisplay.FormatLiteral(schema, quote: true)})]\n";

    [TestMethod]
    public void Settings_AreInTheManifest()
    {
        ServiceManifest manifest = Read(Generated("a.b", Schema("a.b")) + Generated("a.b.night", Schema("a.b.night")) + Generated("a.b.unused", Schema("a.b.unused")) + """
            [MelodySettings("a.b.night", SettingRisk.None)] record Night;
            [MelodySettings("a.b", SettingRisk.None)] record Settings;
            [MelodySettings("a.b.unused", SettingRisk.None)] record Unused;
            [MelodyService("a.b")] class S(Night night, ServiceContext context, Settings settings) { public object[] All => [night, context, settings]; }
            """);

        CollectionAssert.AreEqual(new[] { "a.b", "a.b.night" }, manifest.Settings.Keys);
        Assert.AreEqual(Schema("a.b.night"), manifest.Settings["a.b.night"].GetRawText());
        Assert.AreEqual(2, manifest.Format);
        CollectionAssert.AreEqual(manifest.Settings.Keys, ServiceManifest.Parse(Encoding.UTF8.GetBytes(manifest.ToJson())).Settings.Keys);
    }

    [TestMethod]
    public void ServiceWithoutSettings_HasTheFirstFormat() => Assert.AreEqual(1, Read("""[MelodyService("a.b")] class S;""").Format);

    [TestMethod]
    public void MEL103_SettingsWithoutASchema()
    {
        ManifestException exception = Assert.ThrowsExactly<ManifestException>(() => Read("""[MelodySettings("a.b", SettingRisk.None)] record Settings; [MelodyService("a.b")] class S(Settings settings) { public object All => settings; }"""));
        Assert.AreEqual("MEL103", exception.Code);
        StringAssert.StartsWith(exception.Message, "The settings a.b in ");
        StringAssert.EndsWith(exception.Message, " have no schema. Their project needs the SDK XenoAtom.Melody.Sdk, which generates it.");
    }

    [TestMethod]
    public void MEL106_ManifestThatIsTooLong()
    {
        // Each schema is small enough, and all of them together are not.
        string description = new('a', SettingsSchema.MaxBytes - 1000);
        string[] names = ["a.b", "a.b.c1", "a.b.c2", "a.b.c3", "a.b.c4"];
        string code = string.Concat(names.Select(name => Generated(name, Schema(name, description))));
        string records = string.Concat(names.Select(static (name, i) => $"[MelodySettings(\"{name}\", SettingRisk.None)] record R{i};\n"));
        Assert.HasCount(4, ServiceManifest.Parse(Encoding.UTF8.GetBytes(ReadText(4))).Settings);

        ManifestException exception = Assert.ThrowsExactly<ManifestException>(() => ReadText(5));
        Assert.AreEqual("MEL106", exception.Code);
        StringAssert.StartsWith(exception.Message, "service.json would have ");
        StringAssert.EndsWith(exception.Message, " bytes, and a machine accepts at most 131072. Most of them are the settings: write shorter comments, or fewer settings.");

        string ReadText(int count)
        {
            string parameters = string.Join(", ", Enumerable.Range(0, count).Select(static i => $"R{i} r{i}"));
            string values = string.Join(", ", Enumerable.Range(0, count).Select(static i => $"r{i}"));
            using var reader = new ManifestReader(Compile("Service", $"{code}{records}[MelodyService(\"a.b\")] class S({parameters}) {{ public object[] All => [{values}]; }}", _contracts), [_contracts], []);
            return reader.ReadText("1.0.0", "Service.dll");
        }
    }

    [TestMethod]
    public void Clock_HasTheCommittedManifest()
    {
        string path = typeof(ManifestReaderTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(static attribute => attribute.Key == "ClockManifest").Value!;
        string expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "clock.service.json")).ReplaceLineEndings("\n");
        Assert.AreEqual(expected, File.ReadAllText(path));
        Assert.AreEqual(expected, ServiceManifest.Parse(File.ReadAllBytes(path)).ToJson());
    }

    private ServiceManifest Read(string code, params string[] libraries)
    {
        using var reader = new ManifestReader(Compile("Service", "global using Contracts;\n" + code, [_contracts, .. libraries]), [_contracts, .. libraries], libraries);
        return reader.Read("1.2.3", "Service.dll");
    }

    private string Compile(string name, string code, params string[] references)
    {
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        if (name != "Contracts" && !code.StartsWith("global using", StringComparison.Ordinal)) code = "global using Contracts;\n" + code;

        // Attributes of the assembly come before all types.
        CSharpCompilation compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(Usings, options), CSharpSyntaxTree.ParseText(code, options)],
            [.. s_references, .. references.Where(static path => Path.GetFileName(path) != "native.dll").Select(static path => MetadataReference.CreateFromFile(path))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        string path = Path.Combine(_folder, $"{name}.dll");
        using FileStream file = File.Create(path);
        var result = compilation.Emit(file);
        Assert.AreEqual("", string.Join("\n", result.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        return path;
    }
}
