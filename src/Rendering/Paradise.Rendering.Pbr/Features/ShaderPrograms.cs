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

    /// <summary>The program with <paramref name="material"/> as its group 2, for an alpha-tested depth
    /// program that binds the stock material groups the shading passes bind.</summary>
    /// <remarks>The depth program reads only the base color, and its reflection need not list the
    /// material's other bindings; a bind group is usable only under a layout equal to its own.</remarks>
    public static ShaderProgramDesc WithMaterialGroup(ShaderProgramDesc program, BindGroupLayoutDesc material)
    {
        var groups = new List<BindGroupLayoutDesc>(program.Layout.Groups.Length + 1);
        foreach (var group in program.Layout.Groups)
            if (group.GroupIndex != 2) groups.Add(group);
        groups.Add(material);
        groups.Sort(static (a, b) => a.GroupIndex.CompareTo(b.GroupIndex));
        return program with { Layout = new PipelineLayoutDesc([.. groups], program.Layout.PushConstants) };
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
