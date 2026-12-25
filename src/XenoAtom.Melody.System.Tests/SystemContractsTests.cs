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
    public void Lists_AreWhatTheContractsSay()
    {
        AssertList(SystemContracts.All, typeof(IServices), typeof(IPackages), typeof(ISettings), typeof(IMachine));
        AssertList(SystemContracts.Development, typeof(IDeploy), typeof(ISelfHost));
    }

    /// <summary>Whoever deploys can replace System, so each method needs the permission.</summary>
    [TestMethod]
    [DataRow(typeof(IDeploy))]
    [DataRow(typeof(ISelfHost))]
    public void ContractForDevelopers_HasNoFreeMethod(Type type)
    {
        foreach (MethodInfo method in type.GetMethods()) Assert.AreEqual(PermissionLevel.Development, method.GetCustomAttribute<RequiresPermissionAttribute>()?.Level, method.Name);
    }

    /// <summary>Whoever installs can give rights to a program, so only reading what is installed is free.</summary>
    [TestMethod]
    public void ContractForPackages_IsForTheTrustedOnly()
    {
        AssertFree(typeof(IPackages));
        AssertFree(typeof(IUpdate), nameof(IUpdate.GetSystemAsync), nameof(IUpdate.ListPackagesAsync), nameof(IUpdate.WatchAsync));

        static void AssertFree(Type type, params string[] free)
        {
            MethodInfo[] methods = type.GetMethods();
            Assert.AreSequenceEqual(free, methods.Where(static method => method.GetCustomAttribute<RequiresPermissionAttribute>()?.Level != PermissionLevel.Restricted).Select(static method => method.Name).Order(StringComparer.Ordinal));
        }
    }

    /// <summary>
    /// After a lost connection, the library calls an idempotent method again without telling the caller. So such a stream begins with the whole state. One that gives items would give the first ones twice.
    /// </summary>
    [TestMethod]
    public void OnlyAStreamOfWholeStates_IsRepeated()
    {
        string[] repeated =
        [
            .. typeof(IServices).Assembly.GetTypes().Where(static type => type.IsDefined(typeof(MelodyContractAttribute))).SelectMany(static type => type.GetMethods())
                .Where(static method => method.IsDefined(typeof(IdempotentAttribute)) && method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
                .Select(static method => $"{method.DeclaringType!.Name}.{method.Name}").Order(StringComparer.Ordinal),
        ];
        Assert.AreSequenceEqual(["ICrash.WatchAsync", "IDeploy.WatchAsync", "IDevices.WatchAsync", "IDevlink.WatchSessionsAsync", "IDisplay.WatchScreensAsync", "IMachine.WatchStateAsync", "INetwork.WatchStateAsync", "IServices.WatchAsync", "ISettings.WatchAsync", "ISettings.WatchChangeAsync", "ISettings.WatchProposalsAsync", "IStorage.WatchDisksAsync", "ITime.WatchStateAsync", "IUpdate.WatchAsync"], repeated);
    }

    private static void AssertList(ProvidedContract[] list, params Type[] contracts)
    {
        Assert.HasCount(contracts.Length, list);
        foreach (Type type in contracts)
        {
            var contract = type.GetCustomAttribute<MelodyContractAttribute>()!;
            ProvidedContract provided = list.Single(item => item.Contract == contract.Name);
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
