using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Tamp.Migrate.Verify;

namespace Tamp.Cli.Mcp;

/// <summary>
/// Proves, from a compiled build, that running it hands control to Tamp: its entry point calls
/// <c>Tamp.TampBuild.Execute&lt;T&gt;</c> of Tamp.Core, and on the way there calls nothing that could be another build
/// system. It reads what the compiler wrote, so an alias, an <c>#if</c>, a file that isn't compiled, or a type that only has the
/// right name makes no difference; that <c>T</c> derives from Tamp's <c>TampBuild</c> is the compiler's own
/// constraint on the call. Nothing is loaded or run.
/// <para>
/// It passes what it recognises and refuses the rest: the build's own code (which it follows), everyday types of .NET
/// (not the ones that start a process or load code), and resolved <c>Tamp.*</c> packages. Any other call could do
/// anything, so the answer is "can't tell". Not looked at: what the runtime itself is told to load (startup hooks) and
/// the initializers of referenced assemblies.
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
        "Array", "Boolean", "Char", "Console", "Convert", "DateTime", "DateTimeOffset", "Double", "Enum", "Environment", "GC", "Guid", "IAsyncDisposable",
        "IDisposable", "Index", "Int32", "Int64", "Lazy`1", "Math", "MemoryExtensions", "Nullable`1", "Object", "OperatingSystem", "Range", "ReadOnlySpan`1",
        "Span`1", "String", "StringComparer", "TimeSpan", "Tuple", "Uri", "ValueTuple", "Version",
    };

    private static bool IsEveryday(string space, string type) =>
        Namespaces.Contains(space) || (space == "System" && (SystemTypes.Contains(type) || type.EndsWith("Exception", StringComparison.Ordinal)
            || type is "Action" || type.StartsWith("Action`", StringComparison.Ordinal) || type.StartsWith("Func`", StringComparison.Ordinal)
            || type.StartsWith("Predicate`", StringComparison.Ordinal) || type.StartsWith("ValueTuple`", StringComparison.Ordinal)));

    private sealed class Walk(PEReader pe, MetadataReader reader, IReadOnlyCollection<string> resolved)
    {
        private readonly HashSet<MethodDefinitionHandle> _seen = [];
        private readonly Queue<MethodDefinitionHandle> _next = new();
        private bool _executes;
        private string? _problem;

        public string? Problem(int entryPoint)
        {
            foreach (var h in reader.AssemblyReferences)
                if (reader.GetString(reader.GetAssemblyReference(h).Name) is var name && NukeReferences.IsNuke(name))
                    return $"it is compiled against {name}, so it is still a NUKE build";

            var entry = MetadataTokens.EntityHandle(entryPoint);
            if (entry.Kind != HandleKind.MethodDefinition || entry.IsNil) return "it has no entry point (a Main method)";
            Enqueue((MethodDefinitionHandle)entry);
            // A module initializer runs before Main.
            foreach (var h in reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1)).GetMethods()) Enqueue(h);

            while (_problem is null && _next.TryDequeue(out var method)) Read(method);
            return _problem ?? (_executes ? null : "its Main does not call TampBuild.Execute<T>");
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
                    case (>= 0x7B and <= 0x80) or 0x8C or 0xFE15: // a field, box, initobj: can run the type's initializer, or hand the value on
                        Touch(MetadataTokens.EntityHandle(il.ReadInt32()), all: op is 0x8C or 0xFE15);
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
                    foreach (var type in TypeArguments(generic)) EnqueueType(type, all: true);
                    Call(generic.Method);
                    break;
                case HandleKind.MemberReference:
                    var member = reader.GetMemberReference((MemberReferenceHandle)target);
                    if (member.Parent.Kind == HandleKind.TypeSpecification && OwnType(member.Parent) is { } ownGeneric)
                    {
                        EnqueueType(ownGeneric, all: true);
                        break;
                    }
                    if (Origin(member.Parent) is not { } from)
                        _problem = $"its Main calls {reader.GetString(member.Name)}, and it can't be told where that is from";
                    else if (!(Framework.Value.Contains(from.Assembly) && IsEveryday(from.Namespace, from.Type))
                             && !(from.Assembly.StartsWith("Tamp.", StringComparison.Ordinal) && resolved.Contains(from.Assembly, StringComparer.OrdinalIgnoreCase)))
                        _problem = $"its Main reaches {from.Type}.{reader.GetString(member.Name)} of {from.Assembly}, which could run something other than Tamp. Let Main only call Execute<T>(args), and move the rest into the build";
                    break;
                default:
                    _problem = "its Main makes a call that could not be followed";
                    break;
            }
        }

        // All of a type's methods, or only its static constructor.
        private void EnqueueType(TypeDefinitionHandle type, bool all)
        {
            foreach (var h in reader.GetTypeDefinition(type).GetMethods())
                if (all || reader.GetString(reader.GetMethodDefinition(h).Name) == ".cctor") Enqueue(h);
        }

        private void Touch(EntityHandle token, bool all)
        {
            var type = token.Kind switch
            {
                HandleKind.FieldDefinition => reader.GetFieldDefinition((FieldDefinitionHandle)token).GetDeclaringType(),
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)token).Parent,
                _ => token,
            };
            if (type.Kind == HandleKind.TypeSpecification && OwnType(type) is { } generic) type = generic;
            if (type.Kind == HandleKind.TypeDefinition) EnqueueType((TypeDefinitionHandle)type, all);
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
            switch (type.Kind)
            {
                case HandleKind.TypeReference:
                    var reference = reader.GetTypeReference((TypeReferenceHandle)type);
                    var scope = reference.ResolutionScope;
                    return scope.Kind switch
                    {
                        HandleKind.AssemblyReference => (reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name),
                            reader.GetString(reference.Namespace), reader.GetString(reference.Name)),
                        HandleKind.TypeReference => Origin(scope),
                        _ => null,
                    };
                case HandleKind.TypeSpecification:
                    var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
                    var code = blob.ReadSignatureTypeCode();
                    if (code is SignatureTypeCode.Array or SignatureTypeCode.SZArray) return ("System.Runtime", "System", "Array"); // an array's own Get, Set, Address
                    if (code != SignatureTypeCode.GenericTypeInstance) return null;
                    blob.ReadCompressedInteger(); // class or value type
                    return Origin(blob.ReadTypeHandle());
                default:
                    return null;
            }
        }

        // The build's own generic type behind a type specification, or null.
        private TypeDefinitionHandle? OwnType(EntityHandle specification)
        {
            var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)specification).Signature);
            if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return null;
            blob.ReadCompressedInteger();
            var type = blob.ReadTypeHandle();
            return type.Kind == HandleKind.TypeDefinition ? (TypeDefinitionHandle)type : null;
        }

        private List<TypeDefinitionHandle> TypeArguments(MethodSpecification method)
        {
            var found = new List<TypeDefinitionHandle>();
            method.DecodeSignature(new OwnTypes(found), null);
            return found;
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

    // Collects the build's own types out of a signature.
    private sealed class OwnTypes(List<TypeDefinitionHandle> found) : ISignatureTypeProvider<int, object?>
    {
        public int GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) { found.Add(handle); return 0; }
        public int GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => 0;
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
