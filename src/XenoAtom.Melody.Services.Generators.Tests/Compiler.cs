// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace XenoAtom.Melody.Services.Generators.Tests;

/// <summary>Compiles the code of a test with the generator and the analyzer.</summary>
internal static class Compiler
{
    private const string Usings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using XenoAtom.JsonRpc;
        global using XenoAtom.Melody.Services;

        """;

    /// <summary>Two contracts that the tests use.</summary>
    internal const string Contracts = """
        namespace Contracts
        {
            [MelodyContract("sample.clock", 1)] public interface IClock { Task<string> GetAsync(CancellationToken cancellationToken); }
            [MelodyContract("sample.clock", 2)] public interface IClock2 { Task<string> GetAsync(CancellationToken cancellationToken); }
            [MelodyContract("sample.network", 1)] public interface INetwork { Task ConnectAsync(CancellationToken cancellationToken); }
            [MelodyObject] public interface IConnection : IAsyncDisposable;
        }

        """;

    private static readonly ImmutableArray<MetadataReference> s_references =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(static path => Path.GetFileName(path) is var name && (name.StartsWith("System.", StringComparison.Ordinal) || name is "netstandard.dll" or "mscorlib.dll" || name.StartsWith("XenoAtom.", StringComparison.Ordinal)))
            .Where(static path => !Path.GetFileName(path).Contains("Generators", StringComparison.Ordinal))
            .Select(static path => MetadataReference.CreateFromFile(path)),
    ];

    internal static CSharpCompilation Create(string code, OutputKind kind = OutputKind.DynamicallyLinkedLibrary)
    {
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        return CSharpCompilation.Create("Test",
            [CSharpSyntaxTree.ParseText(Usings, options), CSharpSyntaxTree.ParseText(Contracts, options), CSharpSyntaxTree.ParseText(code, options, path: "Test.cs")],
            s_references, new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Enable));
    }

    /// <summary>Runs the generator, and checks that everything compiles.</summary>
    /// <returns>The generated files.</returns>
    internal static string[] Generate(string code)
    {
        CSharpCompilation compilation = Create(code);
        var driver = CSharpGeneratorDriver.Create([new ServiceGenerator().AsSourceGenerator()], parseOptions: new CSharpParseOptions(LanguageVersion.Preview));
        GeneratorDriver done = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out ImmutableArray<Diagnostic> diagnostics);
        Assert.IsEmpty(diagnostics);
        VerifyCompiles(output, DiagnosticSeverity.Warning);
        return [.. done.GetRunResult().GeneratedTrees.Select(static tree => tree.ToString())];
    }

    /// <summary>Runs the analyzer.</summary>
    /// <param name="code">The code. It has to compile.</param>
    /// <param name="isService">Whether the project is a service, and not for example one with tests.</param>
    /// <returns>For each mistake its id, the code that it marks, and its message.</returns>
    internal static async Task<(string Id, string Code, string Message)[]> AnalyzeAsync(string code, bool isService = true)
    {
        CSharpCompilation compilation = Create(code, code.Contains("static async Task Main", StringComparison.Ordinal) || code.Contains("static void Main", StringComparison.Ordinal) ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary);
        VerifyCompiles(compilation, DiagnosticSeverity.Error);
        var options = new AnalyzerOptions([], new Properties(isService));
        CompilationWithAnalyzers analysis = compilation.WithAnalyzers([new ServiceAnalyzer()], new CompilationWithAnalyzersOptions(options,
            static (exception, _, _) => throw new AssertFailedException("The analyzer failed.", exception), concurrentAnalysis: true, logAnalyzerExecutionTime: false));
        ImmutableArray<Diagnostic> diagnostics = await analysis.GetAnalyzerDiagnosticsAsync();
        return [.. diagnostics.OrderBy(static diagnostic => diagnostic.Location.SourceSpan.Start)
            .Select(static diagnostic => (diagnostic.Id, diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan), diagnostic.GetMessage()))];
    }

    private static void VerifyCompiles(Compilation compilation, DiagnosticSeverity severity) =>
        Assert.AreEqual("", string.Join("\n", compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity >= severity)));

    private sealed class Properties(bool isService) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Values(isService ? ImmutableDictionary<string, string>.Empty.Add("build_property.IsMelodyService", "true") : ImmutableDictionary<string, string>.Empty);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;

        private sealed class Values(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
        }
    }
}
