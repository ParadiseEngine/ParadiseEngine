namespace Paradise.Rendering.Pbr;

/// <summary>What replacing a registered custom program (<see cref="PbrRenderer.ReloadMaterialProgram(int, ShaderProgramDesc)"/>) checks beyond
/// registration and the group-2 layout.</summary>
internal static class MaterialProgramReplacement
{
    /// <summary>Throws unless the program's own group-2 buffers keep the fields their materials' data was written
    /// for: a binding can keep its size and change its fields.</summary>
    public static void RequireSameParameterFields(int programId, ShaderProgramDesc current, ShaderProgramDesc replacement)
    {
        var was = ParameterFields(current);
        var now = ParameterFields(replacement);
        foreach (var binding in was.Keys.Union(now.Keys).Order())
        {
            var before = was.GetValueOrDefault(binding, "none");
            var after = now.GetValueOrDefault(binding, "none");
            if (before == after) continue;
            throw new InvalidOperationException(
                $"Material program {programId} cannot be replaced: group 2 binding {binding} lays out its fields as [{after}] " +
                $"but its materials' data was written for [{before}]. Register a new program to change them.");
        }
    }

    private static bool IsOwn(uint group, uint binding) => group == 2
        && binding is >= MaterialResourceCache.StandardMaterialEntryCount and < MaterialResourceCache.ReservedMaterialBindingStart;

    private static Dictionary<uint, string> ParameterFields(ShaderProgramDesc program)
    {
        static string Fields(UniformFieldDesc[] fields) => string.Join(", ", fields.Select(static field => $"{field.Name}@{field.Offset}+{field.Size}"));
        var layouts = new Dictionary<uint, string>();
        foreach (var block in program.UniformBlocks)
            if (IsOwn(block.Group, block.Binding))
                layouts[block.Binding] = $"{block.SizeBytes} bytes: {Fields(block.Fields)}";
        foreach (var block in program.StorageBlocks)
            if (IsOwn(block.Group, block.Binding))
                layouts[block.Binding] = $"{block.ElementStride}-byte elements: {Fields(block.Fields)}";
        return layouts;
    }
}
