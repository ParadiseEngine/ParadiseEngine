namespace Paradise.Rendering.Pbr;

/// <summary>The extended variants (#578): <c>pbr</c>, <c>pbrInstanced</c> and each surface shader's main program compiled with
/// <c>PARADISE_PBR_EXTENDED_MATERIAL</c>, whose group 2 also holds the extension textures and
/// <c>ExtendedMaterialUniforms</c>.</summary>
/// <remarks>A variant is named by the complement of its program's ID, so it keys its own pipelines in the caches every
/// program shares and sorts GPU-driven groups apart from the base's. Its pipelines are built when a material first draws
/// through it. Depth, shadow, motion and priming passes have no variant: they draw the base program's.</remarks>
internal sealed partial class MaterialPrograms
{
    private const string BuiltInExtendedProgram = "Shaders.pbrExtended";
    private const string InstancedExtendedProgram = "Shaders.pbrInstancedExtended";

    private ShaderProgramDesc? _builtInExtended;
    private ShaderProgramDesc? _instancedExtended;

    /// <summary>The ID that draws <paramref name="programId"/>'s extended variant.</summary>
    public static int ExtendedId(int programId) => ~programId;

    private static bool IsExtendedId(int programId) => programId < 0;

    private static int BaseId(int programId) => IsExtendedId(programId) ? ~programId : programId;

    private static bool IsBuiltIn(int programId) => BaseId(programId) == 0;

    /// <summary><see cref="BuiltIn"/>'s extended variant.</summary>
    public ShaderProgramDesc BuiltInExtended
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _builtInExtended ??= LaidOutExtended(_shaders.Load(BuiltInExtendedProgram));
        }
    }

    /// <summary><see cref="Instanced"/>'s extended variant.</summary>
    public ShaderProgramDesc InstancedExtended
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _instancedExtended ??= _shaders.Load(InstancedExtendedProgram);
        }
    }

    private static ShaderProgramDesc LaidOutExtended(ShaderProgramDesc program)
    {
        UniformLayoutValidator.Validate(program);
        UniformLayoutValidator.ValidateExtended(program);
        return ShaderPrograms.WithDynamicDrawRing(program);
    }

    /// <summary>The group-2 layout of <paramref name="programId"/>'s extended variant, or null with the reason its materials
    /// draw through the base program.</summary>
    public BindGroupLayoutDesc? ExtendedMaterialGroup(int programId, out string? unavailable)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var program = programId == 0 ? BuiltInExtended : GetCustom(programId).Extended?.Program;
        if (program is null)
        {
            unavailable = SurfaceOf(programId) is null
                ? $"material program {programId} is a whole program, which binds no extension texture"
                : $"surface shader '{GetCustom(programId).Program.Name}' was built without its extended variant; rebuild it";
            return null;
        }
        var needed = ShaderPrograms.SampledTexturesPerStage(program);
        var allowed = _renderer.MaxSampledTexturesPerShaderStage;
        if (needed > allowed)
        {
            unavailable = $"its extended program binds {needed} sampled textures a shader stage and the device allows {allowed}";
            return null;
        }
        unavailable = null;
        return ShaderPrograms.FindGroup(program, 2);
    }

    /// <summary>Throws unless group 2 of <paramref name="program"/> holds the engine's reserved bindings as the built-in
    /// program of the same kind does: all of them for an extended variant, none otherwise.</summary>
    private void ValidateReservedBindings(ShaderProgramDesc program, bool extended)
    {
        var reserved = ReservedBindings(program);
        if (!extended)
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
        if (!reserved.SequenceEqual(ReservedBindings(BuiltInExtended)))
            throw new InvalidOperationException(
                $"Extended material program '{program.Name}' does not declare the engine's reserved group 2 bindings as this " +
                "engine does; rebuild it against this package's headers.");
        UniformLayoutValidator.ValidateExtended(program);
    }

    private static BindGroupLayoutEntryDesc[] ReservedBindings(ShaderProgramDesc program) =>
    [
        .. (ShaderPrograms.FindGroupOrNull(program, 2)?.Entries ?? [])
            .Where(static entry => entry.Binding >= MaterialResourceCache.ReservedMaterialBindingStart)
            .OrderBy(static entry => entry.Binding),
    ];

    /// <summary>A surface shader's extended main program, validated as its main program is and declaring the same bindings
    /// of its own; null where the surface was built without one.</summary>
    private CustomProgram? PrepareExtended(int programId, PbrSurfaceShader surface, CustomProgram main, MaterialProgramOptions options)
    {
        if (surface.Extended is not { } program) return null;
        foreach (var (entry, stage) in SurfaceMainEntries) ValidateEntry(program, entry, stage);
        var extended = Prepare(program, main.VertexEntry, main.FragmentEntry, options, extended: true);
        var own = ShaderPrograms.FindGroup(extended.Program, 2).Entries
            .Where(static entry => entry.Binding < MaterialResourceCache.ReservedMaterialBindingStart);
        if (!own.SequenceEqual(ShaderPrograms.FindGroup(main.Program, 2).Entries))
            throw new InvalidOperationException(
                $"Surface shader '{surface.Main.Name}' declares other bindings of its own under PARADISE_PBR_EXTENDED_MATERIAL: a " +
                "material binds one set of them, whichever variant draws it.");
        MaterialProgramReplacement.RequireSameParameterFields(programId, main.Program, extended.Program);
        return extended with { Surface = main.Surface };
    }

    /// <summary>Throws where <paramref name="current"/>'s materials could not draw through <paramref name="replacement"/>'s
    /// extended variant.</summary>
    private static void RequireSameExtended(int programId, CustomProgram current, CustomProgram replacement)
    {
        if (current.Extended is not { } registered) return;
        if (replacement.Extended is null)
            throw new InvalidOperationException(
                $"Material program {programId} cannot be replaced: the surface shader comes without the extended variant its materials may draw through.");
        MaterialProgramReplacement.RequireSameParameterFields(programId, registered.Program, replacement.Extended.Program);
    }
}
