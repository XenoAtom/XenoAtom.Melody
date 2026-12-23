// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace XenoAtom.Melody.Services.Build;

/// <summary>An assembly that is only read and never loaded, so it can be for any platform.</summary>
internal sealed class AssemblyFile : IDisposable
{
    private readonly PEReader _file;

    internal AssemblyFile(string path)
    {
        _file = new PEReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        try
        {
            Reader = _file.GetMetadataReader();
            Name = Reader.GetString(Reader.GetAssemblyDefinition().Name);
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    internal MetadataReader Reader { get; }

    /// <summary>Gets the name of the assembly, without its version.</summary>
    internal string Name { get; }

    public void Dispose() => _file.Dispose();

    /// <summary>Gets the attributes that have a name.</summary>
    /// <param name="attributes">All attributes of a type, a method or a parameter.</param>
    /// <param name="fullName">The name of the attribute with its namespace.</param>
    internal IEnumerable<CustomAttributeValue<string>> GetAttributes(CustomAttributeHandleCollection attributes, string fullName) =>
        from handle in attributes
        let attribute = Reader.GetCustomAttribute(handle)
        where GetAttributeName(attribute) == fullName
        select attribute.DecodeValue(AttributeTypes.Instance);

    /// <summary>Gets the name of a type of this assembly with its namespace and the types around it, such as <c>Space.Outer+Inner</c>.</summary>
    internal string GetFullName(TypeDefinitionHandle handle)
    {
        TypeDefinition type = Reader.GetTypeDefinition(handle);
        TypeDefinitionHandle outer = type.GetDeclaringType();
        return outer.IsNil ? Join(Reader.GetString(type.Namespace), Reader.GetString(type.Name)) : $"{GetFullName(outer)}+{Reader.GetString(type.Name)}";
    }

    /// <summary>Gets the name of a type of another assembly, and the name of this assembly.</summary>
    internal (string? Assembly, string FullName) GetReference(TypeReferenceHandle handle)
    {
        TypeReference type = Reader.GetTypeReference(handle);
        string name = Reader.GetString(type.Name);
        switch (type.ResolutionScope.Kind)
        {
            case HandleKind.TypeReference:
                (string? assembly, string outer) = GetReference((TypeReferenceHandle)type.ResolutionScope);
                return (assembly, $"{outer}+{name}");
            case HandleKind.AssemblyReference:
                return (Reader.GetString(Reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name), Join(Reader.GetString(type.Namespace), name));
            default:
                return (null, Join(Reader.GetString(type.Namespace), name));
        }
    }

    private static string Join(string space, string name) => space.Length == 0 ? name : $"{space}.{name}";

    private string? GetAttributeName(CustomAttribute attribute)
    {
        switch (attribute.Constructor.Kind)
        {
            case HandleKind.MemberReference when Reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent is { Kind: HandleKind.TypeReference } type:
                return GetReference((TypeReferenceHandle)type).FullName;
            case HandleKind.MethodDefinition:
                return GetFullName(Reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType());
            default:
                return null;
        }
    }

    /// <summary>The types in the arguments of attributes. All enums of Melody are of the type <see cref="int"/>.</summary>
    private sealed class AttributeTypes : ICustomAttributeTypeProvider<string>
    {
        internal static readonly AttributeTypes Instance = new();

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSystemType() => "System.Type";

        public string GetSZArrayType(string elementType) => $"{elementType}[]";

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => reader.GetString(reader.GetTypeDefinition(handle).Name);

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => reader.GetString(reader.GetTypeReference(handle).Name);

        public string GetTypeFromSerializedName(string name) => name;

        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;

        public bool IsSystemType(string type) => type == "System.Type";
    }
}

/// <summary>Gets the values of an attribute.</summary>
internal static class AttributeValues
{
    /// <summary>Gets an argument of the constructor.</summary>
    internal static T Get<T>(this CustomAttributeValue<string> attribute, int index) => (T)attribute.FixedArguments[index].Value!;

    /// <summary>Gets an argument of the constructor that is an array.</summary>
    internal static T[] GetArray<T>(this CustomAttributeValue<string> attribute, int index) => ToArray<T>(attribute.Get<ImmutableArray<CustomAttributeTypedArgument<string>>>(index));

    /// <summary>Gets a property, or a default value if it was not set.</summary>
    internal static T Get<T>(this CustomAttributeValue<string> attribute, string property, T defaultValue)
    {
        CustomAttributeNamedArgument<string> argument = attribute.NamedArguments.FirstOrDefault(argument => argument.Name == property);
        return argument.Name is null ? defaultValue : (T)argument.Value!;
    }

    /// <summary>Gets a property that is an array, or an empty array.</summary>
    internal static T[] GetArray<T>(this CustomAttributeValue<string> attribute, string property) => ToArray<T>(attribute.Get(property, ImmutableArray<CustomAttributeTypedArgument<string>>.Empty));

    private static T[] ToArray<T>(ImmutableArray<CustomAttributeTypedArgument<string>> values) => values.Select(static item => (T)item.Value!).ToArray();
}
