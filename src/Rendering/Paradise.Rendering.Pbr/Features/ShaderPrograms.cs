namespace Paradise.Rendering.Pbr;

/// <summary>What every PBR program needs done to its reflection before use.</summary>
internal static class ShaderPrograms
{
    public static ShaderProgramDesc Load(string name) =>
        ShaderProgramLoader.Load(typeof(PbrRenderer).Assembly, name);

    /// <summary>Group 0 becomes a dynamic-offset draw ring. That is a LAYOUT property, so the
    /// program's layout is rebuilt with the flag and both the pipelines and the bind group are
    /// created from the modified layout — the content-keyed layout cache keeps them compatible.</summary>
    public static ShaderProgramDesc WithDynamicDrawRing(ShaderProgramDesc program)
    {
        var groups = (BindGroupLayoutDesc[])program.Layout.Groups.Clone();
        for (var i = 0; i < groups.Length; i++)
        {
            if (groups[i].GroupIndex != 0) continue;
            groups[i] = new BindGroupLayoutDesc(0, [groups[i].Entries[0] with { HasDynamicOffset = true }]);
        }
        // Only the layout changes: dropping VertexBuffersByEntryPoint would silently fall the
        // skinned pipeline back to the rigid 12-float layout, which draws nothing at all.
        return program with { Layout = new PipelineLayoutDesc(groups, program.Layout.PushConstants) };
    }

    /// <summary>The program with one binding of one group bound at a dynamic offset.</summary>
    public static ShaderProgramDesc WithDynamicBinding(ShaderProgramDesc program, uint groupIndex, uint binding)
    {
        var groups = (BindGroupLayoutDesc[])program.Layout.Groups.Clone();
        for (var i = 0; i < groups.Length; i++)
        {
            if (groups[i].GroupIndex != groupIndex) continue;
            var entries = (BindGroupLayoutEntryDesc[])groups[i].Entries.Clone();
            for (var e = 0; e < entries.Length; e++)
                if (entries[e].Binding == binding) entries[e] = entries[e] with { HasDynamicOffset = true };
            groups[i] = new BindGroupLayoutDesc(groupIndex, entries);
        }
        return program with { Layout = new PipelineLayoutDesc(groups, program.Layout.PushConstants) };
    }

    /// <summary>The program with <paramref name="material"/> as its group 2.</summary>
    /// <remarks>An alpha-tested depth program reads only the base color, so its reflected group 2 omits
    /// the material's other bindings; the shading passes' material bind groups are usable only under
    /// a layout equal to their own.</remarks>
    public static ShaderProgramDesc WithMaterialGroup(ShaderProgramDesc program, BindGroupLayoutDesc material)
    {
        var groups = new List<BindGroupLayoutDesc>(program.Layout.Groups.Length + 1);
        foreach (var group in program.Layout.Groups)
            if (group.GroupIndex != 2) groups.Add(group);
        groups.Add(material);
        groups.Sort(static (a, b) => a.GroupIndex.CompareTo(b.GroupIndex));
        return program with { Layout = new PipelineLayoutDesc([.. groups], program.Layout.PushConstants) };
    }

    /// <summary>The sampled textures the program's layout shows the shader stage that sees the most, as WebGPU counts them
    /// against <see cref="IRenderer.MaxSampledTexturesPerShaderStage"/>: every entry a stage may see, sampled or not.</summary>
    public static uint SampledTexturesPerStage(ShaderProgramDesc program)
    {
        var most = 0u;
        foreach (var stage in (ReadOnlySpan<ShaderStage>)[ShaderStage.Vertex, ShaderStage.Fragment, ShaderStage.Compute])
        {
            var count = 0u;
            foreach (var group in program.Layout.Groups)
                foreach (var entry in group.Entries)
                    if ((entry.Visibility & stage) != 0 && entry.Type is BindingResourceType.SampledTexture
                            or BindingResourceType.SampledTextureArray or BindingResourceType.SampledTexture3D
                            or BindingResourceType.UnfilterableFloatTexture or BindingResourceType.DepthTexture
                            or BindingResourceType.DepthTextureArray or BindingResourceType.MultisampledTexture)
                        count += Math.Max(entry.Count, 1);
            most = Math.Max(most, count);
        }
        return most;
    }

    public static BindGroupLayoutDesc? FindGroupOrNull(ShaderProgramDesc program, uint groupIndex)
    {
        foreach (var group in program.Layout.Groups)
            if (group.GroupIndex == groupIndex) return group;
        return null;
    }

    public static BindGroupLayoutDesc FindGroup(ShaderProgramDesc program, uint groupIndex) =>
        FindGroupOrNull(program, groupIndex)
        ?? throw new InvalidOperationException($"Program reflects no bind group {groupIndex}.");

    /// <summary>A position-only vertex layout over the full mesh stride, for the depth-only and
    /// position programs that declare location 0 alone.</summary>
    public static VertexBufferLayoutDesc[] PositionOnlyLayout(ulong meshStride) =>
    [
        new VertexBufferLayoutDesc(meshStride, VertexStepMode.Vertex,
            [new VertexAttributeDesc(0, VertexFormat.Float32x3, 0)]),
    ];
}
