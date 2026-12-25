// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.VmTests;

/// <summary>The configuration of the programs that talk to a machine, as the build writes it.</summary>
[TestClass]
public sealed class ProgramConfigurationTests
{
    /// <summary>.NET reads this switch once, at the first use of TLS. All of them can download something before their first connection to a machine, and would then have no TLS 1.3 on macOS.</summary>
    [TestMethod]
    [DataRow("melody")]
    [DataRow("XenoAtom.Melody.Builder")]
    [DataRow("XenoAtom.Melody.VmTests")]
    public void Program_HasTls13OnMacOS_FromItsStart(string program) =>
        Assert.Contains("\"System.Net.Security.UseNetworkFramework\": true", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, $"{program}.runtimeconfig.json")));
}
