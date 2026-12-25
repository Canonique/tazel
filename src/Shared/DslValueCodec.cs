// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Canonique.Tazel.Dsl.Common;

namespace Canonique.Tazel.PluginHost;

/// <summary>
/// Carries the settings a project file declared, and the globals a MODULE.csx set, across the boundary of the plugin
/// host: a closed set of value types (strings, numbers, booleans, the enums, versions, URLs, time spans, lists and
/// string-keyed maps) and the classes and structs of Canonique.Tazel.Dsl and Canonique.Tazel.PluginApi, nothing
/// else. A type of a plugin, a delegate or any other type is refused, so Tazel never creates an object of a type it
/// does not ship, and every value is checked as it is read: nulls where the type does not allow them, enum values
/// that are not defined, URLs that are not https, members that are missing or extra, depth and size.
/// </summary>
/// <remarks>
/// An object is written by member name, so both sides need the same types: <see cref="Schema"/> is a fingerprint of
/// them, and of the layout of the protocol's messages, that the handshake compares. A class with a constructor without
/// parameters is written as the properties it can set; one without as the properties its constructor takes by name.
/// Platforms, constraints and the short platform names have neither, and are written as
/// <see cref="Dsl.Common.PlatformWire"/> writes them.
/// </remarks>
internal static class DslValueCodec
{
    /// <summary>How deep values may nest.</summary>
    public const int MaxDepth = 32;

    /// <summary>How many values one encoded value may hold.</summary>
    public const int MaxValues = 1_000_000;

    private const byte Null = 0;
    private const byte Text = 1;
    private const byte Boolean = 2;
    private const byte Int32 = 3;
    private const byte Int64 = 4;
    private const byte Double = 5;
    private const byte EnumValue = 6;
    private const byte VersionValue = 7;
    private const byte UriValue = 8;
    private const byte TimeSpanValue = 9;
    private const byte List = 10;
    private const byte Map = 11;
    private const byte Object = 12;
    private const byte Declared = 13;

    private static readonly Assembly[] Allowed =
        [typeof(Dsl.DslException).Assembly, typeof(PluginApi.ITazelPlugin).Assembly];

    private static readonly ConcurrentDictionary<Type, Shape> Shapes = new();
    private static readonly Lazy<string> SchemaValue = new(ComputeSchema);

    /// <summary>
    /// A fingerprint of every type the codec may carry and of <see cref="PluginHostProtocol.Layout"/>; both sides must
    /// have the same.
    /// </summary>
    public static string Schema => SchemaValue.Value;

    /// <summary>Encodes <paramref name="value"/>, which must fit <paramref name="declared"/>.</summary>
    /// <exception cref="NotSupportedException">A value of a type that cannot cross; the message names it.</exception>
    public static byte[] Encode(object? value, Type declared)
    {
        ArgumentNullException.ThrowIfNull(declared);
        var writer = new PluginHostProtocol.PayloadWriter();
        var budget = MaxValues;
        Write(writer, value, declared, nullable: true, 0, ref budget, "the value");
        return writer.ToArray();
    }

    /// <summary>
    /// Decodes a value of <paramref name="declared"/>. A delegate member is not carried; <paramref name="delegates"/>
    /// gives its value, or it keeps its default.
    /// </summary>
    /// <exception cref="PluginHostProtocolException">The bytes are not a valid value of the type.</exception>
    public static object? Decode(byte[] bytes, Type declared, Func<Type, PropertyInfo, object?>? delegates = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(declared);
        var reader = new PluginHostProtocol.PayloadReader(bytes);
        var budget = MaxValues;
        var value = Read(reader, declared, nullable: true, 0, ref budget, delegates, "the value");
        reader.End();
        return value;
    }

    /// <summary>Whether a type is a class or struct of the assemblies the codec may create.</summary>
    public static bool IsCarried(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return Allowed.Contains(type.Assembly);
    }

    private static void Write(
        PluginHostProtocol.PayloadWriter writer, object? value, Type declared, bool nullable, int depth, ref int budget, string where)
    {
        if (depth > MaxDepth)
        {
            throw new NotSupportedException($"{where} nests deeper than {MaxDepth}");
        }

        if (--budget < 0)
        {
            throw new NotSupportedException($"{where} holds more than {MaxValues} values");
        }

        if (value is null)
        {
            if (!nullable)
            {
                throw new NotSupportedException($"{where} is null, which its type does not allow");
            }

            writer.Byte(Null);
            return;
        }

        var type = Nullable.GetUnderlyingType(declared) ?? declared;
        switch (value)
        {
            case string text when type == typeof(string) || type == typeof(object):
                writer.Byte(Text);
                writer.String(text);
                return;
            case bool flag when type == typeof(bool):
                writer.Byte(Boolean);
                writer.Byte(flag ? (byte)1 : (byte)0);
                return;
            case int number when type == typeof(int):
                writer.Byte(Int32);
                writer.Int(number);
                return;
            case long number when type == typeof(long):
                writer.Byte(Int64);
                writer.Long(number);
                return;
            case double number when type == typeof(double):
                writer.Byte(Double);
                writer.Long(BitConverter.DoubleToInt64Bits(number));
                return;
            case Enum when type.IsEnum && type == value.GetType() && IsCarried(type):
                writer.Byte(EnumValue);
                writer.Long(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
                return;
            case Version version when type == typeof(Version):
                writer.Byte(VersionValue);
                writer.String(version.ToString());
                return;
            case Uri uri when type == typeof(Uri):
                writer.Byte(UriValue);
                writer.String(uri.OriginalString);
                return;
            case TimeSpan span when type == typeof(TimeSpan):
                writer.Byte(TimeSpanValue);
                writer.Long(span.Ticks);
                return;
            case TargetConstraint or ConstraintSetting or PlatformNames when type.IsInstanceOfType(value):
                writer.Byte(Declared);
                writer.String(PlatformWire.EncodeDeclared(value));
                return;
        }

        if (MapValue(type) is { } valueType && value is IEnumerable entries)
        {
            var pairs = new List<(string Key, object? Value)>();
            foreach (var entry in entries)
            {
                var pair = entry.GetType();
                pairs.Add(((string)pair.GetProperty("Key")!.GetValue(entry)!, pair.GetProperty("Value")!.GetValue(entry)));
            }

            writer.Byte(Map);
            writer.Int(pairs.Count);
            foreach (var (key, item) in pairs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                writer.String(key);
                Write(writer, item, valueType, nullable: false, depth + 1, ref budget, $"{where}[\"{key}\"]");
            }

            return;
        }

        if (ListElement(type) is { } element && value is IEnumerable items && value is not string)
        {
            var list = items.Cast<object?>().ToList();
            writer.Byte(List);
            writer.Int(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                Write(writer, list[i], element, nullable: false, depth + 1, ref budget, $"{where}[{i}]");
            }

            return;
        }

        var actual = value.GetType();
        if (!IsCarried(actual) || !type.IsAssignableFrom(actual) || actual.IsEnum)
        {
            throw new NotSupportedException(
                $"{where} is a {actual.FullName}, which cannot cross the plugin host boundary; only the types of " +
                "Canonique.Tazel.Dsl and Canonique.Tazel.PluginApi can");
        }

        var shape = ShapeOf(actual) ?? throw new NotSupportedException(
            $"{where} is a {actual.FullName}, which Tazel cannot rebuild on the other side");
        writer.Byte(Object);
        writer.String(actual.FullName!);
        writer.Int(shape.Members.Count);
        foreach (var member in shape.Members)
        {
            writer.String(member.Name);
            Write(writer, member.Get(value), member.Type, member.Nullable, depth + 1, ref budget, $"{where}.{member.Name}");
        }
    }

    private static object? Read(
        PluginHostProtocol.PayloadReader reader, Type declared, bool nullable, int depth, ref int budget,
        Func<Type, PropertyInfo, object?>? delegates, string where)
    {
        if (depth > MaxDepth)
        {
            throw new PluginHostProtocolException($"{where} nests deeper than {MaxDepth}");
        }

        if (--budget < 0)
        {
            throw new PluginHostProtocolException($"{where} holds more than {MaxValues} values");
        }

        var tag = reader.Byte();
        var type = Nullable.GetUnderlyingType(declared) ?? declared;
        var allowsNull = nullable && (!declared.IsValueType || Nullable.GetUnderlyingType(declared) is not null);
        switch (tag)
        {
            case Null when allowsNull:
                return null;
            case Text when type == typeof(string) || type == typeof(object):
                return reader.String();
            case Boolean when type == typeof(bool):
                return reader.Byte() switch
                {
                    0 => false,
                    1 => true,
                    var other => throw new PluginHostProtocolException($"{where} is the boolean {other}"),
                };
            case Int32 when type == typeof(int):
                return reader.Int();
            case Int64 when type == typeof(long):
                return reader.Long();
            case Double when type == typeof(double):
                return BitConverter.Int64BitsToDouble(reader.Long());
            case EnumValue when type.IsEnum && IsCarried(type):
                return ReadEnum(type, reader.Long(), where);
            case VersionValue when type == typeof(Version):
                return Version.TryParse(reader.String(), out var version)
                    ? version
                    : throw new PluginHostProtocolException($"{where} is not a version");
            case UriValue when type == typeof(Uri):
                return ReadUri(reader.String(), where);
            case TimeSpanValue when type == typeof(TimeSpan):
                return TimeSpan.FromTicks(reader.Long());
            case Map when MapValue(type) is { } valueType:
                return ReadMap(reader, valueType, depth, ref budget, delegates, where);
            case List when ListElement(type) is { } element:
                return ReadList(reader, type, element, depth, ref budget, delegates, where);
            case Object:
                return ReadObject(reader, type, depth, ref budget, delegates, where);
            case Declared:
                return ReadDeclared(reader.String(), type, where);
            default:
                throw new PluginHostProtocolException($"{where} holds a value of the tag {tag}, which is not a {declared.Name}");
        }
    }

    private static object ReadEnum(Type type, long raw, string where)
    {
        var value = Enum.ToObject(type, raw);
        if (Enum.IsDefined(type, value))
        {
            return value;
        }

        if (type.IsDefined(typeof(FlagsAttribute), inherit: false))
        {
            var all = Enum.GetValues(type).Cast<object>()
                .Aggregate(0L, (bits, item) => bits | Convert.ToInt64(item, System.Globalization.CultureInfo.InvariantCulture));
            if ((raw & ~all) == 0)
            {
                return value;
            }
        }

        throw new PluginHostProtocolException($"{where} is {raw}, which is not a {type.Name}");
    }

    private static Uri ReadUri(string text, string where) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && Dsl.Module.Prelude.Remote.Takes(uri)
            ? uri
            : throw new PluginHostProtocolException($"{where} is not a URL Remote.From takes");

    // The types a constructor cannot rebuild, which travel as PlatformWire writes them.
    private static bool IsDeclared(Type type) =>
        type.IsAssignableTo(typeof(TargetConstraint)) || type == typeof(ConstraintSetting) || type == typeof(PlatformNames);

    private static object ReadDeclared(string text, Type declared, string where)
    {
        object value;
        try
        {
            value = PlatformWire.DecodeDeclared(text);
        }
        catch (FormatException error)
        {
            throw new PluginHostProtocolException($"{where} could not be rebuilt: {error.Message}", error);
        }

        return declared.IsInstanceOfType(value)
            ? value
            : throw new PluginHostProtocolException($"{where} is a {value.GetType().Name}, which is not a {declared.Name}");
    }

    private static object ReadMap(
        PluginHostProtocol.PayloadReader reader, Type valueType, int depth, ref int budget,
        Func<Type, PropertyInfo, object?>? delegates, string where)
    {
        var count = reader.Count(5);
        var map = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), valueType), StringComparer.Ordinal)!;
        for (var i = 0; i < count; i++)
        {
            var key = reader.String();
            if (map.Contains(key))
            {
                throw new PluginHostProtocolException($"{where} names \"{key}\" twice");
            }

            map[key] = Read(reader, valueType, nullable: false, depth + 1, ref budget, delegates, $"{where}[\"{key}\"]");
        }

        return map;
    }

    private static object ReadList(
        PluginHostProtocol.PayloadReader reader, Type type, Type element, int depth, ref int budget,
        Func<Type, PropertyInfo, object?>? delegates, string where)
    {
        var count = reader.Count(1);
        var array = Array.CreateInstance(element, count);
        for (var i = 0; i < count; i++)
        {
            array.SetValue(Read(reader, element, nullable: false, depth + 1, ref budget, delegates, $"{where}[{i}]"), i);
        }

        if (type.IsArray || type.IsInterface)
        {
            return array;
        }

        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element), count)!;
        foreach (var item in array)
        {
            list.Add(item);
        }

        return list;
    }

    private static object ReadObject(
        PluginHostProtocol.PayloadReader reader, Type declared, int depth, ref int budget,
        Func<Type, PropertyInfo, object?>? delegates, string where)
    {
        var name = reader.String();
        var actual = Allowed.Select(assembly => assembly.GetType(name, throwOnError: false)).FirstOrDefault(type => type is not null);
        if (actual is null || !declared.IsAssignableFrom(actual) || ShapeOf(actual) is not { } shape)
        {
            throw new PluginHostProtocolException($"{where} is a {name}, which is not a {declared.Name} Tazel can rebuild");
        }

        var count = reader.Count(5);
        if (count != shape.Members.Count)
        {
            throw new PluginHostProtocolException($"{where} has {count} members, and a {actual.Name} has {shape.Members.Count}");
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var member = reader.String();
            var known = shape.Find(member) ?? throw new PluginHostProtocolException($"{where} has the member {member}, which a {actual.Name} has not");
            if (values.ContainsKey(member))
            {
                throw new PluginHostProtocolException($"{where} has the member {member} twice");
            }

            values[member] = Read(reader, known.Type, known.Nullable, depth + 1, ref budget, delegates, $"{where}.{member}");
        }

        return shape.Create(values, delegates);
    }

    /// <summary>The value type of a string-keyed map type, or null.</summary>
    private static Type? MapValue(Type type)
    {
        if (!type.IsGenericType)
        {
            return null;
        }

        var definition = type.GetGenericTypeDefinition();
        var arguments = type.GetGenericArguments();
        return (definition == typeof(Dictionary<,>) || definition == typeof(IReadOnlyDictionary<,>) || definition == typeof(IDictionary<,>)) &&
            arguments[0] == typeof(string)
            ? arguments[1]
            : null;
    }

    /// <summary>The element type of a list type, or null.</summary>
    private static Type? ListElement(Type type)
    {
        if (type.IsArray)
        {
            return type.GetArrayRank() == 1 ? type.GetElementType() : null;
        }

        if (!type.IsGenericType)
        {
            return null;
        }

        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(List<>) || definition == typeof(IReadOnlyList<>) || definition == typeof(IList<>) ||
            definition == typeof(IEnumerable<>) || definition == typeof(IReadOnlyCollection<>) || definition == typeof(ICollection<>)
            ? type.GetGenericArguments()[0]
            : null;
    }

    private static Shape? ShapeOf(Type type) => Shapes.GetOrAdd(type, Shape.Build) is { Supported: true } shape ? shape : null;

    private static string ComputeSchema()
    {
        var text = new StringBuilder(PluginHostProtocol.Layout());
        foreach (var assembly in Allowed)
        {
            text.Append(assembly.GetName().Name).Append(' ').Append(assembly.GetName().Version).Append('\n');
            foreach (var type in assembly.GetTypes()
                         .Where(type => !type.Name.Contains('<', StringComparison.Ordinal) &&
                             !type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false))
                         .OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                text.Append(type.FullName).Append('\n');
                if (type.IsEnum)
                {
                    foreach (var name in Enum.GetNames(type))
                    {
                        text.Append("  ").Append(name).Append('=')
                            .Append(Convert.ToInt64(Enum.Parse(type, name), System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
                    }

                    continue;
                }

                if (IsDeclared(type))
                {
                    text.Append("  declared\n");
                }

                if (ShapeOf(type) is { } shape)
                {
                    foreach (var member in shape.Members)
                    {
                        text.Append("  ").Append(member.Name).Append(':').Append(member.Type.FullName)
                            .Append(member.Nullable ? "?" : "").Append('\n');
                    }
                }
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>One member of a carried type: its name, the type it is written and read as, and how it is read.</summary>
    private sealed record Member(string Name, Type Type, bool Nullable, Func<object, object?> Get);

    /// <summary>How a carried type is written and created.</summary>
    private sealed class Shape
    {
        private static readonly NullabilityInfoContext Nullability = new();

        private Type _type = typeof(object);
        private ConstructorInfo? _constructor;
        private ParameterInfo[] _parameters = [];
        private PropertyInfo[] _setters = [];
        private PropertyInfo[] _delegates = [];
        private Dictionary<string, Member> _byName = new(StringComparer.Ordinal);

        public bool Supported { get; private set; }

        public List<Member> Members { get; private set; } = [];

        public Member? Find(string name) => _byName.GetValueOrDefault(name);

        public static Shape Build(Type type)
        {
            var shape = new Shape { _type = type };
            if (!IsCarried(type) || IsDeclared(type) || type.IsAbstract || type.IsInterface || type.IsEnum || type.IsGenericTypeDefinition ||
                typeof(Delegate).IsAssignableFrom(type))
            {
                return shape;
            }

            const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property => property.GetIndexParameters().Length == 0 && property.GetMethod is { IsPublic: true })
                .GroupBy(property => property.Name, StringComparer.Ordinal)
                .Select(group => group.OrderByDescending(property => Depth(property.DeclaringType!)).First())
                .ToList();
            shape._delegates = properties.Where(property => typeof(Delegate).IsAssignableFrom(property.PropertyType) && Setter(property) is not null)
                .ToArray();
            var plain = properties.Where(property => !typeof(Delegate).IsAssignableFrom(property.PropertyType)).ToList();
            var parameterless = type.GetConstructor(Instance, Type.EmptyTypes);
            if (parameterless is not null || type.IsValueType)
            {
                shape._constructor = parameterless;
                shape._setters = plain.Where(property => Setter(property) is not null).OrderBy(property => property.Name, StringComparer.Ordinal).ToArray();
                shape.Members = shape._setters
                    .Select(property => new Member(property.Name, property.PropertyType, IsNullable(property), property.GetValue))
                    .ToList();
            }
            else
            {
                // The constructor that takes the most properties, each by its name.
                var byName = plain.ToDictionary(property => property.Name, StringComparer.OrdinalIgnoreCase);
                var constructor = type.GetConstructors(Instance)
                    .Where(candidate => candidate.GetParameters().Length > 0 &&
                        candidate.GetParameters().All(parameter => parameter.Name is { } name && byName.ContainsKey(name)))
                    .OrderByDescending(candidate => candidate.GetParameters().Length)
                    .FirstOrDefault();
                if (constructor is null || type.GetConstructors(Instance).Count(candidate =>
                        candidate.GetParameters().Length == constructor.GetParameters().Length &&
                        candidate.GetParameters().All(parameter => parameter.Name is { } name && byName.ContainsKey(name))) > 1)
                {
                    return shape;
                }

                shape._constructor = constructor;
                shape._parameters = constructor.GetParameters();
                shape.Members = shape._parameters
                    .Select(parameter =>
                    {
                        var property = byName[parameter.Name!];
                        return new Member(property.Name, parameter.ParameterType,
                            IsNullable(parameter) && IsNullable(property), property.GetValue);
                    })
                    .ToList();
            }

            if (shape.Members.Select(member => member.Name).Distinct(StringComparer.Ordinal).Count() != shape.Members.Count)
            {
                return shape;
            }

            shape._byName = shape.Members.ToDictionary(member => member.Name, StringComparer.Ordinal);
            shape.Supported = true;
            return shape;
        }

        public object Create(Dictionary<string, object?> values, Func<Type, PropertyInfo, object?>? delegates)
        {
            object instance;
            if (_parameters.Length > 0)
            {
                var arguments = Members.Select(member => values[member.Name]).ToArray();
                instance = Invoke(() => _constructor!.Invoke(arguments));
            }
            else
            {
                instance = _constructor is null ? Activator.CreateInstance(_type)! : Invoke(() => _constructor.Invoke([]));
                foreach (var property in _setters)
                {
                    var value = values[property.Name];
                    Invoke(() =>
                    {
                        Setter(property)!.Invoke(instance, [value]);
                        return instance;
                    });
                }
            }

            if (delegates is not null)
            {
                foreach (var property in _delegates)
                {
                    if (delegates(instance.GetType(), property) is { } value)
                    {
                        Setter(property)!.Invoke(instance, [value]);
                    }
                }
            }

            return instance;
        }

        private static object Invoke(Func<object> create)
        {
            try
            {
                return create();
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                throw new PluginHostProtocolException($"a value could not be rebuilt: {error.InnerException.Message}", error.InnerException);
            }
        }

        private static MethodInfo? Setter(PropertyInfo property) =>
            property.DeclaringType!.GetProperty(property.Name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                ?.GetSetMethod(nonPublic: true);

        private static int Depth(Type type)
        {
            var depth = 0;
            for (var current = type.BaseType; current is not null; current = current.BaseType)
            {
                depth++;
            }

            return depth;
        }

        private static bool IsNullable(PropertyInfo property)
        {
            if (property.PropertyType.IsValueType)
            {
                return System.Nullable.GetUnderlyingType(property.PropertyType) is not null;
            }

            lock (Nullability)
            {
                return Nullability.Create(property).ReadState != NullabilityState.NotNull;
            }
        }

        private static bool IsNullable(ParameterInfo parameter)
        {
            if (parameter.ParameterType.IsValueType)
            {
                return System.Nullable.GetUnderlyingType(parameter.ParameterType) is not null;
            }

            lock (Nullability)
            {
                return Nullability.Create(parameter).WriteState != NullabilityState.NotNull;
            }
        }
    }
}
