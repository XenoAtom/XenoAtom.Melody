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

namespace XenoAtom.Melody.Services.Build;

/// <summary>Makes a <see cref="ServiceManifest"/> from the compiled assembly of a service.</summary>
/// <remarks>The analyzers have already checked the class, its constructor and the names.</remarks>
internal sealed class ManifestReader : IDisposable
{
    private const string Namespace = "XenoAtom.Melody.Services.";

    private readonly AssemblyFile _service;
    private readonly ImmutableArray<string> _libraries;
    private readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AssemblyFile?> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Opens the assembly.</summary>
    /// <param name="assembly">The assembly of the service.</param>
    /// <param name="references">The assemblies that the compiler got. The contracts are in them.</param>
    /// <param name="libraries">The assemblies that the service brings along. They can call contracts for it.</param>
    internal ManifestReader(string assembly, IEnumerable<string> references, IEnumerable<string> libraries)
    {
        _service = new AssemblyFile(assembly);
        _files.Add(_service.Name, _service);
        _libraries = [.. libraries.Where(static path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))];
        foreach (string path in references) _paths[Path.GetFileNameWithoutExtension(path)] = path;
    }

    private readonly record struct TypeInFile(AssemblyFile File, TypeDefinition Type, string FullName);

    private sealed record Contract(string Name, ContractVersion Version, string Hash, string Assembly, string FullName, IReadOnlyDictionary<string, (string Name, PermissionLevel Level)> Permissions);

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
        (TypeInFile service, CustomAttributeValue<string> attribute) = FindService();
        ILookup<string, CustomAttributeValue<string>> attributes = new[] { "WaitFor", "SetsCondition", "UseDevice", "UseKernelRight", "UseNetwork", "UseStateDirectory", "ServiceLimits" }
            .SelectMany(name => GetAttributes(service, name).Select(value => (Name: name, Value: value))).ToLookup(static item => item.Name, static item => item.Value);
        CustomAttributeValue<string>[] limits = [.. attributes["ServiceLimits"]];
        return new ServiceManifest
        {
            Id = attribute.Get<string>(0),
            Version = version,
            Entry = entry,
            Start = (ServiceStart)attribute.Get("Start", 0),
            Provides = [.. FindProvided(service).Select(static contract => new ProvidedContract
            {
                Contract = contract.Name,
                Version = contract.Version,
                Hash = contract.Hash,
                Permissions = GetLevels(contract),
            })],
            Use = new ServiceRequests
            {
                Contracts = FindUsed(service),
                Devices = [.. attributes["UseDevice"].Select(static device => new DeviceRequest { Class = device.Get<string>(0), ReadWrite = device.Get("ReadWrite", false) })],
                Kernel = [.. attributes["UseKernelRight"].Select(static right => (KernelRight)right.Get<int>(0)).Distinct()],
                Network = attributes["UseNetwork"].Select(static network => new NetworkRequest { Listen = network.GetArray<int>("Listen") }).FirstOrDefault(),
                State = attributes["UseStateDirectory"].Any(),
            },
            WaitFor = [.. attributes["WaitFor"].Select(static condition => condition.Get<string>(0)).Distinct()],
            Sets = [.. attributes["SetsCondition"].Select(static condition => condition.Get<string>(0)).Distinct()],
            Limits = new ResourceLimits { MemoryMiB = GetLimit("MemoryMiB"), Processes = GetLimit("Processes"), CpuPercent = GetLimit("CpuPercent"), OpenFiles = GetLimit("OpenFiles") },
        };

        int? GetLimit(string name) => limits.Length > 0 && limits[0].NamedArguments.Any(argument => argument.Name == name) ? limits[0].Get(name, 0) : null;
    }

    private static IEnumerable<CustomAttributeValue<string>> GetAttributes(TypeInFile type, string name) => type.File.GetAttributes(type.Type.GetCustomAttributes(), $"{Namespace}{name}Attribute");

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

    private (TypeInFile Service, CustomAttributeValue<string> Attribute) FindService()
    {
        (TypeInFile, CustomAttributeValue<string>)[] services =
        [
            .. from handle in _service.Reader.TypeDefinitions
               let type = new TypeInFile(_service, _service.Reader.GetTypeDefinition(handle), _service.GetFullName(handle))
               from attribute in GetAttributes(type, "MelodyService")
               select (type, attribute),
        ];
        return services.Length switch
        {
            1 => services[0],
            0 => throw new ManifestException("MEL101", "The project has the output type MelodyService, and no class with a [MelodyService]."),
            _ => throw new ManifestException("MEL001", "The project has more than one class with a [MelodyService]. A process runs one service, so each one needs a project of its own."),
        };
    }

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

    /// <summary>Finds the contracts among the parameters of the constructor, and the permissions for what the code calls.</summary>
    private ContractRequest[] FindUsed(TypeInFile service)
    {
        MetadataReader reader = service.File.Reader;
        MethodDefinition constructor = service.Type.GetMethods().Select(reader.GetMethodDefinition)
            .Single(method => reader.StringComparer.Equals(method.Name, ".ctor") && (method.Attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Assembly or MethodAttributes.FamORAssem);
        ImmutableArray<EntityHandle> types = constructor.DecodeSignature(ParameterTypes.Instance, null).ParameterTypes;
        ILookup<int, Parameter> parameters = constructor.GetParameters().Select(reader.GetParameter).ToLookup(static parameter => parameter.SequenceNumber);

        var used = new List<(Contract Contract, bool IsOptional)>();
        for (int i = 0; i < types.Length; i++)
        {
            if (GetContract(service.File, types[i]) is not { } contract) continue;
            if (contract.Assembly == _service.Name)
                throw new ManifestException("MEL105", $"The service uses the contract {contract.Name}, which is a part of its own project. The service that offers it needs it too, so it belongs to a project of its own.");
            bool isOptional = IsNullable(service, constructor, parameters[i + 1]);
            int index = used.FindIndex(item => item.Contract.FullName == contract.FullName);
            if (index < 0) used.Add((contract, isOptional));
            else if (!isOptional) used[index] = (contract, false);
        }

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

    /// <summary>Finds the methods of contracts that the service and the libraries that it brings along call. An assembly has a list of all methods of others that it uses.</summary>
    private Dictionary<string, HashSet<string>> FindPermissions(Contract[] contracts)
    {
        Dictionary<string, HashSet<string>> permissions = contracts.ToDictionary(static contract => contract.FullName, static _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        if (contracts.All(static contract => contract.Permissions.Count == 0)) return permissions;

        Add(_service);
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
            using (file) Add(file);
        }
        return permissions;

        void Add(AssemblyFile file)
        {
            foreach (MemberReferenceHandle handle in file.Reader.MemberReferences)
            {
                MemberReference member = file.Reader.GetMemberReference(handle);
                if (member.Parent.Kind != HandleKind.TypeReference) continue;
                (string? assembly, string fullName) = file.GetReference((TypeReferenceHandle)member.Parent);
                foreach (Contract contract in contracts)
                {
                    if (contract.FullName == fullName && contract.Assembly == assembly && contract.Permissions.TryGetValue(file.Reader.GetString(member.Name), out (string Name, PermissionLevel) permission))
                        permissions[fullName].Add(permission.Name);
                }
            }

            // A helper beside its contract calls MethodDef, not MemberRef. Generated dispatchers also call every method,
            // but those are calls received from somebody else, not permissions that this service asks for.
            Dictionary<string, Contract> local = contracts.Where(contract => contract.Assembly == file.Name && contract.Permissions.Count > 0)
                .ToDictionary(static contract => contract.FullName, StringComparer.Ordinal);
            if (local.Count == 0) return;
            foreach (TypeDefinitionHandle typeHandle in file.Reader.TypeDefinitions)
            {
                if (IsDispatcher(file, typeHandle)) continue;
                foreach (MethodDefinitionHandle methodHandle in file.Reader.GetTypeDefinition(typeHandle).GetMethods())
                {
                    foreach (MethodDefinitionHandle calledHandle in file.GetLocalMethodReferences(file.Reader.GetMethodDefinition(methodHandle)))
                    {
                        MethodDefinition called = file.Reader.GetMethodDefinition(calledHandle);
                        string name = file.GetFullName(called.GetDeclaringType());
                        if (local.TryGetValue(name, out Contract? contract) && contract.Permissions.TryGetValue(file.Reader.GetString(called.Name), out var permission))
                            permissions[name].Add(permission.Name);
                    }
                }
            }
        }
    }

    private bool IsDispatcher(AssemblyFile file, TypeDefinitionHandle handle)
    {
        // Include nested lambdas and state machines belonging to the dispatcher.
        for (; !handle.IsNil; handle = file.Reader.GetTypeDefinition(handle).GetDeclaringType())
        {
            if (Resolve(file, file.Reader.GetTypeDefinition(handle).BaseType) is { } parent &&
                parent.File.Name == "XenoAtom.JsonRpc" && parent.FullName == "XenoAtom.JsonRpc.JsonRpcContractInfo`1")
                return true;
        }
        return false;
    }

    private Contract? GetContract(AssemblyFile file, EntityHandle handle)
    {
        if (Resolve(file, handle) is not { } type || (type.Type.Attributes & TypeAttributes.Interface) == 0) return null;
        CustomAttributeValue<string>[] attributes = [.. GetAttributes(type, "MelodyContract")];
        if (attributes.Length == 0) return null;

        string name = attributes[0].Get<string>(0);
        int major = attributes[0].Get<int>(1);
        string document = (major == 1 ? name : $"{name}.v{major}") + ".openrpc.json";
        string? hash = type.File.GetAttributes(type.File.Reader.GetAssemblyDefinition().GetCustomAttributes(), "XenoAtom.JsonRpc.Generated.JsonRpcGeneratedFileAttribute")
            .Where(value => value.Get<string>(0) == document).Select(static value => value.Get<string?>("Hash", null)).FirstOrDefault();
        if (hash is null) throw new ManifestException("MEL103", $"The contract {name} in {type.File.Name} has no description. Its project needs the SDK XenoAtom.Melody.Sdk, which generates it.");

        var permissions = new Dictionary<string, (string, PermissionLevel)>(StringComparer.Ordinal);
        foreach (MethodDefinitionHandle methodHandle in type.Type.GetMethods())
        {
            MethodDefinition method = type.File.Reader.GetMethodDefinition(methodHandle);
            foreach (CustomAttributeValue<string> permission in type.File.GetAttributes(method.GetCustomAttributes(), $"{Namespace}RequiresPermissionAttribute"))
                permissions[type.File.Reader.GetString(method.Name)] = (permission.Get<string>(0), (PermissionLevel)permission.Get<int>(1));
        }
        return new Contract(name, new ContractVersion(major, attributes[0].Get("Minor", 0)), hash, type.File.Name, type.FullName, permissions);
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
                EntityHandle definitionHandle = file.Reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(ParameterTypes.Instance, null);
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

    /// <summary>Gives the handle of each parameter that is a class or an interface.</summary>
    private sealed class ParameterTypes : ISignatureTypeProvider<EntityHandle, object?>
    {
        internal static readonly ParameterTypes Instance = new();

        public EntityHandle GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => handle;

        public EntityHandle GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => handle;

        public EntityHandle GetModifiedType(EntityHandle modifier, EntityHandle unmodifiedType, bool isRequired) => unmodifiedType;

        public EntityHandle GetArrayType(EntityHandle elementType, ArrayShape shape) => default;

        public EntityHandle GetByReferenceType(EntityHandle elementType) => default;

        public EntityHandle GetFunctionPointerType(MethodSignature<EntityHandle> signature) => default;

        public EntityHandle GetGenericInstantiation(EntityHandle genericType, ImmutableArray<EntityHandle> typeArguments) => genericType;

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
