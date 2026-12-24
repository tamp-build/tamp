using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Tamp.Migrate.Verify;

namespace Tamp.Cli.Mcp;

/// <summary>
/// Follows a compiled build from its entry point to <c>Tamp.TampBuild.Execute&lt;T&gt;</c> of Tamp.Core, and refuses it when
/// it can't, or when something on the way could be another build system. It reads what the compiler wrote, so an alias, an
/// <c>#if</c>, a file that isn't compiled, or a type that only has the right name makes no difference; that <c>T</c> derives
/// from Tamp's <c>TampBuild</c> is the compiler's own constraint on the call. Nothing is loaded or run.
/// <para>
/// On the way there may be the build's own code (which is followed), everyday types of .NET (not the ones that start a
/// process or load code), and resolved <c>Tamp.*</c> packages. Any other type, in whatever instruction or type argument it
/// stands, is a refusal: using it can run its code. So is a <c>Main</c> that never reads its arguments: a <c>--list</c> would not
/// get to Tamp, and the default target would run instead.
/// </para>
/// <para>
/// Not looked at: what <c>Execute&lt;T&gt;</c> does from there on, which includes the build class's constructor and field
/// initializers; what the runtime is told to load (startup hooks); the initializers of referenced assemblies.
/// </para>
/// </summary>
internal static class BuildEntryPoint
{
    private const int MaxMethods = 5000;

    /// <param name="assembly">The build's own assembly: what <c>dotnet run</c> starts.</param>
    /// <param name="resolved">Names of the packages and projects the build resolves to.</param>
    /// <returns>Null when it is proven; otherwise what stands in the way, as the end of a sentence.</returns>
    public static string? Problem(string assembly, IReadOnlyCollection<string> resolved)
    {
        try
        {
            using var stream = File.OpenRead(assembly);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata || pe.PEHeaders.CorHeader is not { } header) return "its output is not a .NET assembly";
            return new Walk(pe, pe.GetMetadataReader(), resolved).Problem(header.EntryPointTokenOrRelativeVirtualAddress);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            return "its compiled output could not be read";
        }
    }

    // Names of the assemblies in the shared framework this process runs on.
    private static readonly Lazy<HashSet<string>> Framework = new(() =>
        Path.GetDirectoryName(typeof(object).Assembly.Location) is { Length: > 0 } directory
            ? Directory.EnumerateFiles(directory, "*.dll").Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "System.Runtime", "System.Private.CoreLib", "System.Console", "System.Linq", "System.Collections", "System.Threading" });

    // What a Main may use of it. No Process, Activator, AppDomain, Type or reflection: those can run anything.
    private static readonly HashSet<string> Namespaces = new(StringComparer.Ordinal)
    {
        "System.Collections", "System.Collections.Generic", "System.Collections.Immutable", "System.Globalization", "System.IO", "System.Linq",
        "System.Runtime.CompilerServices", "System.Runtime.ExceptionServices", "System.Text", "System.Text.RegularExpressions",
        "System.Threading", "System.Threading.Tasks",
    };

    private static readonly HashSet<string> SystemTypes = new(StringComparer.Ordinal)
    {
        "Array", "Boolean", "Byte", "Char", "Comparison`1", "Console", "ConsoleColor", "Convert", "DateOnly", "DateTime", "DateTimeOffset", "Decimal", "Double",
        "Enum", "Environment", "GC", "Guid", "IAsyncDisposable", "IComparable", "IComparable`1", "IDisposable", "IEquatable`1", "Index", "Int16", "Int32", "Int64",
        "IntPtr", "Lazy`1", "Math", "MemoryExtensions", "Nullable`1", "Object", "OperatingSystem", "Range", "ReadOnlySpan`1", "SByte", "Single", "Span`1",
        "String", "StringComparer", "StringComparison", "StringSplitOptions", "TimeOnly", "TimeSpan", "Tuple", "UInt16", "UInt32", "UInt64", "UIntPtr", "Uri",
        "ValueTuple", "ValueType", "Version",
    };

    private static bool IsEveryday(string space, string type) =>
        Namespaces.Contains(space) || (space == "System" && (SystemTypes.Contains(type) || type.EndsWith("Exception", StringComparison.Ordinal)
            || type is "Action" || type.StartsWith("Action`", StringComparison.Ordinal) || type.StartsWith("Func`", StringComparison.Ordinal)
            || type.StartsWith("Predicate`", StringComparison.Ordinal) || type.StartsWith("ValueTuple`", StringComparison.Ordinal)));

    private sealed class Walk(PEReader pe, MetadataReader reader, IReadOnlyCollection<string> resolved)
    {
        private readonly HashSet<MethodDefinitionHandle> _seen = [];
        private readonly HashSet<TypeDefinitionHandle> _whole = [];
        private readonly Queue<MethodDefinitionHandle> _next = new();
        private MethodDefinitionHandle _main;
        private bool _executes;
        private bool _readsArguments;
        private string? _problem;

        public string? Problem(int entryPoint)
        {
            foreach (var h in reader.AssemblyReferences)
                if (reader.GetString(reader.GetAssemblyReference(h).Name) is var name && NukeReferences.IsNuke(name))
                    return $"it is compiled against {name}, so it is still a NUKE build";

            var entry = MetadataTokens.EntityHandle(entryPoint);
            if (entry.Kind != HandleKind.MethodDefinition || entry.IsNil) return "it has no entry point (a Main method)";
            _main = (MethodDefinitionHandle)entry;
            Enqueue(_main);
            // An explicit static constructor of the type Main is in runs before Main. Plain field initializers (which make the
            // type beforefieldinit) run when a field is used, and are followed there.
            var program = reader.GetTypeDefinition(reader.GetMethodDefinition((MethodDefinitionHandle)entry).GetDeclaringType());
            if ((program.Attributes & System.Reflection.TypeAttributes.BeforeFieldInit) == 0) EnqueueType(reader.GetMethodDefinition((MethodDefinitionHandle)entry).GetDeclaringType(), all: false);
            // A module initializer runs before Main.
            foreach (var h in reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1)).GetMethods()) Enqueue(h);

            while (_problem is null && _next.TryDequeue(out var method)) Read(method);
            return _problem ?? (!_executes ? "its Main does not call TampBuild.Execute<T>"
                : !_readsArguments ? "its Main does not use its arguments, so it would run its default target whatever it is asked to do. Pass them on: Execute<T>(args)"
                : null);
        }

        private void Enqueue(MethodDefinitionHandle h)
        {
            if (!_seen.Add(h)) return;
            if (_seen.Count > MaxMethods) _problem = "its Main reaches too much code to follow before it calls TampBuild.Execute<T>";
            else _next.Enqueue(h);
        }

        private void Read(MethodDefinitionHandle h)
        {
            var method = reader.GetMethodDefinition(h);
            if ((method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0)
            {
                _problem = $"its Main reaches native code ({reader.GetString(method.Name)}), so it can't be told what it runs";
                return;
            }
            if (method.RelativeVirtualAddress == 0) return; // abstract: what implements it is constructed somewhere, and followed there
            var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
            while (il.RemainingBytes > 0 && _problem is null)
            {
                int op = il.ReadByte();
                if (op == 0xFE) op = 0xFE00 | il.ReadByte();
                switch (op)
                {
                    case 0x02: // ldarg.0: of Main, which is static, its arguments
                        _readsArguments |= h == _main;
                        break;
                    case 0x27 or 0x28 or 0x6F or 0x73 or 0xFE06 or 0xFE07: // jmp, call, callvirt, newobj, ldftn, ldvirtftn
                        Call(MetadataTokens.EntityHandle(il.ReadInt32()));
                        break;
                    case 0x29: // calli
                        _problem = "its Main calls through a function pointer, so it can't be told what it runs";
                        break;
                    case 0x45: // switch
                        var targets = il.ReadInt32();
                        if (targets < 0 || targets > il.RemainingBytes / 4) throw new BadImageFormatException();
                        il.Offset += targets * 4;
                        break;
                    // ldsfld and the other field instructions, and every one that names a type; ldtoken can also name a method.
                    // A value of the type can be there afterwards without a constructor having run, but for castclass and isinst.
                    case (>= 0x7B and <= 0x80) or 0x70 or 0x71 or 0x74 or 0x75 or 0x79 or 0x81 or 0x8C or 0x8D or 0x8F or (>= 0xA3 and <= 0xA5)
                        or 0xC2 or 0xC6 or 0xD0 or 0xFE15 or 0xFE16 or 0xFE1C:
                        Touch(MetadataTokens.EntityHandle(il.ReadInt32()), all: op is not ((>= 0x7B and <= 0x80) or 0x74 or 0x75));
                        break;
                    default:
                        il.Offset += OperandSize(op);
                        break;
                }
            }
        }

        private void Call(EntityHandle target)
        {
            switch (target.Kind)
            {
                case HandleKind.MethodDefinition:
                    var own = (MethodDefinitionHandle)target;
                    Enqueue(own);
                    // Constructing one of the build's own types can lead to any of its methods (a virtual call, an async state machine).
                    var definition = reader.GetMethodDefinition(own);
                    EnqueueType(definition.GetDeclaringType(), all: reader.GetString(definition.Name) == ".ctor");
                    break;
                case HandleKind.MethodSpecification:
                    var generic = reader.GetMethodSpecification((MethodSpecificationHandle)target);
                    if (generic.Method.Kind == HandleKind.MemberReference && IsExecute(reader.GetMemberReference((MemberReferenceHandle)generic.Method)))
                    {
                        _executes = true; // from here on it is Tamp's
                        break;
                    }
                    // A state machine that is a struct is handed over as a type argument, and never constructed by a call.
                    var arguments = new TypesIn();
                    generic.DecodeSignature(arguments, null);
                    Follow(arguments, all: true);
                    Call(generic.Method);
                    break;
                case HandleKind.MemberReference:
                    var member = reader.GetMemberReference((MemberReferenceHandle)target);
                    if (member.Parent.Kind is HandleKind.TypeReference or HandleKind.TypeSpecification) Touch(target, all: true);
                    else _problem = $"its Main calls {reader.GetString(member.Name)}, and it can't be told where that is from";
                    break;
                default:
                    _problem = "its Main makes a call that could not be followed";
                    break;
            }
        }

        // All of a type's methods, with those it inherits (an interface can bring a body too), or only its static constructor.
        private void EnqueueType(TypeDefinitionHandle type, bool all)
        {
            var definition = reader.GetTypeDefinition(type);
            foreach (var h in definition.GetMethods())
                if (all || reader.GetString(reader.GetMethodDefinition(h).Name) == ".cctor") Enqueue(h);
            if (!all || !_whole.Add(type)) return;
            foreach (var inherited in definition.GetInterfaceImplementations().Select(i => reader.GetInterfaceImplementation(i).Interface).Append(definition.BaseType))
                if (!inherited.IsNil) Touch(inherited, all: true);
        }

        // An instruction that names a type, or a member of one.
        private void Touch(EntityHandle token, bool all)
        {
            var member = "";
            switch (token.Kind)
            {
                case HandleKind.FieldDefinition:
                    (token, all) = (reader.GetFieldDefinition((FieldDefinitionHandle)token).GetDeclaringType(), false);
                    break;
                case HandleKind.MemberReference:
                    var reference = reader.GetMemberReference((MemberReferenceHandle)token);
                    (token, member) = (reference.Parent, "." + reader.GetString(reference.Name));
                    all |= token.Kind == HandleKind.TypeSpecification; // what is generic can use its type arguments anywhere
                    break;
                case HandleKind.MethodDefinition or HandleKind.MethodSpecification: // ldtoken
                    Call(token);
                    return;
            }
            var types = new TypesIn();
            switch (token.Kind)
            {
                case HandleKind.TypeDefinition: types.Own.Add((TypeDefinitionHandle)token); break;
                case HandleKind.TypeReference: types.Others.Add((TypeReferenceHandle)token); break;
                case HandleKind.TypeSpecification: reader.GetTypeSpecification((TypeSpecificationHandle)token).DecodeSignature(types, null); break;
                default: _problem = "its Main uses something that could not be followed"; return;
            }
            Follow(types, all, member);
        }

        // The build's own types are followed. Of the others, only the recognised ones can be there.
        private void Follow(TypesIn types, bool all, string member = "")
        {
            foreach (var type in types.Own) EnqueueType(type, all);
            foreach (var type in types.Others)
            {
                if (_problem is not null) return;
                if (Origin(type) is not { } from)
                    _problem = "its Main uses a type, and it can't be told where that is from";
                else if (!(Framework.Value.Contains(from.Assembly) && IsEveryday(from.Namespace, from.Type))
                         && !(from.Assembly.StartsWith("Tamp.", StringComparison.Ordinal) && resolved.Contains(from.Assembly, StringComparer.OrdinalIgnoreCase)))
                    _problem = $"its Main reaches {from.Type}{member} of {from.Assembly}, which could run something other than Tamp. "
                        + "Let Main, and a static constructor of the class it is in, do nothing but call Execute<T>(args), and move the rest into the build";
            }
        }

        private bool IsExecute(MemberReference member)
        {
            if (reader.GetString(member.Name) != "Execute" || member.Parent.Kind != HandleKind.TypeReference) return false;
            var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
            return reader.GetString(type.Name) == "TampBuild" && reader.GetString(type.Namespace) == "Tamp" && Origin(member.Parent)?.Assembly == "Tamp.Core";
        }

        // Where a type is from; a nested one goes by the type it is in.
        private (string Assembly, string Namespace, string Type)? Origin(EntityHandle type)
        {
            if (type.Kind != HandleKind.TypeReference) return null;
            var reference = reader.GetTypeReference((TypeReferenceHandle)type);
            var scope = reference.ResolutionScope;
            return scope.Kind switch
            {
                HandleKind.AssemblyReference => (reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name),
                    reader.GetString(reference.Namespace), reader.GetString(reference.Name)),
                HandleKind.TypeReference => Origin(scope),
                _ => null,
            };
        }
    }

    // ECMA-335 III: the bytes that follow each opcode. Not listed: none.
    private static int OperandSize(int op) => op switch
    {
        >= 0x0E and <= 0x13 or 0x1F or (>= 0x2B and <= 0x37) or 0xDE or 0xFE12 or 0xFE19 => 1,
        (>= 0xFE09 and <= 0xFE0E) => 2,
        0x20 or 0x22 or (>= 0x38 and <= 0x44) or 0xDD
            or 0x70 or 0x71 or 0x72 or 0x74 or 0x75 or 0x79 or (>= 0x7B and <= 0x81) or 0x8C or 0x8D or 0x8F or (>= 0xA3 and <= 0xA5)
            or 0xC2 or 0xC6 or 0xD0 or 0xFE15 or 0xFE16 or 0xFE1C => 4,
        0x21 or 0x23 => 8,
        _ => 0,
    };

    // Collects the types a signature names, at any depth.
    private sealed class TypesIn : ISignatureTypeProvider<int, object?>
    {
        public List<TypeDefinitionHandle> Own { get; } = [];
        public List<TypeReferenceHandle> Others { get; } = [];

        public int GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) { Own.Add(handle); return 0; }
        public int GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) { Others.Add(handle); return 0; }
        public int GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        public int GetPrimitiveType(PrimitiveTypeCode typeCode) => 0;
        public int GetSZArrayType(int elementType) => 0;
        public int GetArrayType(int elementType, ArrayShape shape) => 0;
        public int GetByReferenceType(int elementType) => 0;
        public int GetPointerType(int elementType) => 0;
        public int GetPinnedType(int elementType) => 0;
        public int GetFunctionPointerType(MethodSignature<int> signature) => 0;
        public int GetGenericInstantiation(int genericType, System.Collections.Immutable.ImmutableArray<int> typeArguments) => 0;
        public int GetGenericMethodParameter(object? genericContext, int index) => 0;
        public int GetGenericTypeParameter(object? genericContext, int index) => 0;
        public int GetModifiedType(int modifier, int unmodifiedType, bool isRequired) => 0;
    }
}
