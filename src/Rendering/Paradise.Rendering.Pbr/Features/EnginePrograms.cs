namespace Paradise.Rendering.Pbr;

/// <summary>Where the renderer's parts get the engine's own programs, the <c>Shaders.*</c> this assembly embeds, and
/// where <see cref="PbrRenderer.ReloadEngineProgram"/> replaces one.</summary>
/// <remarks>A part loads a program here when it is made, for its layouts, and when it builds its pipelines, in the first
/// frame that draws with them (#652), and in no frame after: a host that replaces nothing pays one dictionary lookup per load. A replacement keeps the program's interface (see
/// <see cref="RequireSameInterface"/>), so bind groups and uniform mirrors built from the embedded program stay valid;
/// <see cref="IEngineProgramUser"/>s rebuild their pipelines from it.</remarks>
internal sealed class EnginePrograms
{
    private readonly Dictionary<string, ShaderProgramDesc> _replaced = new(StringComparer.Ordinal);

    /// <summary>The program <paramref name="name"/> (<c>Shaders.bloom</c>, say) as it is now: its replacement, or the
    /// embedded one.</summary>
    public ShaderProgramDesc Load(string name) => _replaced.TryGetValue(name, out var program) ? program : ShaderPrograms.Load(name);

    /// <summary>Programs replaced so far.</summary>
    public int ReplacedCount => _replaced.Count;

    /// <summary>Makes <paramref name="program"/> what <see cref="Load"/> returns for <paramref name="name"/>, once it
    /// keeps the interface of the program it replaces; changes nothing otherwise.</summary>
    /// <returns>The program it replaced.</returns>
    /// <exception cref="ArgumentException">The assembly embeds no program <paramref name="name"/>.</exception>
    /// <exception cref="InvalidOperationException">The replacement changes the program's interface; the message names
    /// what.</exception>
    public ShaderProgramDesc Replace(string name, ShaderProgramDesc program)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(program);
        if (typeof(PbrRenderer).Assembly.GetManifestResourceInfo(name + ".reflection.json") is null)
            throw new ArgumentException($"'{name}' is not one of the engine's programs.", nameof(name));
        var current = Load(name);
        RequireSameInterface(name, current, program);
        _replaced[name] = program;
        return current;
    }

    /// <summary>Puts <paramref name="created"/> where <paramref name="pipeline"/> was and destroys the one it held.</summary>
    /// <remarks>Create the replacement in the call: if creating it throws, the pipeline it would replace is still there,
    /// whole, for <see cref="PbrRenderer.ReloadEngineProgram"/> to roll back to.</remarks>
    public static void Swap(IRenderer renderer, ref PipelineHandle pipeline, PipelineHandle created)
    {
        var old = pipeline;
        pipeline = created;
        if (old.IsValid) renderer.DestroyPipeline(old);
    }

    /// <inheritdoc cref="Swap(IRenderer, ref PipelineHandle, PipelineHandle)"/>
    public static void Swap(IRenderer renderer, ref ComputePipelineHandle pipeline, ComputePipelineHandle created)
    {
        var old = pipeline;
        pipeline = created;
        if (old.IsValid) renderer.DestroyComputePipeline(old);
    }

    /// <summary>Throws unless <paramref name="replacement"/> has <paramref name="current"/>'s entry points, bind group
    /// layouts, push constants, vertex inputs and buffer fields: what the renderer built around the program.</summary>
    internal static void RequireSameInterface(string name, ShaderProgramDesc current, ShaderProgramDesc replacement)
    {
        void Refuse(string what, string was, string now) => throw new InvalidOperationException(
            $"Engine program '{name}' cannot be replaced: {what} is [{now}] but the program it replaces has [{was}]. " +
            "A replacement keeps the program's entry points, bindings, vertex inputs and buffer fields; only its code changes.");

        static string Entries(ShaderProgramDesc program) => string.Join(", ",
            program.Modules.Select(static module => $"{module.Stage} {module.EntryPoint}").Distinct().Order(StringComparer.Ordinal));
        if (Entries(current) != Entries(replacement)) Refuse("its entry points", Entries(current), Entries(replacement));

        var groups = current.Layout.Groups.Select(static group => group.GroupIndex)
            .Union(replacement.Layout.Groups.Select(static group => group.GroupIndex)).Order();
        foreach (var group in groups)
        {
            var was = Bindings(current, group);
            var now = Bindings(replacement, group);
            foreach (var binding in was.Keys.Union(now.Keys).Order())
            {
                var before = was.GetValueOrDefault(binding);
                var after = now.GetValueOrDefault(binding);
                if (before != after)
                    Refuse($"group {group} binding {binding}", before?.ToString() ?? "no such binding", after?.ToString() ?? "no such binding");
            }
        }

        static string Ranges(PushConstantRangeDesc[] ranges) => string.Join(", ", ranges.Select(static range => range.ToString()));
        if (Ranges(current.Layout.PushConstants) != Ranges(replacement.Layout.PushConstants))
            Refuse("its push constants", Ranges(current.Layout.PushConstants), Ranges(replacement.Layout.PushConstants));

        var vertexEntries = current.VertexBuffersByEntryPoint.Keys.Union(replacement.VertexBuffersByEntryPoint.Keys).Order(StringComparer.Ordinal);
        foreach (var entry in vertexEntries.Prepend(""))
        {
            var was = VertexInputs(current, entry);
            var now = VertexInputs(replacement, entry);
            if (was != now) Refuse(entry.Length == 0 ? "its vertex input" : $"the vertex input of '{entry}'", was, now);
        }

        var buffers = BufferFields(current);
        var replaced = BufferFields(replacement);
        foreach (var key in buffers.Keys.Union(replaced.Keys).Order())
        {
            var was = buffers.GetValueOrDefault(key, "none");
            var now = replaced.GetValueOrDefault(key, "none");
            if (was != now) Refuse($"the fields of group {key.Group} binding {key.Binding}", was, now);
        }
    }

    private static Dictionary<uint, BindGroupLayoutEntryDesc> Bindings(ShaderProgramDesc program, uint group)
    {
        var entries = new Dictionary<uint, BindGroupLayoutEntryDesc>();
        foreach (var layout in program.Layout.Groups)
        {
            if (layout.GroupIndex != group) continue;
            foreach (var entry in layout.Entries) entries[entry.Binding] = entry;
        }

        return entries;
    }

    private static string VertexInputs(ShaderProgramDesc program, string entryPoint)
    {
        var buffers = entryPoint.Length == 0
            ? program.VertexBuffers
            : program.VertexBuffersByEntryPoint.GetValueOrDefault(entryPoint, []);
        return string.Join("; ", buffers.Select(static buffer =>
            $"{buffer.Stride} {buffer.StepMode}: {string.Join(", ", buffer.Attributes.Select(static attribute => attribute.ToString()))}"));
    }

    private static Dictionary<(uint Group, uint Binding), string> BufferFields(ShaderProgramDesc program)
    {
        static string Fields(UniformFieldDesc[] fields) => string.Join(", ", fields.Select(static field => $"{field.Name}@{field.Offset}+{field.Size}"));
        var layouts = new Dictionary<(uint, uint), string>();
        foreach (var block in program.UniformBlocks)
            layouts[(block.Group, block.Binding)] = $"{block.SizeBytes} bytes: {Fields(block.Fields)}";
        foreach (var block in program.StorageBlocks)
            layouts[(block.Group, block.Binding)] = $"{block.ElementStride}-byte elements: {Fields(block.Fields)}";
        return layouts;
    }
}

/// <summary>A part of the renderer that builds pipelines from the engine's programs (<see cref="EnginePrograms"/>), and
/// builds them again from one <see cref="PbrRenderer.ReloadEngineProgram"/> replaced.</summary>
internal interface IEngineProgramUser
{
    /// <summary>Destroys what it built from program <paramref name="name"/>, if anything, and builds it again from
    /// <paramref name="program"/> now or on its next use; between frames.</summary>
    /// <remarks>A pipeline built again at once is created before the one it replaces is destroyed
    /// (<see cref="EnginePrograms.Swap(IRenderer, ref PipelineHandle, PipelineHandle)"/>): if the backend refuses it,
    /// every handle the part holds is still whole, and the renderer calls this again with the program it had.</remarks>
    void ProgramReplaced(string name, ShaderProgramDesc program);

    /// <summary>Builds the pipelines the part's own passes always draw with, those not built yet, as its first frame would:
    /// <see cref="PbrRenderer.WarmUp"/>.</summary>
    void WarmUp()
    {
    }
}
