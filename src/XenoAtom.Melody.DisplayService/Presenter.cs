// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;

namespace XenoAtom.Melody.DisplayService;

/// <summary>Shows the surface in front on the screen of the card, one picture after the other. Without something new, it only waits.</summary>
internal sealed class Presenter(ServiceContext context, SurfaceStack<Surface> stack)
{
    private readonly Signal _changed = new();
    private bool _isOld = true;
    private bool _wantsNoCard;
    private DisplayCard? _next;
    private string? _error;
    private AppImage? _shown;
    private FramePlan _plan;
    private long _lastChange = context.Time.GetTimestamp();
    private TaskCompletionSource? _cardIsNext;

    /// <summary>Gets the card. It changes only between two pictures.</summary>
    internal DisplayCard? Card { get; private set; }

    /// <summary>Gets what says where the pointer is.</summary>
    internal required Func<(int X, int Y)?> GetPointer { get; init; }

    /// <summary>Gets what is called when <see cref="Card"/> or its screen can be another one.</summary>
    internal required Action OnCardChanged { get; init; }

    /// <summary>Gets for how long nothing new was shown. It is zero while something waits to be shown.</summary>
    internal TimeSpan QuietTime => Card?.Screen is not null && (_isOld || stack.Front?.HasNewImage == true) ? TimeSpan.Zero : context.Time.GetElapsedTime(_lastChange);

    /// <summary>Tells that the surface in front has a new image.</summary>
    internal void OnImage() => _changed.Set();

    /// <summary>Tells that the picture is not right anymore, because of another surface, another screen or the pointer.</summary>
    internal void Refresh()
    {
        _isOld = true;
        _changed.Set();
    }

    /// <summary>Uses a card from the next picture on, with the monitor that it has now.</summary>
    /// <returns>A task that ends when it does, and when the card of before is closed.</returns>
    internal Task UseAsync(DisplayCard? card)
    {
        _next = card;
        _wantsNoCard = card is null;
        _cardIsNext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _changed.Set();
        return _cardIsNext.Task;
    }

    internal async Task RunAsync(CancellationToken stopping)
    {
        while (true)
        {
            if (_next is not null || _wantsNoCard) ChangeCard();
            if (!await TryShowAsync(stopping)) await _changed.WaitAsync(stopping);
        }
    }

    /// <summary>Shows the next picture, if there is something new.</summary>
    private async Task<bool> TryShowAsync(CancellationToken stopping)
    {
        if (Card is not { Screen: { } screen } card) return false;
        Surface? front = stack.Front;

        // The app that was in front before a crash is not back yet. Its old picture is still there.
        if (stack.IsWaiting) return false;

        AppImage? previous = null;
        bool isNew = front?.HasNewImage == true;
        if (!isNew && !_isOld) return false;
        _isOld = false;
        if (isNew) previous = front!.Images.TakeNext();
        AppImage? image = front?.Images.Current;
        if (front is not null && image is null)
        {
            // The app has replaced its images before the first one was shown.
            _isOld = true;
            return false;
        }

        image?.Use();
        try
        {
            FramePlan plan = await card.ShowAsync(image, card.DrawsPointer ? GetPointer() : null);
            if (plan != _plan) context.Log.Info($"The way to the screen: {plan.Way}. {plan.Reason}");
            _plan = plan;
            _error = null;
            TimeSpan? time = null;
            if (plan.Way != FrameWay.None)
            {
                time = await card.WaitUntilShownAsync(stopping);
                if (time is null) context.Log.Warn("The card did not say that the screen shows the picture.");
                (_shown, image) = (image, _shown);
            }
            _lastChange = context.Time.GetTimestamp();
            if (isNew && plan.Way != FrameWay.None) front!.Notify(new SurfaceEvent(Shown: new ShownImage(_shown!.Number, time ?? TimeSpan.Zero, GetRefreshTime(screen))));
        }
        catch (JsonRpcException exception)
        {
            // Without this surface, the next picture is another one.
            front!.End(exception);
        }
        catch (Exception exception) when (exception is InvalidOperationException or LinuxException)
        {
            // The next picture tries it again. Without one, only another monitor or card helps.
            if (_error != exception.Message) context.Log.Error(exception, "The card does not show the picture.");
            _error = exception.Message;
        }
        finally
        {
            // Either the picture of before, which is not on the screen anymore, or this one, which never was.
            image?.EndUse();
            previous?.EndUse();
        }
        return true;
    }

    private void ChangeCard()
    {
        DisplayCard? previous = Card;
        Card = _next;
        _next = null;
        _wantsNoCard = false;
        _isOld = true;
        if (previous != Card)
        {
            _shown?.EndUse();
            _shown = null;
        }
        Card?.UpdateScreen();
        OnCardChanged();

        // The images that only this card knows have ended now, so nothing of them stays in it.
        if (previous != Card) previous?.Dispose();
        _cardIsNext!.TrySetResult();
    }

    internal static TimeSpan GetRefreshTime(ScreenInfo screen) => screen.RefreshRate > 0 ? TimeSpan.FromSeconds(1 / screen.RefreshRate) : TimeSpan.Zero;

    /// <summary>Wakes one waiter. Several signals before it waits count as one.</summary>
    private sealed class Signal
    {
        private TaskCompletionSource? _waiter;
        private bool _isSet;

        internal void Set()
        {
            _isSet = true;
            _waiter?.TrySetResult();
        }

        internal async Task WaitAsync(CancellationToken cancellationToken)
        {
            if (!_isSet)
            {
                _waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await _waiter.Task.WaitAsync(cancellationToken);
                _waiter = null;
            }
            _isSet = false;
        }
    }
}
