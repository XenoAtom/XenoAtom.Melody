// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using System.Text.Json;

namespace XenoAtom.Melody.Services.Build;

/// <summary>Makes a <see cref="ServiceManifest"/> from the compiled assembly of a service or of an app.</summary>
/// <remarks>The analyzers have already checked the class, its constructor and the names.</remarks>
internal sealed class ManifestReader : IDisposable
{
    private const string Namespace = "XenoAtom.Melody.Services.";

    private readonly AssemblyFile _program;
    private readonly ImmutableArray<string> _libraries;
    private readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AssemblyFile?> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Opens the assembly.</summary>
    /// <param name="assembly">The assembly of the service or of the app.</param>
    /// <param name="references">The assemblies that the compiler got. The contracts are in them.</param>
    /// <param name="libraries">The assemblies that the program brings along. They can call contracts for it.</param>
    internal ManifestReader(string assembly, IEnumerable<string> references, IEnumerable<string> libraries)
    {
        _program = new AssemblyFile(assembly);
        _files.Add(_program.Name, _program);
        _libraries = [.. libraries.Where(static path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))];
        foreach (string path in references) _paths[Path.GetFileNameWithoutExtension(path)] = path;
    }

    private readonly record struct TypeInFile(AssemblyFile File, TypeDefinition Type, string FullName);

    /// <summary>A method of a contract, or of an object that the contract returns.</summary>
    private readonly record struct ContractMethod(string? Assembly, string Type, string Name);

    private sealed record Contract(string Name, ContractVersion Version, string Hash, string File, string Description, string Assembly, string FullName, IReadOnlyDictionary<ContractMethod, (string Name, PermissionLevel Level)> Permissions);

    private sealed record UsedContract(Contract Contract, bool IsOptional);

    public void Dispose()
    {
        foreach (AssemblyFile? file in _files.Values) file?.Dispose();
    }

    /// <summary>Reads the manifest.</summary>
    /// <param name="version">The version of the project.</param>
    /// <param name="entry">The name of the assembly with <c>Main</c>.</param>
    /// <exception cref="ManifestException">The project has a mistake.</exception>
    internal ServiceManifest Read(string version, string entry)
    {
        (TypeInFile Type, CustomAttributeValue<string> Attribute)[] services = FindServices();
        CustomAttributeHandleCollection ofAssembly = _program.Reader.GetAssemblyDefinition().GetCustomAttributes();
        CustomAttributeValue<string>[] apps = [.. GetAttributes(_program, ofAssembly, "MelodyApp")];
        switch (services.Length + apps.Length)
        {
            case 0:
                throw new ManifestException("MEL101", "The project has no class with a [MelodyService], and no [assembly: MelodyApp(\"…\")].");
            case > 1:
                throw new ManifestException("MEL001", "The project has more than one [MelodyService] or [assembly: MelodyApp]. A process runs one service or is one app, so each one needs a project of its own.");
        }

        if (services.Length == 0)
        {
            // Nobody calls an app, so only its target can start it, or a person.
            return Create(ServiceKind.App, apps[0].Get<string>(0), ServiceStart.Boot, ofAssembly, [], FindOpened(), new(StringComparer.Ordinal));
        }
        (TypeInFile service, CustomAttributeValue<string> attribute) = services[0];
        return Create(ServiceKind.Service, attribute.Get<string>(0), (ServiceStart)attribute.Get("Start", 0), service.Type.GetCustomAttributes(), FindProvided(service), FindInjected(service), FindSettings(service));

        ServiceManifest Create(ServiceKind kind, string id, ServiceStart start, CustomAttributeHandleCollection attributes, Contract[] provided, List<UsedContract> used, SortedDictionary<string, JsonElement> settings) => new()
        {
            Kind = kind,
            Id = id,
            Version = version,
            Entry = entry,
            Start = start,
            Provides = [.. provided.Select(static contract => new ProvidedContract
            {
                Contract = contract.Name,
                Version = contract.Version,
                Hash = contract.Hash,
                Permissions = GetLevels(contract),
            })],
            Use = CreateRequests(attributes, used),
            WaitFor = [.. GetAttributes(_program, attributes, "WaitFor").Select(static condition => condition.Get<string>(0)).Distinct()],
            Sets = [.. GetAttributes(_program, attributes, "SetsCondition").Select(static condition => condition.Get<string>(0)).Distinct()],
            Settings = settings,
            OldSettings = [.. GetAttributes(_program, attributes, "UseSetting").Select(static setting => new SettingDefinition { Name = setting.Get<string>(0), Description = setting.Get<string>(1), Default = setting.Get<string?>("Default", null) })],
            Limits = GetAttributes(_program, attributes, "ServiceLimits").Select(CreateLimits).FirstOrDefault() ?? new(),
        };
    }

    /// <summary>Creates the content of <c>service.json</c>.</summary>
    /// <param name="version">The version of the project.</param>
    /// <param name="entry">The name of the assembly with <c>Main</c>.</param>
    /// <exception cref="ManifestException">The project has a mistake, or the file would be too large for a machine.</exception>
    /// <exception cref="InvalidDataException">An attribute has an impossible value.</exception>
    internal string ReadText(string version, string entry)
    {
        string manifest = Read(version, entry).ToJson();
        return Encoding.UTF8.GetByteCount(manifest) is var length and > ServiceManifest.MaxLength
            ? throw new ManifestException("MEL106", $"{ServiceManifest.FileName} would have {length} bytes, and a machine accepts at most {ServiceManifest.MaxLength}. Most of them are the settings: write shorter comments, or fewer settings.")
            : manifest;
    }

    /// <summary>Reads the description of each contract that the service offers.</summary>
    /// <returns>The name of its file, such as <c>sample.clock.openrpc.json</c>, its content, and its hash as in the manifest.</returns>
    /// <exception cref="ManifestException">The project has a mistake.</exception>
    internal IEnumerable<(string File, string Content, string Hash)> ReadDescriptions() =>
        FindServices().SelectMany(service => FindProvided(service.Type)).Select(static contract => (contract.File, contract.Description, contract.Hash));

    private ServiceRequests CreateRequests(CustomAttributeHandleCollection attributes, List<UsedContract> used) => new()
    {
        Contracts = CreateRequests(used),
        AllContracts = GetAttributes(_program, attributes, "UseAllContracts").Any(),
        Devices = [.. GetAttributes(_program, attributes, "UseDevice").Select(static device => new DeviceRequest { Class = device.Get<string>(0), ReadWrite = device.Get("ReadWrite", false) })],
        Kernel = [.. GetAttributes(_program, attributes, "UseKernelRight").Select(static right => (KernelRight)right.Get<int>(0)).Distinct()],
        Programs = [.. GetAttributes(_program, attributes, "UseProgram").Select(static program => program.Get<string>(0)).Distinct()],
        Network = GetAttributes(_program, attributes, "UseNetwork").Select(static network => new NetworkRequest { Listen = network.GetArray<int>("Listen") }).FirstOrDefault(),
        State = GetAttributes(_program, attributes, "UseStateDirectory").Any(),
    };

    private static ResourceLimits CreateLimits(CustomAttributeValue<string> attribute)
    {
        return new ResourceLimits { MemoryMiB = Get("MemoryMiB"), Processes = Get("Processes"), CpuPercent = Get("CpuPercent"), OpenFiles = Get("OpenFiles") };

        int? Get(string name) => attribute.NamedArguments.Any(argument => argument.Name == name) ? attribute.Get(name, 0) : null;
    }

    private static IEnumerable<CustomAttributeValue<string>> GetAttributes(AssemblyFile file, CustomAttributeHandleCollection attributes, string name) => file.GetAttributes(attributes, $"{Namespace}{name}Attribute");

    private static IEnumerable<CustomAttributeValue<string>> GetAttributes(TypeInFile type, string name) => GetAttributes(type.File, type.Type.GetCustomAttributes(), name);

    private static SortedDictionary<string, PermissionLevel> GetLevels(Contract contract)
    {
        var levels = new SortedDictionary<string, PermissionLevel>(StringComparer.Ordinal);
        foreach ((string name, PermissionLevel level) in contract.Permissions.Values)
        {
            if (levels.TryGetValue(name, out PermissionLevel other) && other != level)
                throw new ManifestException("MEL104", $"The contract {contract.Name} has the permission '{name}' with the levels {other} and {level}. One permission has one level.");
            levels[name] = level;
        }
        return levels;
    }

    /// <summary>Finds the classes with a <c>[MelodyService]</c>.</summary>
    private (TypeInFile Type, CustomAttributeValue<string> Attribute)[] FindServices() =>
    [
        .. from handle in _program.Reader.TypeDefinitions
           let type = new TypeInFile(_program, _program.Reader.GetTypeDefinition(handle), _program.GetFullName(handle))
           from attribute in GetAttributes(type, "MelodyService")
           select (type, attribute),
    ];

    /// <summary>Finds the contracts among the interfaces of the class and its base classes.</summary>
    private Contract[] FindProvided(TypeInFile service)
    {
        var contracts = new Dictionary<string, Contract>(StringComparer.Ordinal);
        for (TypeInFile? type = service; type is { } current; type = Resolve(current.File, current.Type.BaseType))
        {
            // The compiler lists the interfaces of the interfaces too.
            foreach (InterfaceImplementationHandle handle in current.Type.GetInterfaceImplementations())
            {
                if (GetContract(current.File, current.File.Reader.GetInterfaceImplementation(handle).Interface) is { } contract) contracts[contract.FullName] = contract;
            }
        }
        return [.. contracts.Values.OrderBy(static contract => contract.Name, StringComparer.Ordinal).ThenBy(static contract => contract.Version.Major)];
    }

    /// <summary>Finds the contracts among the parameters of the constructor of a service.</summary>
    private List<UsedContract> FindInjected(TypeInFile service)
    {
        (MethodDefinition constructor, ImmutableArray<EntityHandle> types) = FindConstructor(service);
        ILookup<int, Parameter> parameters = constructor.GetParameters().Select(service.File.Reader.GetParameter).ToLookup(static parameter => parameter.SequenceNumber);

        var used = new List<UsedContract>();
        for (int i = 0; i < types.Length; i++)
        {
            if (GetContract(service.File, types[i]) is { } contract) Add(used, contract, IsNullable(service, constructor, parameters[i + 1]));
        }
        return used;
    }

    /// <summary>Finds the schemas of the groups of settings among the parameters of the constructor of a service.</summary>
    /// <returns>The schemas by the name of their group.</returns>
    private SortedDictionary<string, JsonElement> FindSettings(TypeInFile service)
    {
        var settings = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (EntityHandle handle in FindConstructor(service).Parameters)
        {
            if (Resolve(service.File, handle) is not { } type || GetAttributes(type, "MelodySettings").Select(static attribute => (CustomAttributeValue<string>?)attribute).FirstOrDefault() is not { } attribute) continue;
            string name = attribute.Get<string>(0);
            string content = FindGenerated(type.File, $"{name}.schema.json").Content
                ?? throw new ManifestException("MEL103", $"The settings {name} in {type.File.Name} have no schema. Their project needs the SDK XenoAtom.Melody.Sdk, which generates it.");
            using JsonDocument document = JsonDocument.Parse(content);
            settings[name] = document.RootElement.Clone();
        }
        return settings;
    }

    /// <summary>Finds the constructor of a service. The analyzers have checked that there is only one.</summary>
    /// <returns>The constructor, and the class or interface of each parameter.</returns>
    private static (MethodDefinition Constructor, ImmutableArray<EntityHandle> Parameters) FindConstructor(TypeInFile service)
    {
        MetadataReader reader = service.File.Reader;
        MethodDefinition constructor = service.Type.GetMethods().Select(reader.GetMethodDefinition)
            .Single(method => reader.StringComparer.Equals(method.Name, ".ctor") && (method.Attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Assembly or MethodAttributes.FamORAssem);
        return (constructor, constructor.DecodeSignature(SignatureTypes.Instance, null).ParameterTypes);
    }

    /// <summary>Finds a file that the source generator of XenoAtom.JsonRpc has put into an assembly.</summary>
    private static (string? Content, string? Hash) FindGenerated(AssemblyFile file, string name) =>
        file.GetAttributes(file.Reader.GetAssemblyDefinition().GetCustomAttributes(), "XenoAtom.JsonRpc.Generated.JsonRpcGeneratedFileAttribute")
            .Where(value => value.Get<string>(0) == name).Select(static value => ((string?)value.Get<string>(1), value.Get<string?>("Hash", null))).FirstOrDefault();

    /// <summary>Finds the contracts that an app opens, also in the libraries that it brings along. An assembly has a list of all generic methods that it calls, with their types.</summary>
    private List<UsedContract> FindOpened()
    {
        var used = new List<UsedContract>();
        AddOpened(_program);
        ReadLibraries(AddOpened);
        return used;

        void AddOpened(AssemblyFile file)
        {
            for (int row = 1; row <= file.Reader.GetTableRowCount(TableIndex.MethodSpec); row++)
            {
                MethodSpecification call = file.Reader.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row));
                if (call.Method.Kind != HandleKind.MemberReference) continue;
                MemberReference method = file.Reader.GetMemberReference((MemberReferenceHandle)call.Method);
                if (method.Parent.Kind != HandleKind.TypeReference || file.GetReference((TypeReferenceHandle)method.Parent).FullName != $"{Namespace}MelodyClient") continue;
                bool isOptional = file.Reader.StringComparer.Equals(method.Name, "OpenIfAvailable");
                if (!isOptional && !file.Reader.StringComparer.Equals(method.Name, "Open")) continue;

                // A generic method of a library passes its own type on. Then this has no handle, and the caller of the library has to open the contract.
                if (GetContract(file, call.DecodeSignature(SignatureTypes.Instance, null)[0]) is { } contract) Add(used, contract, isOptional);
            }
        }
    }

    private void Add(List<UsedContract> used, Contract contract, bool isOptional)
    {
        if (contract.Assembly == _program.Name)
            throw new ManifestException("MEL105", $"The program uses the contract {contract.Name}, which is a part of its own project. The service that offers it needs it too, so it belongs to a project of its own.");
        int index = used.FindIndex(item => item.Contract.FullName == contract.FullName);
        if (index < 0) used.Add(new UsedContract(contract, isOptional));
        else if (!isOptional) used[index] = new UsedContract(contract, false);
    }

    private ContractRequest[] CreateRequests(List<UsedContract> used)
    {
        Dictionary<string, HashSet<string>> permissions = FindPermissions([.. used.Select(static item => item.Contract)]);
        return
        [
            .. used.OrderBy(static item => item.Contract.Name, StringComparer.Ordinal).ThenBy(static item => item.Contract.Version.Major).Select(item => new ContractRequest
            {
                Contract = item.Contract.Name,
                Version = item.Contract.Version,
                IsOptional = item.IsOptional,
                Permissions = [.. permissions[item.Contract.FullName].OrderBy(static name => name, StringComparer.Ordinal)],
            }),
        ];
    }

    /// <summary>Finds the methods of contracts that the program and the libraries that it brings along call. An assembly has a list of all methods of others that it uses.</summary>
    private Dictionary<string, HashSet<string>> FindPermissions(Contract[] contracts)
    {
        Dictionary<string, HashSet<string>> permissions = contracts.ToDictionary(static contract => contract.FullName, static _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        if (contracts.All(static contract => contract.Permissions.Count == 0)) return permissions;

        AddCalled(_program);
        ReadLibraries(AddCalled);
        return permissions;

        void AddCalled(AssemblyFile file)
        {
            foreach (MemberReferenceHandle handle in file.Reader.MemberReferences)
            {
                MemberReference member = file.Reader.GetMemberReference(handle);
                if (member.Parent.Kind != HandleKind.TypeReference) continue;
                (string? assembly, string fullName) = file.GetReference((TypeReferenceHandle)member.Parent);
                var method = new ContractMethod(assembly, fullName, file.Reader.GetString(member.Name));
                foreach (Contract contract in contracts)
                {
                    if (contract.Permissions.TryGetValue(method, out (string Name, PermissionLevel) permission)) permissions[contract.FullName].Add(permission.Name);
                }
            }
        }
    }

    /// <summary>Reads each library that the program brings along.</summary>
    private void ReadLibraries(Action<AssemblyFile> read)
    {
        foreach (string library in _libraries)
        {
            AssemblyFile file;
            try
            {
                file = new AssemblyFile(library);
            }
            catch (Exception exception) when (exception is BadImageFormatException or InvalidOperationException)
            {
                continue; // A native library.
            }
            using (file) read(file);
        }
    }

    private Contract? GetContract(AssemblyFile file, EntityHandle handle)
    {
        if (Resolve(file, handle) is not { } type || (type.Type.Attributes & TypeAttributes.Interface) == 0) return null;
        CustomAttributeValue<string>[] attributes = [.. GetAttributes(type, "MelodyContract")];
        if (attributes.Length == 0) return null;

        string name = attributes[0].Get<string>(0);
        int major = attributes[0].Get<int>(1);
        string document = (major == 1 ? name : $"{name}.v{major}") + ".openrpc.json";
        (string? Content, string? Hash) description = FindGenerated(type.File, document);
        if (description.Hash is null) throw new ManifestException("MEL103", $"The contract {name} in {type.File.Name} has no description. Its project needs the SDK XenoAtom.Melody.Sdk, which generates it.");

        return new Contract(name, new ContractVersion(major, attributes[0].Get("Minor", 0)), description.Hash, document, description.Content!, type.File.Name, type.FullName, GetPermissions(type));
    }

    /// <summary>Gets the permissions of a contract, also those of the objects that its methods return.</summary>
    private Dictionary<ContractMethod, (string Name, PermissionLevel Level)> GetPermissions(TypeInFile contract)
    {
        var permissions = new Dictionary<ContractMethod, (string, PermissionLevel)>();
        var types = new List<TypeInFile> { contract };
        for (int i = 0; i < types.Count; i++)
        {
            (AssemblyFile file, TypeDefinition type, string fullName) = types[i];
            foreach (MethodDefinitionHandle handle in type.GetMethods())
            {
                MethodDefinition method = file.Reader.GetMethodDefinition(handle);
                foreach (CustomAttributeValue<string> permission in file.GetAttributes(method.GetCustomAttributes(), $"{Namespace}RequiresPermissionAttribute"))
                    permissions[new ContractMethod(file.Name, fullName, file.Reader.GetString(method.Name))] = (permission.Get<string>(0), (PermissionLevel)permission.Get<int>(1));

                EntityHandle result = method.DecodeSignature(SignatureTypes.Results, null).ReturnType;
                if (Resolve(file, result) is { } other && GetAttributes(other, "MelodyObject").Any() && !types.Exists(known => known.File == other.File && known.FullName == other.FullName)) types.Add(other);
            }
        }
        return permissions;
    }

    /// <summary>Finds a type, also in another assembly.</summary>
    /// <returns>The definition, also for a constructed generic base type, or <see langword="null"/> when the assembly is not there.</returns>
    private TypeInFile? Resolve(AssemblyFile file, EntityHandle handle)
    {
        if (handle.IsNil) return null;
        switch (handle.Kind)
        {
            case HandleKind.TypeSpecification:
                // Contracts cannot be generic, but a service can inherit them through a generic base class.
                EntityHandle definitionHandle = file.Reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(SignatureTypes.Instance, null);
                return Resolve(file, definitionHandle);
            case HandleKind.TypeDefinition:
                var definition = (TypeDefinitionHandle)handle;
                return new TypeInFile(file, file.Reader.GetTypeDefinition(definition), file.GetFullName(definition));
            case HandleKind.TypeReference:
                (string? assembly, string fullName) = file.GetReference((TypeReferenceHandle)handle);
                if (assembly is null || Open(assembly) is not { } other) return null;
                string name = file.Reader.GetString(file.Reader.GetTypeReference((TypeReferenceHandle)handle).Name);
                foreach (TypeDefinitionHandle candidate in other.Reader.TypeDefinitions)
                {
                    TypeDefinition type = other.Reader.GetTypeDefinition(candidate);
                    if (other.Reader.StringComparer.Equals(type.Name, name) && other.GetFullName(candidate) == fullName) return new TypeInFile(other, type, fullName);
                }
                return null;
            default:
                return null;
        }
    }

    private AssemblyFile? Open(string name)
    {
        if (_files.TryGetValue(name, out AssemblyFile? file)) return file;
        file = _paths.TryGetValue(name, out string? path) ? new AssemblyFile(path) : null;
        _files.Add(name, file);
        return file;
    }

    /// <summary>Gets whether a parameter has a question mark. The compiler writes this once for a whole method or class when most of its types have the same answer.</summary>
    private static bool IsNullable(TypeInFile service, MethodDefinition method, IEnumerable<Parameter> parameters)
    {
        AssemblyFile file = service.File;
        foreach (Parameter parameter in parameters)
        {
            foreach (CustomAttributeValue<string> attribute in file.GetAttributes(parameter.GetCustomAttributes(), "System.Runtime.CompilerServices.NullableAttribute"))
                return attribute.FixedArguments[0].Value is byte value ? value == 2 : attribute.Get<ImmutableArray<CustomAttributeTypedArgument<string>>>(0)[0].Value is (byte)2;
        }

        byte? context = GetContext(method.GetCustomAttributes());
        for (TypeDefinitionHandle type = method.GetDeclaringType(); context is null && !type.IsNil; type = file.Reader.GetTypeDefinition(type).GetDeclaringType())
            context = GetContext(file.Reader.GetTypeDefinition(type).GetCustomAttributes());
        return context == 2;

        byte? GetContext(CustomAttributeHandleCollection attributes) =>
            file.GetAttributes(attributes, "System.Runtime.CompilerServices.NullableContextAttribute").Select(static attribute => (byte?)attribute.Get<byte>(0)).FirstOrDefault();
    }

    /// <summary>Gives the handle of each class or interface in a signature.</summary>
    /// <param name="takesArgument">Whether a generic type with one argument, such as <c>Task&lt;T&gt;</c>, gives this argument instead of itself.</param>
    private sealed class SignatureTypes(bool takesArgument) : ISignatureTypeProvider<EntityHandle, object?>
    {
        internal static readonly SignatureTypes Instance = new(takesArgument: false);

        /// <summary>Gives what the task of a method contains.</summary>
        internal static readonly SignatureTypes Results = new(takesArgument: true);

        public EntityHandle GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => handle;

        public EntityHandle GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => handle;

        public EntityHandle GetModifiedType(EntityHandle modifier, EntityHandle unmodifiedType, bool isRequired) => unmodifiedType;

        public EntityHandle GetArrayType(EntityHandle elementType, ArrayShape shape) => default;

        public EntityHandle GetByReferenceType(EntityHandle elementType) => default;

        public EntityHandle GetFunctionPointerType(MethodSignature<EntityHandle> signature) => default;

        public EntityHandle GetGenericInstantiation(EntityHandle genericType, ImmutableArray<EntityHandle> typeArguments) => takesArgument && typeArguments.Length == 1 ? typeArguments[0] : genericType;

        public EntityHandle GetGenericMethodParameter(object? genericContext, int index) => default;

        public EntityHandle GetGenericTypeParameter(object? genericContext, int index) => default;

        public EntityHandle GetPinnedType(EntityHandle elementType) => default;

        public EntityHandle GetPointerType(EntityHandle elementType) => default;

        public EntityHandle GetPrimitiveType(PrimitiveTypeCode typeCode) => default;

        public EntityHandle GetSZArrayType(EntityHandle elementType) => default;

        public EntityHandle GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }
}
