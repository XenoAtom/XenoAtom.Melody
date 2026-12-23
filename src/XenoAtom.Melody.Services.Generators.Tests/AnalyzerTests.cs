// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services.Generators.Tests;

[TestClass]
public sealed class AnalyzerTests
{
    /// <summary>A service around some code of a method.</summary>
    private static string InService(string code, string attributes = "") => $$"""
        using Contracts;
        [MelodyService("sample.clock")] {{attributes}}
        class ClockService(ServiceContext context, INetwork network) : IClock
        {
            public async Task<string> GetAsync(CancellationToken cancellationToken)
            {
                await network.ConnectAsync(cancellationToken);
                {{code}}
                return context.Id;
            }
        }
        """;

    [TestMethod]
    public async Task GoodService_HasNoMistake()
    {
        Assert.IsEmpty(await Compiler.AnalyzeAsync(InService("""
            await Task.Delay(1, cancellationToken);
            await context.SetConditionAsync("clock.synchronized", true, cancellationToken);
            await context.Melody.Open<INetwork>().ConnectAsync(cancellationToken);
            await Task.Run(() => Thread.Sleep(1));
            new Thread(() => Task.Delay(1).Wait()).Start();
            """, """[SetsCondition("clock.synchronized")] [WaitFor("disk.ready")]""")));
    }

    [TestMethod]
    public async Task MEL001_TwoServices()
    {
        const string Code = """[MelodyService("a.b")] class First; [MelodyService("a.c")] class Second;""";
        (string id, string code, string message) = Assert.ContainsSingle(await Compiler.AnalyzeAsync(Code));
        Assert.AreEqual("MEL001", id);
        Assert.AreEqual("Second", code);
        Assert.AreEqual("'Second' is a second service in this project. A project is one process with one service: move it to a project of its own.", message);
        Assert.IsEmpty(await Compiler.AnalyzeAsync(Code, isService: false));
    }

    [TestMethod]
    [DataRow("string name", "string")]
    [DataRow("IServiceProvider services", "System.IServiceProvider")]
    [DataRow("Func<Contracts.INetwork> network", "System.Func<Contracts.INetwork>")]
    [DataRow("in ServiceContext context", "XenoAtom.Melody.Services.ServiceContext")]
    [DataRow("Contracts.IConnection connection", "Contracts.IConnection", DisplayName = "An object, which only a method can return")]
    public async Task MEL002_WrongParameter(string parameter, string type)
    {
        (string id, string code, string message) = Assert.ContainsSingle(await Compiler.AnalyzeAsync($$"""[MelodyService("a.b")] class S { public S({{parameter}}) { } }"""));
        Assert.AreEqual("MEL002", id);
        string name = parameter.Split(' ')[^1];
        Assert.AreEqual(name, code);
        Assert.AreEqual($"The service cannot get the parameter '{name}' of the type '{type}'. A parameter is a ServiceContext, a TimeProvider, a MelodyClient, or an interface with a [MelodyContract].", message);
    }

    [TestMethod]
    [DataRow("_ = Task.FromResult(1).Result;", "Task.FromResult(1).Result")]
    [DataRow("_ = new ValueTask<int>(1).Result;", "new ValueTask<int>(1).Result")]
    [DataRow("Task.Delay(1).Wait();", "Task.Delay(1).Wait()")]
    [DataRow("Task.Delay(1).Wait(100);", "Task.Delay(1).Wait(100)")]
    [DataRow("Task.Delay(1).GetAwaiter().GetResult();", "Task.Delay(1).GetAwaiter().GetResult()")]
    [DataRow("_ = Task.FromResult(1).GetAwaiter().GetResult();", "Task.FromResult(1).GetAwaiter().GetResult()")]
    [DataRow("Task.Delay(1).ConfigureAwait(false).GetAwaiter().GetResult();", "Task.Delay(1).ConfigureAwait(false).GetAwaiter().GetResult()")]
    [DataRow("Thread.Sleep(1);", "Thread.Sleep(1)")]
    [DataRow("Task.WaitAll(Task.Delay(1));", "Task.WaitAll(Task.Delay(1))")]
    [DataRow("Task.WaitAny(Task.Delay(1));", "Task.WaitAny(Task.Delay(1))")]
    [DataRow("new SemaphoreSlim(1).Wait();", "new SemaphoreSlim(1).Wait()")]
    [DataRow("context.RunInBackground(_ => { Thread.Sleep(1); return Task.CompletedTask; });", "Thread.Sleep(1)")]
    public async Task MEL003_Blocks(string statement, string marked)
    {
        (string id, string code, string message) = Assert.ContainsSingle(await Compiler.AnalyzeAsync(InService(statement)));
        Assert.AreEqual("MEL003", id);
        Assert.AreEqual(marked, code);
        StringAssert.Contains(message, "blocks the only thread of the service");
        Assert.IsEmpty(await Compiler.AnalyzeAsync(InService(statement), isService: false));
    }

    [TestMethod]
    public async Task MEL003_MainThread_MayBlock() =>
        Assert.IsEmpty(await Compiler.AnalyzeAsync("""[MelodyService("a.b")] class S { static void Main(string[] args) => MelodyHost.RunAsync<S>(args).GetAwaiter().GetResult(); }"""));

    [TestMethod]
    [DataRow("Open")]
    [DataRow("OpenIfAvailable")]
    public async Task MEL004_ContractNotInTheConstructor(string method)
    {
        string source = InService($"context.Melody.{method}<IClock2>();");
        Assert.IsEmpty(await Compiler.AnalyzeAsync(source, isService: false));
        (string id, string code, string message) = Assert.ContainsSingle(await Compiler.AnalyzeAsync(source));
        Assert.AreEqual("MEL004", id);
        Assert.AreEqual($"context.Melody.{method}<IClock2>()", code);
        Assert.AreEqual("The service may not open 'IClock2', because it is not a parameter of its constructor. Add the parameter and use it instead of this call.", message);
    }

    [TestMethod]
    public async Task MEL005_ConditionNotDeclared()
    {
        (string id, string code, string message) = Assert.ContainsSingle(await Compiler.AnalyzeAsync(InService("""await context.SetConditionAsync("clock.synchronised", true);""", """[SetsCondition("clock.synchronized")]""")));
        Assert.AreEqual("MEL005", id);
        Assert.AreEqual("\"clock.synchronised\"", code);
        Assert.AreEqual("""The service may not set the condition 'clock.synchronised'. Add [SetsCondition("clock.synchronised")] to its class.""", message);
    }

    [TestMethod]
    [DataRow("""[MelodyService("Clock")] class S;""", "Clock")]
    [DataRow("""[MelodyService("a.b")] [SetsCondition("ready")] class S;""", "ready")]
    [DataRow("""[MelodyService("a.b")] [WaitFor("a..b")] class S;""", "a..b")]
    [DataRow("""[MelodyContract("clock", 1)] interface IBad { Task AAsync(CancellationToken t); }""", "clock")]
    public async Task MEL006_InvalidName(string source, string name)
    {
        (string id, _, string message) = Assert.ContainsSingle(await Compiler.AnalyzeAsync(source));
        Assert.AreEqual("MEL006", id);
        StringAssert.StartsWith(message, $"'{name}' is not a valid name. It needs at least two words separated by dots, such as 'sample.clock'.");
    }

    [TestMethod]
    [DataRow("abstract class S;", "is abstract.")]
    [DataRow("static class S;", "is static.")]
    [DataRow("class S<T>;", "is generic.")]
    [DataRow("class S { private S() { } }", "needs exactly one constructor that is public, internal or protected internal.")]
    [DataRow("class S { private protected S() { } }", "needs exactly one constructor that is public, internal or protected internal.")]
    [DataRow("class S { public S() { } public S(ServiceContext context) { } }", "needs exactly one constructor that is public, internal or protected internal.")]
    [DataRow("file class S;", "is private. The generated code has to create it.")]
    public async Task MEL007_NotAService(string declaration, string reason)
    {
        (string id, string code, string message) = Assert.ContainsSingle(await Compiler.AnalyzeAsync($"""[MelodyService("a.b")] {declaration}"""));
        Assert.AreEqual("MEL007", id);
        Assert.AreEqual("S", code);
        Assert.AreEqual($"'S' cannot be a service, because it {reason}", message);
    }

    [TestMethod]
    [DataRow("time.SetAsync(default)", "time.SetAsync(default)")]
    [DataRow("timer.StopAsync(default)", "timer.StopAsync(default)", "stop", "ITimer.StopAsync", DisplayName = "Of an object")]
    [DataRow("Task.Run(() => time.SetAsync(default))", "time.SetAsync(default)", DisplayName = "In a lambda")]
    [DataRow("((Func<CancellationToken, Task>)time.SetAsync)(default)", "time.SetAsync", DisplayName = "As a delegate")]
    [DataRow("time.GetAsync(default)", null, DisplayName = "Without a permission")]
    [DataRow("Task.FromResult(nameof(time.SetAsync))", null, DisplayName = "Only the name")]
    public async Task MEL008_CallInTheProjectOfTheContract(string call, string? marked, string permission = "set", string method = "ITime.SetAsync")
    {
        string source = $$"""
            [MelodyContract("sample.time", 1)] public interface ITime
            {
                Task GetAsync(CancellationToken cancellationToken);
                [RequiresPermission("set", PermissionLevel.Restricted)] Task SetAsync(CancellationToken cancellationToken);
            }
            [MelodyObject] public interface ITimer : IAsyncDisposable { [RequiresPermission("stop", PermissionLevel.Restricted)] Task StopAsync(CancellationToken cancellationToken); }
            public static class TimeExtensions { public static Task SetNowAsync(this ITime time, ITimer timer) => {{call}}; }
            """;
        (string Id, string Code, string Message)[] mistakes = await Compiler.AnalyzeAsync(source, isService: false);
        if (marked is null)
        {
            Assert.IsEmpty(mistakes);
            return;
        }
        Assert.AreEqual(("MEL008", marked, $"A service that uses this code would not ask for the permission '{permission}' of '{method}', because its build does not see calls in the project of the contract. Move the code to a project of its own."),
            Assert.ContainsSingle(mistakes));

        // A program with its own contract, such as a project of tests, is not a library of a service.
        Assert.IsEmpty(await Compiler.AnalyzeAsync(source + "static class Program { static void Main() { } }", isService: false));
    }
}
