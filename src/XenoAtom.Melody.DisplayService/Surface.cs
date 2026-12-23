// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Surfaces;

namespace XenoAtom.Melody.DisplayService;

/// <summary>A surface of an app. It ends with its connection, or when the app does something that the display cannot accept.</summary>
internal sealed class Surface(DisplayService display, int id, ServiceCaller owner, string title, SurfaceImages images) : ISurface
{
    /// <summary>How many calls of <see cref="PresentAsync"/> can wait at the same time. Each one has the fence of the app and one of its buffer, also when its image has lost its place meanwhile.</summary>
    private const int MaxWaitingCalls = 16;

    private readonly SurfaceEventQueue _events = new();
    private JsonRpcConnection? _connection;
    private JsonRpcException? _reason;
    private int _waitingCalls;
    private bool _isAttaching;
    private bool _hasEnded;

    /// <summary>Gets the number for <see cref="IDisplay.CaptureAsync"/>.</summary>
    internal int Id => id;

    /// <summary>Gets the id of the app.</summary>
    internal string App => owner.Component;

    internal string Title => title;

    internal SurfaceImages Images => images;

    internal bool HasEnded => _hasEnded;

    /// <summary>Gets whether an image is on its way that the screen has not shown yet.</summary>
    internal bool HasNewImage => images.Next is not null;

    public async Task<int> AttachImagesAsync(SurfaceImage[] added, CancellationToken cancellationToken)
    {
        AppImage[] accepted = images.Table.Check(owner.User, added);
        try
        {
            BeginCall();
            if (_isAttaching) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The images of the call before are not attached yet.");
            _isAttaching = true;
            try
            {
                await display.PrepareAsync(accepted, cancellationToken);
            }
            finally
            {
                _isAttaching = false;
            }
            BeginCall();
        }
        catch
        {
            foreach (AppImage image in accepted) image.Detach();
            throw;
        }
        int first = images.Attach(accepted);
        display.OnImagesChanged(this);
        return first;
    }

    public async Task PresentAsync(int image, OwnedFd? rendered, CancellationToken cancellationToken)
    {
        using (rendered)
        {
            if (_hasEnded) return;
            BeginCall();
            if (_waitingCalls >= MaxWaitingCalls)
            {
                End(new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"The surface already waits for {MaxWaitingCalls} images that are not finished."));
                return;
            }
            WaitingImage? waiting;
            try
            {
                waiting = images.Present(image);
            }
            catch (ArgumentOutOfRangeException)
            {
                End(new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The surface never had an image {image}."));
                return;
            }
            if (waiting is null) return;

            // When this image has waited before, it has lost its place, and the one behind it can be the next.
            display.OnImagesChanged(this);
            _waitingCalls++;
            try
            {
                // The connection waits for this call before it ends the surface, so an app that leaves has to end it.
                using var end = CancellationTokenSource.CreateLinkedTokenSource(waiting.Dropped, cancellationToken);
                await display.WaitUntilFinishedAsync(waiting.Image, rendered, end.Token);
            }
            catch (Exception) when (waiting.Dropped.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                // Nobody wants to see the image anymore. Its memory can be closed already, and then even a good wait fails.
                return;
            }
            catch (InvalidOperationException exception)
            {
                End(new JsonRpcException(JsonRpcErrorCodes.InvalidParams, exception.Message));
                return;
            }
            catch (LinuxException exception)
            {
                // The images behind it would wait for ever.
                End(new JsonRpcException(JsonRpcErrorCodes.Unavailable, $"The display cannot wait for the image {image}: {exception.Error}. Create the surface again."));
                return;
            }
            finally
            {
                _waitingCalls--;
            }

            waiting.IsReady = true;
            display.OnImagesChanged(this);
        }
    }

    public IAsyncEnumerable<SurfaceEvent> ReadEventsAsync(CancellationToken cancellationToken)
    {
        BeginCall();
        return _events.ReadAsync(cancellationToken);
    }

    /// <summary>Tells the app what has happened.</summary>
    internal void Notify(SurfaceEvent happened)
    {
        if (!_hasEnded && !_events.TryAdd(happened)) End(new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"The app has not read {SurfaceEventQueue.Limit} events of its surface."));
    }

    /// <summary>Ends the surface. The app gets the reason.</summary>
    internal void End(JsonRpcException reason)
    {
        if (_hasEnded) return;
        _reason = reason;
        Release();
        display.Log.Info($"The surface {id} of {App} ends: {reason.Message}");

        // Before its first call, the app has not used the connection, so it gets the reason with that call.
        if (_connection is not null) _ = _connection.CloseAsync(reason);
    }

    /// <summary>The connection has ended.</summary>
    public ValueTask DisposeAsync()
    {
        Release();
        return ValueTask.CompletedTask;
    }

    private void BeginCall()
    {
        _connection ??= JsonRpcConnection.Current;
        if (_hasEnded) throw _reason ?? new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The surface has ended.");
    }

    private void Release()
    {
        if (_hasEnded) return;
        _hasEnded = true;
        display.Remove(this);
        images.Dispose();
    }
}
