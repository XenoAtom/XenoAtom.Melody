// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Knows which method of a contract runs on a loop, for the warning about a loop that is blocked. Only for development, because the first use of <see cref="Activity"/> takes about 5 ms.
/// </summary>
internal static class LoopMethods
{
    // XenoAtom.JsonRpc creates an activity for each call when somebody listens. The name flows with the call, also over an await, and the loop is told each time when it changes.
    private static readonly AsyncLocal<string?> s_method = new(static change => ServiceLoop.OnMethodChanged(change.CurrentValue));

    static LoopMethods()
    {
        ActivitySource.AddActivityListener(new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "XenoAtom.JsonRpc",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
            ActivityStarted = static activity => s_method.Value = activity.OperationName,
        });
    }

    /// <summary>Starts to follow the methods of all loops of the process.</summary>
    internal static void Follow()
    {
        // The static constructor does it, once.
    }
}
