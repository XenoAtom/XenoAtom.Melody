namespace XenoAtom.Melody.Graphics.Drm;

// drmHandleEvent invokes callbacks synchronously on the calling thread. user_data is an opaque,
// never-reused integer cookie, NOT a pointer to a stack frame or a freed GCHandle. Late events
// after a timeout/disposal can therefore be ignored without touching abandoned memory.
internal static class PageFlipEvents
{
    private static long _nextToken;
    [ThreadStatic] private static nuint _expected;
    [ThreadStatic] private static bool _completed;

    internal static nuint NewToken() => checked((nuint)Interlocked.Increment(ref _nextToken));
    internal static bool IsCompleted => _completed;

    internal static void Begin(nuint token)
    {
        _expected = token;
        _completed = false;
    }

    internal static void Complete(nuint token)
    {
        if (token != 0 && token == _expected)
        {
            _completed = true;
        }
    }

    internal static void End()
    {
        _expected = 0;
        _completed = false;
    }
}
