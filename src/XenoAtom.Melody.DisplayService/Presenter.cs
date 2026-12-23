// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.DisplayService;

/// <summary>Shows the surface in front on the screen of the card, one picture after the other. Without something new, it only waits.</summary>
internal sealed class Presenter(ServiceContext context, SurfaceStack<Surface> stack)
{
    /// <summary>How long to wait after a picture that the card did not show, the first time and at most.</summary>
    private static readonly TimeSpan s_firstPause = TimeSpan.FromMilliseconds(100), s_lastPause = TimeSpan.FromSeconds(1.6);

    private readonly Signal _changed = new();
    private bool _isOld = true;
    private bool _isShowing;
    private bool _wantsNoCard;
    private DisplayCard? _next;
    private string? _error;
    private FramePlan _plan;
    private long _lastChange = context.Time.GetTimestamp();
    private TaskCompletionSource? _cardIsNext;

    /// <summary>Gets the card. It changes only between two pictures.</summary>
    internal DisplayCard? Card { get; private set; }

    /// <summary>Gets the image that is on the screen. It is <see langword="null"/> when the screen is black, or shows a picture of the process before.</summary>
    internal AppImage? Shown { get; private set; }

    /// <summary>Gets what says where the pointer is.</summary>
    internal required Func<(int X, int Y)?> GetPointer { get; init; }

    /// <summary>Gets what is called when <see cref="Card"/> or its screen can be another one.</summary>
    internal required Action OnCardChanged { get; init; }

    /// <summary>Gets what is called when the screen shows a surface, or none. The surface can have ended while its picture was on the way.</summary>
    internal required Action<Surface?> OnShown { get; init; }

    /// <summary>Gets for how long nothing new was shown. It is zero while something waits to be shown, or is on its way to the screen.</summary>
    internal TimeSpan QuietTime => Card?.Screen is not null && (_isOld || _isShowing || stack.Front?.HasNewImage == true) ? TimeSpan.Zero : context.Time.GetElapsedTime(_lastChange);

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
        TimeSpan pause = s_firstPause;
        while (true)
        {
            if (_next is not null || _wantsNoCard) ChangeCard();
            if (!HasNewPicture)
            {
                await _changed.WaitAsync(stopping);
            }
            else if (await ShowAsync(Card!, stopping))
            {
                pause = s_firstPause;
            }
            else
            {
                // It also holds back an app that draws all the time, because the refresh of the screen does not do it now.
                await Task.Delay(pause, context.Time, stopping);
                if (pause < s_lastPause) pause *= 2;
            }
        }
    }

    /// <summary>Gets whether the screen has to show something else than now. While the app that was in front before a crash is not back, its old picture stays.</summary>
    private bool HasNewPicture => Card?.Screen is not null && !stack.IsWaiting && (_isOld || stack.Front?.HasNewImage == true);

    /// <summary>Shows the next picture.</summary>
    /// <returns><see langword="false"/> if the card has failed. Then the picture is still to be shown.</returns>
    private async Task<bool> ShowAsync(DisplayCard card, CancellationToken stopping)
    {
        ScreenInfo screen = card.Screen!;
        Surface? front = stack.Front;

        // An image that the screen did not show has its turn again before the next one.
        bool isNext = front is { HasNewImage: true, Images: { Current: null } or { IsCurrentKnown: true } };
        AppImage? previous = isNext ? front!.Images.TakeNext() : null, image = front?.Images.Current;
        (_isOld, _isShowing) = (false, true);
        image?.Use();
        try
        {
            FramePlan plan = await card.ShowAsync(image, card.DrawsPointer ? GetPointer() : null);
            if (plan.Way == FrameWay.None) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, plan.Reason);
            if (plan != _plan) context.Log.Info($"The way to the screen: {plan.ToString()}");
            _plan = plan;
            TimeSpan time = await card.WaitUntilShownAsync(stopping);
            _error = null;
            (Shown, image) = (image, Shown);
            _lastChange = context.Time.GetTimestamp();
            OnShown(front);
            if (front is null) return true;
            front.Way = plan;
            if (front.Images.IsCurrentKnown) return true;
            front.Images.IsCurrentKnown = true;
            front.OnShown(new ShownImage(Shown!.Number, time, GetRefreshTime(screen)));
        }
        catch (JsonRpcException exception)
        {
            // Without this surface, the next picture is another one.
            front!.End(exception);
        }
        catch (Exception exception) when (exception is InvalidOperationException or LinuxException)
        {
            if (_error != exception.Message) context.Log.Error(exception, "The card does not show the picture.");
            _error = exception.Message;
            _isOld = true;
            return false;
        }
        finally
        {
            _isShowing = false;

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
            Shown?.EndUse();
            Shown = null;
        }
        Card?.UpdateScreen();
        if (previous != Card || Card?.Screen is null) OnShown(null);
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
