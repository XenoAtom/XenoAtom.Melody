// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>A contract whose methods return objects.</summary>
[MelodyContract("test.library", 1, Json = typeof(CounterJson), MaxAttachments = 1)]
public interface ILibrary
{
    Task<IBook> OpenAsync(string title, CancellationToken cancellationToken = default);

    /// <summary>Gives the books that are open.</summary>
    [Idempotent]
    IAsyncEnumerable<string> WatchOpenAsync(CancellationToken cancellationToken = default);
}

/// <summary>An open book.</summary>
[MelodyObject]
public interface IBook : IAsyncDisposable
{
    [OneWay]
    Task WriteAsync(string text, CancellationToken cancellationToken = default);

    Task<string> ReadAsync(CancellationToken cancellationToken = default);

    /// <summary>Counts what was written slowly, into all books.</summary>
    Task<int> CountSlowAsync(CancellationToken cancellationToken = default);

    /// <summary>Writes the name of a file, or the number of its descriptor on Windows.</summary>
    Task WriteNameAsync(OwnedFd file, CancellationToken cancellationToken = default);

    [RequiresPermission("burn", PermissionLevel.Restricted)]
    Task BurnAsync(CancellationToken cancellationToken = default);

    /// <summary>Tells who calls, and on which thread.</summary>
    Task<string> DescribeAsync(CancellationToken cancellationToken = default);

    /// <summary>Opens the book of the same name in another library.</summary>
    Task<string> ReadOtherAsync(CancellationToken cancellationToken = default);
}

[MelodyService("test.library")]
internal sealed class LibraryService(ServiceContext context, IOtherLibrary? other) : ILibrary, IDisposable
{
    private readonly Watched<string> _open = new("");
    private readonly List<string> _titles = [];
    private int _slowCount;

    /// <summary>Gets what the last service of a test has left open when it stopped.</summary>
    internal static string? OpenAtTheEnd { get; set; }

    /// <summary>What a test writes into a book when the call has to take 3 ms.</summary>
    internal const string Slowly = "slowly";

    public Task<IBook> OpenAsync(string title, CancellationToken cancellationToken)
    {
        if (title == "") throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "There is no book without a title.");
        _titles.Add(title);
        _open.Value = string.Join(", ", _titles);
        return Task.FromResult<IBook>(new Book(this, title));
    }

    public IAsyncEnumerable<string> WatchOpenAsync(CancellationToken cancellationToken) => _open.WatchAsync(cancellationToken);

    public void Dispose() => OpenAtTheEnd = _open.Value;

    private sealed class Book(LibraryService library, string title) : IBook
    {
        private readonly ServiceContext _context = library.Context;
        private string _text = "";

        public Task WriteAsync(string text, CancellationToken cancellationToken)
        {
            if (text == Slowly)
            {
                Thread.Sleep(3);
                library._slowCount++;
            }
            _text += text;
            return Task.CompletedTask;
        }

        public Task<string> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(_text);

        public Task<int> CountSlowAsync(CancellationToken cancellationToken) => Task.FromResult(library._slowCount);

        public Task WriteNameAsync(OwnedFd file, CancellationToken cancellationToken)
        {
            using (file) _text += CounterService.GetName(file);
            return Task.CompletedTask;
        }

        public Task BurnAsync(CancellationToken cancellationToken)
        {
            _ = JsonRpcConnection.Current!.CloseAsync(new JsonRpcException(7, $"{title} is burned."));
            return Task.CompletedTask;
        }

        public Task<string> DescribeAsync(CancellationToken cancellationToken) => Task.FromResult($"{ServiceCaller.Current.Component} {ServiceCaller.Current.User} {_context.Loop.IsCurrent}");

        public async Task<string> ReadOtherAsync(CancellationToken cancellationToken)
        {
            await using IOtherBook book = await library.Other!.OpenAsync(title, cancellationToken);
            return await book.ReadAsync(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            library._titles.Remove(title);
            library._open.Value = string.Join(", ", library._titles);
            return ValueTask.CompletedTask;
        }
    }

    private ServiceContext Context => context;

    private IOtherLibrary? Other => other;
}

/// <summary>What the library uses: another service that returns objects.</summary>
[MelodyContract("test.other", 1, Json = typeof(CounterJson), MaxAttachments = 1)]
public interface IOtherLibrary
{
    Task<IOtherBook> OpenAsync(string title, CancellationToken cancellationToken = default);
}

[MelodyObject]
public interface IOtherBook : IAsyncDisposable
{
    Task<string> ReadAsync(CancellationToken cancellationToken = default);
}

internal sealed class FakeOtherLibrary : IOtherLibrary
{
    /// <summary>Gets the end of the last book.</summary>
    internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<IOtherBook> OpenAsync(string title, CancellationToken cancellationToken) => Task.FromResult<IOtherBook>(new Book(this, title));

    private sealed class Book(FakeOtherLibrary library, string title) : IOtherBook
    {
        public Task<string> ReadAsync(CancellationToken cancellationToken) => Task.FromResult($"the other {title}");

        public ValueTask DisposeAsync()
        {
            library.Closed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
