// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Probe;

namespace XenoAtom.Melody.LaterTimesService;

[MelodyService("test.times")]
internal sealed class LaterTimesService(TimesSettings settings) : ITimesProbe
{
    public Task<string> GetSettingsAsync(CancellationToken cancellationToken) => Task.FromResult(JsonSerializer.Serialize(settings, TimesSettingsJson.Default.TimesSettings));
}
