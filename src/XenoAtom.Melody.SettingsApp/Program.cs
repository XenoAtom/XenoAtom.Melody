// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.SettingsApp;

[assembly: MelodyApp("melody.settings-page")]

await using MelodyClient melody = await MelodyClient.ConnectAsync();
await SettingsApp.RunAsync(melody);
