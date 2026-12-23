// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.FailingService;

/// <summary>Never gets ready. A target that needs it is a bad version of the system.</summary>
[MelodyService("test.failing", Start = ServiceStart.Boot)]
internal sealed class FailingService : IServiceStart
{
    public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("This service never starts.");
}
