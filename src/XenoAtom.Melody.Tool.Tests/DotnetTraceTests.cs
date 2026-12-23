// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>How <c>dotnet-trace</c> is found, and its report read. <see cref="MelodyMcpTests"/> runs it.</summary>
[TestClass]
public sealed class DotnetTraceTests
{
    [TestMethod]
    public void TheProgram_IsFound_OnlyInAWholePath()
    {
        string folder = Directory.CreateTempSubdirectory("melody-trace-").FullName;
        try
        {
            MelodyDeviceException error = Assert.ThrowsExactly<MelodyDeviceException>(() => DotnetTrace.Find(null, ["", folder]));
            Assert.Contains("'dotnet tool install --global dotnet-trace'", error.NextStep);
            File.WriteAllText(Path.Combine(folder, OperatingSystem.IsWindows() ? "dotnet-trace.exe" : "dotnet-trace"), "");
            Assert.IsNotNull(DotnetTrace.Find("", ["", folder]));
            Assert.ThrowsExactly<MelodyDeviceException>(() => DotnetTrace.Find(null, [Path.GetRelativePath(Environment.CurrentDirectory, folder) is var relative && Path.IsPathFullyQualified(relative) ? "." : relative]));
            Assert.ThrowsExactly<MelodyDeviceException>(() => DotnetTrace.Find(Path.Combine(folder, "other"), [folder]));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void AReport_IsRead_WithoutWhatTookNoTime()
    {
        TraceFunction[] functions = DotnetTrace.ReadReport("""
            Top 6 Functions (Exclusive)                                                  Inclusive           Exclusive           
            1. busy!Work.Spin(int32)                                                     96.18%              90%                 
            2. DateTime.get_UtcNow()                                                     3.82%               3.82%               
            3. (Non-Activities)                                                          100%                0%                  
            4. Threads                                                                   100%                0%                  
            12. A.B(int,class System.String[]*,int32*,bool,clas                          100%                0.5%                
               s System.Exception*)                                            
            """.Split('\n').Append("13. Evil\u001b[2J.Name()   1%   1%"));
        Assert.AreSequenceEqual([new("busy!Work.Spin(int32)", 90, 96.18), new("DateTime.get_UtcNow()", 3.82, 3.82), new("A.B(int,class System.String[]*,int32*,bool,clas", 0.5, 100), new("Evil.Name()", 1, 1)], functions);
    }
}
