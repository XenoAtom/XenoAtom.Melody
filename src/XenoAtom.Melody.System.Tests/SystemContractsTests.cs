// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class SystemContractsTests
{
    /// <summary>All libraries of System are in the shared framework too, so each service would load them.</summary>
    [TestMethod]
    public void System_HasNoLibraryForGraphics()
    {
        string libraries = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "XenoAtom.Melody.System.Tests.deps.json"));
        Assert.Contains("\"XenoAtom.Melody.System/", libraries);
        foreach (string library in (string[])["XenoAtom.Melody.Graphics", "XenoAtom.Graphics", "XenoAtom.Interop"]) Assert.DoesNotContain(library, libraries);
    }

    /// <summary>The build of the image has no <c>service.json</c> of System. It trusts this list.</summary>
    [TestMethod]
    public void List_IsWhatTheContractsSay()
    {
        Type[] contracts = [typeof(IServices)];
        Assert.HasCount(contracts.Length, SystemContracts.All);
        foreach (Type type in contracts)
        {
            var contract = type.GetCustomAttribute<MelodyContractAttribute>()!;
            ProvidedContract provided = SystemContracts.All.Single(item => item.Contract == contract.Name);
            Assert.AreEqual(new ContractVersion(contract.Version, contract.Minor), provided.Version);
            string[] permissions =
            [
                .. type.GetMethods().Select(static method => method.GetCustomAttribute<RequiresPermissionAttribute>()).OfType<RequiresPermissionAttribute>()
                    .Select(static permission => $"{permission.Name}: {permission.Level}").Distinct(),
            ];
            CollectionAssert.AreEquivalent(permissions, provided.Permissions.Select(static permission => $"{permission.Key}: {permission.Value}").ToArray());
        }
    }
}
