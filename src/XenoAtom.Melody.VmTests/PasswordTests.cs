// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Sdk.Tests;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Tool;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The passwords of <c>test.vault</c>: only this service of the image gets their text, and nothing else on the machine or on the PC has it. The service only tells their hash.
/// </summary>
[TestClass]
public sealed class PasswordTests : VmTest
{
    private const string Devlink = "melody.devlink";

    // Nothing has these texts by chance, so a search finds each copy.
    private const string First = "horse-7c1e52d8", Second = "staple-93ab60f4", Home = "battery-5be2d917", Refused = "correct-0d44c1b6";

    private static readonly SettingEdit s_account = new("account", SettingEditKind.Set, "\"me\"");

    [TestMethod]
    public async Task A_person_types_a_password_that_the_terminal_does_not_show()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("Needs the program 'script', which gives a command a terminal.");
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await StartAsync(disk);

        // The answers come at once after each question, as from a person who types ahead.
        (int exitCode, string text) = await RunAtTerminalAsync(["settings", "set", Vault, "account=me", "password", "--reason", PasswordReason], ("password, which the terminal does not show:", First), ("The same again:", First));
        Assert.AreEqual(0, exitCode, text);
        Assert.Contains("saves a password on its disk, which is not encrypted: whoever takes the disk can read it.", text);
        Assert.Contains("password is the new password", text);
        Assert.AreEqual(Hash(First), (await GetVaultAsync(vm)).Password);

        (exitCode, string refusal) = await RunAtTerminalAsync(["settings", "set", Vault, "password"], ("password, which the terminal does not show:", Second), ("The same again:", Refused));
        Assert.AreEqual(1, exitCode, refusal);
        Assert.Contains("These were two different passwords.", refusal);
        Assert.AreEqual(Hash(First), (await GetVaultAsync(vm)).Password);
        AssertHasNoPassword("the terminal", text + refusal);
        AssertPcHasNoPassword();
    }

    [TestMethod]
    public async Task Only_the_service_gets_a_password()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        string serialLog;
        await using (MelodyVm vm = await StartAsync(disk))
        {
            var seen = new StringBuilder();
            Assert.IsNull((await GetVaultAsync(vm)).Password);
            await SetPasswordAsync(vm, "password", First, s_account);
            await SetPasswordAsync(vm, "networks/home/password", Home, new SettingEdit("networks/home", SettingEditKind.Set, """{"ssid":"Home"}"""));
            VaultState vault = await GetVaultAsync(vm);
            Assert.AreEqual((Hash(First), Hash(Home), true), (vault.Password, vault.Networks["home"], vault.IsSaved));

            // No other way in takes a text, and none repeats it.
            SettingsState state = await vm.Device.GetSettingsAsync(Vault);
            SettingsOutcome refused = await vm.Device.ChangeSettingsAsync(Vault, state.View, [new("password", SettingEditKind.Set, $"\"{Refused}\"")]);
            Assert.AreEqual("password", refused.Problems.Single().Path);
            seen.AppendLine(refused.Problems.Single().Text);
            await vm.Device.ReleaseAsync();
            await using (McpClient agent = await StartAgentAsync())
            {
                seen.AppendLine($"{await CallToolAsync(agent, "settings_get", new() { ["group"] = Vault })}");
                await CallToolAsync(agent, "device_claim", []); // So the claim is not the reason why a tool refuses.
                JsonElement change = await CallToolAsync(agent, "settings_change", new() { ["group"] = Vault, ["view"] = state.View, ["edits"] = new object[] { new { path = "password", value = Refused } } }, isError: true);
                Assert.AreEqual(refused.Problems.Single().Text, change.GetProperty("problems")[0].GetProperty("text").GetString());
                var request = new { id = new string('a', 32), group = Vault, view = state.View, edits = Array.Empty<object>(), passwords = new object[] { new { path = "password", text = Refused } } };
                string call = $"{await CallToolAsync(agent, "contract_call", new() { ["method"] = "melody.settings/setPasswords", ["parameters"] = new { request } }, isError: true)}";
                Assert.Contains("Use settings_change or settings_undo.", call);
                seen.AppendLine($"{change}").AppendLine(call);
                await CallToolAsync(agent, "device_release", []);
            }
            Assert.AreEqual(state.View, (await vm.Device.GetSettingsAsync(Vault)).View);

            // A crash while the service uses the password. The report has no memory of the process.
            ICrash crashes = vm.Open<ICrash>();
            await vm.Open<IVault>().FailAsync("throw");
            await WaitForCrashesAsync(crashes, static all => all is [{ Component: Vault, Exception: "System.InvalidOperationException", Method: not null }]);
            Assert.AreNotEqual(vault.ProcessId, (await GetVaultAsync(vm)).ProcessId);
            await vm.Open<IVault>().FailAsync("crash");
            CrashInfo[] both = await WaitForCrashesAsync(crashes, static all => all is [{ Component: Vault, Method: not null } or { Component: Vault, Signal: "SIGSEGV" }, _]); // On x64, .NET writes no report of this one.
            foreach (CrashInfo crash in both) seen.AppendLine($"{crash}").AppendLine(await ReadReportAsync(crashes, crash));
            Assert.AreEqual(Hash(First), (await GetVaultAsync(vm)).Password);

            // Its debugger and its profilers could read the memory.
            JsonRpcException closed = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Device.EnsureDiagnosticsAsync(Vault, canRestart: true));
            Assert.AreEqual(JsonRpcErrorCodes.WrongState, closed.Code);
            Assert.StartsWith("The memory of test.vault would have a password of this machine", closed.Message);

            // Another password, and then the way back: System keeps no earlier one.
            await SetPasswordAsync(vm, "password", Second);
            await ChangeSettingsAsync(vm, Vault, new SettingEdit("place", SettingEditKind.Set, "\"Hall\""));
            SettingsOutcome undone = await vm.Device.UndoSettingsAsync(Vault, (await vm.Device.GetSettingsAsync(Vault)).View, 2);
            Assert.AreEqual(SettingsResult.Saved, undone.Change?.Result, undone.Change?.Error);
            Assert.Contains("System does not keep earlier passwords", undone.Change!.Notice!);
            vault = await GetVaultAsync(vm);
            Assert.AreEqual((Hash(Second), ""), (vault.Password, vault.Place));

            // Everything that a person or a program can read.
            foreach (string[] command in (string[][])[["settings", "get", Vault], ["settings", "history", Vault], ["settings"], ["logs"], ["services", "why", Vault]])
            {
                foreach (string[] arguments in (string[][])[command, [.. command, "--json"]]) seen.AppendLine(await RunAsync(arguments));
            }
            string export = await RunAsync("settings", "export", Vault);
            Assert.Contains("\"$secret\": true", export);
            seen.AppendLine(export);
            seen.AppendLine(await vm.LogsAsync());
            seen.AppendLine(JsonSerializer.Serialize(await vm.Device.GetSettingsAsync(Vault), SettingsJson.Default.SettingsState));
            Assert.Contains("melody.devlink changes 'password' of test.vault.", seen.ToString());
            AssertHasNoPassword("an answer of the machine", seen.ToString());

            await vm.PressPowerButtonAsync();
            await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(20));
            serialLog = vm.SerialLogPath;
        }
        AssertHasNoPassword("the console", await File.ReadAllTextAsync(serialLog));
        AssertPcHasNoPassword();

        // The disk has them, and only in the files for them. Each one replaces the file before, whose space is free now, and can still have the first password.
        foreach (string text in (string[])[First, Second, Home, Refused])
        {
            string[] places = await disk.FindAsync(text, contextLength: SecretsFileText.Length);
            TestContext.WriteLine($"{text}: {places.Length} times");
            if (text == Refused) Assert.IsEmpty(places);
            else if (text != First) Assert.IsNotEmpty(places);
            foreach (string before in places) Assert.AreEqual(SecretsFileText, before);
        }
    }

    [TestMethod]
    public async Task A_password_stays_with_its_service_and_its_account()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using MelodyVm vm = await StartAsync(disk, isLong: true);
        await SetPasswordAsync(vm, "password", First, s_account);

        // Whoever changes the account does not get the password for the other one.
        SettingsState state = await vm.Device.GetSettingsAsync(Vault);
        SettingsOutcome moved = await vm.Device.ChangeSettingsAsync(Vault, state.View, [new("account", SettingEditKind.Set, "\"somebody\"")]);
        Assert.AreEqual("password", moved.Problems.Single().Path);
        Assert.AreEqual(state.View, (await vm.Device.GetSettingsAsync(Vault)).View);

        // A package cannot have a password, also with the name of the service and a signature that the image trusts.
        ModuleFramework framework = await TestPackages.GetFrameworkAsync(vm.Device);
        string package = TestPackages.Create(BuiltService.GetOutput("XenoAtom.Melody.VaultService"), "2.0.0", framework, owners: [TestPackages.TrustedOwner]);
        PackageCandidate candidate = await vm.Device.CheckPackageAsync(package);
        Assert.Contains("Only a service of the image can get one", string.Join(' ', candidate.Check.Errors));

        // A version from the PC runs with open diagnostics, and gets none. The installed one has it again.
        DeploymentState deployed = await vm.Device.DeployAsync(BuiltService.GetOutput("XenoAtom.Melody.VaultService"));
        Assert.AreEqual(DeploymentResult.Done, deployed.Result, deployed.Error);
        VaultState vault = await GetVaultAsync(vm);
        Assert.AreEqual(("me", "lost"), (vault.Account, vault.Password));
        Assert.IsTrue(await vm.Device.HasDiagnosticsAsync(Vault));
        state = await vm.Device.GetSettingsAsync(Vault);
        Assert.Contains("was deployed from the PC, so it gets no password", state.Problems.Single().Text);
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Device.SetPasswordsAsync(Vault, state.View, [], [new("password", Second)]))).Code);
        DeploymentState removed = await vm.Device.UndeployAsync(Vault);
        Assert.AreEqual(DeploymentResult.Done, removed.Result, removed.Error);
        Assert.AreEqual(Hash(First), (await GetVaultAsync(vm)).Password);

        // A password goes through the service with the connection of the PC. So nobody may be able to read its memory either.
        Assert.IsTrue(await vm.Device.EnsureDiagnosticsAsync(Devlink, canRestart: true));
        state = await vm.Device.GetSettingsAsync(Vault);
        MelodyDeviceException open = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => vm.Device.SetPasswordsAsync(Vault, state.View, [], [new("password", Second)]));
        Assert.StartsWith("Nothing was sent. The diagnostics of melody.devlink are open", open.Message);
        JsonRpcException refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Open<ISettings>().SetPasswordsAsync(new PasswordsRequest(CreateId(), Vault, state.View, [], [new("password", Refused)])));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, refusal.Code);
        await vm.Device.RestartServiceAsync(Devlink);
        await SetPasswordAsync(vm, "password", Second);
        Assert.AreEqual(Hash(Second), (await GetVaultAsync(vm)).Password);
    }

    [TestMethod]
    public async Task A_power_cut_leaves_the_old_or_the_new_password()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using MelodyVm vm = await StartAsync(disk, isLong: true);
        await SetPasswordAsync(vm, "password", First, s_account);

        // What the answer says is on the disk.
        await RestartAsync();
        Assert.AreEqual(Hash(First), (await GetVaultAsync(vm)).Password);

        string last = First;
        foreach (string step in (string[])["starting", "watching", "saving"])
        {
            string next = last == First ? Second : First;
            string id = CreateId();
            SettingsState state = await vm.Device.GetSettingsAsync(Vault);
            Assert.IsEmpty(await vm.Open<ISettings>().SetPasswordsAsync(new PasswordsRequest(id, Vault, state.View, [], [new("password", next)], PasswordReason)));
            await foreach (SettingsChange change in vm.Open<ISettings>().WatchChangeAsync(id))
            {
                if (change.Step == step || change.Result != SettingsResult.Running) break; // The last step is short, so its end can be the first news.
            }
            await RestartAsync();

            VaultState vault = await GetVaultAsync(vm);
            string found = vault.Password == Hash(next) ? next : last;
            TestContext.WriteLine($"{step}: the {(found == next ? "new" : "old")} password");
            Assert.AreEqual((Hash(found), "me"), (vault.Password, vault.Account), step);
            state = await vm.Device.GetSettingsAsync(Vault);
            Assert.IsEmpty(state.Problems, step);
            Assert.AreEqual("""{"account":"me","password":{"$secret":true}}""", state.Overrides, step);
            if (step != "saving") Assert.AreEqual(last, found, "Nothing is saved before the service works with it.");
            last = found;
        }

        async Task RestartAsync()
        {
            await vm.ResetAsync();
            await vm.Console.WaitForAsync("The data of Melody is on ");
            await vm.Console.WaitForAsync("Confirmed active generation");

            // A connection from before the reset looks alive until its first call. A change cannot be sent twice, so each contract gets a call that can.
            await vm.Open<IDevlink>().GetDeviceAsync(TestContext.CancellationToken);
        }
    }

    /// <summary>The service changes one of its own settings while it runs. It keeps its password, which System does not send again.</summary>
    [TestMethod]
    public async Task A_service_changes_its_own_settings()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using MelodyVm vm = await StartAsync(disk);
        await SetPasswordAsync(vm, "password", First, s_account);
        int processId = (await GetVaultAsync(vm)).ProcessId;

        string id = CreateId();
        Assert.IsEmpty(await vm.Open<IVault>().MoveAsync("Hall", id));
        VaultState vault = await GetVaultAsync(vm);
        Assert.AreEqual((processId, "Hall", Hash(First)), (vault.ProcessId, vault.Place, vault.Password));
        SettingsChange end = await FollowAsync(id);
        Assert.AreEqual((SettingsResult.Saved, 2), (end.Result, end.Revision), end.Error);
        Assert.IsTrue(await RetryAsync("the news in the service", async cancellationToken => await vm.Open<IVault>().GetAsync(cancellationToken) is { IsSaved: true } saved ? (true, saved.ProcessId == processId) : (false, false)));
        SettingsRevision version = await vm.Open<ISettings>().GetHistoryAsync(Vault).FirstAsync();
        Assert.AreEqual((2, Vault, "The vault moves."), (version.Revision, version.By, version.Reason));

        // A wrong value changes nothing. When the service cannot use one, a new process has the old values.
        Assert.AreEqual("place", (await vm.Open<IVault>().MoveAsync(new string('x', 41))).Single().Path);
        Assert.AreEqual(processId, (await GetVaultAsync(vm)).ProcessId);
        id = CreateId();
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Open<IVault>().MoveAsync("Cellar", id, "The door is locked."));
        end = await FollowAsync(id);
        Assert.AreEqual(SettingsResult.Undone, end.Result);
        Assert.Contains("The door is locked.", end.Error!);
        vault = await GetVaultAsync(vm);
        Assert.AreNotEqual(processId, vault.ProcessId);
        Assert.AreEqual(("Hall", Hash(First)), (vault.Place, vault.Password));

        // The disk has what is saved.
        await vm.ResetAsync();
        await vm.Console.WaitForAsync("The data of Melody is on ");
        await vm.Console.WaitForAsync("Confirmed active generation");
        vault = await GetVaultAsync(vm);
        Assert.AreEqual(("me", "Hall", Hash(First)), (vault.Account, vault.Place, vault.Password));

        Task<SettingsChange> FollowAsync(string id) => RetryAsync("the end of the change", async cancellationToken =>
        {
            SettingsChange? last = null;
            await foreach (SettingsChange change in vm.Open<ISettings>().WatchChangeAsync(id, cancellationToken)) last = change;
            return (last is { Result: not SettingsResult.Running }, last!);
        });
    }

    /// <summary>Starts a machine whose vault runs. Only a service that runs can try other settings, and this one starts with the first call.</summary>
    private async Task<MelodyVm> StartAsync(VmDisk disk, bool isLong = false)
    {
        MelodyVm vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk, IsLongTest = isLong });
        try
        {
            await GetVaultAsync(vm);
            return vm;
        }
        catch
        {
            await vm.DisposeAsync();
            throw;
        }
    }

    private static string CreateId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private static void AssertHasNoPassword(string where, string text)
    {
        // A part would be a leak too, and a long line can be cut.
        foreach (string password in (string[])[First, Second, Home, Refused]) Assert.DoesNotContain(password[^8..], text, $"A password is in {where}.");
    }

    /// <summary>Checks what the tools have left in the folder of the user.</summary>
    private static void AssertPcHasNoPassword()
    {
        string[] files = Directory.GetFiles(VmTestFolder.Current.Home, "*", SearchOption.AllDirectories);
        Assert.IsNotEmpty(files);
        foreach (string file in files) AssertHasNoPassword(file, Encoding.Latin1.GetString(File.ReadAllBytes(file)));
    }

    /// <summary>Runs a command of <c>melody</c> as a program does.</summary>
    /// <returns>All that it has written.</returns>
    private async Task<string> RunAsync(params string[] arguments)
    {
        using Process process = MelodyPackages.CreateDotnet(VmTestFolder.Current.Path, ["exec", BuiltService.GetTool(), .. arguments]);
        process.StartInfo.Environment[MelodyHome.Variable] = VmTestFolder.Current.Home;
        process.Start();
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.CancellationToken), error = process.StandardError.ReadToEndAsync(TestContext.CancellationToken);
        await WaitForExitAsync(process, $"melody {string.Join(' ', arguments)}");
        Assert.AreEqual(0, process.ExitCode, await error);
        return $"{await output}\n{await error}";
    }

    /// <summary>Runs a command of <c>melody</c> at a terminal, with a person who answers its questions.</summary>
    /// <returns>The exit code, and all that the terminal has shown.</returns>
    private async Task<(int ExitCode, string Text)> RunAtTerminalAsync(string[] arguments, params (string Question, string Answer)[] answers)
    {
        // The two programs have the same name and other options.
        string[] command = ["dotnet", "exec", BuiltService.GetTool(), .. arguments];
        using Process process = MelodyPackages.CreateDotnet(VmTestFolder.Current.Path, OperatingSystem.IsMacOS() ? ["-q", "/dev/null", .. command] : ["-qec", string.Join(' ', command.Select(static part => $"'{part}'")), "/dev/null"]);
        process.StartInfo.FileName = "script";
        process.StartInfo.Environment[MelodyHome.Variable] = VmTestFolder.Current.Home;
        process.Start();
        var text = new StringBuilder();
        Task reading = ReadAsync();
        try
        {
            foreach ((string question, string answer) in answers)
            {
                await RetryAsync($"the question '{question}'", _ =>
                {
                    string shown = GetText();
                    Assert.IsFalse(process.HasExited && !shown.Contains(question), shown);
                    return Task.FromResult((shown.Contains(question), shown));
                });
                await process.StandardInput.WriteAsync($"{answer}\r");
                await process.StandardInput.FlushAsync(TestContext.CancellationToken);
            }
            await WaitForExitAsync(process, $"melody {string.Join(' ', arguments)}");
            await reading;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            TestContext.WriteLine(GetText());
        }
        return (process.ExitCode, GetText());

        async Task ReadAsync()
        {
            char[] buffer = new char[1024];
            while (await process.StandardOutput.ReadAsync(buffer, TestContext.CancellationToken) is > 0 and var count)
            {
                lock (text) text.Append(buffer, 0, count);
            }
        }

        string GetText()
        {
            lock (text) return text.ToString();
        }
    }
}
