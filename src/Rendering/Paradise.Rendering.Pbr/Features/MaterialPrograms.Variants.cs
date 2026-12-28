namespace Paradise.Rendering.Pbr;

/// <summary>The variants of the main-pass programs (<see cref="PbrMaterialVariants"/>): <c>pbr</c>, <c>pbrInstanced</c> and each
/// surface shader's main program compiled under a variant's defines.</summary>
/// <remarks>A variant is named by its program's ID with the variant in the top byte, so it keys its own pipelines in the
/// caches every program shares and sorts GPU-driven groups apart from the base's. Its pipelines are built when a material
/// first draws through it. The prepass and the shadow casters have one only for a masked material whose features move where
/// its opacity is read (<see cref="MaterialResourceCache.SurfaceDepthProgram"/>); they, the motion and the priming passes draw every
/// other with the base program's.</remarks>
internal sealed partial class MaterialPrograms
{
    private const int VariantShift = 24;

    private readonly Dictionary<PbrMaterialVariant, ShaderProgramDesc> _builtInVariants = [];
    private readonly Dictionary<PbrMaterialVariant, ShaderProgramDesc> _instancedVariants = [];

    /// <summary>The depth program of the built-in program's extended variants, one for them all: they differ in shading.</summary>
    internal const string CoverageProgram = "Shaders.depthCoverage";
    private (ShaderProgramDesc Single, ShaderProgramDesc Instanced)? _coverage;

    /// <summary>Group 2 of <see cref="CoverageProgram"/>: the standard entries, the extended block and the height map.</summary>
    internal BindGroupLayoutDesc CoverageGroup => (_coverage ??= LoadCoverage()).Single.Layout.Groups.Single(static group => group.GroupIndex == 2);

    private (ShaderProgramDesc Single, ShaderProgramDesc Instanced) LoadCoverage() => LaidOutCoverage(_shaders.Load(CoverageProgram));

    private (ShaderProgramDesc Single, ShaderProgramDesc Instanced) LaidOutCoverage(ShaderProgramDesc program)
    {
        UniformLayoutValidator.ValidateExtended(program);
        return LaidOutDepth(program, ShaderPrograms.FindGroup(program, 2));
    }

    /// <summary>Whether the depth passes have a program of <paramref name="programId"/>'s <paramref name="variant"/>.</summary>
    public bool HasDepthVariant(int programId, PbrMaterialVariant variant) => programId == 0
        ? PbrMaterialVariants.BindsExtended(variant)
        : GetCustom(programId) is { Surface: { } main } custom && custom.Variants.GetValueOrDefault(variant)?.Surface is { } own
            && !ReferenceEquals(own, main);

    /// <summary>The ID that draws <paramref name="programId"/>'s <paramref name="variant"/>; the program's own for the base.</summary>
    public static int VariantId(int programId, PbrMaterialVariant variant) => programId | ((int)variant << VariantShift);

    /// <summary>Set in the ID that draws a material with a feature (detail maps, triplanar mapping, parallax): the extended
    /// variant's program through its featured fragment entries.</summary>
    /// <remarks>An entry of the same program, as the unmasked one is (#506 item 8), not a variant: it binds what the others do. A
    /// material extended for its extension textures alone draws through the entries that hold none of the features' code.</remarks>
    private const int FeaturedBit = 1 << 30;

    internal const string FeaturedSuffix = "Featured";

    /// <summary><paramref name="programId"/>, an extended variant's, drawing through its featured entries.</summary>
    public static int FeaturedId(int programId) => programId | FeaturedBit;

    private static int Unfeatured(int programId) => programId & ~FeaturedBit;

    /// <summary>The fragment entry <paramref name="programId"/> draws through: <paramref name="entry"/>, or its featured twin.</summary>
    private static string EntryOf(int programId, string entry) => (programId & FeaturedBit) == 0 ? entry : entry + FeaturedSuffix;

    private static PbrMaterialVariant VariantOf(int programId) => (PbrMaterialVariant)(Unfeatured(programId) >>> VariantShift);

    private static int BaseId(int programId) => programId & ((1 << VariantShift) - 1);

    private static bool IsBuiltIn(int programId) => BaseId(programId) == 0;

    /// <summary><see cref="BuiltIn"/>, or its variant.</summary>
    private ShaderProgramDesc BuiltInOf(PbrMaterialVariant variant)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (variant == PbrMaterialVariant.Base) return BuiltIn;
        if (!_builtInVariants.TryGetValue(variant, out var program))
            _builtInVariants.Add(variant, program = LaidOutVariant(_shaders.Load(PbrMaterialVariants.Of(variant).Program)));
        return program;
    }

    /// <summary><see cref="Instanced"/>, or its variant.</summary>
    private ShaderProgramDesc InstancedOf(PbrMaterialVariant variant)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (variant == PbrMaterialVariant.Base) return Instanced;
        if (!_instancedVariants.TryGetValue(variant, out var program))
            _instancedVariants.Add(variant, program = _shaders.Load(PbrMaterialVariants.Of(variant).InstancedProgram));
        return program;
    }

    private static ShaderProgramDesc LaidOutVariant(ShaderProgramDesc program)
    {
        UniformLayoutValidator.Validate(program);
        ValidateReservedBlocks(program);
        return ShaderPrograms.WithDynamicDrawRing(program);
    }

    /// <summary>Validates the engine's own blocks among a program's reserved bindings, whichever of them it declares.</summary>
    private static void ValidateReservedBlocks(ShaderProgramDesc program)
    {
        foreach (var entry in ReservedBindings(program))
        {
            if (entry.Binding == MaterialResourceCache.ReservedMaterialBindingStart) UniformLayoutValidator.ValidateExtended(program);
            else if (entry.Binding == MaterialResourceCache.DiffuseTransmissionBinding) UniformLayoutValidator.ValidateDiffuseTransmission(program);
        }
    }

    /// <summary>Takes a replaced stock variant and destroys what was built from the one it replaces.</summary>
    private void VariantReplaced(string name, ShaderProgramDesc program)
    {
        if (name == CoverageProgram)
        {
            if (_coverage is null) return;
            _coverage = LaidOutCoverage(program);
            ReleaseSurfacePipelines(VariantId(0, PbrMaterialVariant.Extended));
            return;
        }
        foreach (var info in PbrMaterialVariants.All)
        {
            var instanced = name == info.InstancedProgram;
            if (!instanced && name != info.Program) continue;
            if (instanced) _instancedVariants[info.Variant] = program;
            else _builtInVariants[info.Variant] = LaidOutVariant(program);
            DestroyPipelinesOf(VariantId(0, info.Variant), instanced);
        }
    }

    /// <summary>The group-2 layout of <paramref name="programId"/>'s <paramref name="variant"/>, or null with the reason its
    /// materials do not draw through it.</summary>
    /// <remarks>The reason is null too for a whole program's layered variant, since it shades with the material's factors itself
    /// or chose not to, and for a variant that only the stock programs have.</remarks>
    public BindGroupLayoutDesc? VariantMaterialGroup(int programId, PbrMaterialVariant variant, out string? unavailable)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var program = programId == 0 ? BuiltInOf(variant) : GetCustom(programId).Variants.GetValueOrDefault(variant)?.Program;
        var info = PbrMaterialVariants.Of(variant);
        var name = (info.BindsExtended ? nameof(PbrMaterialVariant.Extended) : info.Name).ToLowerInvariant();
        if (program is null)
        {
            var whole = SurfaceOf(programId) is null;
            unavailable = info.Translucent
                ? "only the stock programs have the translucent variants, which shade KHR_materials_diffuse_transmission; " +
                    $"material program {programId} draws it without"
                : info.StockOnly || (whole && variant == PbrMaterialVariant.Layered) ? null
                : whole ? $"material program {programId} is a whole program, which has no {name} variant"
                : $"surface shader '{GetCustom(programId).Program.Name}' was built without its {name} variant; rebuild it";
            return null;
        }
        var needed = ShaderPrograms.SampledTexturesPerStage(program);
        var allowed = _renderer.MaxSampledTexturesPerShaderStage;
        if (needed > allowed)
        {
            unavailable = $"its {name} program binds {needed} sampled textures a shader stage and the device allows {allowed}";
            return null;
        }
        unavailable = null;
        return ShaderPrograms.FindGroup(program, 2);
    }

    /// <summary>Throws unless group 2 of <paramref name="program"/> holds the engine's reserved bindings as the built-in
    /// program of the same variant does: none for the base.</summary>
    private void ValidateReservedBindings(ShaderProgramDesc program, PbrMaterialVariant variant)
    {
        var reserved = ReservedBindings(program);
        if (variant == PbrMaterialVariant.Base)
        {
            if (reserved.Length == 0) return;
            var binding = reserved[0].Binding;
            var name = program.UniformBlocks.FirstOrDefault(block => block.Group == 2 && block.Binding == binding)?.Name
                ?? program.StorageBlocks.FirstOrDefault(block => block.Group == 2 && block.Binding == binding)?.Name;
            throw new InvalidOperationException(
                $"Custom material program '{program.Name}' declares group 2 binding {binding}{(name is null ? "" : $" ('{name}')")}, a " +
                $"{reserved[0].Type}, in the range the engine reserves for its own material bindings " +
                $"({MaterialResourceCache.ReservedMaterialBindingStart} and up). A game's own bindings are " +
                $"{MaterialResourceCache.StandardMaterialEntryCount} to {MaterialResourceCache.ReservedMaterialBindingStart - 1}.");
        }
        if (!reserved.SequenceEqual(ReservedBindings(BuiltInOf(variant))))
            throw new InvalidOperationException(
                $"Material program '{program.Name}', a {variant} variant, does not declare the engine's reserved group 2 bindings as " +
                "this engine does; rebuild it against this package's headers.");
        ValidateReservedBlocks(program);
    }

    private static BindGroupLayoutEntryDesc[] ReservedBindings(ShaderProgramDesc program) =>
    [
        .. (ShaderPrograms.FindGroupOrNull(program, 2)?.Entries ?? [])
            .Where(static entry => entry.Binding >= MaterialResourceCache.ReservedMaterialBindingStart)
            .OrderBy(static entry => entry.Binding),
    ];

    /// <summary>A surface shader's variants, each validated as its main program is and declaring the same bindings of its
    /// own; those it was built without are left out.</summary>
    private Dictionary<PbrMaterialVariant, CustomProgram> PrepareVariants(int programId, PbrSurfaceShader surface, CustomProgram main,
        MaterialProgramOptions options)
    {
        var variants = new Dictionary<PbrMaterialVariant, CustomProgram>();
        foreach (var info in PbrMaterialVariants.OfSurfaces)
        {
            if (!surface.Variants.TryGetValue(info.Variant, out var program)) continue;
            foreach (var (entry, stage) in SurfaceMainEntries) ValidateEntry(program, entry, stage);
            if (info.Variant == PbrMaterialVariant.Extended)
                foreach (var entry in new[] { main.FragmentEntry, SurfacePrograms.UnmaskedEntry }) ValidateEntry(program, entry + FeaturedSuffix, ShaderStage.Fragment);
            var prepared = Prepare(program, main.VertexEntry, main.FragmentEntry, options, info.Variant);
            var own = ShaderPrograms.FindGroup(prepared.Program, 2).Entries
                .Where(static entry => entry.Binding < MaterialResourceCache.ReservedMaterialBindingStart);
            if (!own.SequenceEqual(ShaderPrograms.FindGroup(main.Program, 2).Entries))
                throw new InvalidOperationException(
                    $"Surface shader '{surface.Main.Name}' declares other bindings of its own under {string.Join(", ", info.Defines)}: a " +
                    "material binds one set of them, whichever variant draws it.");
            MaterialProgramReplacement.RequireSameParameterFields(programId, main.Program, prepared.Program);
            var passes = main.Surface!;
            if (info.HasDepthProgram && surface.DepthVariants.TryGetValue(info.Variant, out var depth))
            {
                PbrShaderApi.EnsureCompatible(depth);
                var material = ShaderPrograms.FindGroup(prepared.Program, 2);
                if (!ShaderPrograms.FindGroup(depth, 2).Entries.OrderBy(static entry => entry.Binding).SequenceEqual(material.Entries))
                    throw new InvalidOperationException(
                        $"Surface shader '{surface.Main.Name}' declares other bindings in its {info.Variant} depth program than in its main one; " +
                        "rebuild them together.");
                MaterialProgramReplacement.RequireSameParameterFields(programId, main.Program, depth);
                var (single, instanced) = LaidOutDepth(depth, material);
                passes = passes with { Depth = single, DepthInstanced = instanced };
            }
            variants.Add(info.Variant, prepared with { Surface = passes });
        }
        return variants;
    }

    /// <summary>Throws where <paramref name="current"/>'s materials could not draw through <paramref name="replacement"/>'s
    /// variants.</summary>
    private static void RequireSameVariants(int programId, CustomProgram current, CustomProgram replacement)
    {
        foreach (var (variant, registered) in current.Variants)
        {
            if (!replacement.Variants.TryGetValue(variant, out var replaced))
                throw new InvalidOperationException(
                    $"Material program {programId} cannot be replaced: the surface shader comes without the {variant} variant its " +
                    "materials may draw through.");
            if (!ReferenceEquals(registered.Surface, current.Surface) && ReferenceEquals(replaced.Surface, replacement.Surface))
                throw new InvalidOperationException(
                    $"Material program {programId} cannot be replaced: the surface shader comes without the {variant} depth program its " +
                    "masked materials may be cut out with.");
            MaterialProgramReplacement.RequireSameParameterFields(programId, registered.Program, replaced.Program);
        }
    }
}
