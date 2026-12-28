using System.Runtime.CompilerServices;

namespace Paradise.Rendering.Pbr;

/// <summary>What of a program's own group-2 bindings a record of its materials holds: at most one uniform block, in the
/// record's bytes for it, and plain 2D textures, each in the slot its binding names.</summary>
/// <param name="BlockBinding">The block's binding; null for a program that declares none.</param>
/// <param name="BlockBytes">The bytes of the block its fields take, which a record holds as its bind group's buffer does.</param>
/// <param name="TextureBindings">The bindings of its textures.</param>
internal sealed record RecordParameterLayout(uint? BlockBinding, int BlockBytes, uint[] TextureBindings)
{
    /// <summary>A program without bindings of its own.</summary>
    public static RecordParameterLayout None { get; } = new(null, 0, []);

    /// <summary>The slot of a record that names the texture at <paramref name="binding"/>.</summary>
    public static int SlotOf(uint binding) => MaterialTable.ParameterTextureStart + (int)binding - MaterialResourceCache.StandardMaterialEntryCount;
}

/// <summary>The record programs (#604): the instanced main-pass programs compiled with
/// <c>PARADISE_PBR_BINDLESS_MATERIAL</c>, which read each instance's material from its record in
/// <see cref="MaterialTable"/> instead of a bind group, so that the GPU-driven path draws many materials in one call.</summary>
/// <remarks>One for each variant of the stock program but the translucent ones (<c>pbrBindless</c>,
/// <c>pbrBindless&lt;Name&gt;</c>), for each a surface shader was built with, and the one a whole program was registered
/// with (<see cref="MaterialProgramOptions.RecordProgram"/>). They exist as SPIR-V alone and are loaded only where
/// <see cref="SupportsRecords"/>, when a material first draws through one. All bind one group 2, the table's, and the
/// instanced program's other groups; their vertices take the record's index from a second buffer stepped per instance
/// (<c>MaterialRecordLocation</c>). A program's own bindings ride in the record where <see cref="OwnParametersOf"/> finds
/// they can and the record program lays its block out as the bound one does.</remarks>
internal sealed partial class MaterialPrograms
{
    internal const string RecordProgram = "Shaders.pbrBindless";

    /// <summary>The vertex entry of the stock and the generated record programs: rigid, which is all the GPU-driven path draws.</summary>
    private const string RecordVertexEntry = "vertexMain";

    /// <summary>The fragment entry of a whole program's record program, unless its options name another.</summary>
    private const string RecordFragmentEntry = "fragmentMain";

    /// <summary><c>MaterialRecordLocation</c> in <c>Common/pbrInstancing.slang</c>.</summary>
    private const uint RecordLocation = 4;

    private const string RecordBuffer = "materialRecords";
    private const string RecordParametersField = "parameters";

    private readonly Dictionary<PbrMaterialVariant, ShaderProgramDesc> _recordVariants = [];
    private readonly Dictionary<(int ProgramId, Facing Facing), PipelineHandle> _recordPipelines = [];
    private BindGroupLayoutDesc? _recordGroup;

    /// <summary>Whether the backend can draw materials from their records: it has bindless tables that hold at least one
    /// material's textures beside the table's own.</summary>
    public bool SupportsRecords => _renderer.SupportsBindless && _renderer.BindlessCapacity > MaterialTable.SlotsPerRecord;

    /// <summary>Whether <paramref name="programId"/>'s <paramref name="variant"/> has a record program: every variant of
    /// the built-in program but the translucent ones, whose block no record holds, those a surface shader was built with,
    /// and a whole program's own. A material of any other keeps its bind group on the GPU-driven path.</summary>
    public bool ReadsRecords(int programId, PbrMaterialVariant variant)
    {
        if (_disposed || !SupportsRecords) return false;
        if (programId == 0) return variant == PbrMaterialVariant.Base || PbrMaterialVariants.Of(variant).RecordProgram is not null;
        return programId <= _customPrograms.Count && _customPrograms[programId - 1] is { } custom && custom.Records.ContainsKey(variant);
    }

    /// <summary>What a record holds of <paramref name="programId"/>'s own bindings, or null where they do not ride in one:
    /// its materials then keep their bind groups (<see cref="PbrRecordReason.OwnBindings"/>).</summary>
    public RecordParameterLayout? RecordParametersOf(int programId)
    {
        if (programId == 0) return RecordParameterLayout.None;
        return !_disposed && programId <= _customPrograms.Count && _customPrograms[programId - 1] is { } custom ? custom.RecordParameters : null;
    }

    /// <summary>Group 2 of every record program: the records, the material sampler and the texture table.</summary>
    public BindGroupLayoutDesc RecordGroup => _recordGroup ??= ShaderPrograms.FindGroup(RecordProgramOf(0).Program, 2);

    /// <summary>The record program that stands in for the instanced program <paramref name="programId"/> draws with, and
    /// the entries it draws through.</summary>
    private (ShaderProgramDesc Program, string VertexEntry, string FragmentEntry) RecordProgramOf(int programId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var variant = VariantOf(programId);
        if (!IsBuiltIn(programId))
        {
            var custom = GetCustom(BaseId(programId));
            var own = custom.Records.GetValueOrDefault(variant)
                ?? throw new ArgumentException($"Material program {BaseId(programId)} has no record program of its {variant} variant.", nameof(programId));
            return custom.Surface is null
                ? (own, custom.RecordVertexEntry, custom.RecordFragmentEntry)
                : (own, RecordVertexEntry, EntryOf(programId, UnmaskedEntry));
        }
        if (!_recordVariants.TryGetValue(variant, out var program))
        {
            // The base program's group is the one every other is held to.
            if (variant != PbrMaterialVariant.Base) _ = RecordGroup;
            _recordVariants.Add(variant, program = LaidOutRecords(_shaders.Load(RecordProgramName(variant)), RecordVertexEntry));
        }
        return (program, RecordVertexEntry, EntryOf(programId, UnmaskedEntry));
    }

    private static string RecordProgramName(PbrMaterialVariant variant) =>
        variant == PbrMaterialVariant.Base ? RecordProgram : PbrMaterialVariants.Of(variant).RecordProgram
            ?? throw new ArgumentException($"The stock program has no record program of its {variant} variant.", nameof(variant));

    /// <summary>What a record could hold of a bound program's own group-2 bindings, or null where it declares one a record
    /// has no place for: a second block or one too large, a sampler, a storage buffer, a texture that is not a plain 2D
    /// one, or one at a binding past the record's slots.</summary>
    /// <param name="bound">The program laid out as its materials' bind groups are (<see cref="Prepare"/>).</param>
    internal static RecordParameterLayout? OwnParametersOf(ShaderProgramDesc bound)
    {
        uint? blockBinding = null;
        var blockBytes = 0;
        var textures = new List<uint>();
        foreach (var entry in ShaderPrograms.FindGroup(bound, 2).Entries)
        {
            if (entry.Binding is < MaterialResourceCache.StandardMaterialEntryCount or >= MaterialResourceCache.ReservedMaterialBindingStart) continue;
            switch (entry.Type)
            {
                case BindingResourceType.UniformBuffer when blockBinding is null && OwnBlock(bound, entry.Binding) is { } block:
                    blockBytes = BytesOf(block);
                    if (blockBytes > MaterialTable.ParameterBytes) return null;
                    blockBinding = entry.Binding;
                    break;
                case BindingResourceType.SampledTexture when entry.Count == 1
                    && entry.Binding - MaterialResourceCache.StandardMaterialEntryCount < MaterialTable.ParameterTextures:
                    textures.Add(entry.Binding);
                    break;
                default:
                    return null;
            }
        }
        return blockBinding is null && textures.Count == 0 ? RecordParameterLayout.None : new RecordParameterLayout(blockBinding, blockBytes, [.. textures]);
    }

    private static UniformBlockDesc? OwnBlock(ShaderProgramDesc bound, uint binding) =>
        bound.UniformBlocks.FirstOrDefault(block => block.Group == 2 && block.Binding == binding);

    private static int BytesOf(UniformBlockDesc block) => block.Fields.Length == 0 ? 0 : (int)block.Fields.Max(static field => field.Offset + field.Size);

    /// <summary>The records a record program reads.</summary>
    /// <exception cref="InvalidOperationException">It is no record program: it was not compiled under the define.</exception>
    private static StorageBlockDesc RecordsOf(ShaderProgramDesc program) =>
        program.StorageBlocks.FirstOrDefault(static block => block.Name == RecordBuffer)
        ?? throw new InvalidOperationException(
            $"Record program '{program.Name}' reflects no structured buffer named '{RecordBuffer}': compile it with " +
            "PARADISE_PBR_BINDLESS_MATERIAL defined.");

    /// <summary>Checks that a record program reads <see cref="MaterialRecordGpu"/>: the engine's members where the table
    /// writes them, and records of the table's size.</summary>
    /// <exception cref="InvalidOperationException">It was built against other headers; names what differs.</exception>
    internal static void VerifyRecord(ShaderProgramDesc program)
    {
        var records = RecordsOf(program);
        UniformFieldDesc[] expected =
        [
            new("uniforms", 0, (uint)Unsafe.SizeOf<MaterialUniformsGpu>()),
            new("extended", MaterialTable.ExtendedOffset, (uint)Unsafe.SizeOf<ExtendedMaterialUniformsGpu>()),
            new("textures", MaterialTable.TexturesOffset, (uint)Unsafe.SizeOf<MaterialTextureSlotsGpu>()),
        ];
        var fields = records.Fields;
        for (var i = 0; i < expected.Length; i++)
        {
            if (i < fields.Length && fields[i] == expected[i]) continue;
            throw new InvalidOperationException(
                $"Record program '{program.Name}' lays out field {i} of a material record as " +
                $"{(i < fields.Length ? $"'{fields[i].Name}'@{fields[i].Offset}+{fields[i].Size}" : "nothing")}, where the table writes " +
                $"'{expected[i].Name}'@{expected[i].Offset}+{expected[i].Size}; rebuild it against this package's headers.");
        }
        if (fields.Length != expected.Length + 2 || fields[expected.Length] is not { Name: RecordParametersField, Offset: MaterialTable.ParametersOffset } own)
            throw new InvalidOperationException(
                $"Record program '{program.Name}' does not end a material record with its program's own block at " +
                $"{MaterialTable.ParametersOffset}; rebuild it against this package's headers.");
        if (own.Size > MaterialTable.ParameterBytes)
            throw new InvalidOperationException(
                $"Record program '{program.Name}' declares a block of its own of {own.Size} bytes, and a material record holds " +
                $"{MaterialTable.ParameterBytes}.");

        // The reflection does not say where the last member is, which is what makes a record the table's size.
        var spirv = program.Modules.FirstOrDefault(static module => module.Spirv is not null)?.Spirv
            ?? throw new InvalidOperationException($"Record program '{program.Name}' has no SPIR-V module.");
        var stride = SpirvStorage.ElementStride(spirv.Bytes.Span, 2, 0);
        if (stride != MaterialTable.RecordBytes)
            throw new InvalidOperationException(
                $"Record program '{program.Name}' reads material records of {(stride is { } read ? $"{read}" : "unknown")} bytes, and the table " +
                $"holds them at {MaterialTable.RecordBytes}; rebuild it against this package's headers.");
    }

    /// <summary>Whether a record program reads its program's own bindings from the record, and lays the block out as
    /// <paramref name="bound"/>, the block of the bound program, is: field for field at the same offsets, so that a record
    /// holds the bytes the bind group's buffer does.</summary>
    /// <remarks>A constant buffer and a structured buffer's element are laid out by different rules, which part where a
    /// block holds an array or a struct.</remarks>
    private static bool SameBlock(ShaderProgramDesc program, UniformBlockDesc? bound)
    {
        // A binding it declares itself, where materialParameterBlock or materialParameterTexture would have put it in the record.
        if (ShaderPrograms.FindGroupOrNull(program, 2)?.Entries.Any(static entry => entry.Binding
            is >= MaterialResourceCache.StandardMaterialEntryCount and < MaterialResourceCache.ReservedMaterialBindingStart) == true)
            return false;
        if (bound is null) return true;
        // A program with no records at all is refused by name where it is laid out.
        if (program.StorageBlocks.FirstOrDefault(static block => block.Name == RecordBuffer) is not { } records) return true;
        return records.StructFields.TryGetValue(RecordParametersField, out var fields) && fields.AsSpan().SequenceEqual(bound.Fields);
    }

    /// <summary>A record program under the layout its pipelines are built with, after checking that it reflects what the
    /// GPU-driven main pass binds: the instanced program's groups, the table's group and a record index per instance.</summary>
    private ShaderProgramDesc LaidOutRecords(ShaderProgramDesc program, string vertexEntry)
    {
        PbrShaderApi.EnsureCompatible(program);
        VerifyRecord(program);
        var groups = (BindGroupLayoutDesc[])Instanced.Layout.Groups.Clone();
        for (var i = 0; i < groups.Length; i++)
        {
            var reflected = ShaderPrograms.FindGroupOrNull(program, groups[i].GroupIndex)
                ?? throw new InvalidOperationException($"Record program '{program.Name}' reflects no group {groups[i].GroupIndex}.");
            if (groups[i].GroupIndex == 2)
            {
                if (_recordGroup is { } shared && !reflected.Entries.SequenceEqual(shared.Entries))
                    throw new InvalidOperationException(
                        $"Record program '{program.Name}' declares another material group than the engine's record programs: " +
                        "rebuild it against this package's headers, and declare bindings of its own with materialParameterBlock " +
                        "and materialParameterTexture (Common/material.slang), which a record holds.");
                groups[i] = _recordGroup ?? reflected;
            }
            else if (!reflected.Entries.SequenceEqual(groups[i].Entries))
            {
                throw new InvalidOperationException(
                    $"Record program '{program.Name}' does not declare group {groups[i].GroupIndex} as the instanced program does; " +
                    "rebuild it against this package's headers.");
            }
        }

        // The loader reflects the entry's vertex struct alone; the record index beside it is the second buffer below.
        if (!program.VertexBuffersByEntryPoint.TryGetValue(vertexEntry, out var reflectedVertices) || reflectedVertices.Length != 1
            || !SameVertexLayout(reflectedVertices[0], BuiltIn.VertexBuffers[0]))
            throw new InvalidOperationException(
                $"Record program '{program.Name}' has no '{vertexEntry}' that takes the rigid vertex stream.");
        VertexBufferLayoutDesc[] vertices =
        [
            BuiltIn.VertexBuffers[0],
            new VertexBufferLayoutDesc(sizeof(uint), VertexStepMode.Instance, [new VertexAttributeDesc(RecordLocation, VertexFormat.Uint32, 0)]),
        ];
        return program with
        {
            Layout = new PipelineLayoutDesc(groups, Instanced.Layout.PushConstants),
            VertexBuffers = vertices,
            VertexBuffersByEntryPoint = new Dictionary<string, VertexBufferLayoutDesc[]>(StringComparer.Ordinal) { [vertexEntry] = vertices },
        };
    }

    /// <summary>A surface shader with the record programs the GPU-driven path can draw it through, laid out; none where the
    /// backend has no bindless tables, the surface moves its vertices (it is off that path), or it has bindings of its own
    /// a record does not hold.</summary>
    private CustomProgram WithRecords(PbrSurfaceShader surface, CustomProgram main)
    {
        if (!SupportsRecords || surface.Displaces || surface.Records.Count == 0 || main.RecordParameters is not { } own) return main;
        var block = own.BlockBinding is { } binding ? OwnBlock(main.Program, binding) : null;
        _ = RecordGroup;
        var records = new Dictionary<PbrMaterialVariant, ShaderProgramDesc>();
        foreach (var (variant, program) in surface.Records)
        {
            if (variant != PbrMaterialVariant.Base && !main.Variants.ContainsKey(variant)) continue;
            ValidateEntry(program, RecordVertexEntry, ShaderStage.Vertex);
            ValidateEntry(program, SurfacePrograms.UnmaskedEntry, ShaderStage.Fragment);
            if (PbrMaterialVariants.BindsExtended(variant))
                ValidateEntry(program, SurfacePrograms.UnmaskedEntry + FeaturedSuffix, ShaderStage.Fragment);
            if (!SameBlock(program, block)) return main with { RecordParameters = null };
            records.Add(variant, LaidOutRecords(program, RecordVertexEntry));
        }
        return main with { Records = records };
    }

    /// <summary>A whole program with the record program its options came with, where the GPU-driven path can draw it and
    /// a record holds its own bindings.</summary>
    private CustomProgram WithRecords(CustomProgram custom, MaterialProgramOptions options)
    {
        if (options.RecordProgram is not { } program) return custom;
        if (custom.InstancedProgram is null || !options.PreservesMeshBounds)
            throw new ArgumentException(
                "A record program draws a whole program on the GPU-driven path, which takes one that has an instanced vertex " +
                $"entry and promises {nameof(MaterialProgramOptions.PreservesMeshBounds)}.", nameof(options));
        var vertexEntry = options.RecordVertexEntryPoint ?? RecordVertexEntry;
        var fragmentEntry = options.RecordFragmentEntryPoint ?? RecordFragmentEntry;
        ValidateEntry(program, vertexEntry, ShaderStage.Vertex);
        ValidateEntry(program, fragmentEntry, ShaderStage.Fragment);
        // On every backend, so that one without the tables does not take what another refuses.
        PbrShaderApi.EnsureCompatible(program);
        _ = RecordsOf(program);
        // Bindings a record does not hold leave the program on bind groups: they are no fault of its record program, which
        // is held to the table's layout only where it could be drawn through.
        if (custom.RecordParameters is not { } own) return custom;
        if (!SameBlock(program, own.BlockBinding is { } binding ? OwnBlock(custom.Program, binding) : null))
            return custom with { RecordParameters = null };
        VerifyRecord(program);
        if (!SupportsRecords) return custom;
        _ = RecordGroup;
        return custom with
        {
            Records = new Dictionary<PbrMaterialVariant, ShaderProgramDesc> { [PbrMaterialVariant.Base] = LaidOutRecords(program, vertexEntry) },
            RecordVertexEntry = vertexEntry,
            RecordFragmentEntry = fragmentEntry,
        };
    }

    /// <summary>The main pass's pipeline for GPU-driven groups whose materials are read from their records.</summary>
    /// <param name="programId">What <see cref="MaterialResourceCache.GetDrawProgramId"/> gives for the group's material.</param>
    public PipelineHandle GetRecordPipeline(int programId, Facing facing)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_recordPipelines.TryGetValue((programId, facing), out var pipeline)) return pipeline;
        var (program, vertexEntry, fragmentEntry) = RecordProgramOf(programId);
        pipeline = _renderer.CreatePipeline(program, PbrTargets.HdrFormat,
            depthStencilFormat: TextureFormat.Depth32Float, blend: BlendMode.Opaque,
            depthWriteEnabled: true, depthCompare: PbrTargets.NearerDepth,
            vertexEntryPoint: vertexEntry, fragmentEntryPoint: fragmentEntry,
            cullMode: facing.Cull, frontFace: facing.FrontFace);
        _recordPipelines.Add((programId, facing), pipeline);
        return pipeline;
    }

    /// <summary>Takes a replaced stock record program; false for a name that is none.</summary>
    private bool RecordProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name == RecordProgram)
        {
            Replace(PbrMaterialVariant.Base);
            return true;
        }
        foreach (var info in PbrMaterialVariants.All)
        {
            if (name != info.RecordProgram) continue;
            Replace(info.Variant);
            return true;
        }
        return false;

        void Replace(PbrMaterialVariant variant)
        {
            if (!_recordVariants.ContainsKey(variant)) return;
            _recordVariants[variant] = LaidOutRecords(program, RecordVertexEntry);
            DestroyRecordPipelines(VariantId(0, variant));
        }
    }

    private void DestroyRecordPipelines(int programId)
    {
        foreach (var key in _recordPipelines.Keys.Where(key => Unfeatured(key.ProgramId) == programId).ToArray())
        {
            _recordPipelines.Remove(key, out var pipeline);
            _renderer.DestroyPipeline(pipeline);
        }
    }

    private void DisposeRecordPipelines()
    {
        foreach (var pipeline in _recordPipelines.Values) _renderer.DestroyPipeline(pipeline);
        _recordPipelines.Clear();
    }

    /// <summary>Record pipelines built so far, for tests.</summary>
    internal int RecordPipelineCount => _recordPipelines.Count;
}
