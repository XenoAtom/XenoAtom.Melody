// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Tests;

// The tests in MelodyHostTests start this assembly as the process of a service. The test runner does not use this method.
return await MelodyHost.RunAsync<CounterService>(args);
