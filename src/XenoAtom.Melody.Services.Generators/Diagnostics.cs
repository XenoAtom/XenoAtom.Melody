// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.CodeAnalysis;

namespace XenoAtom.Melody.Services.Generators;

/// <summary>The mistakes that the build reports. The guide <c>doc/02-services/01-writing-a-service.md</c> lists them.</summary>
internal static class Diagnostics
{
    internal static readonly DiagnosticDescriptor SeveralServices = Create("MEL001", "Two services in one project",
        "'{0}' is a second service in this project. A project is one process with one service: move it to a project of its own.", isAtEnd: true);

    internal static readonly DiagnosticDescriptor WrongParameter = Create("MEL002", "Constructor parameter that is not possible",
        "The service cannot get the parameter '{0}' of the type '{1}'. A parameter is a ServiceContext, a TimeProvider, a MelodyClient, a record with a [MelodySettings], or an interface with a [MelodyContract].");

    internal static readonly DiagnosticDescriptor Blocks = Create("MEL003", "Call that blocks the service",
        "'{0}' blocks the only thread of the service: no other call runs meanwhile, and the service can wait for itself for ever. {1}", DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor ContractNotDeclared = Create("MEL004", "Contract that is not in the constructor",
        "The service may not open '{0}', because it is not a parameter of its constructor. Add the parameter and use it instead of this call.");

    internal static readonly DiagnosticDescriptor ConditionNotDeclared = Create("MEL005", "Condition without [SetsCondition]",
        "The service may not set the condition '{0}'. Add [SetsCondition(\"{0}\")] to its class.");

    internal static readonly DiagnosticDescriptor InvalidName = Create("MEL006", "Invalid id",
        "'{0}' is not a valid name. It needs " + ServiceName.Rule + ".");

    internal static readonly DiagnosticDescriptor NotAService = Create("MEL007", "Class that cannot be a service",
        "'{0}' cannot be a service, because it {1}");

    internal static readonly DiagnosticDescriptor CallBesideContract = Create("MEL008", "Call that the build of a service does not see",
        "A service that uses this code would not ask for the permission '{1}' of '{0}', because its build does not see calls in the project of the contract. Move the code to a project of its own.");

    internal static readonly DiagnosticDescriptor WrongGroupName = Create("MEL009", "Name of a group of settings that is not possible",
        "'{0}' cannot be a group of settings of the service '{1}'. " + SettingsGroupName.Rule + ".");

    internal static readonly DiagnosticDescriptor GroupTwice = Create("MEL010", "Group of settings that is there twice",
        "The service gets the group of settings '{0}' twice. Each parameter with settings needs a record with another name.");

    internal static readonly DiagnosticDescriptor WrongReplacement = Create("MEL011", "Replaced setting and conversion that do not belong together",
        "The record '{0}' {1}");

    internal static readonly DiagnosticDescriptor WrongLiveGroup = Create("MEL012", "Live settings that the service does not use, or other ones that it uses as if they were live",
        "The service '{0}' {1}");

    private static DiagnosticDescriptor Create(string id, string title, string message, DiagnosticSeverity severity = DiagnosticSeverity.Error, bool isAtEnd = false) =>
        new(id, title, message, "Melody", severity, isEnabledByDefault: true, customTags: isAtEnd ? [WellKnownDiagnosticTags.CompilationEnd] : []);
}
