// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Generated;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>Objects that a service returns, in a test machine and over real sockets.</summary>
[TestClass]
[DoNotParallelize] // The service tells in a static property what it has left open.
public sealed class ObjectTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly FakeOtherLibrary _other = new();

    [TestMethod]
    public async Task Object_LivesAsLongAsItsClient()
    {
        await using TestMachine machine = await TestMachine.StartAsync<LibraryService>(_other);
        await VerifyAsync(machine.Open<ILibrary>(), "test 1000 True");
    }

    [TestMethod]
    public async Task Object_OverRealSockets()
    {
        LinuxOnly.Require();
        await using (_ = new Machine(_other)) { }
        string[] descriptors = LinuxOnly.GetDescriptors();
        await using (var machine = new Machine(_other))
        {
            await machine.StartAsync();
            await VerifyAsync(machine.Connect<ILibrary>("test.library", maxAttachments: 16), "sample.app 1000 True");
        }

        // The threads of the loops close their descriptors after the last callback.
        string[] left = [];
        for (int i = 0; i < 100; i++)
        {
            left = [.. LinuxOnly.GetDescriptors().Except(descriptors)];
            if (left.Length == 0) return;
            await Task.Delay(20);
        }
        Assert.Fail($"These descriptors are still open: {string.Join(", ", left)}");
    }

    private async Task VerifyAsync(ILibrary library, string caller)
    {
        await using IAsyncEnumerator<string> open = library.WatchOpenAsync().GetAsyncEnumerator();
        IBook first = await library.OpenAsync("Momo").WaitAsync(s_timeout), second = await library.OpenAsync("Emil").WaitAsync(s_timeout);
        await WaitForOpenAsync(open, "Momo, Emil");

        // Each one is an instance of its own.
        await first.WriteAsync("one ");
        await second.WriteAsync("two");
        using (OwnedFd file = CounterService.CreateFile("file", 1234)) await first.WriteNameAsync(file).WaitAsync(s_timeout);
        Assert.AreEqual(OperatingSystem.IsLinux() ? "one memfd:file (deleted)" : "one 1234", await first.ReadAsync().WaitAsync(s_timeout));
        Assert.AreEqual("two", await second.ReadAsync().WaitAsync(s_timeout));
        Assert.AreEqual(caller, await first.DescribeAsync().WaitAsync(s_timeout));

        // The service is a client of another object.
        Assert.AreEqual("the other Emil", await second.ReadOtherAsync().WaitAsync(s_timeout));
        await _other.Closed.Task.WaitAsync(s_timeout);

        await first.DisposeAsync();
        await WaitForOpenAsync(open, "Emil");
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => first.ReadAsync().WaitAsync(s_timeout))).Code);
        Assert.AreEqual("two", await second.ReadAsync().WaitAsync(s_timeout));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => library.OpenAsync("").WaitAsync(s_timeout))).Code);
    }

    [TestMethod]
    public async Task Permission_OfAMethodOfAnObject()
    {
        await using TestMachine machine = await TestMachine.StartAsync<LibraryService>();
        await using IBook visitor = await machine.Open<ILibrary>([]).OpenAsync("Momo");
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => visitor.BurnAsync());
        Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
        Assert.AreEqual("test.library/burn", exception.Permission);

        // A client of the test has all permissions, and the service ends the object with a reason.
        await using IBook book = await machine.Open<ILibrary>().OpenAsync("Emil");
        try
        {
            await book.BurnAsync();
        }
        catch (JsonRpcException)
        {
            // The end can be faster than the answer.
        }
        exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => book.ReadAsync());
        Assert.AreEqual(7, exception.Code);
        Assert.AreEqual("Emil is burned.", exception.Message);
        Assert.AreEqual("", await visitor.ReadAsync());
    }

    [TestMethod]
    public async Task ManyObjectsOfOneClient_LeaveTheServiceToOthers()
    {
        LinuxOnly.Require();
        await using var machine = new Machine(new FakeOtherLibrary());
        await machine.StartAsync();
        ILibrary library = machine.Connect<ILibrary>("test.library", maxAttachments: 1);
        (ILibrary others, OwnedFd end) = machine.CreateClient<ILibrary>(maxAttachments: 1);
        await machine.AcceptAsync("test.library", 1, end, user: 1001).WaitAsync(s_timeout);
        IBook other = await others.OpenAsync("of another client").WaitAsync(s_timeout);
        var books = new List<IBook>();
        for (int i = 0; i < 60; i++) books.Add(await library.OpenAsync($"{i}").WaitAsync(s_timeout));

        // Each object has a connection of its own. All calls are there before the service goes on, and the one of the other client is the last.
        Task<int> count = Task.FromResult(0);
        machine.Loop.Send(_ =>
        {
            foreach (IBook book in books) _ = book.WriteAsync(LibraryService.Slowly);
            count = other.CountSlowAsync();
        }, null);
        Assert.IsInRange(0, 3, await count.WaitAsync(s_timeout));
        while (await other.CountSlowAsync().WaitAsync(s_timeout) != books.Count) await Task.Delay(5);
    }

    [TestMethod]
    public async Task Restart_EndsTheObjectsAndNotTheContract()
    {
        await using TestMachine machine = await TestMachine.StartAsync<LibraryService>();
        ILibrary library = machine.Open<ILibrary>();
        IBook book = await library.OpenAsync("Momo");
        await book.WriteAsync("lost");
        Assert.AreEqual("lost", await book.ReadAsync());

        await machine.RestartAsync();

        // The object never moves to the new process, which does not know it.
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => book.ReadAsync().WaitAsync(s_timeout))).Code);
        await book.DisposeAsync();
        await using IBook next = await library.OpenAsync("Momo");
        Assert.AreEqual("", await next.ReadAsync());
        await using IAsyncEnumerator<string> open = library.WatchOpenAsync().GetAsyncEnumerator();
        await WaitForOpenAsync(open, "Momo");
    }

    [TestMethod]
    public async Task Stop_DisposesTheObjectsBeforeTheService()
    {
        LibraryService.OpenAtTheEnd = null;
        await using TestMachine machine = await TestMachine.StartAsync<LibraryService>();
        IBook book = await machine.Open<ILibrary>().OpenAsync("Momo");
        await machine.StopAsync();
        Assert.AreEqual("", LibraryService.OpenAtTheEnd);
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => book.ReadAsync().WaitAsync(s_timeout))).Code);
    }

    [TestMethod]
    public async Task TooManyObjectsOfOneClient_AreRefused()
    {
        await using TestMachine machine = await TestMachine.StartAsync<LibraryService>();
        ILibrary library = machine.Open<ILibrary>();
        var books = new List<IBook>();
        for (int i = 0; i < 64; i++) books.Add(await library.OpenAsync($"{i}"));
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => library.OpenAsync("one more"))).Code);

        // Another client is not concerned.
        await using IBook book = await machine.Open<ILibrary>().OpenAsync("Momo");
        Assert.AreEqual("", await book.ReadAsync());
        foreach (IBook item in books) await item.DisposeAsync();
    }

    /// <summary>The 64 objects of one connection are no limit for a client that opens another one.</summary>
    [TestMethod]
    public async Task TooManyConnectionsAndObjectsOfOneClient_AreRefused()
    {
        LinuxOnly.Require();
        await using var machine = new Machine(_other, maxConnectionsOfClient: 10);
        await machine.StartAsync();
        ILibrary[] libraries = [machine.Connect<ILibrary>("test.library", maxAttachments: 1), machine.Connect<ILibrary>("test.library", maxAttachments: 1)];
        await using IAsyncEnumerator<string> open = libraries[0].WatchOpenAsync().GetAsyncEnumerator();
        var books = new List<IBook>();
        for (int i = 0; i < 8; i++) books.Add(await libraries[i % 2].OpenAsync($"{i}").WaitAsync(s_timeout));
        string titles = string.Join(", ", Enumerable.Range(0, 8));
        await WaitForOpenAsync(open, titles);

        // The service has already created the object, and gets it back. The connection goes on.
        foreach (ILibrary library in libraries) await AssertRefusedAsync(library.OpenAsync("one more"));
        Assert.AreEqual(titles, await GetOpenAsync(libraries[1]));
        await AssertRefusedAsync(machine.Connect<ILibrary>("test.library", maxAttachments: 1).OpenAsync("on one more connection"));

        // Another client is not concerned.
        (ILibrary others, OwnedFd end) = machine.CreateClient<ILibrary>(maxAttachments: 1);
        await machine.AcceptAsync("test.library", 1, end, user: 1001).WaitAsync(s_timeout);
        await using (IBook other = await others.OpenAsync("of another client").WaitAsync(s_timeout)) Assert.AreEqual("", await other.ReadAsync().WaitAsync(s_timeout));

        // Each end makes room for the next one. The service has closed the connection before it tells that the book is closed.
        for (int i = 0; i < 20; i++)
        {
            await books[0].DisposeAsync();
            books.RemoveAt(0);
            while (await TryOpenAsync($"again {i}") is not { } book) await Task.Delay(5);
        }
        await AssertRefusedAsync(libraries[0].OpenAsync("one more"));

        async Task<IBook?> TryOpenAsync(string title)
        {
            try
            {
                books.Add(await libraries[1].OpenAsync(title).WaitAsync(s_timeout));
                return books[^1];
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Exhausted)
            {
                return null;
            }
        }

        static async Task AssertRefusedAsync(Task<IBook> opening)
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => opening.WaitAsync(s_timeout));
            Assert.AreEqual(JsonRpcErrorCodes.Exhausted, exception.Code);
            Assert.StartsWith("This client has 10 connections and objects of the service", exception.Message);
        }

        static async Task<string> GetOpenAsync(ILibrary library)
        {
            await using IAsyncEnumerator<string> open = library.WatchOpenAsync().GetAsyncEnumerator();
            Assert.IsTrue(await open.MoveNextAsync().AsTask().WaitAsync(s_timeout));
            return open.Current;
        }
    }

    private static async Task WaitForOpenAsync(IAsyncEnumerator<string> open, string titles)
    {
        do Assert.IsTrue(await open.MoveNextAsync().AsTask().WaitAsync(s_timeout));
        while (open.Current != titles);
    }

    /// <summary>The library over real sockets.</summary>
    private sealed class Machine : TestSystem
    {
        private readonly ServiceLoop _serviceLoop = ServiceLoop.Start("test.library");
        private readonly ServiceHost _host;

        internal Machine(IOtherLibrary other, int maxConnectionsOfClient = ServicePlatform.MaxConnectionsOfClient)
        {
            var platform = new MachinePlatform();
            _host = new ServiceHost(MelodyServiceInfo<LibraryService>.Info, _serviceLoop, platform.CreateTransport(_serviceLoop, TakeOther(), 16), platform) { MaxConnectionsOfClient = maxConnectionsOfClient };
            _host.Start();
            Provide("test.other", other, maxAttachments: 1);
        }

        internal ServiceLoop Loop => _serviceLoop;

        internal Task StartAsync() => Process.StartAsync(new Control.StartInfo("test.library", "1.0.0", IsDevelopment: true, StateDirectory: null, Contracts, []), default).WaitAsync(s_timeout);

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await _host.Ended.WaitAsync(s_timeout);
            _serviceLoop.Stop();
            await _serviceLoop.Ended.WaitAsync(s_timeout);
        }
    }
}
