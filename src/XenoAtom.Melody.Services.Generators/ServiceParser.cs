// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace XenoAtom.Melody.Services.Generators;

/// <summary>Reads a class with a <c>[MelodyService]</c>. The generator needs the model, and the analyzer what is wrong with it.</summary>
internal static class ServiceParser
{
    internal const string Namespace = "XenoAtom.Melody.Services";
    internal const string ServiceAttribute = Namespace + ".MelodyServiceAttribute";

    private static readonly SymbolDisplayFormat s_fullName = SymbolDisplayFormat.FullyQualifiedFormat;

    /// <summary>Reads a service.</summary>
    /// <param name="type">The class.</param>
    /// <param name="report">Gets each mistake.</param>
    /// <returns>The model, or <see langword="null"/> after a mistake.</returns>
    internal static ServiceModel? Parse(INamedTypeSymbol type, Action<DiagnosticDescriptor, Location?, object[]> report)
    {
        bool isValid = true;
        void Report(DiagnosticDescriptor descriptor, Location? location, params object[] arguments)
        {
            isValid = false;
            report(descriptor, location, arguments);
        }

        AttributeData? service = FindAttribute(type, "MelodyServiceAttribute");
        string? id = GetName(service);
        if (service is null || id is null) return null;
        if (!ServiceName.IsValid(id)) Report(Diagnostics.InvalidName, GetLocation(service), id);

        Location? location = type.Locations.FirstOrDefault();
        string? problem = type switch
        {
            { IsStatic: true } => "is static.",
            { IsAbstract: true } => "is abstract.",
            _ when IsGeneric(type) => "is generic.",
            _ when !IsAccessible(type) => "is private. The generated code has to create it.",
            _ when FindConstructor(type) is null => "needs exactly one constructor that is public, internal or protected internal.",
            _ => null,
        };
        if (problem is not null) Report(Diagnostics.NotAService, location, type.Name, problem);

        var parameters = ImmutableArray.CreateBuilder<ParameterModel>();
        var groups = ImmutableArray.CreateBuilder<GroupModel>();
        var live = new List<ITypeSymbol>();
        foreach (IParameterSymbol parameter in FindConstructor(type)?.Parameters ?? [])
        {
            Location? place = parameter.Locations.FirstOrDefault();
            if (parameter.RefKind == RefKind.None && FindAttribute(parameter.Type, "MelodySettingsAttribute") is { } group) AddGroup(parameter.Type, group, place);
            else if (GetParameter(parameter) is { } model) parameters.Add(model);
            else Report(Diagnostics.WrongParameter, place, parameter.Name, parameter.Type.ToDisplayString());
        }

        var provides = ImmutableArray.CreateBuilder<ContractModel>();
        foreach (INamedTypeSymbol contract in type.AllInterfaces)
        {
            if (GetContract(contract) is { } model) provides.Add(model);
            if (Is(contract, "IUseSettings") && !live.Exists(record => SymbolEqualityComparer.Default.Equals(record, contract.TypeArguments[0])))
                Report(Diagnostics.WrongLiveGroup, location, type.Name, $"implements IUseSettings<{contract.TypeArguments[0].Name}>, but its constructor has no such parameter with live settings. Add IsLive = true to the [MelodySettings] of the record, or remove the interface.");
        }
        provides.Sort(static (first, second) => string.CompareOrdinal(first.TypeName, second.TypeName));

        var sets = ImmutableArray.CreateBuilder<string>();
        foreach (AttributeData attribute in type.GetAttributes())
        {
            if (!Is(attribute.AttributeClass, "SetsConditionAttribute") && !Is(attribute.AttributeClass, "WaitForAttribute")) continue;
            if (GetName(attribute) is not { } name) continue;
            if (!ServiceName.IsValid(name)) Report(Diagnostics.InvalidName, GetLocation(attribute), name);
            else if (Is(attribute.AttributeClass, "SetsConditionAttribute") && !sets.Contains(name)) sets.Add(name);
        }

        if (!isValid) return null;
        string fullName = type.ToDisplayString(s_fullName);
        string infoName = fullName.Replace("global::", "").Replace("@", "").Replace('.', '_') + "Info";
        return new ServiceModel(fullName, infoName, id, new(parameters.ToImmutable()), new(provides.ToImmutable()), new(sets.ToImmutable()), FindAttribute(type, "UseStateDirectoryAttribute") is not null, new(groups.ToImmutable()));

        void AddGroup(ITypeSymbol record, AttributeData attribute, Location? place)
        {
            string name = GetName(attribute) ?? "";
            if (SettingsGroupName.FindWord(id, name) is null) Report(Diagnostics.WrongGroupName, place, name, id);
            else if (groups.Any(group => group.Name == name)) Report(Diagnostics.GroupTwice, place, name);

            bool hasReplaced = HasReplacedSetting(record);
            bool converts = record.AllInterfaces.Any(type => Is(type, "IReplaceSettings") && SymbolEqualityComparer.Default.Equals(type.TypeArguments[0], record));
            if (hasReplaced && !converts) Report(Diagnostics.WrongReplacement, place, record.Name, $"has a setting with [ReplacedBy], but it does not implement IReplaceSettings<{record.Name}>. A machine that has a value for the old setting needs this conversion.");
            else if (converts && !hasReplaced) Report(Diagnostics.WrongReplacement, place, record.Name, $"implements IReplaceSettings<{record.Name}>, but none of its settings has a [ReplacedBy]. Mark the old setting, or remove the interface.");

            if (attribute.NamedArguments.Any(static argument => argument is { Key: "IsLive", Value.Value: true }))
            {
                live.Add(record);
                if (!type.AllInterfaces.Any(user => Is(user, "IUseSettings") && SymbolEqualityComparer.Default.Equals(user.TypeArguments[0], record)))
                    Report(Diagnostics.WrongLiveGroup, place, type.Name, $"gets the live settings {record.Name}, but it does not implement IUseSettings<{record.Name}>. System gives it other values while it runs.");
            }

            // The generator of XenoAtom.JsonRpc reports a record without a JSON context.
            if (attribute.NamedArguments.FirstOrDefault(static argument => argument.Key == "Json").Value.Value is not INamedTypeSymbol json)
            {
                isValid = false;
                return;
            }
            string typeName = record.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(s_fullName);
            groups.Add(new GroupModel(typeName, name, json.ToDisplayString(s_fullName), hasReplaced));
            parameters.Add(new ParameterModel(ParameterKind.Settings, typeName));
        }
    }

    /// <summary>Gets whether a property of a record has a <c>[ReplacedBy]</c>, also an inherited one or one that is a parameter. The generator of XenoAtom.JsonRpc checks what the attribute says.</summary>
    private static bool HasReplacedSetting(ITypeSymbol record)
    {
        for (INamedTypeSymbol? type = record as INamedTypeSymbol; type is not null; type = type.BaseType)
        {
            if (type.GetMembers().OfType<IPropertySymbol>().Any(IsReplaced) || type.InstanceConstructors.SelectMany(static constructor => constructor.Parameters).Any(IsReplaced)) return true;
        }
        return false;

        static bool IsReplaced(ISymbol symbol) => symbol.GetAttributes().Any(static attribute => attribute.AttributeClass is { Name: "ReplacedByAttribute" } type && type.ContainingNamespace.ToDisplayString() == "XenoAtom.JsonRpc");
    }

    /// <summary>Gets the constructor that creates the service, or <see langword="null"/> if it is not clear which one.</summary>
    internal static IMethodSymbol? FindConstructor(INamedTypeSymbol type)
    {
        IMethodSymbol[] constructors = [.. type.InstanceConstructors.Where(static constructor => constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)];
        return constructors.Length == 1 ? constructors[0] : null;
    }

    /// <summary>Gets the contract of an interface, or <see langword="null"/> if it has none.</summary>
    internal static ContractModel? GetContract(ITypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Interface) return null;
        foreach (AttributeData attribute in type.GetAttributes())
        {
            if (Is(attribute.AttributeClass, "MelodyContractAttribute") && GetName(attribute) is { } name && attribute.ConstructorArguments.Length == 2 && attribute.ConstructorArguments[1].Value is int version)
                return new ContractModel(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(s_fullName), name, version);
        }
        return null;
    }

    internal static bool Is(INamedTypeSymbol? type, string name) => type is not null && type.Name == name && type.ContainingNamespace.ToDisplayString() == Namespace;

    internal static AttributeData? FindAttribute(ISymbol symbol, string name) => symbol.GetAttributes().FirstOrDefault(attribute => Is(attribute.AttributeClass, name));

    /// <summary>Gets the first argument of an attribute.</summary>
    internal static string? GetName(AttributeData? attribute) => attribute is { ConstructorArguments.Length: > 0 } ? attribute.ConstructorArguments[0].Value as string : null;

    internal static Location? GetLocation(AttributeData attribute) => attribute.ApplicationSyntaxReference is { } syntax ? Location.Create(syntax.SyntaxTree, syntax.Span) : null;

    private static ParameterModel? GetParameter(IParameterSymbol parameter)
    {
        if (parameter.RefKind != RefKind.None || parameter.Type is not INamedTypeSymbol type) return null;
        if (Is(type, "ServiceContext")) return new(ParameterKind.Context, "");
        if (Is(type, "MelodyClient")) return new(ParameterKind.Client, "");
        if (type.Name == "TimeProvider" && type.ContainingNamespace.ToDisplayString() == "System") return new(ParameterKind.Time, "");
        if (GetContract(type) is not { } contract) return null;
        return new(type.NullableAnnotation == NullableAnnotation.Annotated ? ParameterKind.OptionalContract : ParameterKind.Contract, contract.TypeName);
    }

    private static bool IsGeneric(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
        {
            if (current.IsGenericType) return true;
        }
        return false;
    }

    private static bool IsAccessible(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
        {
            if (current.IsFileLocal || current.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal) return false;
        }
        return true;
    }
}
