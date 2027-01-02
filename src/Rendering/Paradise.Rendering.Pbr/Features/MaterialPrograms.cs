namespace Paradise.Rendering.Pbr;

/// <summary>The built-in PBR program, the game-registered extensions of it, and the pipeline
/// variants built from either: opaque or blend, rigid or skinned.</summary>
internal sealed partial class MaterialPrograms : IDisposable
{
    private const string BuiltInProgram = "Shaders.pbr";
    private const string InstancedProgram = "Shaders.pbrInstanced";

    private readonly IRenderer _renderer;
    private readonly EnginePrograms _shaders;
    // Cull is part of every key: a single-sided material needs its own back-face-culling variant.
    // Masked too: the built-in opaque pipelines of a material without an alpha cutout use a fragment
    // entry with no discard (UnmaskedEntry).
    private readonly Dictionary<(int ProgramId, BlendMode Blend, Facing Facing, bool Masked), PipelineHandle> _pipelines = new();
    private readonly Dictionary<(int ProgramId, bool Skinned, BlendMode Blend, Facing Facing, bool Masked), PipelineHandle> _instancedPipelines = [];
    // Skinned twins of the built-in pipelines, built lazily so a scene with nothing skinned never
    // compiles them.
    private readonly Dictionary<(BlendMode Blend, Facing Facing, bool Masked), PipelineHandle> _skinnedPipelines = new();
    private readonly Dictionary<(bool Instanced, bool Skinned, Facing Facing), PipelineHandle> _depthPrimePipelines = [];
    // Game-registered material programs (Register): index + 1 = programId; 0 is the built-in PBR
    // program. Each entry stores the MERGED desc (custom modules over the built-in pipeline
    // layout, see Register) plus its entry-point names.
    private readonly List<CustomProgram?> _customPrograms = [];
    private int _customProgramCount;
    private ShaderProgramDesc? _instanced;
    private bool _disposed;

    private sealed record CustomProgram(ShaderProgramDesc Program, string VertexEntry, string FragmentEntry,
        ShaderProgramDesc? InstancedProgram, string? InstancedVertexEntry, string? InstancedFragmentEntry)
    {
        /// <summary>The generated programs of a surface shader (RegisterSurface); null for a whole program.</summary>
        public SurfacePrograms? Surface { get; init; }

        /// <summary>A surface shader's variants of its main program; none for a whole program.</summary>
        public Dictionary<PbrMaterialVariant, CustomProgram> Variants { get; init; } = [];

        /// <summary>Its record programs, by the variant each stands in for: a surface shader's, or a whole program's one
        /// under <see cref="PbrMaterialVariant.Base"/> (<see cref="WithRecords(PbrSurfaceShader, CustomProgram)"/>).</summary>
        public Dictionary<PbrMaterialVariant, ShaderProgramDesc> Records { get; init; } = [];

        /// <summary>What a record holds of its own group-2 bindings; null where they do not ride in one.</summary>
        public RecordParameterLayout? RecordParameters { get; init; } = RecordParameterLayout.None;

        /// <summary>The entries a whole program's record program draws through.</summary>
        public string RecordVertexEntry { get; init; } = MaterialPrograms.RecordVertexEntry;

        public string RecordFragmentEntry { get; init; } = MaterialPrograms.RecordFragmentEntry;
    }

    /// <param name="shaders">Where the built-in programs load from; the embedded ones when null.</param>
    public MaterialPrograms(IRenderer renderer, EnginePrograms? shaders = null)
    {
        _renderer = renderer;
        _shaders = shaders ?? new EnginePrograms();
        var program = _shaders.Load(BuiltInProgram);
        UniformLayoutValidator.Validate(program);
        BuiltIn = ShaderPrograms.WithDynamicDrawRing(program);
    }

    /// <summary>The built-in program with its draw ring made dynamic-offset: the layout every
    /// pipeline and every engine bind group is created from.</summary>
    /// <remarks>A replacement (<see cref="PbrRenderer.ReloadEngineProgram"/>) changes its code, never its layout.</remarks>
    public ShaderProgramDesc BuiltIn { get; private set; }

    public ShaderProgramDesc Instanced
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _instanced ??= _shaders.Load(InstancedProgram);
        }
    }

    /// <summary>Destroys the built-in program's pipelines built from a replaced <c>pbr</c> or <c>pbrInstanced</c>, which
    /// rebuild on their next use; custom programs keep theirs, laid out over the same groups.</summary>
    public void ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (_disposed) return;
        HistoryReplaced(name, program);
        if (name == BuiltInProgram)
        {
            BuiltIn = ShaderPrograms.WithDynamicDrawRing(program);
            DestroyBuiltInPipelines(instanced: false);
        }
        else if (name == InstancedProgram)
        {
            _instanced = program;
            DestroyBuiltInPipelines(instanced: true);
        }
        else if (!RecordProgramReplaced(name, program))
        {
            VariantReplaced(name, program);
        }
    }

    private void DestroyBuiltInPipelines(bool instanced)
    {
        DestroyPipelinesOf(0, instanced);
        if (!instanced)
        {
            foreach (var pipeline in _skinnedPipelines.Values) _renderer.DestroyPipeline(pipeline);
            _skinnedPipelines.Clear();
        }
        foreach (var key in _depthPrimePipelines.Keys.Where(key => key.Instanced == instanced).ToArray())
        {
            _depthPrimePipelines.Remove(key, out var pipeline);
            _renderer.DestroyPipeline(pipeline);
        }
    }

    /// <summary>The interleaved mesh stride every program's vertex stream shares.</summary>
    public ulong MeshStride => BuiltIn.VertexBuffers[0].Stride;

    public BindGroupLayoutDesc Group(uint groupIndex) => ShaderPrograms.FindGroup(BuiltIn, groupIndex);

    public int PipelineCount => _pipelines.Count;
    public int SkinnedPipelineCount => _skinnedPipelines.Count;
    public int CustomProgramCount => _customProgramCount;

    /// <summary>Register a game-supplied program. See <see cref="PbrRenderer.RegisterMaterialProgram(ShaderProgramDesc, MaterialProgramOptions, string, string)"/>
    /// for the contract; this is its body.</summary>
    /// <param name="replacedProgramId">A registered program that <paramref name="program"/> replaces under its ID, or 0 to
    /// register a new one (see <see cref="Reload"/>).</param>
    public int Register(MaterialResourceCache materials, ShaderProgramDesc program, string vertexEntryPoint,
        string fragmentEntryPoint, MaterialProgramOptions options = default, int replacedProgramId = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var custom = WithRecords(Prepare(program, vertexEntryPoint, fragmentEntryPoint, options, PbrMaterialVariant.Base), options);
        if (replacedProgramId != 0)
        {
            Replace(materials, replacedProgramId, custom);
            return replacedProgramId;
        }
        var programId = _customPrograms.Count + 1;
        materials.RegisterProgramLayout(programId, ShaderPrograms.FindGroup(custom.Program, 2), options, program.UniformBlocks);
        try
        {
            _customPrograms.Add(custom);
        }
        catch
        {
            materials.ReleaseProgramLayout(programId);
            throw;
        }
        _customProgramCount++;
        return programId;
    }

    /// <summary>Validates a program as registration does and lays it out over the built-in groups; changes nothing.</summary>
    /// <param name="variant">Which variant of a surface shader's main program it is; the base for every whole program.</param>
    private CustomProgram Prepare(ShaderProgramDesc program, string vertexEntryPoint, string fragmentEntryPoint,
        MaterialProgramOptions options, PbrMaterialVariant variant)
    {
        // Before the layout checks: a stale program's layout message names an offset, not the cause.
        PbrShaderApi.EnsureCompatible(program);
        UniformLayoutValidator.Validate(program);
        ValidateEntry(program, vertexEntryPoint, ShaderStage.Vertex);
        ValidateEntry(program, fragmentEntryPoint, ShaderStage.Fragment);
        var instancedVertex = options.InstancedVertexEntryPoint;
        if (options.InstancedFragmentEntryPoint is not null && instancedVertex is null)
            throw new ArgumentException("An instanced fragment entry requires an instanced vertex entry.", nameof(options));
        var instancedFragment = instancedVertex is null ? null : options.InstancedFragmentEntryPoint ?? fragmentEntryPoint;
        if (instancedVertex is not null)
        {
            ValidateEntry(program, instancedVertex, ShaderStage.Vertex);
            ValidateEntry(program, instancedFragment!, ShaderStage.Fragment);
        }

        ValidateReservedBindings(program, variant);

        // Subset compatibility: every binding the custom program reflects in groups 0/1/3, and in
        // group 2 below the extension slots, must exist in the built-in program with an identical
        // entry. Group 0 is compared with the dynamic-offset ring flag applied, since the raw
        // reflection cannot know about that renderer-side rewrite.
        foreach (var group in program.Layout.Groups)
        {
            var builtIn = ShaderPrograms.FindGroupOrNull(BuiltIn, group.GroupIndex);
            foreach (var entry in group.Entries)
            {
                if (group.GroupIndex == 2 && entry.Binding >= MaterialResourceCache.StandardMaterialEntryCount)
                    continue; // the extension's own bindings, and the reserved ones checked above
                var instanceStorage = group.GroupIndex == 0 && entry.Binding is 1 or 2 && instancedVertex is not null;
                var actual = group.GroupIndex == 0 && !instanceStorage ? entry with { HasDynamicOffset = true } : entry;
                BindGroupLayoutEntryDesc? expected = null;
                var expectedGroup = instanceStorage ? ShaderPrograms.FindGroup(Instanced, 0) : builtIn;
                if (expectedGroup is not null)
                {
                    foreach (var candidate in expectedGroup.Entries)
                    {
                        if (candidate.Binding == entry.Binding) { expected = candidate; break; }
                    }
                }
                if (expected is null || expected != actual)
                    throw new InvalidOperationException(
                        $"Custom material program is not layout-compatible with the PBR frame: group {group.GroupIndex} " +
                        $"binding {entry.Binding} reflects [{actual}] but the built-in program expects " +
                        $"[{expected?.ToString() ?? "no such binding"}]. Extension shaders must #include Common/pbrCore.slang " +
                        "unmodified and add their own bindings only in group 2 at binding " +
                        $"{MaterialResourceCache.StandardMaterialEntryCount}+.");
            }
        }

        // The custom vertex entry must consume the standard rigid stream — primitives are uploaded
        // once and shared across programs.
        var vertexLayout = program.VertexBuffersByEntryPoint.TryGetValue(vertexEntryPoint, out var byEntry)
            ? byEntry
            : program.VertexBuffers;
        if (vertexLayout.Length == 0)
            throw new InvalidOperationException($"Custom material program reflects no vertex layout for entry point '{vertexEntryPoint}'.");
        if (vertexLayout[0].Stride != MeshStride)
            throw new InvalidOperationException(
                $"Custom material program's '{vertexEntryPoint}' consumes a {vertexLayout[0].Stride}-byte vertex, " +
                $"but PBR primitives are {MeshStride}-byte (pos3/normal3/uv2/tangent4). " +
                "Custom programs are rigid-only.");
        if (instancedVertex is not null)
        {
            if (!program.VertexBuffersByEntryPoint.TryGetValue(instancedVertex, out var instancedLayout)
                || instancedLayout.Length != vertexLayout.Length
                || !instancedLayout.Zip(vertexLayout).All(static layouts => SameVertexLayout(layouts.First, layouts.Second)))
                throw new InvalidOperationException(
                    $"Custom material program's '{instancedVertex}' must consume the same rigid vertex layout as '{vertexEntryPoint}'.");
            if (!program.Layout.Groups.Any(static group => group.GroupIndex == 0
                && group.Entries.Any(static entry => entry.Binding == 1) && group.Entries.Any(static entry => entry.Binding == 2)))
                throw new InvalidOperationException(
                    "Custom instanced material programs must declare instance storage at group 0 bindings 1 and 2 (Common/pbrInstancing.slang).");
        }

        // Merge: built-in groups 0/1/3 verbatim (dynamic draw ring included); group 2 = the seven
        // standard entries plus the extension's extras, sorted by binding.
        var extras = new List<BindGroupLayoutEntryDesc>();
        foreach (var group in program.Layout.Groups)
        {
            if (group.GroupIndex != 2) continue;
            foreach (var entry in group.Entries)
            {
                if (entry.Binding >= MaterialResourceCache.StandardMaterialEntryCount) extras.Add(entry);
            }
        }
        extras.Sort(static (a, b) => a.Binding.CompareTo(b.Binding));

        var mergedGroups = (BindGroupLayoutDesc[])BuiltIn.Layout.Groups.Clone();
        for (var i = 0; i < mergedGroups.Length; i++)
        {
            if (mergedGroups[i].GroupIndex != 2) continue;
            var entries = new BindGroupLayoutEntryDesc[mergedGroups[i].Entries.Length + extras.Count];
            mergedGroups[i].Entries.CopyTo(entries, 0);
            extras.CopyTo(entries, mergedGroups[i].Entries.Length);
            mergedGroups[i] = new BindGroupLayoutDesc(2, entries);
        }
        var merged = program with { Layout = new PipelineLayoutDesc(mergedGroups, BuiltIn.Layout.PushConstants) };

        ShaderProgramDesc? instanced = null;
        if (instancedVertex is not null)
        {
            var instancedGroups = (BindGroupLayoutDesc[])mergedGroups.Clone();
            for (var i = 0; i < instancedGroups.Length; i++)
                if (instancedGroups[i].GroupIndex == 0) instancedGroups[i] = ShaderPrograms.FindGroup(Instanced, 0);
            instanced = merged with { Layout = new PipelineLayoutDesc(instancedGroups, BuiltIn.Layout.PushConstants) };
        }
        return new CustomProgram(merged, vertexEntryPoint, fragmentEntryPoint, instanced, instancedVertex, instancedFragment)
        {
            RecordParameters = OwnParametersOf(merged),
        };
    }

    /// <summary>Puts <paramref name="replacement"/> under <paramref name="programId"/> once its materials can draw with it,
    /// and destroys the program's pipelines, which rebuild on their next use.</summary>
    private void Replace(MaterialResourceCache materials, int programId, CustomProgram replacement)
    {
        materials.RequireProgramLayout(programId, ShaderPrograms.FindGroup(replacement.Program, 2));
        var current = GetCustom(programId);
        MaterialProgramReplacement.RequireSameParameterFields(programId, current.Program, replacement.Program);
        RequireSameVariants(programId, current, replacement);
        _customPrograms[programId - 1] = replacement;
        DestroyPipelines(programId);
    }

    public bool Release(MaterialResourceCache materials, int programId)
    {
        if (_disposed || programId <= 0 || programId > _customPrograms.Count || _customPrograms[programId - 1] is null)
            return false;
        // Layout removal validates dependencies before any pipeline or program state changes.
        if (!materials.ReleaseProgramLayout(programId))
            throw new InvalidOperationException($"Material program {programId} has no registered layout in this material cache.");
        _customPrograms[programId - 1] = null;
        _customProgramCount--;
        DestroyPipelines(programId);
        return true;
    }

    /// <summary>Replaces a registered program's shaders under its ID. See <see cref="PbrRenderer.ReloadMaterialProgram(int, ShaderProgramDesc)"/>
    /// for the contract.</summary>
    /// <remarks>The replacement is validated with the entry points and options the program was registered with,
    /// before anything changes: a refused one leaves the registered program and its pipelines as they were.
    /// A surface shader is refused: its passes' programs are replaced together, by <see cref="ReloadSurface"/>.</remarks>
    /// <param name="recordProgram">The replacement of its record program, compiled from the same edit; null leaves the
    /// program without one, and its materials to their bind groups.</param>
    public void Reload(MaterialResourceCache materials, int programId, ShaderProgramDesc program, ShaderProgramDesc? recordProgram = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var current = GetCustom(programId);
        if (current.Surface is not null)
            throw new InvalidOperationException(
                $"Material program {programId} is a surface shader: its passes' programs are replaced together, with " +
                $"{nameof(PbrRenderer)}.{nameof(PbrRenderer.ReloadSurfaceShader)}.");
        Register(materials, program, current.VertexEntry, current.FragmentEntry,
            materials.ProgramOptions(programId) with { RecordProgram = recordProgram }, programId);
    }

    private void DestroyPipelines(int programId)
    {
        DestroyVariant(PbrMaterialVariant.Base);
        foreach (var info in PbrMaterialVariants.All) DestroyVariant(info.Variant);

        void DestroyVariant(PbrMaterialVariant variant)
        {
            DestroyPipelinesOf(VariantId(programId, variant), instanced: false);
            DestroyPipelinesOf(VariantId(programId, variant), instanced: true);
        }
    }

    /// <summary>Destroys the main pass's instanced pipelines of one program or variant, or its others, those of its own passes included.</summary>
    private void DestroyPipelinesOf(int programId, bool instanced)
    {
        if (instanced)
        {
            foreach (var key in _instancedPipelines.Keys.Where(key => Unfeatured(key.ProgramId) == programId).ToArray())
            {
                _instancedPipelines.Remove(key, out var pipeline);
                _renderer.DestroyPipeline(pipeline);
            }
            // A custom program's record programs are replaced with it; the stock ones have names of their own.
            if (!IsBuiltIn(programId)) DestroyRecordPipelines(programId);
            return;
        }
        ReleaseSurfacePipelines(programId);
        foreach (var key in _pipelines.Keys.Where(key => Unfeatured(key.ProgramId) == programId).ToArray())
        {
            _pipelines.Remove(key, out var pipeline);
            _renderer.DestroyPipeline(pipeline);
        }
    }

    private static void ValidateEntry(ShaderProgramDesc program, string entryPoint, ShaderStage stage)
    {
        if (!program.Modules.Any(module => module.Stage == stage && module.EntryPoint == entryPoint))
            throw new InvalidOperationException($"Custom material program has no {stage.ToString().ToLowerInvariant()} entry point '{entryPoint}'.");
    }

    private static bool SameVertexLayout(VertexBufferLayoutDesc first, VertexBufferLayoutDesc second) =>
        first.Stride == second.Stride && first.StepMode == second.StepMode && first.Attributes.SequenceEqual(second.Attributes);

    /// <summary>The built-in fragment entry for a pipeline: without the cutout's <c>discard</c> where nothing
    /// can be cut out, an opaque pipeline whose material is not alpha-masked (#506 item 8). A <c>discard</c>
    /// the shader holds may turn early depth testing off even where it never runs; the image is the same.</summary>
    private static string BuiltInFragmentEntry(BlendMode blend, bool masked) =>
        blend == BlendMode.Opaque && !masked ? UnmaskedEntry : "fragmentMain";

    internal const string UnmaskedEntry = "fragmentMainUnmasked";

    public (ShaderProgramDesc Program, string VertexEntry, string FragmentEntry) GetInstanced(int programId, bool skinned,
        BlendMode blend = BlendMode.Opaque, bool masked = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsBuiltIn(programId))
            return (InstancedOf(VariantOf(programId)), skinned ? "vertexMainSkinned" : "vertexMain",
                EntryOf(programId, BuiltInFragmentEntry(blend, masked)));
        var custom = GetCustom(programId);
        if (custom.Surface is not null)
            return (custom.InstancedProgram!, SurfacePrograms.InstancedVertexEntry(skinned), EntryOf(programId, SurfacePrograms.FragmentEntry(blend, masked)));
        if (skinned || custom.InstancedProgram is null)
            throw new ArgumentException($"Material program {programId} does not support this instanced vertex path.", nameof(programId));
        return (custom.InstancedProgram!, custom.InstancedVertexEntry!, custom.InstancedFragmentEntry!);
    }

    /// <param name="masked">Whether the material cuts out by alpha (<see cref="MaterialResourceCache.IsCutout"/>).</param>
    public PipelineHandle GetInstancedPipeline(int programId, bool skinned, BlendMode blend, Facing facing, bool masked = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Only the built-in program's and surface shaders' opaque pipelines have an unmasked twin.
        masked |= !HasUnmaskedTwin(programId) || blend != BlendMode.Opaque;
        if (_instancedPipelines.TryGetValue((programId, skinned, blend, facing, masked), out var pipeline)) return pipeline;
        var (program, vertexEntry, fragmentEntry) = GetInstanced(programId, skinned, blend, masked);
        pipeline = _renderer.CreatePipeline(program, PbrTargets.HdrFormat,
            depthStencilFormat: TextureFormat.Depth32Float, blend: blend,
            depthWriteEnabled: blend == BlendMode.Opaque, depthCompare: PbrTargets.NearerDepth,
            vertexEntryPoint: vertexEntry, fragmentEntryPoint: fragmentEntry, cullMode: facing.Cull, frontFace: facing.FrontFace);
        _instancedPipelines.Add((programId, skinned, blend, facing, masked), pipeline);
        WarmSingleDrawTwin(programId, skinned, blend, facing, masked);
        return pipeline;
    }

    /// <summary>Compiles the single-draw pipeline a batch of this kind falls back to.</summary>
    /// <remarks>A batch that frustum culling or the draw order leaves with one draw is drawn without
    /// instancing. Left to <see cref="Get"/>, that pipeline would be compiled the first time it happens,
    /// which a scene whose renderables come and go may reach only after minutes of play: a compile in
    /// the middle of a frame, with the allocations and native objects it brings.</remarks>
    private void WarmSingleDrawTwin(int programId, bool skinned, BlendMode blend, Facing facing, bool masked) =>
        _ = skinned ? GetSkinned(programId, blend, facing, masked) : Get(programId, blend, facing, masked);

    private CustomProgram GetCustom(int programId)
    {
        if (VariantOf(programId) is var variant and not PbrMaterialVariant.Base)
            return GetCustom(BaseId(programId)).Variants.GetValueOrDefault(variant)
                ?? throw new ArgumentException($"Material program {BaseId(programId)} has no {variant} variant.", nameof(programId));
        if (programId <= 0 || programId > _customPrograms.Count || _customPrograms[programId - 1] is not { } custom)
            throw new ArgumentException($"Material program {programId} is unknown or has been released.", nameof(programId));
        return custom;
    }

    /// <param name="masked">Whether the material cuts out by alpha (<see cref="MaterialResourceCache.IsCutout"/>).</param>
    public PipelineHandle Get(int programId, BlendMode blend, Facing facing, bool masked = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        masked |= !HasUnmaskedTwin(programId) || blend != BlendMode.Opaque;
        if (_pipelines.TryGetValue((programId, blend, facing, masked), out var pipeline)) return pipeline;
        var custom = IsBuiltIn(programId) ? null : GetCustom(programId);
        var (program, vertexEntry, fragmentEntry) = custom is null
            ? (BuiltInOf(VariantOf(programId)), "vertexMain", EntryOf(programId, BuiltInFragmentEntry(blend, masked)))
            : (custom.Program, custom.VertexEntry, custom.Surface is null ? custom.FragmentEntry : EntryOf(programId, SurfacePrograms.FragmentEntry(blend, masked)));
        pipeline = _renderer.CreatePipeline(
            program,
            PbrTargets.HdrFormat, // the main pass emits LINEAR HDR; the composite pass tonemaps
            depthStencilFormat: TextureFormat.Depth32Float,
            blend: blend,
            depthWriteEnabled: blend == BlendMode.Opaque, // blended surfaces read but don't write depth
            depthCompare: PbrTargets.NearerDepth,
            fragmentEntryPoint: fragmentEntry, // always linear (the sRGB decision lives in composite)
            vertexEntryPoint: vertexEntry,
            cullMode: facing.Cull,
            frontFace: facing.FrontFace);
        _pipelines[(programId, blend, facing, masked)] = pipeline;
        return pipeline;
    }

    /// <summary>The skinned twin of <see cref="Get"/>. Identical except for the vertex entry
    /// point — which also selects its 20-float vertex layout, since the two are reflected
    /// together.</summary>
    public PipelineHandle GetSkinned(BlendMode blend, Facing facing, bool masked = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        masked |= blend != BlendMode.Opaque;
        if (_skinnedPipelines.TryGetValue((blend, facing, masked), out var pipeline)) return pipeline;
        pipeline = _renderer.CreatePipeline(
            BuiltIn,
            PbrTargets.HdrFormat,
            depthStencilFormat: TextureFormat.Depth32Float,
            blend: blend,
            depthWriteEnabled: blend == BlendMode.Opaque,
            depthCompare: PbrTargets.NearerDepth,
            fragmentEntryPoint: BuiltInFragmentEntry(blend, masked),
            vertexEntryPoint: "vertexMainSkinned",
            cullMode: facing.Cull,
            frontFace: facing.FrontFace);
        _skinnedPipelines[(blend, facing, masked)] = pipeline;
        return pipeline;
    }

    /// <summary>The depth-only priming twin of a stock opaque pipeline (see SceneFeature.DepthPrime).</summary>
    /// <remarks>Its layout holds only the transform's groups, the draw (0) and the frame with its
    /// joint palette (1), so a priming draw binds no material.</remarks>
    public PipelineHandle GetDepthPrime(bool instanced, bool skinned, Facing facing)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        facing = facing.DepthOnly;
        if (_depthPrimePipelines.TryGetValue((instanced, skinned, facing), out var pipeline)) return pipeline;
        var program = instanced ? Instanced : BuiltIn;
        var entry = skinned ? "vertexDepthPrimeSkinned" : "vertexDepthPrime";
        var vertexLayouts = program.VertexBuffersByEntryPoint.TryGetValue(entry, out var layouts) ? layouts : program.VertexBuffers;
        var transformOnly = program with
        {
            Layout = program.Layout with { Groups = [.. program.Layout.Groups.Where(group => group.GroupIndex <= 1)] },
        };
        pipeline = _renderer.CreateDepthOnlyPipeline(transformOnly, TextureFormat.Depth32Float, vertexLayouts,
            PbrTargets.NearerDepth, entry, facing.Cull, frontFace: facing.FrontFace);
        _depthPrimePipelines.Add((instanced, skinned, facing), pipeline);

        // An instanced batch left with one draw primes through the single-draw twin: compile it now, for the
        // reason WarmSingleDrawTwin gives.
        if (instanced) _ = GetDepthPrime(instanced: false, skinned, facing);
        return pipeline;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var pipeline in _pipelines.Values) _renderer.DestroyPipeline(pipeline);
        foreach (var pipeline in _skinnedPipelines.Values) _renderer.DestroyPipeline(pipeline);
        foreach (var pipeline in _instancedPipelines.Values) _renderer.DestroyPipeline(pipeline);
        foreach (var pipeline in _depthPrimePipelines.Values) _renderer.DestroyPipeline(pipeline);
        DisposeSurfacePipelines();
        DisposeRecordPipelines();
        _pipelines.Clear();
        _skinnedPipelines.Clear();
        _instancedPipelines.Clear();
        _depthPrimePipelines.Clear();
        _customPrograms.Clear();
        _customProgramCount = 0;
    }
}
