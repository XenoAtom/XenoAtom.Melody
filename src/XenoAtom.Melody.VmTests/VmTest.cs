// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Tool.Tests;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Base class of the tests that start a virtual machine.
/// </summary>
/// <remarks>
/// The tests are inconclusive without QEMU. A test that fails leaves the console and the last screen of its machines in
/// <c>out/vm-tests/tests/&lt;class&gt;.&lt;test&gt;/</c>, and shows them with its result.
/// </remarks>
[TestCategory("VM")]
public abstract class VmTest
{
    /// <summary>
    /// Gets or sets the context of the test.
    /// </summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    /// Creates the folder of the test.
    /// </summary>
    [TestInitialize]
    public void BeginVmTest()
    {
        if (VmRun.WhyUnavailable() is { } reason) Assert.Inconclusive(reason);
        VmTestFolder.Create(TestContext);
    }

    /// <summary>
    /// Ends the machines of the test, and keeps what explains a failure.
    /// </summary>
    [TestCleanup]
    public async Task EndVmTestAsync()
    {
        if (VmTestFolder.Find(TestContext) is { } folder) await folder.EndAsync();
    }

    /// <summary>
    /// Waits until the crash service has certain reports. System gives it a part of them only after the process has ended.
    /// </summary>
    /// <param name="service">The crash service.</param>
    /// <param name="condition">Whether these are all.</param>
    protected Task<CrashInfo[]> WaitForCrashesAsync(ICrash service, Func<CrashInfo[], bool> condition) => RetryAsync("the crash reports", async cancellationToken =>
    {
        CrashInfo[] crashes = await service.ListAsync(cancellationToken);
        return (condition(crashes), crashes);
    });

    /// <summary>
    /// Reads a whole crash report.
    /// </summary>
    protected static async Task<string> ReadReportAsync(ICrash service, CrashInfo crash)
    {
        var text = new StringBuilder();
        await foreach (string part in service.ReadReportAsync(crash.Id)) text.Append(part);
        return text.ToString();
    }

    /// <summary>
    /// Reads the log.
    /// </summary>
    protected Task<List<LogEntry>> ReadAsync(ILog log, LogQuery query) => RetryAsync("the messages", async cancellationToken =>
    {
        var entries = new List<LogEntry>();
        await foreach (LogEntry entry in log.QueryAsync(query, cancellationToken)) entries.Add(entry);
        return (true, entries);
    });

    /// <summary>
    /// Waits until the screen shows an app, which gets the keys then.
    /// </summary>
    protected Task<SurfaceInfo> WaitForFrontAsync(MelodyVm vm, string app) => RetryAsync($"{app} in front", async cancellationToken =>
    {
        SurfaceInfo[] surfaces = await vm.Open<IDisplay>().ListSurfacesAsync(cancellationToken);
        return (surfaces.Length > 0 && surfaces[0].App == app && surfaces[0].HasFocus, surfaces.FirstOrDefault()!);
    });

    /// <summary>
    /// Gets the state of a service.
    /// </summary>
    protected static async Task<ServiceStatus> GetStatusAsync(IServices services, string service, CancellationToken cancellationToken = default) =>
        (await services.ListAsync(cancellationToken)).Single(status => status.Id == service);

    /// <summary>
    /// Changes settings, and waits until they are saved.
    /// </summary>
    /// <param name="vm">The machine.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="edits">The changes. Each value is JSON.</param>
    protected static async Task ChangeSettingsAsync(MelodyVm vm, string group, params SettingEdit[] edits)
    {
        SettingsOutcome outcome = await vm.Device.ChangeSettingsAsync(group, (await vm.Device.GetSettingsAsync(group)).View, edits);
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result, $"{outcome.Change?.Error}{string.Join(' ', outcome.Problems.AsEnumerable())}");
    }

    /// <summary>
    /// The service of the test image that has passwords, and the name of its settings.
    /// </summary>
    protected const string Vault = "test.vault";

    /// <summary>
    /// The reason that <see cref="SetPasswordAsync"/> gives.
    /// </summary>
    protected const string PasswordReason = "A test of passwords";

    /// <summary>
    /// What is before a password in the file of System for it. A message has the same without a space, so a copy of one looks different.
    /// </summary>
    protected const string SecretsFileText = "\"text\": \"";

    /// <summary>
    /// Gets what the vault has. It starts with the first call.
    /// </summary>
    /// <param name="vm">The machine, with the test image.</param>
    protected Task<VaultState> GetVaultAsync(MelodyVm vm) => RetryAsync("the vault", async cancellationToken => (true, await vm.Open<IVault>().GetAsync(cancellationToken)));

    /// <summary>
    /// Sets a password of the vault with the library of the PC, which every program uses, and waits until it is saved. The vault has to run.
    /// </summary>
    /// <param name="vm">The machine, with the test image.</param>
    /// <param name="path">The setting.</param>
    /// <param name="text">The password.</param>
    /// <param name="edits">What else changes.</param>
    protected static async Task SetPasswordAsync(MelodyVm vm, string path, string text, params SettingEdit[] edits)
    {
        SettingsOutcome outcome = await vm.Device.SetPasswordsAsync(Vault, (await vm.Device.GetSettingsAsync(Vault)).View, edits, [new(path, text)], new SettingsChangeOptions { Reason = PasswordReason });
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result, $"{outcome.Change?.Error}{string.Join(' ', outcome.Problems.AsEnumerable())}");
        Assert.AreEqual("{\"$secret\":true}", outcome.State!.Values.Single(value => value.Path == path).Value);
    }

    /// <summary>
    /// Gets what the vault tells of a password.
    /// </summary>
    protected static string Hash(string password) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(password)));

    /// <summary>
    /// Has System send a signal to a service, or log what the service has used. The machine needs <c>melody.test_crash=service-signals</c>.
    /// </summary>
    /// <param name="vm">The machine, with the test image.</param>
    /// <param name="service">The id of the service.</param>
    /// <param name="signal"><c>kill</c>, <c>stop</c> or <c>usage</c>.</param>
    protected static async Task SendSignalAsync(MelodyVm vm, string service, string signal) =>
        Assert.AreEqual("allowed", await vm.Open<IGrantedProbe>().TryAsync("create", $"{{state}}/{service}.{signal}"));

    /// <summary>
    /// Starts <c>melody mcp</c>, which an agent has for the machines of the test.
    /// </summary>
    protected async Task<McpClient> StartAgentAsync() => await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
    {
        Command = "dotnet",
        Arguments = ["exec", BuiltService.GetTool(), "mcp"],
        EnvironmentVariables = new Dictionary<string, string?> { [MelodyHome.Variable] = VmTestFolder.Current.Home },
    }), cancellationToken: TestContext.CancellationToken);

    /// <summary>
    /// Calls a tool of an agent.
    /// </summary>
    /// <returns>The data of the answer, or all of it when the call has failed before the machine did anything.</returns>
    protected async Task<JsonElement> CallToolAsync(McpClient agent, string tool, Dictionary<string, object?> parameters, bool isError = false)
    {
        CallToolResult result = await agent.CallToolAsync(tool, parameters, cancellationToken: TestContext.CancellationToken);
        string text = ((TextContentBlock)result.Content[0]).Text;
        TestContext.WriteLine($"{tool}\n{text}");
        Assert.AreEqual(isError, result.IsError ?? false, text);
        if (!text.StartsWith('{')) return default;
        JsonElement answer = JsonElement.Parse(text);
        return answer.TryGetProperty("data", out JsonElement data) ? data : answer;
    }

    /// <summary>
    /// Waits for the end of a command that has nothing more to do.
    /// </summary>
    /// <param name="process">The process of the command.</param>
    /// <param name="command">The command, for the message of a failure.</param>
    /// <exception cref="AssertFailedException">It did not end in a minute.</exception>
    protected async Task WaitForExitAsync(Process process, string command)
    {
        TimeSpan limit = TimeSpan.FromSeconds(60) * VmRun.Current.TimeoutFactor;
        try
        {
            await process.WaitForExitAsync(TestContext.CancellationToken).WaitAsync(limit);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"'{command}' did not end in {limit.TotalSeconds:0} s.");
        }
    }

    /// <summary>
    /// Asks services until they give the answer that the test waits for. A service that crashes during the answer is unavailable, and the next call starts it.
    /// </summary>
    /// <param name="what">What the test waits for, for the message of a failure.</param>
    /// <param name="attempt">Asks once. It returns whether the answer is the right one.</param>
    /// <returns>The right answer.</returns>
    /// <exception cref="AssertFailedException">It did not come in a minute.</exception>
    protected async Task<T> RetryAsync<T>(string what, Func<CancellationToken, Task<(bool IsDone, T Value)>> attempt)
    {
        TimeSpan limit = TimeSpan.FromSeconds(60) * VmRun.Current.TimeoutFactor;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(limit);
        string last = "no answer";
        try
        {
            while (true)
            {
                try
                {
                    (bool isDone, T value) = await attempt(timeout.Token);
                    if (isDone) return value;
                    last = value is Array array ? $"[{string.Join(", ", array.Cast<object>())}]" : $"{value}";
                }
                catch (JsonRpcException exception) when (exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded)
                {
                    last = exception.Message;
                }
                await Task.Delay(50, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!TestContext.CancellationToken.IsCancellationRequested)
        {
            throw new AssertFailedException($"Waited {limit.TotalSeconds:0} s for {what}. The last answer: {last}");
        }
    }
}
