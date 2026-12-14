using System.Text.Json.Nodes;
using DuetCanMessage.SourceGenerators.Emit;
using DuetCanMessage.SourceGenerators.Model;

namespace DuetCanMessage.SourceGenerators;

/// <summary>
/// Generates the C++ and C# representations of the Duet 3 CAN message formats from the neutral schema,
/// together with the conformance harnesses that verify their layouts.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        Dictionary<string, string> options = ParseArgs(args, out bool check);
        string repoRoot = options.GetValueOrDefault("root") ?? FindRepoRoot();
        string schemaPath = options.GetValueOrDefault("schema")
            ?? Path.Combine(repoRoot, "src/DuetCanMessage.SourceGenerators/Schema/can-messages.json");

        CanSchema schema;
        try
        {
            schema = CanSchema.Load(schemaPath);
            ExpandTemplates(schema);
            CheckEveryMessageCanNameItsType(schema);
            CheckEnumFields(schema);
            LayoutEngine.ComputeAll(schema);
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 2;
        }

        CppEmitter cpp = new(schema);
        CppTablesEmitter cppTables = new(schema);
        CSharpEmitter csharp = new(schema);
        CSharpTablesEmitter csharpTables = new(schema);
        CSharpEnumEmitter csharpEnum = new(schema);
        ConformanceEmitter conformance = new(schema);
        List<LayoutFacts> facts = conformance.Collect();

        string csharpDir = options.GetValueOrDefault("csharp-out")
            ?? Path.Combine(repoRoot, "src/DuetControlServer/Link/Protocol/CanMessages/Generated");
        string testDir = options.GetValueOrDefault("test-out")
            ?? Path.Combine(repoRoot, "src/UnitTests/Link");

        List<(string Path, string Content)> outputs =
        [
            .. schema.CppHeaders.Select((h, index) =>
                (Path.Combine(repoRoot, index == 0 ? options.GetValueOrDefault("cpp-out") ?? h.OutputPath : h.OutputPath),
                 new CppEmitter(schema).Emit(h, index == 0))),
            .. schema.CppHeaders.Select((h, index) => (h, index)).Where(x => x.h.Source is not null).Select(x =>
                (Path.Combine(repoRoot, x.h.Source!.OutputPath), new CppEmitter(schema).EmitSource(x.h, x.index == 0))),
            (options.GetValueOrDefault("cpp-tables-out") ?? Path.Combine(repoRoot, "src/DuetCanMessage.SourceGenerators/generated/cpp/CanMessageGenericTables.h"),
             cppTables.Emit()),
            (Path.Combine(csharpDir, "CanMessageFormats.g.cs"), csharp.EmitStructs()),
            (Path.Combine(csharpDir, "CanMessageUnion.g.cs"), csharp.EmitUnion()),
            (Path.Combine(csharpDir, "CanMessageBuffers.g.cs"), csharp.EmitBuffers()),
            (Path.Combine(csharpDir, "CanMessageSupport.g.cs"), csharp.EmitSupport()),
            (Path.Combine(csharpDir, "CanGenericTables.g.cs"), csharpTables.Emit()),
            .. schema.Enums.Where(e => !e.CheckOnly).Select(e =>
                (Path.Combine(repoRoot, e.OutputPath ?? throw new InvalidDataException($"enum {e.Name} has no output path")),
                 csharpEnum.Emit(e))),
            .. schema.ConstantGroups.Select(g => (Path.Combine(repoRoot, g.OutputPath), csharpEnum.Emit(g))),
            (Path.Combine(csharpDir, "CanGenericMessages.g.cs"), csharpTables.EmitMessages()),
            (Path.Combine(csharpDir, "CanFrameDecoder.g.cs"), new CSharpDecoderEmitter(schema).Emit()),
            (options.GetValueOrDefault("probe-out") ?? Path.Combine(repoRoot, "src/DuetCanMessage.SourceGenerators/generated/cpp/CanMessageLayoutProbe.cpp"),
             conformance.EmitCppProbe(facts)),
            (Path.Combine(repoRoot, "src/DuetCanMessage.SourceGenerators/generated/cpp/CanMessageBehaviourProbe.cpp"),
             conformance.EmitCppBehaviourProbe()),
            (options.GetValueOrDefault("tables-probe-out") ?? Path.Combine(repoRoot, "src/DuetCanMessage.SourceGenerators/generated/cpp/CanMessageGenericTablesProbe.cpp"),
             conformance.EmitCppTablesProbe()),
            (Path.Combine(testDir, "CanMessageLayout.g.cs"), conformance.EmitCSharpTests(facts, "UnitTests.Link")),
            (Path.Combine(testDir, "CanGenericTableLayout.g.cs"), conformance.EmitCSharpTablesTests("UnitTests.Link"))
        ];

        int stale = 0;
        foreach ((string path, string content) in outputs)
        {
            if (check)
            {
                string existing = File.Exists(path) ? File.ReadAllText(path) : "";
                if (existing != content)
                {
                    Console.Error.WriteLine($"out of date: {Path.GetRelativePath(repoRoot, path)}");
                    stale++;
                }
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path) || File.ReadAllText(path) != content)
            {
                File.WriteAllText(path, content);
                Console.WriteLine($"wrote {Path.GetRelativePath(repoRoot, path)}");
            }
        }

        if (check)
        {
            if (stale > 0)
            {
                Console.Error.WriteLine($"{stale} generated file(s) do not match the schema; run 'scripts/codegen.py'");
                return 1;
            }
            Console.WriteLine($"all generated CAN message files are up to date ({facts.Count} structs)");
            return 0;
        }

        Console.WriteLine($"generated {facts.Count} CAN message structs, {facts.Sum(f => f.BitPatterns.Count)} bitfields");
        return 0;
    }

    /// <summary>
    /// Every message the C# side can send has to be able to name its own message type. Without one it would
    /// go out as UnusedMessageType, which is the same value as NoReply, so the board would see a malformed
    /// CAN id and nothing would report it. A body that is genuinely never sent has to say so with
    /// <c>bodyOnly</c>, rather than being told apart from a mistake by the absence of a message type.
    /// </summary>
    private static void CheckEveryMessageCanNameItsType(CanSchema schema)
    {
        List<string> offenders = [.. schema.Structs
            .Where(s => s.IsGenerated(Language.CSharp) && s.IsMessage && s.MessageType is null && !s.BodyOnly)
            .Select(s => s.Name)];
        if (offenders.Count > 0)
        {
            throw new InvalidDataException(
                $"these messages have no messageType: {string.Join(", ", offenders)}. "
                + "Give each one the CanMessageType it is sent under, or mark it \"bodyOnly\": true if it is never sent");
        }
    }

    /// <summary>
    /// Check the enums that fields carry. Such a field is typed as the enum on the C# side, so the enum has
    /// to exist and the generated file has to be able to name it, and the field has to be able to hold every
    /// enumerator: one too wide would be truncated on the wire. A field that SetRequestId or
    /// ClearReservedFields zeroes is rejected as well, because those are generated as an assignment of 0,
    /// which is not a value of an enum type in C#.
    /// </summary>
    private static void CheckEnumFields(CanSchema schema)
    {
        foreach (StructDef s in schema.Structs)
        {
            foreach (BitFieldDef f in s.AllBitFields.Where(f => f.Enum is not null))
            {
                MessageTypeEnumDef e = Carried(schema, s, f.Name, f.Enum!);
                if (f.Bool || f.Signed)
                {
                    throw new InvalidDataException($"{s.Name}.{f.Name} carries enum '{f.Enum}' as well as being bool or signed");
                }
                CheckNotCleared(s, f.Name, f.Enum!, f.Reserved);

                MessageTypeDef? tooWide = e.Values.FirstOrDefault(v => v.Section is null && !v.IsAlias && !FitsIn(v.Value, f.Width));
                if (tooWide is not null)
                {
                    throw new InvalidDataException(
                        $"{s.Name}.{f.Name} is {f.Width} bits wide but {f.Enum}.{tooWide.Name} is {tooWide.Value}, which does not fit");
                }
            }

            foreach (MemberDef m in s.FlatMembers.Where(m => m.Enum is not null))
            {
                MessageTypeEnumDef e = Carried(schema, s, m.Name, m.Enum!);
                if (m.Kind != MemberKind.Field)
                {
                    throw new InvalidDataException($"{s.Name}.{m.Name} carries enum '{m.Enum}' but is not a scalar field");
                }
                CheckNotCleared(s, m.Name, m.Enum!, m.Reserved);

                // The declared type is what the field takes on the wire, so an enum built on a different
                // integer could hold values the field cannot carry
                string storage = Types.CSharp(schema, m.Type);
                if (storage != e.UnderlyingType)
                {
                    throw new InvalidDataException(
                        $"{s.Name}.{m.Name} is a {m.Type} ({storage}) but enum '{m.Enum}' is built on {e.UnderlyingType}");
                }
            }
        }
    }

    /// <summary>Resolve the enum a field says it carries, and check that the generated C# can name it.</summary>
    private static MessageTypeEnumDef Carried(CanSchema schema, StructDef s, string field, string name)
    {
        MessageTypeEnumDef e = schema.FindEnum(name)
            ?? throw new InvalidDataException($"{s.Name}.{field} carries enum '{name}', which the schema does not declare");
        if (e.CheckOnly && e.CSharpNamespace is null)
        {
            throw new InvalidDataException(
                $"{s.Name}.{field} carries enum '{name}', which is checked rather than generated and does not say "
                + "where its C# counterpart lives. Give it a \"csharpNamespace\" so the generated messages can import it");
        }
        return e;
    }

    private static void CheckNotCleared(StructDef s, string field, string name, bool reserved)
    {
        if (reserved || s.SetRequestIdAlsoClears.Contains(field) || s.ClearAlsoClears.Contains(field))
        {
            throw new InvalidDataException(
                $"{s.Name}.{field} carries enum '{name}' and is also cleared by SetRequestId or ClearReservedFields, "
                + "which are generated as an assignment of 0. Drop the \"enum\" key or stop clearing the field");
        }
    }

    /// <summary>True if an enumerator value can be carried in a bitfield of the given width.</summary>
    private static bool FitsIn(string value, int width)
    {
        long parsed = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt64(value[2..], 16)
            : long.Parse(value);
        return parsed >= 0 && (width >= 63 || parsed < 1L << width);
    }

    /// <summary>
    /// Replace each template struct with the concrete instantiations that the C# side needs. C++ keeps
    /// the template itself, so the template's own definition stays in the C++ output only.
    /// </summary>
    private static void ExpandTemplates(CanSchema schema)
    {
        List<StructDef> expanded = [];
        foreach (StructDef template in schema.Structs.Where(s => s.TemplateParam is not null).ToList())
        {
            foreach (InstantiationDef instantiation in template.Instantiations)
            {
                StructDef concrete = new()
                {
                    Name = template.Name + instantiation.Suffix,
                    Packed = template.Packed,
                    IsUnion = template.IsUnion,
                    // A payload sent under several message types has one expansion per type
                    MessageType = instantiation.MessageType ?? template.MessageType,
                    BodyOnly = instantiation.BodyOnly || template.BodyOnly,
                    Doc = instantiation.Doc ?? template.Doc,
                    Emit = [Language.CSharp],
                    Constants = template.Constants,
                    Members = [.. template.Members.Select(CloneMember)],
                    Methods = template.Methods,
                    RequestIdField = template.RequestIdField,
                    SetRequestIdAlsoClears = template.SetRequestIdAlsoClears,
                    ClearAlsoClears = template.ClearAlsoClears,
                    // The rest of StructDef (CppFinal, NestedIn, Existing, CppStaticAsserts, CppHeader,
                    // CppClass) is C++-only and irrelevant here, since an instantiation is always C#-only.
                    CSharpPartial = template.CSharpPartial,
                    TemplateArg = instantiation.Arg,
                    TemplateParamName = template.TemplateParam,
                    TemplateOf = template.Name
                };
                int substituted = concrete.Members.Count(m => m.Type == template.TemplateParam);
                if (substituted == 0)
                {
                    throw new InvalidDataException(
                        $"{template.Name}{instantiation.Suffix} substitutes '{template.TemplateParam}' but no member has that type");
                }
                foreach (MemberDef m in concrete.Members.Where(m => m.Type == template.TemplateParam))
                {
                    m.Type = instantiation.Arg;
                }
                expanded.Add(concrete);
            }
            template.Emit = [Language.Cpp];
        }
        schema.Structs.AddRange(expanded);
    }

    /// <summary>
    /// Deep-copy a member so that expanding a template does not disturb the template itself. Every
    /// declared field is copied; the layout fields (Offset, Size, ResolvedLength) are deliberately left
    /// at their defaults because <see cref="LayoutEngine"/> fills those in for the expansion.
    /// </summary>
    private static MemberDef CloneMember(MemberDef m) => new()
    {
        Kind = m.Kind,
        Name = m.Name,
        Type = m.Type,
        Doc = m.Doc,
        Enum = m.Enum,
        Length = m.Length,
        Storage = m.Storage,
        Fields = [.. m.Fields.Select(f => new BitFieldDef
        {
            Name = f.Name, Width = f.Width, Bool = f.Bool, Signed = f.Signed, Reserved = f.Reserved,
            Enum = f.Enum, Doc = f.Doc, CppAccessPath = f.CppAccessPath
        })],
        Anonymous = m.Anonymous,
        Alternatives = [.. m.Alternatives.Select(CloneMember)],
        Unaligned = m.Unaligned,
        Reserved = m.Reserved,
        CppPrivate = m.CppPrivate,
        CppAccessPath = m.CppAccessPath
    };

    private static Dictionary<string, string> ParseArgs(string[] args, out bool check)
    {
        Dictionary<string, string> options = [];
        check = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--check")
            {
                check = true;
            }
            else if (arg.StartsWith("--") && i + 1 < args.Length)
            {
                options[arg[2..]] = args[++i];
            }
        }
        return options;
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, ".git")) && !File.Exists(Path.Combine(directory.FullName, ".git")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? Directory.GetCurrentDirectory();
    }
}
