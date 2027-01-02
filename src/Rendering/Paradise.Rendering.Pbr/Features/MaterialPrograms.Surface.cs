namespace Paradise.Rendering.Pbr;

/// <summary>The passes a surface shader's generated programs draw besides the main one.</summary>
internal enum SurfacePass
{
    /// <summary>The main pass's skinned single draws.</summary>
    MainSkinned,
    Prepass,
    Shadow,
    Motion,
    DepthPrime,
    /// <summary>The surface history, of opaque draws and of blended ones that keep the motion of what is behind them.</summary>
    History,
    /// <summary>The surface history of blended draws whose own surface it follows: written over what is there, with their depth.</summary>
    HistoryFollowed,
}

/// <summary>A registered surface shader's programs for the passes it generates, laid out for the groups those
/// passes bind: group 0 their draws, group 1 <see cref="MaterialPrograms.SurfaceFrameGroup"/> (or
/// <see cref="MaterialPrograms.SurfaceMotionFrameGroup"/>), group 2 the material's own.</summary>
/// <param name="Displaces">Whether the surface has a vertex hook; one that does not draws its motion, and its depth
/// where it is not cut out, with the stock programs.</param>
/// <param name="Reprojects">Whether the surface has a reproject hook.</param>
/// <param name="History">The surface history's entries of its motion program; null for one built before it had them, which the stock
/// program draws instead.</param>
internal sealed record SurfacePrograms(ShaderProgramDesc Depth, ShaderProgramDesc DepthInstanced,
    ShaderProgramDesc Motion, ShaderProgramDesc MotionInstanced, bool Displaces, bool Reprojects, HistoryPrograms? History)
{
    public const string UnmaskedEntry = "fragmentMainUnmasked";

    /// <summary>The main pass's fragment entry: without the cutout's <c>discard</c> where nothing can be cut out,
    /// as <see cref="MaterialPrograms.UnmaskedEntry"/> for the built-in program.</summary>
    public static string FragmentEntry(BlendMode blend, bool masked) =>
        blend == BlendMode.Opaque && !masked ? UnmaskedEntry : "fragmentMain";

    public static string InstancedVertexEntry(bool skinned) => skinned ? "vertexMainSkinnedInstanced" : "vertexMainInstanced";

    public static string VertexEntry(bool instanced, bool skinned) => instanced
        ? InstancedVertexEntry(skinned)
        : skinned ? "vertexMainSkinned" : "vertexMain";
}

/// <summary>A program of <c>Surface/surfaceHistory.slang</c> laid out for instanced batches and for GPU-driven groups.</summary>
internal sealed record HistoryPrograms(ShaderProgramDesc Instanced, ShaderProgramDesc Gpu);

internal sealed partial class MaterialPrograms
{
    private readonly Dictionary<(int ProgramId, SurfacePass Pass, bool Instanced, bool Skinned, Facing Facing, BlendMode Blend, bool Masked),
        PipelineHandle> _surfacePipelines = [];

    private const ShaderStage RasterStages = ShaderStage.Vertex | ShaderStage.Fragment;

    /// <summary>Group 0 of a surface's instanced depth draws: the batch's draw uniforms, at binding 3.</summary>
    internal static BindGroupLayoutDesc SurfaceDepthInstancesGroup { get; } =
        new(0, [new BindGroupLayoutEntryDesc(3, RasterStages, BindingResourceType.ReadonlyStorageBuffer)]);

    /// <summary>Group 0 of a surface's single motion draws: its record in a ring at a dynamic offset, at binding 3.</summary>
    internal static BindGroupLayoutDesc SurfaceMotionDrawGroup { get; } =
        new(0, [new BindGroupLayoutEntryDesc(3, RasterStages, BindingResourceType.UniformBuffer,
            MinBufferSize: (ulong)System.Runtime.CompilerServices.Unsafe.SizeOf<MotionDrawGpu>(), HasDynamicOffset: true)]);

    /// <summary>Group 0 of a surface's instanced motion draws, at binding 4.</summary>
    internal static BindGroupLayoutDesc SurfaceMotionInstancesGroup { get; } =
        new(0, [new BindGroupLayoutEntryDesc(4, RasterStages, BindingResourceType.ReadonlyStorageBuffer)]);

    /// <summary>Group 0 of the surface history's batches: their draws, at binding 5.</summary>
    internal static BindGroupLayoutDesc SurfaceHistoryInstancesGroup { get; } =
        new(0, [new BindGroupLayoutEntryDesc(5, RasterStages, BindingResourceType.ReadonlyStorageBuffer)]);

    /// <summary>Group 0 of the surface history's GPU-driven groups: the instance store's draws (6), the view's visible list (7), the
    /// previous models (8) and the instances (9).</summary>
    internal static BindGroupLayoutDesc SurfaceHistoryGpuGroup { get; } =
        new(0, [.. Enumerable.Range(6, 4).Select(static binding => new BindGroupLayoutEntryDesc((uint)binding, RasterStages, BindingResourceType.ReadonlyStorageBuffer))]);

    /// <summary>Group 3 of the surface history's program: what the material says, in a ring at a dynamic offset.</summary>
    internal static BindGroupLayoutDesc SurfaceHistoryMaterialGroup { get; } =
        new(3, [new BindGroupLayoutEntryDesc(20, RasterStages, BindingResourceType.UniformBuffer,
            MinBufferSize: (ulong)System.Runtime.CompilerServices.Unsafe.SizeOf<SurfaceHistoryMaterialGpu>(), HasDynamicOffset: true)]);

    /// <summary>The stock material's surface history, which draws whole programs' materials too.</summary>
    internal const string HistoryProgram = "Shaders.surfaceHistory";
    private HistoryPrograms? _history;

    /// <summary>Group 1 of a surface's depth programs: the frame uniforms (0) and the joint palette (4), as the
    /// main program binds them.</summary>
    internal BindGroupLayoutDesc SurfaceFrameGroup => field ??= new(1, [FrameEntry(0), FrameEntry(4)]);

    /// <summary>Group 1 of a surface's motion program: <see cref="SurfaceFrameGroup"/>'s and the previous
    /// frame's palette (10).</summary>
    internal BindGroupLayoutDesc SurfaceMotionFrameGroup => field ??= new(1,
        [FrameEntry(0), FrameEntry(4), new BindGroupLayoutEntryDesc(10, RasterStages, BindingResourceType.ReadonlyStorageBuffer)]);

    private BindGroupLayoutEntryDesc FrameEntry(uint binding) => Group(1).Entries.Single(entry => entry.Binding == binding);

    /// <summary>Registers a surface shader's programs. See <see cref="PbrRenderer.RegisterSurfaceShader"/>.</summary>
    public int RegisterSurface(MaterialResourceCache materials, PbrSurfaceShader surface)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(surface);
        foreach (var (entry, stage) in SurfaceMainEntries)
            ValidateEntry(surface.Main, entry, stage);
        // A surface's own capabilities follow from what the build found in it, not from promises: without a vertex
        // hook it places the stock vertices, which keep the mesh's bounds and, opaque, its coverage.
        var programId = Register(materials, surface.Main, "vertexMain", "fragmentMain", new MaterialProgramOptions
        {
            PreservesMeshBounds = !surface.Displaces,
            OpaqueCoverage = !surface.Displaces,
            AllowsOpaqueReordering = true,
            InstancedVertexEntryPoint = "vertexMainInstanced",
        });
        try
        {
            var custom = _customPrograms[programId - 1]!;
            var material = ShaderPrograms.FindGroup(custom.Program, 2);
            custom = custom with { Surface = SurfaceProgramsOf(surface, material) };
            custom = custom with { Variants = PrepareVariants(programId, surface, custom, materials.ProgramOptions(programId)) };
            _customPrograms[programId - 1] = WithRecords(surface, custom);
            materials.RegisterSurfaceProgram(programId, surface.Displaces, surface.Reprojects, [surface.Depth, surface.Motion]);
        }
        catch
        {
            Release(materials, programId);
            throw;
        }
        return programId;
    }

    /// <summary>Replaces a registered surface shader's programs under its ID. See <see cref="PbrRenderer.ReloadSurfaceShader"/>
    /// for the contract.</summary>
    /// <remarks>All three are validated as registration validates them, before anything changes: a refused surface
    /// leaves the registered programs and their pipelines as they were.</remarks>
    public void ReloadSurface(MaterialResourceCache materials, int programId, PbrSurfaceShader surface)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(surface);
        var current = GetCustom(programId);
        if (current.Surface is not { } registered)
            throw new InvalidOperationException(
                $"Material program {programId} is not a surface shader; replace it with {nameof(PbrRenderer)}.{nameof(PbrRenderer.ReloadMaterialProgram)}.");
        // Whether a surface displaces decided, when each of its materials was made, how every pass draws, culls and
        // caches it (MaterialResourceCache's entries, the program's options): an edit that changes it is not replaced.
        if (surface.Displaces != registered.Displaces)
            throw new InvalidOperationException(
                $"Surface shader '{surface.Main.Name}' (material program {programId}) cannot be replaced: the edit " +
                $"{(surface.Displaces ? "adds" : "removes")} its vertex hook (displace), which changes how every pass draws " +
                "its materials, as they were made. Restart to apply it.");
        // The same holds of what its materials say of their past.
        if (surface.Reprojects != registered.Reprojects)
            throw new InvalidOperationException(
                $"Surface shader '{surface.Main.Name}' (material program {programId}) cannot be replaced: the edit " +
                $"{(surface.Reprojects ? "adds" : "removes")} its reproject hook, which decides what temporal effects know of " +
                "its materials, as they were made. Restart to apply it.");
        foreach (var (entry, stage) in SurfaceMainEntries)
            ValidateEntry(surface.Main, entry, stage);
        var options = materials.ProgramOptions(programId);
        var main = Prepare(surface.Main, current.VertexEntry, current.FragmentEntry, options, PbrMaterialVariant.Base);
        main = main with { Surface = SurfaceProgramsOf(surface, ShaderPrograms.FindGroup(main.Program, 2)) };
        main = main with { Variants = PrepareVariants(programId, surface, main, options) };
        // A surface replaced without its record programs draws through bind groups from here on (MaterialResourceCache.DrawRecordOf).
        var replacement = WithRecords(surface, main);
        // Material parameters are checked against the depth and motion programs registered (MaterialResourceCache), which
        // a replacement stands in for only while their fields are the same, as Replace requires of the main program's.
        // Its depth variants declare those fields as its own depth program does (PrepareVariants).
        MaterialProgramReplacement.RequireSameParameterFields(programId, registered.Depth, surface.Depth);
        MaterialProgramReplacement.RequireSameParameterFields(programId, registered.Motion, surface.Motion);
        Replace(materials, programId, replacement);
    }

    private static readonly (string Entry, ShaderStage Stage)[] SurfaceMainEntries =
    [
        ("vertexMainSkinned", ShaderStage.Vertex), ("vertexMainSkinnedInstanced", ShaderStage.Vertex),
        ("vertexDepthPrime", ShaderStage.Vertex), ("vertexDepthPrimeSkinned", ShaderStage.Vertex),
        ("vertexDepthPrimeInstanced", ShaderStage.Vertex), ("vertexDepthPrimeSkinnedInstanced", ShaderStage.Vertex),
        (SurfacePrograms.UnmaskedEntry, ShaderStage.Fragment),
    ];

    private static readonly (string Entry, ShaderStage Stage)[] SurfaceDepthEntries =
    [
        ("vertexMain", ShaderStage.Vertex), ("vertexMainSkinned", ShaderStage.Vertex),
        ("vertexMainInstanced", ShaderStage.Vertex), ("vertexMainSkinnedInstanced", ShaderStage.Vertex),
        ("fragmentMain", ShaderStage.Fragment), ("fragmentCutout", ShaderStage.Fragment), ("fragmentShadowCutout", ShaderStage.Fragment),
    ];

    private static readonly (string Entry, ShaderStage Stage)[] SurfaceMotionEntries =
    [
        ("vertexMain", ShaderStage.Vertex), ("vertexMainSkinned", ShaderStage.Vertex),
        ("vertexMainInstanced", ShaderStage.Vertex), ("vertexMainSkinnedInstanced", ShaderStage.Vertex),
        ("fragmentMain", ShaderStage.Fragment),
    ];

    private static readonly (string Entry, ShaderStage Stage)[] SurfaceHistoryEntries =
    [
        ("historyVertex", ShaderStage.Vertex), ("historyVertexSkinned", ShaderStage.Vertex), ("historyVertexGpu", ShaderStage.Vertex),
        ("historyFragment", ShaderStage.Fragment), ("historyFragmentCovered", ShaderStage.Fragment),
    ];

    private HistoryPrograms LaidOutHistory(ShaderProgramDesc program, BindGroupLayoutDesc material)
    {
        foreach (var (entry, stage) in SurfaceHistoryEntries) ValidateEntry(program, entry, stage);
        ShaderStruct.VerifyStorage<SurfaceHistoryDrawGpu>(program, "surfaceHistoryDraws");
        ShaderStruct.VerifyUniform<SurfaceHistoryMaterialGpu>(program, "surfaceHistoryMaterial");
        Expect(program, SurfaceHistoryInstancesGroup);
        Expect(program, SurfaceHistoryGpuGroup);
        Expect(program, SurfaceHistoryMaterialGroup);
        Expect(program, SurfaceMotionFrameGroup);
        return new HistoryPrograms(WithGroups(program, SurfaceHistoryInstancesGroup, SurfaceMotionFrameGroup, material, SurfaceHistoryMaterialGroup),
            WithGroups(program, SurfaceHistoryGpuGroup, SurfaceMotionFrameGroup, material, SurfaceHistoryMaterialGroup));
    }

    /// <summary>The program whose surface history draws a material of <paramref name="programId"/>: a surface shader's own, or 0 for the
    /// stock one.</summary>
    public int HistoryProgramOf(int programId) => SurfaceOf(programId)?.History is null ? 0 : programId;

    /// <summary>A pipeline of the surface history.</summary>
    /// <param name="programId">As <see cref="HistoryProgramOf"/> has it.</param>
    /// <param name="gpu">Whether it draws a GPU-driven group, or a batch.</param>
    /// <param name="covered">Whether it works out the opacity, to cut the material out or to take it for its reactivity.</param>
    /// <param name="behind">Whether the draw is blended and only adds its reactivity to what is there.</param>
    /// <param name="followed">Whether the draw is blended and replaces what is there, with its own depth.</param>
    public PipelineHandle GetHistory(int programId, bool gpu, bool skinned, Facing facing, bool covered, bool behind, bool followed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var blend = behind ? BlendMode.Additive : BlendMode.Opaque;
        var key = (programId, followed ? SurfacePass.HistoryFollowed : SurfacePass.History, !gpu, skinned, facing, blend, covered);
        if (_surfacePipelines.TryGetValue(key, out var pipeline)) return pipeline;
        var programs = programId == 0 ? _history ??= LaidOutHistory(_shaders.Load(HistoryProgram), Group(2)) : RequireSurface(programId).History!;
        pipeline = _renderer.CreatePipeline(gpu ? programs.Gpu : programs.Instanced, TextureFormat.Rgba16Float,
            depthStencilFormat: TextureFormat.Depth32Float, blend: blend, depthWriteEnabled: followed, depthCompare: PbrTargets.NearerOrEqualDepth,
            fragmentEntryPoint: covered ? "historyFragmentCovered" : "historyFragment",
            vertexEntryPoint: gpu ? "historyVertexGpu" : skinned ? "historyVertexSkinned" : "historyVertex",
            cullMode: facing.Cull, frontFace: facing.FrontFace);
        _surfacePipelines.Add(key, pipeline);
        return pipeline;
    }

    /// <summary>Lays the stock surface history out again from a replaced program, whose pipelines rebuild on their next use.</summary>
    private void HistoryReplaced(string name, ShaderProgramDesc program)
    {
        if (name != HistoryProgram || _history is null) return;
        _history = LaidOutHistory(program, Group(2));
        ReleaseSurfacePipelines(0);
    }

    /// <summary>The depth and motion programs laid out for the groups their passes bind, after checking that what
    /// they reflect there is what those groups hold.</summary>
    private SurfacePrograms SurfaceProgramsOf(PbrSurfaceShader surface, BindGroupLayoutDesc material)
    {
        foreach (var (entry, stage) in SurfaceMotionEntries) ValidateEntry(surface.Motion, entry, stage);
        MotionVectorsFeature.ValidateSurfaceMotion(surface.Motion);
        if (!ShaderPrograms.FindGroup(surface.Depth, 2).Entries.SequenceEqual(material.Entries)
            || !ShaderPrograms.FindGroup(surface.Motion, 2).Entries.SequenceEqual(material.Entries))
            throw new InvalidOperationException(
                "A surface shader's depth and motion programs must declare the material group its main program does; rebuild them together.");

        var (depth, depthInstanced) = LaidOutDepth(surface.Depth, material);
        var motionFrame = SurfaceMotionFrameGroup;
        Expect(surface.Motion, SurfaceMotionDrawGroup);
        Expect(surface.Motion, SurfaceMotionInstancesGroup);
        Expect(surface.Motion, motionFrame);
        return new SurfacePrograms(
            depth, depthInstanced,
            WithGroups(surface.Motion, SurfaceMotionDrawGroup, motionFrame, material),
            WithGroups(surface.Motion, SurfaceMotionInstancesGroup, motionFrame, material),
            surface.Displaces, surface.Reprojects,
            surface.Motion.Modules.Any(static module => module.EntryPoint == "historyFragment") ? LaidOutHistory(surface.Motion, material) : null);
    }

    /// <summary>A program of <c>Surface/surfaceDepth.slang</c> laid out for single draws and for batches, after checking that
    /// it reflects what the depth passes bind.</summary>
    private (ShaderProgramDesc Single, ShaderProgramDesc Instanced) LaidOutDepth(ShaderProgramDesc program, BindGroupLayoutDesc material)
    {
        foreach (var (entry, stage) in SurfaceDepthEntries) ValidateEntry(program, entry, stage);
        UniformLayoutValidator.ValidateDraw(program);
        UniformLayoutValidator.ValidateInstanceDraws(program, "surfaceDepthDraws");
        Expect(program, SurfaceDepthInstancesGroup);
        Expect(program, SurfaceFrameGroup);
        return (WithGroups(program, Group(0), SurfaceFrameGroup, material), WithGroups(program, SurfaceDepthInstancesGroup, SurfaceFrameGroup, material));
    }

    private static ShaderProgramDesc WithGroups(ShaderProgramDesc program, params BindGroupLayoutDesc[] groups) =>
        program with { Layout = new PipelineLayoutDesc(groups, program.Layout.PushConstants) };

    private static BindGroupLayoutEntryDesc Reflected(ShaderProgramDesc program, uint group, uint binding) =>
        ShaderPrograms.FindGroup(program, group).Entries.FirstOrDefault(entry => entry.Binding == binding)
        ?? throw new InvalidOperationException(
            $"Surface shader program '{program.Name}' reflects no group {group} binding {binding}; it was not built from Surface/ templates.");

    /// <summary>Throws unless <paramref name="program"/> reflects every entry of <paramref name="expected"/> as it is
    /// there, the dynamic offset aside, which is a property of the layout alone.</summary>
    private static void Expect(ShaderProgramDesc program, BindGroupLayoutDesc expected)
    {
        foreach (var entry in expected.Entries)
        {
            var reflected = Reflected(program, expected.GroupIndex, entry.Binding);
            if (reflected with { HasDynamicOffset = entry.HasDynamicOffset } != entry)
                throw new InvalidOperationException(
                    $"Surface shader program '{program.Name}' reflects [{reflected}] at group {expected.GroupIndex} binding " +
                    $"{entry.Binding}, where the pass binds [{entry}]. A surface's own bindings belong in group 2 from " +
                    $"{MaterialResourceCache.StandardMaterialEntryCount} up.");
        }
    }

    private SurfacePrograms? SurfaceOf(int programId) => IsBuiltIn(programId) ? null : GetCustom(BaseId(programId)).Surface;

    /// <summary>Whether the program has the opaque fragment entry without the cutout's <c>discard</c>.</summary>
    private bool HasUnmaskedTwin(int programId) => IsBuiltIn(programId) || SurfaceOf(programId) is not null;

    /// <summary>Whether the program draws skinned primitives: the built-in one and surface shaders.</summary>
    public bool SupportsSkinning(int programId) => HasUnmaskedTwin(programId);

    /// <summary>The skinned twin of <see cref="Get"/> for the built-in program or a surface shader.</summary>
    public PipelineHandle GetSkinned(int programId, BlendMode blend, Facing facing, bool masked = true)
    {
        if (programId == 0) return GetSkinned(blend, facing, masked);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var custom = IsBuiltIn(programId) ? null : GetCustom(programId);
        if (custom is { Surface: null })
            throw new InvalidOperationException(
                $"Material program {programId} is rigid-only, but it is assigned to a skinned primitive. " +
                "Whole material programs do not support the skinned vertex path; a surface shader does.");
        masked |= blend != BlendMode.Opaque;
        var key = (programId, SurfacePass.MainSkinned, false, true, facing, blend, masked);
        if (_surfacePipelines.TryGetValue(key, out var pipeline)) return pipeline;
        pipeline = _renderer.CreatePipeline(custom?.Program ?? BuiltInOf(VariantOf(programId)), PbrTargets.HdrFormat,
            depthStencilFormat: TextureFormat.Depth32Float, blend: blend,
            depthWriteEnabled: blend == BlendMode.Opaque, depthCompare: PbrTargets.NearerDepth,
            fragmentEntryPoint: EntryOf(programId, SurfacePrograms.FragmentEntry(blend, masked)), vertexEntryPoint: "vertexMainSkinned",
            cullMode: facing.Cull, frontFace: facing.FrontFace);
        _surfacePipelines.Add(key, pipeline);
        return pipeline;
    }

    /// <summary>The surface's depth + normal prepass pipeline: its vertex hook, and its opacity where
    /// <paramref name="cutout"/>.</summary>
    public PipelineHandle GetSurfacePrepass(int programId, bool instanced, bool skinned, Facing facing, bool cutout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = (programId, SurfacePass.Prepass, instanced, skinned, facing, BlendMode.Opaque, cutout);
        if (_surfacePipelines.TryGetValue(key, out var pipeline)) return pipeline;
        var (single, batched) = DepthPrograms(programId);
        pipeline = _renderer.CreatePipeline(instanced ? batched : single, PrepassFeature.NormalFormat,
            depthStencilFormat: TextureFormat.Depth32Float, depthWriteEnabled: true, depthCompare: PbrTargets.NearerDepth,
            fragmentEntryPoint: cutout ? "fragmentCutout" : "fragmentMain",
            vertexEntryPoint: SurfacePrograms.VertexEntry(instanced, skinned), cullMode: facing.Cull, frontFace: facing.FrontFace);
        _surfacePipelines.Add(key, pipeline);
        return pipeline;
    }

    /// <summary>The surface's shadow caster pipeline: both sides, its vertex hook, and its opacity where
    /// <paramref name="cutout"/>.</summary>
    public PipelineHandle GetSurfaceShadow(int programId, bool instanced, bool skinned, bool cutout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = (programId, SurfacePass.Shadow, instanced, skinned, default(Facing), BlendMode.Opaque, cutout);
        if (_surfacePipelines.TryGetValue(key, out var pipeline)) return pipeline;
        var (single, batched) = DepthPrograms(programId);
        var program = instanced ? batched : single;
        var entry = SurfacePrograms.VertexEntry(instanced, skinned);
        pipeline = _renderer.CreateDepthOnlyPipeline(program, TextureFormat.Depth32Float, program.VertexBuffersByEntryPoint[entry],
            vertexEntryPoint: entry, fragmentEntryPoint: cutout ? "fragmentShadowCutout" : null);
        _surfacePipelines.Add(key, pipeline);
        return pipeline;
    }

    /// <summary>The motion-vector pipeline of a displacing surface.</summary>
    public PipelineHandle GetSurfaceMotion(int programId, bool instanced, bool skinned, Facing facing)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        facing = facing.DepthOnly;
        var key = (programId, SurfacePass.Motion, instanced, skinned, facing, BlendMode.Opaque, false);
        if (_surfacePipelines.TryGetValue(key, out var pipeline)) return pipeline;
        var surface = RequireSurface(programId);
        pipeline = _renderer.CreatePipeline(instanced ? surface.MotionInstanced : surface.Motion, TextureFormat.Rgba16Float,
            depthStencilFormat: TextureFormat.Depth32Float, depthWriteEnabled: true, depthCompare: PbrTargets.NearerDepth,
            vertexEntryPoint: SurfacePrograms.VertexEntry(instanced, skinned), cullMode: facing.Cull, frontFace: facing.FrontFace);
        _surfacePipelines.Add(key, pipeline);
        return pipeline;
    }

    /// <summary>The depth priming pipeline of a displacing surface: its own transform, which the stock one would not
    /// match. Laid out as <see cref="GetDepthPrime"/>'s, with the draw (0) and frame (1) groups, and the material (2)
    /// the vertex hook may read.</summary>
    public PipelineHandle GetSurfaceDepthPrime(int programId, bool instanced, bool skinned, Facing facing)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        facing = facing.DepthOnly;
        var key = (programId, SurfacePass.DepthPrime, instanced, skinned, facing, BlendMode.Opaque, false);
        if (_surfacePipelines.TryGetValue(key, out var pipeline)) return pipeline;
        var custom = GetCustom(programId);
        _ = RequireSurface(programId);
        var program = instanced ? custom.InstancedProgram! : custom.Program;
        var entry = (instanced, skinned) switch
        {
            (false, false) => "vertexDepthPrime",
            (false, true) => "vertexDepthPrimeSkinned",
            (true, false) => "vertexDepthPrimeInstanced",
            (true, true) => "vertexDepthPrimeSkinnedInstanced",
        };
        var transformOnly = program with
        {
            Layout = program.Layout with { Groups = [.. program.Layout.Groups.Where(group => group.GroupIndex <= 2)] },
        };
        pipeline = _renderer.CreateDepthOnlyPipeline(transformOnly, TextureFormat.Depth32Float, program.VertexBuffersByEntryPoint[entry],
            PbrTargets.NearerDepth, entry, facing.Cull, frontFace: facing.FrontFace);
        _surfacePipelines.Add(key, pipeline);
        return pipeline;
    }

    /// <summary>The depth programs of a surface shader, of its variant, or of the built-in program's extended variant.</summary>
    private (ShaderProgramDesc Single, ShaderProgramDesc Instanced) DepthPrograms(int programId)
    {
        if (IsBuiltIn(programId) && VariantOf(programId) == PbrMaterialVariant.Extended) return _coverage ??= LoadCoverage();
        var surface = VariantOf(programId) == PbrMaterialVariant.Base ? RequireSurface(programId) : GetCustom(programId).Surface!;
        return (surface.Depth, surface.DepthInstanced);
    }

    private SurfacePrograms RequireSurface(int programId) => SurfaceOf(programId)
        ?? throw new ArgumentException($"Material program {programId} is not a surface shader.", nameof(programId));

    /// <summary>Every layout a surface shader's pipelines are built under, by pass, for tests that hold them to a budget.</summary>
    internal IEnumerable<(string Pass, ShaderProgramDesc Program)> SurfaceLayouts(int programId)
    {
        var custom = GetCustom(programId);
        var surface = RequireSurface(programId);
        static ShaderProgramDesc Priming(ShaderProgramDesc program) => program with
        {
            Layout = program.Layout with { Groups = [.. program.Layout.Groups.Where(group => group.GroupIndex <= 2)] },
        };
        yield return ("main", custom.Program);
        yield return ("main, instanced", custom.InstancedProgram!);
        yield return ("depth priming", Priming(custom.Program));
        yield return ("depth priming, instanced", Priming(custom.InstancedProgram!));
        yield return ("prepass and shadow", surface.Depth);
        yield return ("prepass and shadow, instanced", surface.DepthInstanced);
        yield return ("motion", surface.Motion);
        yield return ("motion, instanced", surface.MotionInstanced);
        if (surface.History is not { } history) yield break;
        yield return ("surface history", history.Instanced);
        yield return ("surface history, GPU-driven", history.Gpu);
    }

    /// <summary>The layouts the pipelines of a surface shader's <paramref name="variant"/> are built under, as <see cref="SurfaceLayouts"/>.</summary>
    internal IEnumerable<(string Pass, ShaderProgramDesc Program)> VariantLayouts(int programId, PbrMaterialVariant variant)
    {
        var program = GetCustom(VariantId(programId, variant));
        yield return ($"{variant}", program.Program);
        yield return ($"{variant}, instanced", program.InstancedProgram!);
    }

    /// <summary>Pipelines of surface shaders built so far, for tests that count what a surface adds.</summary>
    internal int SurfacePipelineCount(SurfacePass pass) => _surfacePipelines.Keys.Count(key => key.Pass == pass);

    private void ReleaseSurfacePipelines(int programId)
    {
        foreach (var key in _surfacePipelines.Keys.Where(key => Unfeatured(key.ProgramId) == programId).ToArray())
        {
            _surfacePipelines.Remove(key, out var pipeline);
            _renderer.DestroyPipeline(pipeline);
        }
    }

    private void DisposeSurfacePipelines()
    {
        foreach (var pipeline in _surfacePipelines.Values) _renderer.DestroyPipeline(pipeline);
        _surfacePipelines.Clear();
    }
}
