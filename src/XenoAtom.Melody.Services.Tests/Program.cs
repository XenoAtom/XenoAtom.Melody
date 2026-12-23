// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Tests;

// The tests in MelodyHostTests and AppTests start this assembly as the process of a service or of an app. The test runner does not use this method.
return Environment.GetEnvironmentVariable(AppProgram.Variable) is { } what ? await AppProgram.RunAsync(what) : await MelodyHost.RunAsync<CounterService>(args);
