// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Screens;

namespace XenoAtom.Melody.DisplayService;

/// <summary>Keeps the pointer on the screen right: where the user has moved it, and with the picture that it has there.</summary>
/// <remarks>
/// Only what is right now counts. So a mouse that moves a thousand times in a second, or an app that sends as many cursors, costs one step of the card for each refresh at most, and nobody waits for it.
/// </remarks>
internal sealed class PointerPresenter(ServiceContext context, Presenter presenter)
{
    private readonly Signal _changed = new();

    /// <summary>Gets what says where the pointer is and how it looks now, or <see langword="null"/> without one.</summary>
    internal required Func<Pointer?> GetPointer { get; init; }

    /// <summary>Gets what is called when the card does not draw the pointer anymore, so that the CPU does it from now on.</summary>
    internal required Action OnRefused { get; init; }

    /// <summary>Tells that the pointer or the screen can be another one.</summary>
    internal void OnChanged() => _changed.Set();

    internal async Task RunAsync(CancellationToken stopping)
    {
        while (true)
        {
            await _changed.WaitAsync(stopping);
            if (presenter.Card is not { Screen: { } screen } card) continue;
            Pointer? pointer = GetPointer();
            if (!card.DrawsPointer)
            {
                if (pointer == card.Pointer) continue;
                bool hasNewPicture = pointer?.Picture != card.Pointer?.Picture;
                if (await card.SetPointerAsync(pointer))
                {
                    // Until the next refresh, nobody would see another picture, and the card can still read the one before.
                    if (hasNewPicture) await Task.Delay(GetPause(screen), context.Time, stopping);
                    continue;
                }
                if (card != presenter.Card || !card.DrawsPointer) continue; // The card or its screen is gone, which says nothing about the next one.
                OnRefused();
            }
            if (pointer != presenter.DrawnPointer) presenter.Refresh();
        }
    }

    /// <summary>Gets the time of one refresh. A timer has whole milliseconds.</summary>
    internal static TimeSpan GetPause(ScreenInfo screen) => TimeSpan.FromMilliseconds(screen.RefreshRate > 0 ? Math.Clamp(Math.Ceiling(1000 / screen.RefreshRate), 1, 100) : 17);
}
