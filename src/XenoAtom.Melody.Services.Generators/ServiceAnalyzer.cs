// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace XenoAtom.Melody.Services.Generators;

/// <summary>Reports the mistakes of <see cref="Diagnostics"/>.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ServiceAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// The property that the SDK sets for a service. A project of tests can contain several services, its own threads may block, and it can have the client of an app.
    /// </summary>
    private const string IsServiceProperty = "build_property.IsMelodyService";

    private const string Await = "Use await.";

    /// <summary>Methods and properties that wait: the type, the member, and what to do instead.</summary>
    private static readonly (string Type, string Member, string Advice)[] s_blocking =
    [
        ("System.Threading.Tasks.Task`1", "Result", Await),
        ("System.Threading.Tasks.ValueTask`1", "Result", Await),
        ("System.Threading.Tasks.Task", "Wait", Await),
        ("System.Threading.Tasks.Task", "WaitAll", "Use await Task.WhenAll."),
        ("System.Threading.Tasks.Task", "WaitAny", "Use await Task.WhenAny."),
        ("System.Runtime.CompilerServices.TaskAwaiter", "GetResult", Await),
        ("System.Runtime.CompilerServices.TaskAwaiter`1", "GetResult", Await),
        ("System.Runtime.CompilerServices.ValueTaskAwaiter", "GetResult", Await),
        ("System.Runtime.CompilerServices.ValueTaskAwaiter`1", "GetResult", Await),
        ("System.Runtime.CompilerServices.ConfiguredTaskAwaitable+ConfiguredTaskAwaiter", "GetResult", Await),
        ("System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1+ConfiguredTaskAwaiter", "GetResult", Await),
        ("System.Threading.Thread", "Sleep", "Use await Task.Delay with the TimeProvider of the service."),
        ("System.Threading.Thread", "Join", "Use await Task.Run."),
        ("System.Threading.SemaphoreSlim", "Wait", "Use await WaitAsync."),
        ("System.Threading.ManualResetEventSlim", "Wait", "Use a TaskCompletionSource and await it."),
        ("System.Threading.WaitHandle", "WaitOne", "Use a TaskCompletionSource and await it."),
    ];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [
        Diagnostics.SeveralServices, Diagnostics.WrongParameter, Diagnostics.Blocks, Diagnostics.ContractNotDeclared, Diagnostics.ConditionNotDeclared, Diagnostics.InvalidName, Diagnostics.NotAService,
        Diagnostics.CallBesideContract, Diagnostics.WrongGroupName, Diagnostics.GroupTwice, Diagnostics.WrongReplacement, Diagnostics.WrongLiveGroup,
    ];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static context =>
        {
            if (context.Compilation.GetTypeByMetadataName(ServiceParser.ServiceAttribute) is null) return;
            bool isService = context.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(IsServiceProperty, out string? value) && value.Equals("true", StringComparison.OrdinalIgnoreCase);

            context.RegisterSymbolAction(AnalyzeType, SymbolKind.NamedType);
            if (isService) RegisterServiceCount(context);
            RegisterCalls(context, isService);
            if (context.Compilation.Options.OutputKind == OutputKind.DynamicallyLinkedLibrary) context.RegisterOperationAction(AnalyzeCallBesideContract, OperationKind.Invocation, OperationKind.MethodReference);
        });
    }

    private static void AnalyzeType(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind == TypeKind.Class)
        {
            ServiceParser.Parse(type, (descriptor, location, arguments) => context.ReportDiagnostic(Diagnostic.Create(descriptor, location, arguments)));
        }
        else if (type.TypeKind == TypeKind.Interface && ServiceParser.FindAttribute(type, "MelodyContractAttribute") is { } contract && ServiceParser.GetName(contract) is { } name && !ServiceName.IsValid(name))
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.InvalidName, ServiceParser.GetLocation(contract), name));
        }
    }

    private static void RegisterServiceCount(CompilationStartAnalysisContext context)
    {
        var services = new ConcurrentBag<INamedTypeSymbol>();
        context.RegisterSymbolAction(context =>
        {
            if (ServiceParser.FindAttribute(context.Symbol, "MelodyServiceAttribute") is not null) services.Add((INamedTypeSymbol)context.Symbol);
        }, SymbolKind.NamedType);
        context.RegisterCompilationEndAction(context =>
        {
            foreach (INamedTypeSymbol type in services.OrderBy(static type => type.ToDisplayString(), StringComparer.Ordinal).Skip(1))
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.SeveralServices, type.Locations.FirstOrDefault(), type.Name));
        });
    }

    private static void RegisterCalls(CompilationStartAnalysisContext context, bool isService)
    {
        Compilation compilation = context.Compilation;
        INamedTypeSymbol? serviceContext = compilation.GetTypeByMetadataName(ServiceParser.Namespace + ".ServiceContext");
        INamedTypeSymbol? client = compilation.GetTypeByMetadataName(ServiceParser.Namespace + ".MelodyClient");
        var services = new Lazy<ImmutableArray<INamedTypeSymbol>>(() => FindServices(compilation.Assembly.GlobalNamespace));

        var blocking = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        if (isService)
        {
            foreach ((string typeName, string member, string advice) in s_blocking)
            {
                foreach (ISymbol symbol in compilation.GetTypeByMetadataName(typeName)?.GetMembers(member) ?? []) blocking[symbol] = advice;
            }
        }
        IMethodSymbol? main = compilation.GetEntryPoint(context.CancellationToken);

        context.RegisterOperationAction(context =>
        {
            ISymbol member = context.Operation is IInvocationOperation invocation ? invocation.TargetMethod.OriginalDefinition : ((IPropertyReferenceOperation)context.Operation).Property.OriginalDefinition;
            if (blocking.TryGetValue(member, out string? advice))
            {
                // The main thread and those of Task.Run are not the loop.
                if (!SymbolEqualityComparer.Default.Equals(context.ContainingSymbol, main) && !IsOnAnotherThread(context.Operation))
                    context.ReportDiagnostic(Diagnostic.Create(Diagnostics.Blocks, context.Operation.Syntax.GetLocation(), $"{member.ContainingType.Name}.{member.Name}", advice));
                return;
            }

            if (context.Operation is not IInvocationOperation call) return;
            if (isService && member.Name is ("Open" or "OpenIfAvailable") && SymbolEqualityComparer.Default.Equals(member.ContainingType, client)) AnalyzeOpen(context, call, services.Value);
            else if (member.Name == "SetConditionAsync" && SymbolEqualityComparer.Default.Equals(member.ContainingType, serviceContext)) AnalyzeSetCondition(context, call, services.Value);
        }, OperationKind.Invocation, OperationKind.PropertyReference);
    }

    /// <summary>
    /// Finds a method beside a contract that calls it or one of its objects, such as an extension method. The SDK finds the permissions of a service in the references of its assemblies to the methods of others, and this is a method of the same assembly.
    /// </summary>
    private static void AnalyzeCallBesideContract(OperationAnalysisContext context)
    {
        IMethodSymbol method = context.Operation is IInvocationOperation call ? call.TargetMethod : ((IMethodReferenceOperation)context.Operation).Method;
        if (method.ContainingType is not { TypeKind: TypeKind.Interface } contract || !SymbolEqualityComparer.Default.Equals(contract.ContainingAssembly, context.Compilation.Assembly)) return;
        if (ServiceParser.FindAttribute(contract, "MelodyContractAttribute") is null && ServiceParser.FindAttribute(contract, "MelodyObjectAttribute") is null) return;
        if (ServiceParser.GetName(ServiceParser.FindAttribute(method, "RequiresPermissionAttribute")) is not { } permission) return;
        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.CallBesideContract, context.Operation.Syntax.GetLocation(), $"{contract.Name}.{method.Name}", permission));
    }

    private static void AnalyzeOpen(OperationAnalysisContext context, IInvocationOperation call, ImmutableArray<INamedTypeSymbol> services)
    {
        if (services.IsEmpty || call.TargetMethod.TypeArguments.FirstOrDefault() is not INamedTypeSymbol contract) return;
        bool isDeclared = services.Any(service => ServiceParser.FindConstructor(service)?.Parameters.Any(parameter => SymbolEqualityComparer.Default.Equals(parameter.Type, contract)) == true);
        if (!isDeclared) context.ReportDiagnostic(Diagnostic.Create(Diagnostics.ContractNotDeclared, call.Syntax.GetLocation(), contract.Name));
    }

    private static void AnalyzeSetCondition(OperationAnalysisContext context, IInvocationOperation call, ImmutableArray<INamedTypeSymbol> services)
    {
        IArgumentOperation? argument = call.Arguments.FirstOrDefault(static argument => argument.Parameter?.Name == "name");
        if (services.IsEmpty || argument?.Value.ConstantValue is not { HasValue: true, Value: string name }) return;
        bool isDeclared = services.Any(service => service.GetAttributes().Any(attribute => ServiceParser.Is(attribute.AttributeClass, "SetsConditionAttribute") && ServiceParser.GetName(attribute) == name));
        if (!isDeclared) context.ReportDiagnostic(Diagnostic.Create(Diagnostics.ConditionNotDeclared, argument.Syntax.GetLocation(), name));
    }

    /// <summary>Gets whether code is in a function that <c>Task.Run</c> or a new <c>Thread</c> gets.</summary>
    private static bool IsOnAnotherThread(IOperation operation)
    {
        for (IOperation? current = operation; current is not null; current = current.Parent)
        {
            if (current is not IAnonymousFunctionOperation) continue;
            IOperation? user = current.Parent;
            while (user is IDelegateCreationOperation or IConversionOperation or IArgumentOperation) user = user.Parent;
            if (user is IInvocationOperation { TargetMethod: { Name: "Run" or "StartNew", ContainingType.Name: "Task" or "TaskFactory" } }) return true;
            if (user is IObjectCreationOperation { Type.Name: "Thread" }) return true;
        }
        return false;
    }

    private static ImmutableArray<INamedTypeSymbol> FindServices(INamespaceSymbol root)
    {
        var services = ImmutableArray.CreateBuilder<INamedTypeSymbol>();
        var open = new Stack<INamespaceOrTypeSymbol>([root]);
        while (open.Count > 0)
        {
            foreach (ISymbol member in open.Pop().GetMembers())
            {
                if (member is not INamespaceOrTypeSymbol next) continue;
                open.Push(next);
                if (member is INamedTypeSymbol type && ServiceParser.FindAttribute(type, "MelodyServiceAttribute") is not null) services.Add(type);
            }
        }
        return services.ToImmutable();
    }
}
