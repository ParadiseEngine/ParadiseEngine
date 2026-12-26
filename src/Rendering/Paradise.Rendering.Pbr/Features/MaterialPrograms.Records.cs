namespace Paradise.Rendering.Pbr;

/// <summary>The record programs (#604): the instanced main-pass programs compiled with
/// <c>PARADISE_PBR_BINDLESS_MATERIAL</c>, which read each instance's material from its record in
/// <see cref="MaterialTable"/> instead of a bind group, so that the GPU-driven path draws many materials in one call.</summary>
/// <remarks>One for each variant of the stock program but the translucent ones (<c>pbrBindless</c>,
/// <c>pbrBindless&lt;Name&gt;</c>) and for each a surface shader was built with. They exist as SPIR-V alone and are loaded only where <see cref="SupportsRecords"/>, when
/// a material first draws through one. All bind one group 2, the table's, and the instanced program's other groups; their
/// vertices take the record's index from a second buffer stepped per instance (<c>MaterialRecordLocation</c>).</remarks>
internal sealed partial class MaterialPrograms
{
    internal const string RecordProgram = "Shaders.pbrBindless";

    /// <summary>The vertex entry of every record program: rigid, which is all the GPU-driven path draws.</summary>
    private const string RecordVertexEntry = "vertexMain";

    /// <summary><c>MaterialRecordLocation</c> in <c>Common/pbrInstancing.slang</c>.</summary>
    private const uint RecordLocation = 4;

    private readonly Dictionary<PbrMaterialVariant, ShaderProgramDesc> _recordVariants = [];
    private readonly Dictionary<(int ProgramId, Facing Facing), PipelineHandle> _recordPipelines = [];
    private BindGroupLayoutDesc? _recordGroup;

    /// <summary>Whether the backend can draw materials from their records: it has bindless tables that hold at least one
    /// material's textures beside the table's own.</summary>
    public bool SupportsRecords => _renderer.SupportsBindless && _renderer.BindlessCapacity > MaterialTable.TexturesPerRecord;

    /// <summary>Whether <paramref name="programId"/>'s <paramref name="variant"/> has a record program: every variant of
    /// the built-in program but the translucent ones, whose block no record holds, and those a surface shader was built
    /// with. A material of any other keeps its bind group on the GPU-driven path.</summary>
    public bool ReadsRecords(int programId, PbrMaterialVariant variant)
    {
        if (_disposed || !SupportsRecords) return false;
        if (programId == 0) return variant == PbrMaterialVariant.Base || PbrMaterialVariants.Of(variant).RecordProgram is not null;
        return programId <= _customPrograms.Count && _customPrograms[programId - 1] is { } custom && custom.Records.ContainsKey(variant);
    }

    /// <summary>Group 2 of every record program: the records, the material sampler and the texture table.</summary>
    public BindGroupLayoutDesc RecordGroup => _recordGroup ??= ShaderPrograms.FindGroup(RecordProgramOf(0), 2);

    /// <summary>The record program that stands in for the instanced program <paramref name="programId"/> draws with.</summary>
    private ShaderProgramDesc RecordProgramOf(int programId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var variant = VariantOf(programId);
        if (!IsBuiltIn(programId))
            return GetCustom(BaseId(programId)).Records.GetValueOrDefault(variant)
                ?? throw new ArgumentException($"Material program {BaseId(programId)} has no record program of its {variant} variant.", nameof(programId));
        if (_recordVariants.TryGetValue(variant, out var program)) return program;
        // The base program's group is the one every other is held to.
        if (variant != PbrMaterialVariant.Base) _ = RecordGroup;
        _recordVariants.Add(variant, program = LaidOutRecords(_shaders.Load(RecordProgramName(variant))));
        return program;
    }

    private static string RecordProgramName(PbrMaterialVariant variant) =>
        variant == PbrMaterialVariant.Base ? RecordProgram : PbrMaterialVariants.Of(variant).RecordProgram
            ?? throw new ArgumentException($"The stock program has no record program of its {variant} variant.", nameof(variant));

    /// <summary>A record program under the layout its pipelines are built with, after checking that it reflects what the
    /// GPU-driven main pass binds: the instanced program's groups, the table's group and a record index per instance.</summary>
    private ShaderProgramDesc LaidOutRecords(ShaderProgramDesc program)
    {
        PbrShaderApi.EnsureCompatible(program);
        ShaderStruct.VerifyStorage<MaterialRecordGpu>(program, "materialRecords");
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
                        "rebuild it against this package's headers. Bindings of its own do not ride in a record yet.");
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
        if (!program.VertexBuffersByEntryPoint.TryGetValue(RecordVertexEntry, out var reflectedVertices) || reflectedVertices.Length != 1
            || !SameVertexLayout(reflectedVertices[0], BuiltIn.VertexBuffers[0]))
            throw new InvalidOperationException(
                $"Record program '{program.Name}' has no '{RecordVertexEntry}' that takes the rigid vertex stream.");
        VertexBufferLayoutDesc[] vertices =
        [
            BuiltIn.VertexBuffers[0],
            new VertexBufferLayoutDesc(sizeof(uint), VertexStepMode.Instance, [new VertexAttributeDesc(RecordLocation, VertexFormat.Uint32, 0)]),
        ];
        return program with
        {
            Layout = new PipelineLayoutDesc(groups, Instanced.Layout.PushConstants),
            VertexBuffers = vertices,
            VertexBuffersByEntryPoint = new Dictionary<string, VertexBufferLayoutDesc[]>(StringComparer.Ordinal) { [RecordVertexEntry] = vertices },
        };
    }

    /// <summary>The record programs of a surface shader the GPU-driven path can draw through, laid out; none where the
    /// backend has no bindless tables, the surface moves its vertices (it is off that path), or it has bindings of its own,
    /// which no record holds yet.</summary>
    private Dictionary<PbrMaterialVariant, ShaderProgramDesc> PrepareRecords(PbrSurfaceShader surface, CustomProgram main)
    {
        var records = new Dictionary<PbrMaterialVariant, ShaderProgramDesc>();
        if (!SupportsRecords || surface.Displaces || surface.Records.Count == 0) return records;
        if (ShaderPrograms.FindGroup(main.Program, 2).Entries.Length != MaterialResourceCache.StandardMaterialEntryCount) return records;
        _ = RecordGroup;
        foreach (var (variant, program) in surface.Records)
        {
            if (variant != PbrMaterialVariant.Base && !main.Variants.ContainsKey(variant)) continue;
            ValidateEntry(program, RecordVertexEntry, ShaderStage.Vertex);
            ValidateEntry(program, SurfacePrograms.UnmaskedEntry, ShaderStage.Fragment);
            if (PbrMaterialVariants.BindsExtended(variant))
                ValidateEntry(program, SurfacePrograms.UnmaskedEntry + FeaturedSuffix, ShaderStage.Fragment);
            records.Add(variant, LaidOutRecords(program));
        }
        return records;
    }

    /// <summary>The main pass's pipeline for GPU-driven groups whose materials are read from their records.</summary>
    /// <param name="programId">What <see cref="MaterialResourceCache.GetDrawProgramId"/> gives for the group's material.</param>
    public PipelineHandle GetRecordPipeline(int programId, Facing facing)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_recordPipelines.TryGetValue((programId, facing), out var pipeline)) return pipeline;
        pipeline = _renderer.CreatePipeline(RecordProgramOf(programId), PbrTargets.HdrFormat,
            depthStencilFormat: TextureFormat.Depth32Float, blend: BlendMode.Opaque,
            depthWriteEnabled: true, depthCompare: PbrTargets.NearerDepth,
            vertexEntryPoint: RecordVertexEntry, fragmentEntryPoint: EntryOf(programId, UnmaskedEntry),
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
            _recordVariants[variant] = LaidOutRecords(program);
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
