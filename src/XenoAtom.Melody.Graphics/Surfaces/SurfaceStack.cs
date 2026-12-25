// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Graphics.Surfaces;

/// <summary>
/// The order of the surfaces. The first one fills the screen and has the focus. A surface is only added when it has something to show, so a new one never makes the screen black.
/// </summary>
/// <typeparam name="TSurface">The type of a surface.</typeparam>
/// <remarks>
/// After a crash of the display, the apps come back in any order. So the stack can begin with the order of before, and each app gets its place again. The same is true for a surface that the display itself has ended
/// (<see cref="KeepPlace"/>). Until the app in front is back, there is no surface in front, also not a new one: otherwise the next keys would go to an app that was behind.
/// </remarks>
public sealed class SurfaceStack<TSurface> where TSurface : class
{
    // The first one is in front. Without a surface, it is a place that waits for its app.
    private readonly List<(TSurface? Surface, string App)> _places;

    /// <summary>Creates a stack.</summary>
    /// <param name="before">The <see cref="Apps"/> of an earlier stack.</param>
    public SurfaceStack(IEnumerable<string>? before = null) => _places = [.. (before ?? []).Select(static app => ((TSurface?)null, app))];

    /// <summary>Gets the surface that is in front, or <see langword="null"/> when there is none or when its app is not back yet.</summary>
    public TSurface? Front => _places.Count > 0 ? _places[0].Surface : null;

    /// <summary>Gets whether the app that was in front before has not come back yet. The screen keeps its picture then.</summary>
    public bool IsWaiting => _places.Count > 0 && _places[0].Surface is null;

    /// <summary>Gets the surfaces, the one in front first.</summary>
    public IEnumerable<TSurface> Surfaces => _places.Where(static place => place.Surface is not null).Select(static place => place.Surface!);

    /// <summary>Gets the app of each place, the one in front first.</summary>
    public IEnumerable<string> Apps => _places.Select(static place => place.App);

    /// <summary>Adds a surface that has its first image: at its place of before, or in front. While <see cref="IsWaiting"/> is <see langword="true"/>, it is only the first one behind the place that waits.</summary>
    /// <param name="surface">The surface.</param>
    /// <param name="app">The id of its app.</param>
    public void Add(TSurface surface, string app)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentException.ThrowIfNullOrEmpty(app);
        int place = _places.FindIndex(place => place.Surface is null && place.App == app);
        if (place >= 0) _places[place] = (surface, app);
        else _places.Insert(IsWaiting ? 1 : 0, (surface, app));
    }

    /// <summary>Removes a surface that has ended.</summary>
    /// <param name="surface">The surface.</param>
    /// <returns><see langword="false"/> if it was not added.</returns>
    public bool Remove(TSurface surface)
    {
        int place = _places.FindIndex(place => ReferenceEquals(place.Surface, surface));
        if (place < 0) return false;
        _places.RemoveAt(place);
        return true;
    }

    /// <summary>Removes a surface, and keeps its place until its app adds the next one.</summary>
    /// <param name="surface">The surface. When it was not added, nothing happens.</param>
    public void KeepPlace(TSurface surface)
    {
        int place = _places.FindIndex(place => ReferenceEquals(place.Surface, surface));
        if (place >= 0) _places[place] = (null, _places[place].App);
    }

    /// <summary>Brings the next surface to the front, and puts the one in front behind all others. So each surface has its turn.</summary>
    public void BringNextToFront()
    {
        StopWaiting();
        if (_places.Count < 2) return;
        _places.Add(_places[0]);
        _places.RemoveAt(0);
    }

    /// <summary>Gives up the places of the apps that have not come back.</summary>
    public void StopWaiting() => _places.RemoveAll(static place => place.Surface is null);
}
