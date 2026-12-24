namespace Paradise.Rendering.Pbr;

/// <summary>One field of a uniform block, as a generated parameters type laid it out, with the shader's annotations.</summary>
/// <remarks>What a material editor reads to offer the parameter: <see cref="Minimum"/> and <see cref="Maximum"/> come from
/// <c>[Range]</c>, <see cref="Default"/> from <c>[Default]</c> (Common/materialParameters.slang), one value a component.</remarks>
public sealed record MaterialParameterField(string Name, uint Offset, uint Size)
{
    public double? Minimum { get; init; }
    public double? Maximum { get; init; }
    public IReadOnlyList<double> Default { get; init; } = [];
}

/// <summary>One uniform block of a generated parameters type: its binding in group 2, its size and its fields.</summary>
public sealed record MaterialParameterBlock(string Name, uint Binding, uint Size, IReadOnlyList<MaterialParameterField> Fields);

/// <summary>A texture or sampler of a generated parameters type: the shader's name, the property that sets it and its binding.</summary>
public sealed record MaterialParameterResource(string Name, string Property, uint Binding, BindingResourceType Type);

/// <summary>The group-2 layout a generated parameters type was made from, which registration checks against the program.</summary>
/// <remarks>A generated file older than its shader cannot draw: <see cref="Verify(ShaderProgramDesc)"/> refuses it, naming the
/// first field, texture or sampler that differs, as <see cref="ShaderStruct"/> does for the engine's own blocks.</remarks>
public sealed class MaterialParameterLayout
{
    public MaterialParameterLayout(string typeName, string programName, IReadOnlyList<MaterialParameterBlock> blocks,
        IReadOnlyList<MaterialParameterResource> textures, IReadOnlyList<MaterialParameterResource> samplers)
    {
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(programName);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(textures);
        ArgumentNullException.ThrowIfNull(samplers);
        if (blocks.Count > 32) throw new ArgumentException("A parameters type holds at most 32 uniform blocks.", nameof(blocks));
        TypeName = typeName;
        ProgramName = programName;
        Blocks = blocks;
        Textures = textures;
        Samplers = samplers;
    }

    /// <summary>The generated type's name, which errors about it use.</summary>
    public string TypeName { get; }

    /// <summary>The name the program's compiled shaders are embedded under (<see cref="ShaderProgramLoader.Load"/>'s prefix).</summary>
    public string ProgramName { get; }

    public IReadOnlyList<MaterialParameterBlock> Blocks { get; }
    public IReadOnlyList<MaterialParameterResource> Textures { get; }
    public IReadOnlyList<MaterialParameterResource> Samplers { get; }

    /// <summary>Whether this type sets binding <paramref name="binding"/> of group 2.</summary>
    public bool Owns(uint binding)
    {
        foreach (var block in Blocks) if (block.Binding == binding) return true;
        foreach (var texture in Textures) if (texture.Binding == binding) return true;
        foreach (var sampler in Samplers) if (sampler.Binding == binding) return true;
        return false;
    }

    /// <summary>Checks that <paramref name="program"/> reflects this layout.</summary>
    /// <exception cref="InvalidOperationException">Names the first block, field, texture or sampler that differs.</exception>
    public void Verify(ShaderProgramDesc program)
    {
        ArgumentNullException.ThrowIfNull(program);
        Verify(program, ProgramName);
    }

    /// <summary>Checks that every pass's program of <paramref name="surface"/> reflects this layout.</summary>
    /// <exception cref="InvalidOperationException">Names the program and the first block, field, texture or sampler that differs.</exception>
    public void Verify(PbrSurfaceShader surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        Verify(surface.Main, ProgramName);
        foreach (var (variant, program) in surface.Variants)
            Verify(program, program.Name ?? ProgramName + PbrMaterialVariants.Of(variant).SurfaceSuffix);
        foreach (var (variant, program) in surface.DepthVariants)
            Verify(program, program.Name ?? ProgramName + PbrMaterialVariants.Of(variant).SurfaceDepthSuffix);
        Verify(surface.Depth, surface.Depth.Name ?? ProgramName + ".depth");
        Verify(surface.Motion, surface.Motion.Name ?? ProgramName + ".motion");
    }

    internal void Verify(ShaderProgramDesc program, string programName)
    {
        var group = Array.Find(program.Layout.Groups, static group => group.GroupIndex == 2)
            ?? new BindGroupLayoutDesc(2, []);
        Verify(group, program.UniformBlocks, programName);
    }

    /// <summary>Checks the program's group-2 layout and uniform blocks.</summary>
    /// <param name="programName">The program the errors name; <see cref="ProgramName"/> where null.</param>
    /// <remarks>Every uniform block, sampled texture and sampler the program declares from binding 7 to 31 must be this type's:
    /// the generator mirrors all of them, so one it lacks means the shader changed since. Other kinds (storage buffers,
    /// storage textures) are left to extra entries. Texture and sampler kinds follow the loader, which binds a few
    /// well-known names (<c>prepassDepthTexture</c>, <c>shadowSampler</c>) as depth or comparison kinds.</remarks>
    internal void Verify(BindGroupLayoutDesc group2, IReadOnlyList<UniformBlockDesc> uniformBlocks, string? programName = null)
    {
        var stale = $"{TypeName} was generated from an older '{programName ?? ProgramName}'; rebuild to regenerate it";
        foreach (var block in Blocks)
        {
            var reflected = FindBlock(uniformBlocks, block.Binding)
                ?? throw new InvalidOperationException(
                    $"{TypeName} holds uniform block '{block.Name}' at group 2 binding {block.Binding}, but the program reflects none there: {stale}.");
            if (!string.Equals(reflected.Name, block.Name, StringComparison.Ordinal) || reflected.SizeBytes != block.Size)
                throw new InvalidOperationException(
                    $"{TypeName} holds uniform block '{block.Name}' of {block.Size} bytes at binding {block.Binding}, but the program " +
                    $"reflects '{reflected.Name}' of {reflected.SizeBytes} bytes: {stale}.");
            VerifyFields(block, reflected, stale);
        }

        foreach (var entry in group2.Entries)
        {
            if (entry.Binding is < MaterialResourceCache.StandardMaterialEntryCount or >= MaterialResourceCache.ReservedMaterialBindingStart) continue;
            var resource = FindResource(Textures, entry.Binding) ?? FindResource(Samplers, entry.Binding);
            switch (entry.Type)
            {
                case BindingResourceType.UniformBuffer when FindBlock(Blocks, entry.Binding) is null:
                    throw new InvalidOperationException(
                        $"The program declares uniform block '{FindBlock(uniformBlocks, entry.Binding)?.Name}' at group 2 binding {entry.Binding}, " +
                        $"which {TypeName} does not hold: {stale}.");
                case BindingResourceType.UniformBuffer:
                    break;
                case BindingResourceType.SampledTexture or BindingResourceType.SampledTextureArray or BindingResourceType.SampledTexture3D
                    or BindingResourceType.UnfilterableFloatTexture or BindingResourceType.DepthTextureArray
                    or BindingResourceType.Sampler or BindingResourceType.ComparisonSampler when resource is null:
                    throw new InvalidOperationException(
                        $"The program declares a {entry.Type} at group 2 binding {entry.Binding}, which {TypeName} does not hold: {stale}.");
                default:
                    if (resource is not null && (resource.Type != entry.Type || entry.Count != 1))
                        throw new InvalidOperationException(
                            $"{TypeName}.{resource.Property} ('{resource.Name}') is a {resource.Type} at binding {entry.Binding}, but the program " +
                            $"declares {(entry.Count == 1 ? "a" : $"{entry.Count} of")} {entry.Type} there: {stale}.");
                    break;
            }
        }

        VerifyDeclared(Textures, group2, stale);
        VerifyDeclared(Samplers, group2, stale);
    }

    private void VerifyFields(MaterialParameterBlock block, UniformBlockDesc reflected, string stale)
    {
        var count = Math.Max(block.Fields.Count, reflected.Fields.Length);
        for (var i = 0; i < count; i++)
        {
            var mine = i < block.Fields.Count ? block.Fields[i] : null;
            var theirs = i < reflected.Fields.Length ? reflected.Fields[i] : null;
            if (mine is not null && theirs is not null && string.Equals(mine.Name, theirs.Name, StringComparison.Ordinal)
                && mine.Offset == theirs.Offset && mine.Size == theirs.Size)
            {
                continue;
            }

            var held = mine is null ? "no field" : $"'{mine.Name}'@{mine.Offset}+{mine.Size}";
            var declared = theirs is null ? "no field" : $"'{theirs.Name}'@{theirs.Offset}+{theirs.Size}";
            throw new InvalidOperationException(
                $"{TypeName} block '{block.Name}' field {i} is {held}, but the program reflects {declared} " +
                $"(field '{theirs?.Name ?? mine!.Name}'): {stale}.");
        }
    }

    private void VerifyDeclared(IReadOnlyList<MaterialParameterResource> resources, BindGroupLayoutDesc group2, string stale)
    {
        foreach (var resource in resources)
        {
            if (Array.Exists(group2.Entries, entry => entry.Binding == resource.Binding)) continue;
            throw new InvalidOperationException(
                $"{TypeName}.{resource.Property} ('{resource.Name}') binds group 2 binding {resource.Binding}, " +
                $"but the program declares nothing there: {stale}.");
        }
    }

    private static UniformBlockDesc? FindBlock(IReadOnlyList<UniformBlockDesc> blocks, uint binding)
    {
        foreach (var block in blocks)
            if (block.Group == 2 && block.Binding == binding) return block;
        return null;
    }

    private static MaterialParameterBlock? FindBlock(IReadOnlyList<MaterialParameterBlock> blocks, uint binding)
    {
        foreach (var block in blocks)
            if (block.Binding == binding) return block;
        return null;
    }

    private static MaterialParameterResource? FindResource(IReadOnlyList<MaterialParameterResource> resources, uint binding)
    {
        foreach (var resource in resources)
            if (resource.Binding == binding) return resource;
        return null;
    }
}
