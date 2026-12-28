using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace Tamp;

/// <summary>
/// Resolves <c>[Parameter]</c>-annotated properties on a build instance from
/// command-line arguments, environment variables, and property defaults — in
/// that order of precedence.
/// </summary>
/// <remarks>
/// <para>
/// A value is made from text for <c>string</c>, <c>bool</c>, enums, the numeric types, <c>char</c>,
/// <c>DateTime</c> and <see cref="AbsolutePath"/>; for any type with a <see cref="TypeConverter"/> that takes
/// text (<c>Uri</c>, <c>Guid</c>, <c>TimeSpan</c>, <c>Version</c>, a class of the build's own); and for any
/// type with a public static <c>Parse(string)</c>. Text is read with the invariant culture.
/// </para>
/// <para>
/// A one-dimensional array of these is a list. <c>--feeds a b</c> gives two items: every word up to the next
/// <c>--switch</c>. <c>--feeds=a</c> and the environment variable give one item, whatever is in it.
/// </para>
/// <para>
/// Converters and <c>Parse</c> methods are found by reflection, as the members themselves are, so a build that
/// is trimmed can lose them. Tamp doesn't support trimming a build (ADR 0011).
/// </para>
/// <para>
/// Secret resolution is intentionally NOT in this binder. Secrets resolve
/// lazily (only when a target that needs them is about to run) and through
/// a separate path that includes CI/local secret stores. See ADR 0005
/// (deferred) for the eventual contract.
/// </para>
/// </remarks>
public static class ParameterBinder
{
    /// <summary>
    /// Bind every <c>[Parameter]</c>-decorated member on <paramref name="build"/>.
    /// </summary>
    /// <param name="build">The build instance whose parameters to populate.</param>
    /// <param name="args">Command-line arguments, e.g., from <c>Main</c>.</param>
    /// <param name="getEnv">
    /// Environment-variable lookup. Pass <see cref="Environment.GetEnvironmentVariable(string)"/>
    /// in production; pass a fake in tests.
    /// </param>
    /// <param name="tolerateInjectionFailures">
    /// When <c>true</c>, per-member exceptions raised by <see cref="ValueInjectionAttribute"/>
    /// resolution are swallowed silently and the member retains its declared default.
    /// Used during <c>--list</c> / <c>--list-tree</c> invocations where target
    /// introspection should not fail because a tool isn't yet on PATH
    /// (HoldFast friction #20 — TAM-209). Default <c>false</c> preserves
    /// the historic fail-fast behavior for normal builds.
    /// </param>
    public static void Bind(
        TampBuild build,
        string[] args,
        Func<string, string?> getEnv,
        bool tolerateInjectionFailures = false)
    {
        if (build is null) throw new ArgumentNullException(nameof(build));
        if (args is null) throw new ArgumentNullException(nameof(args));
        if (getEnv is null) throw new ArgumentNullException(nameof(getEnv));

        var cliValues = ParseCli(args);

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = build.GetType();

        // Phase 1: ValueInjection attributes (Solution, GitRepository, future
        // codegen-style auto-loaders). These run before [Parameter] binding
        // so [Parameter] resolution can read injected values if it ever
        // needs to (none today, but the ordering is intentional).
        BindInjectedValues(build, type, flags, tolerateInjectionFailures);

        foreach (var member in EnumerateAnnotatedMembers(type, flags))
        {
            if (member.Attribute is null) continue;
            var attr = member.Attribute;
            var memberType = member.MemberType;
            var key = CliKeys(member).FirstOrDefault(cliValues.ContainsKey);
            var rawValue = key is not null ? cliValues[key]
                : EnvironmentKeys(attr.EnvironmentVariable, member.Name).Select(getEnv).FirstOrDefault(v => !string.IsNullOrEmpty(v));

            if (rawValue is null) continue;  // No CLI / env value; keep the property's default.

            var words = key is null ? [rawValue] : WordsAfter(args, key);
            if (ListItem(memberType) is { } itemType)
            {
                var list = Array.CreateInstance(itemType, words.Count);
                for (var i = 0; i < words.Count; i++) list.SetValue(FromText(member, words[i], itemType), i);
                member.SetValue(build, list);
                continue;
            }

            // A switch with nothing after it is "true". That is right for a bool, usual for a string, and would be a path too.
            if (words.Count == 0 && memberType != typeof(object) && !IsConvertible(memberType))
                throw new InvalidOperationException(
                    $"Failed to bind parameter '{member.Name}' (type {NameOf(memberType)}): --{key} has no value after it.");

            member.SetValue(build, FromText(member, rawValue, memberType));
        }
    }

    private static object? FromText(AnnotatedMember member, string text, Type type)
    {
        try
        {
            return Convert(text, type);
        }
        catch (Exception ex)
        {
            var from = HoldsSecret(member.MemberType) ? "" : $" from value '{text}'";
            throw new InvalidOperationException(
                $"Failed to bind parameter '{member.Name}' (type {NameOf(member.MemberType)}){from}: {ex.Message}",
                ex);
        }
    }

    // `Secret`, `Secret[]`, `List<Secret>`: no value of these is repeated in a message.
    private static bool HoldsSecret(Type type)
        => type == typeof(Secret) || (type.GetElementType() is { } item && HoldsSecret(item)) || type.GetGenericArguments().Any(HoldsSecret);

    /// <summary>The type of the items when a parameter of <paramref name="type"/> takes a list, else null.</summary>
    private static Type? ListItem(Type type)
        => type.IsSZArray && type.GetElementType() is { IsArray: false } item ? item : null;

    /// <summary>What follows the last <c>--key</c>, up to the next switch; the one value of <c>--key=value</c>.</summary>
    private static IReadOnlyList<string> WordsAfter(string[] args, string key)
    {
        var last = Array.FindLastIndex(args, a => a == "--" + key || a.StartsWith("--" + key + "=", StringComparison.Ordinal));
        return args[last].Length > key.Length + 2
            ? [args[last][(key.Length + 3)..]]
            : args.Skip(last + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
    }

    private static void BindInjectedValues(TampBuild build, Type type, BindingFlags flags, bool tolerateFailures)
    {
        foreach (var p in type.GetProperties(flags))
        {
            var attr = p.GetCustomAttribute<ValueInjectionAttribute>(inherit: true);
            if (attr is null) continue;
            if (!p.CanWrite) continue;
            if (p.GetIndexParameters().Length > 0) continue;
            try
            {
                var value = attr.GetValue(p, p.PropertyType);
                p.SetValue(build, value);
            }
            catch (Exception ex)
            {
                if (tolerateFailures) continue;
                throw new InvalidOperationException(
                    $"Failed to inject value into '{p.Name}' via [{attr.GetType().Name}]: {ex.Message}",
                    ex);
            }
        }
        foreach (var f in type.GetFields(flags))
        {
            var attr = f.GetCustomAttribute<ValueInjectionAttribute>(inherit: true);
            if (attr is null) continue;
            // readonly fields are deliberately allowed: reflection can still
            // write them, and the NUKE-style `readonly Solution Solution;`
            // idiom is what most build scripts use.
            try
            {
                var value = attr.GetValue(f, f.FieldType);
                f.SetValue(build, value);
            }
            catch (Exception ex)
            {
                if (tolerateFailures) continue;
                throw new InvalidOperationException(
                    $"Failed to inject value into '{f.Name}' via [{attr.GetType().Name}]: {ex.Message}",
                    ex);
            }
        }
    }

    /// <summary>
    /// The set of CLI keys (kebab-case, without the <c>--</c>) that bind a declared
    /// <c>[Parameter]</c> member on <paramref name="buildType"/> — an explicit
    /// <c>[Parameter(Name = "…")]</c> wins, else the member name kebab-cased. Used by the
    /// invocation parser to tell a real <c>--param</c> from a typo so unknown flags can
    /// fail closed instead of being silently ignored (#70).
    /// </summary>
    internal static IReadOnlySet<string> CliKeys(Type buildType)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in EnumerateAnnotatedMembers(buildType, flags))
            keys.UnionWith(CliKeys(m));
        return keys;
    }

    /// <summary>Those of <see cref="CliKeys(Type)"/> that take a list: every word up to the next switch.</summary>
    internal static IReadOnlySet<string> ListKeys(Type buildType)
        => EnumerateAnnotatedMembers(buildType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => ListItem(m.MemberType) is not null)
            .SelectMany(CliKeys)
            .ToHashSet(StringComparer.Ordinal);

    // Up to 1.21 a capital after an underscore got a separator of its own: `my_Value` was `--my_-value` and `MY__VALUE`
    // (#289). Those spellings still work, and win over the new ones: nobody uses one by accident.
    private static IEnumerable<string> CliKeys(AnnotatedMember member)
        => member.Attribute.Name is { } name ? [name]
            : new[] { Separate(member.Name, '-', doubled: true).ToLowerInvariant(), ToKebabCase(member.Name) }.Distinct();

    /// <summary>
    /// The environment variables a member is read from, in order: the one its attribute names, else the old spelling of
    /// its name in UPPER_SNAKE_CASE where that differs (#289), then <see cref="ToUpperSnakeCase"/>.
    /// </summary>
    internal static IEnumerable<string> EnvironmentKeys(string? explicitName, string memberName)
        => explicitName is not null ? [explicitName]
            : new[] { Separate(memberName, '_', doubled: true).ToUpperInvariant(), ToUpperSnakeCase(memberName) }.Distinct();

    private static IEnumerable<AnnotatedMember> EnumerateAnnotatedMembers(Type type, BindingFlags flags)
    {
        foreach (var p in type.GetProperties(flags))
        {
            var attr = p.GetCustomAttribute<ParameterAttribute>(inherit: true);
            if (attr is null) continue;
            if (!p.CanWrite) continue;
            if (p.GetIndexParameters().Length > 0) continue;
            yield return new AnnotatedMember(p.Name, p.PropertyType, attr,
                (instance, value) => p.SetValue(instance, value));
        }
        foreach (var f in type.GetFields(flags))
        {
            var attr = f.GetCustomAttribute<ParameterAttribute>(inherit: true);
            if (attr is null) continue;
            // readonly fields are deliberately allowed — reflection can still
            // write them. Match the NUKE-style `[Parameter] readonly string X;`
            // idiom that build scripts conventionally use.
            yield return new AnnotatedMember(f.Name, f.FieldType, attr,
                (instance, value) => f.SetValue(instance, value));
        }
    }

    /// <summary>
    /// Parse <paramref name="args"/> into a flag→value map. Supports both
    /// <c>--name value</c> and <c>--name=value</c> forms; bare flags
    /// (<c>--quiet</c>) become <c>name=true</c>. Of several words after one
    /// flag this has the first: which flags take a list is up to the build.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseCli(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var tok = args[i];
            if (!tok.StartsWith("--", StringComparison.Ordinal)) continue;

            var rest = tok[2..];
            if (rest.Length == 0) continue;

            var eq = rest.IndexOf('=');
            if (eq >= 0)
            {
                var k = rest[..eq];
                var v = rest[(eq + 1)..];
                if (k.Length > 0) result[k] = v;
                continue;
            }

            // Look ahead for a value; if next token is another flag or
            // missing, treat current as a boolean flag.
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                result[rest] = args[i + 1];
                i++;
            }
            else
            {
                result[rest] = "true";
            }
        }
        return result;
    }

    /// <summary>Converts a string from CLI/env into the member's declared type.</summary>
    internal static object? Convert(string raw, Type targetType)
    {
        var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (underlying == typeof(string) || underlying == typeof(object)) return raw;

        if (underlying == typeof(bool))
        {
            if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return false;
            if (raw == "1") return true;
            if (raw == "0") return false;
            throw new FormatException($"Cannot interpret '{raw}' as a boolean.");
        }

        // One with a converter of its own can have other names for its members.
        if (underlying.IsEnum && !(underlying.IsDefined(typeof(TypeConverterAttribute), inherit: false) && !Enum.TryParse(underlying, raw, ignoreCase: true, out _)))
        {
            return Enum.Parse(underlying, raw, ignoreCase: true);
        }

        // Common scalar types via Convert.ChangeType (IConvertible).
        if (IsConvertible(underlying) && !underlying.IsEnum)
        {
            return System.Convert.ChangeType(raw, underlying, CultureInfo.InvariantCulture);
        }

        if (underlying == typeof(AbsolutePath)) return AbsolutePath.Create(raw);

        if (TextConverter(underlying) is { } convert)
        {
            return convert(raw) is { } value && underlying.IsInstanceOfType(value) ? value
                : throw new FormatException($"'{raw}' gives no {NameOf(underlying)}.");
        }

        throw new InvalidOperationException(
            $"No conversion from string to {NameOf(underlying)} is registered. {Advice(underlying)}");
    }

    // .NET's own scalars. A class that implements IConvertible says nothing about making one from text.
    private static bool IsConvertible(Type type)
        => Type.GetTypeCode(Nullable.GetUnderlyingType(type) ?? type) is not (TypeCode.Object or TypeCode.DBNull or TypeCode.Empty);

    // The type's TypeConverter, else its public static Parse.
    private static Func<string, object?>? TextConverter(Type type)
    {
        var converter = TypeDescriptor.GetConverter(type);
        if (converter.CanConvertFrom(typeof(string)))
        {
            // Those of .NET make the year 1 of an empty text (DateOnly, TimeOnly, DateTimeOffset).
            var isDotNets = converter.GetType().Assembly == typeof(TypeDescriptor).Assembly;
            return text => isDotNets && string.IsNullOrWhiteSpace(text) ? null : converter.ConvertFromInvariantString(text);
        }

        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DoNotWrapExceptions;
        if (type.GetMethod("Parse", flags, [typeof(string), typeof(IFormatProvider)]) is { } invariant && type.IsAssignableFrom(invariant.ReturnType))
            return text => invariant.Invoke(null, flags, null, [text, CultureInfo.InvariantCulture], null);
        if (type.GetMethod("Parse", flags, [typeof(string)]) is { } parse && type.IsAssignableFrom(parse.ReturnType))
            return text => parse.Invoke(null, flags, null, [text], null);
        return null;
    }

    private static string Advice(Type type)
    {
        if (type == typeof(Secret)) return "Mark it [Secret] in place of [Parameter].";
        if (!type.IsArray && typeof(IEnumerable).IsAssignableFrom(type) && type.GetGenericArguments() is [var item])
            return $"For a list, declare it as an array: {NameOf(item)}[].";
        var isTheBuilds = !type.IsArray && type.Namespace?.Split('.')[0] != "System";
        return "Declare it as a string and convert that where it is used"
            + (!isTheBuilds ? "." : ", or give the type a [TypeConverter] or a public static Parse(string).");
    }

    // `TimeSpan?`, `List<String>`, `String[]`; Type.Name has "Nullable`1" for the first.
    private static string NameOf(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } inner) return NameOf(inner) + "?";
        if (type.IsArray) return $"{NameOf(type.GetElementType()!)}[{new string(',', type.GetArrayRank() - 1)}]";
        return type.IsGenericType && type.Name.IndexOf('`') is > 0 and var tick
            ? $"{type.Name[..tick]}<{string.Join(", ", type.GetGenericArguments().Select(NameOf))}>"
            : type.Name;
    }

    /// <summary>
    /// Convert PascalCase or camelCase to kebab-case (e.g., MyValue → my-value). An underscore is kept, and separates by
    /// itself (my_Value → my_value).
    /// </summary>
    public static string ToKebabCase(string name)
        => string.IsNullOrEmpty(name) ? name : Separate(name, '-').ToLowerInvariant();

    /// <summary>Convert PascalCase to UPPER_SNAKE_CASE (e.g., MyValue → MY_VALUE, my_Value → MY_VALUE).</summary>
    public static string ToUpperSnakeCase(string name)
        => string.IsNullOrEmpty(name) ? name : Separate(name, '_').ToUpperInvariant();

    // Put a separator before each capital that starts a word. `doubled` also puts one after an underscore, as up to 1.21.
    private static string Separate(string name, char separator, bool doubled = false)
    {
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var startsWord = i > 0 && char.IsUpper(name[i])
                && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1])));
            if (startsWord && (doubled || name[i - 1] != '_')) sb.Append(separator);
            sb.Append(name[i]);
        }
        return sb.ToString();
    }

    private sealed record AnnotatedMember(
        string Name,
        Type MemberType,
        ParameterAttribute Attribute,
        Action<object, object?> SetValue);
}
