using System;
using System.IO;
using System.Reflection;
using System.Collections.Generic;
using System.Text.Json;

namespace Paradise.Rendering;

/// <summary>Loads embedded WGSL and Slang reflection into a backend-independent shader
/// program.</summary>
/// <remarks>The loader derives vertex layouts and normalizes reflection schema details;
/// Slang.targets produces the resources at build time.</remarks>
public static class ShaderProgramLoader
{
    // Well-known shader parameter names whose bind-group layout must be forced to the shadow-map
    // depth-texture / comparison-sampler kinds (slangc reflection can't express them). Must match
    // the declarations in pbr.slang and the Slang.targets WGSL depth-texture patch.
    private const string ShadowTextureName = "shadowTexture";
    private const string ShadowSamplerName = "shadowSampler";
    // The depth + normal pre-pass's depth (Depth32Float viewed as unfilterable float, textureLoad only).
    private const string PrepassDepthTextureName = "prepassDepthTexture";
    // The opaque scene depth read by the capture blit (Depth32Float viewed as unfilterable float,
    // textureLoad only — WebGPU allows depth formats under the unfilterable-float sample type).
    private const string CaptureDepthTextureName = "captureDepthTexture";
    private const string MotionDepthTextureName = "motionDepthTexture";
    // Full-precision temporal depth history uses R32Float, which is not filterable by default.
    private const string HistoryDepthTextureName = "historyDepthTexture";
    // The SDF scene pass's device depth, read back by the passes that shade from it (Depth32Float
    // viewed as unfilterable float, textureLoad only).
    private const string SdfDepthTextureName = "sdfDepthTexture";
    // Where the SDF scene pass's eye rays may start, a texel per tile (R32Float, which is not
    // filterable by default; textureLoad only).
    private const string SdfConeStartsTextureName = "sdfConeStarts";
    // How far along its eye ray each pixel hit, which the SDF shadow mask and scene pass shade from
    // (R32Float, textureLoad only).
    private const string SdfEyeDepthTextureName = "sdfEyeDepth";
    // Which of the SDF scene pass's pixels the fallback pass shaded again, and in which slot of its
    // list (R32Float, textureLoad only).
    private const string SdfFallbackSlotsTextureName = "sdfFallbackSlots";
    // The attribute a header's version is declared with (Pbr's Common/shaderApi.slang).
    private const string ShaderApiAttribute = "ShaderApi";

    /// <summary>Load <paramref name="logicalNamePrefix"/>.wgsl + .reflection.json from
    /// <paramref name="assembly"/>. Returns a <see cref="ShaderProgramDesc"/> with one
    /// <see cref="ShaderModuleDesc"/> per Slang entry point (each carrying the same WGSL blob; the
    /// entry point name + stage selects what the WebGPU shader stage compiles). Vertex layouts
    /// are keyed by entry point; VertexBuffers retains the first vertex entry's layout.</summary>
    /// <remarks>When the assembly also embeds <c>.spv</c> (Slang.targets compiles both), every module carries it as
    /// <see cref="ShaderModuleDesc.Spirv"/>, read only when a SPIR-V backend first asks. Slang lays out both targets
    /// from one reflection, so the bindings and uniform offsets apply to either.</remarks>
    public static ShaderProgramDesc Load(Assembly assembly, string logicalNamePrefix)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (string.IsNullOrEmpty(logicalNamePrefix)) throw new ArgumentException("Prefix required.", nameof(logicalNamePrefix));

        var wgsl = ReadResourceString(assembly, logicalNamePrefix + ".wgsl");
        var reflectionJson = ReadResourceString(assembly, logicalNamePrefix + ".reflection.json");
        var spirvName = logicalNamePrefix + ".spv";
        var spirv = assembly.GetManifestResourceInfo(spirvName) is null
            ? null
            : new ShaderBinary(() => ReadResourceBytes(assembly, spirvName));
        return Build(logicalNamePrefix, wgsl, reflectionJson, spirv);
    }

    /// <summary>Builds a program from compiled WGSL, Slang reflection JSON and, when the program was compiled for it,
    /// SPIR-V that did not come from an assembly, as <see cref="Load(Assembly, string)"/> builds one from resources.</summary>
    /// <param name="name">The program's <see cref="ShaderProgramDesc.Name"/>.</param>
    /// <param name="wgsl">The patched WGSL; empty for a program compiled to SPIR-V alone.</param>
    /// <param name="reflectionJson">slangc's <c>-reflection-json</c> output.</param>
    /// <param name="spirv">The SPIR-V module, or null when the program was compiled for WGSL only.</param>
    public static ShaderProgramDesc FromCompiled(string name, string wgsl, string reflectionJson, byte[]? spirv = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(wgsl);
        ArgumentNullException.ThrowIfNull(reflectionJson);
        return Build(name, wgsl, reflectionJson, spirv is null ? null : new ShaderBinary(spirv));
    }

    /// <summary>Loads <paramref name="name"/>.wgsl, .reflection.json and, when present and not empty, .spv from
    /// <paramref name="directory"/>, the files Slang.targets writes before it embeds them.</summary>
    public static ShaderProgramDesc LoadFiles(string directory, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var stem = Path.Combine(directory, name);
        var spirvPath = stem + ".spv";
        // A build with SPIR-V off leaves an empty .spv to keep its outputs up to date.
        var spirv = File.Exists(spirvPath) && new FileInfo(spirvPath).Length > 0 ? File.ReadAllBytes(spirvPath) : null;
        return FromCompiled(name, File.ReadAllText(stem + ".wgsl"), File.ReadAllText(stem + ".reflection.json"), spirv);
    }

    private static ShaderProgramDesc Build(string name, string wgsl, string reflectionJson, ShaderBinary? spirv)
    {
        var reflection = JsonSerializer.Deserialize(reflectionJson, SlangReflectionJsonContext.Default.SlangReflection)
            ?? throw new InvalidOperationException($"Reflection JSON for '{name}' deserialized to null.");
        return BuildProgramDesc(wgsl, reflection, spirv) with { Name = name };
    }

    private static byte[] ReadResourceBytes(Assembly assembly, string logicalName)
    {
        using var stream = assembly.GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException($"Embedded resource '{logicalName}' not found in '{assembly.GetName().Name}'.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static string ReadResourceString(Assembly assembly, string logicalName)
    {
        using var stream = assembly.GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException(
                $"Embedded resource '{logicalName}' not found in '{assembly.GetName().Name}'. " +
                $"Available: {string.Join(", ", assembly.GetManifestResourceNames())}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Translate a Slang reflection record into a <see cref="ShaderProgramDesc"/>.</summary>
    internal static ShaderProgramDesc BuildProgramDesc(string wgsl, SlangReflection reflection, ShaderBinary? spirv = null)
    {
        var entryPoints = reflection.EntryPoints ?? Array.Empty<SlangEntryPoint>();
        // Slang's JSON names no stage for ray-tracing entry points; the SPIR-V's execution models do.
        if (spirv is not null && Array.Exists(entryPoints, static ep => string.IsNullOrEmpty(ep.Stage)))
        {
            var stages = SpirvStages(spirv.Bytes.Span);
            entryPoints = Array.ConvertAll(entryPoints, ep => string.IsNullOrEmpty(ep.Stage) && stages.TryGetValue(ep.Name, out var stage)
                ? ep with { Stage = stage }
                : ep);
        }

        var modules = new ShaderModuleDesc[entryPoints.Length];
        for (var i = 0; i < entryPoints.Length; i++)
        {
            var ep = entryPoints[i];
            modules[i] = new ShaderModuleDesc(wgsl, ep.Name, ParseStage(ep.Stage)) { Spirv = spirv };
        }

        var vertexBuffers = ExtractVertexBuffers(entryPoints);
        var byEntryPoint = new Dictionary<string, VertexBufferLayoutDesc[]>(StringComparer.Ordinal);
        foreach (var ep in entryPoints)
        {
            if (!string.Equals(ep.Stage, "vertex", StringComparison.Ordinal)) continue;
            byEntryPoint[ep.Name] = ExtractVertexBuffers([ep]);
        }
        // Slang lists globals for every entry point, so visibility uses the file's stage union.
        // Writable storage excludes Vertex in BuildLayout.
        var hasCompute = false;
        var hasRaster = false;
        var extendedStages = ShaderStage.None;
        foreach (var ep in entryPoints)
        {
            var stage = ParseStage(ep.Stage);
            if (stage == ShaderStage.Compute) hasCompute = true;
            else if (stage is ShaderStage.Vertex or ShaderStage.Fragment) hasRaster = true;
            else extendedStages |= stage;
        }
        var defaultVisibility = (hasCompute, hasRaster) switch
        {
            (true, false) => ShaderStage.Compute,
            (false, false) when extendedStages != ShaderStage.None => ShaderStage.None,
            (false, _) => ShaderStage.Vertex | ShaderStage.Fragment,
            (true, true) => ShaderStage.Vertex | ShaderStage.Fragment | ShaderStage.Compute,
        };
        // A mesh program's fragment stage reads the same bindings as its mesh stage.
        if ((extendedStages & (ShaderStage.Mesh | ShaderStage.Task)) != 0) extendedStages |= ShaderStage.Fragment;
        defaultVisibility |= extendedStages;
        var parameters = reflection.Parameters ?? Array.Empty<SlangParameter>();
        var (layout, uniformBlocks) = BuildLayout(parameters, defaultVisibility, hasCompute, extendedStages);

        return new ShaderProgramDesc(modules, layout, vertexBuffers)
        {
            UniformBlocks = uniformBlocks,
            StorageBlocks = BuildStorageBlocks(parameters),
            VertexBuffersByEntryPoint = byEntryPoint,
            ShaderApis = ShaderApis(parameters),
        };
    }

    /// <summary>The API versions the program's headers declared, from the
    /// <c>[ShaderApi("name", version)]</c> attributes on its global parameters.</summary>
    private static Dictionary<string, int> ShaderApis(SlangParameter[] parameters)
    {
        var apis = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            foreach (var attribute in parameter.UserAttribs ?? [])
            {
                if (attribute is { Name: ShaderApiAttribute, Arguments: [{ ValueKind: JsonValueKind.String } name, { ValueKind: JsonValueKind.Number } version] }
                    && version.TryGetInt32(out var number))
                {
                    apis[name.GetString()!] = number;
                }
            }
        }

        return apis;
    }

    /// <summary>Build bind-group layouts + uniform-block byte layouts from the reflection's
    /// top-level global parameters. Bindings are grouped by descriptor space (bind group),
    /// ordered by binding index within each group. Visibility is
    /// <paramref name="defaultVisibility"/> for every entry (slangc's per-entry-point "bindings"
    /// lists ALL globals rather than per-stage usage, and over-visible bindings are valid
    /// WebGPU), except write-access storage resources, which drop Vertex visibility — WebGPU
    /// rejects write storage in the vertex stage.</summary>
    private static (PipelineLayoutDesc Layout, UniformBlockDesc[] UniformBlocks) BuildLayout(
        SlangParameter[] parameters, ShaderStage defaultVisibility, bool hasCompute, ShaderStage extendedStages)
    {
        if (parameters.Length == 0)
        {
            return (new PipelineLayoutDesc(
                Groups: Array.Empty<BindGroupLayoutDesc>(),
                PushConstants: Array.Empty<PushConstantRangeDesc>()), Array.Empty<UniformBlockDesc>());
        }

        var groups = new SortedDictionary<uint, List<BindGroupLayoutEntryDesc>>();
        var uniformBlocks = new List<UniformBlockDesc>();

        foreach (var p in parameters)
        {
            var binding = p.Binding ?? throw new InvalidOperationException(
                $"Global shader parameter '{p.Name ?? "<unnamed>"}' has no binding — Slang reflection schema may have changed.");
            if (binding.Kind != "descriptorTableSlot")
            {
                throw new NotSupportedException(
                    $"Global shader parameter '{p.Name ?? "<unnamed>"}' has binding kind '{binding.Kind ?? "<null>"}'. " +
                    "Only descriptor-table bindings (ConstantBuffer/Texture2D/SamplerState) are supported; " +
                    "push constants and other binding kinds are not plumbed through.");
            }

            var group = binding.Space ?? 0; // slangc omits `space` for group 0
            var declared = p.Type ?? throw new InvalidOperationException(
                $"Global shader parameter '{p.Name ?? "<unnamed>"}' has no type node.");
            // An array of resources binds as one entry of Count elements; zero is unbounded (bindless).
            var count = 1u;
            var type = declared;
            if (declared is { Kind: "array", ElementType: { } element })
            {
                count = declared.ElementCount ?? 0;
                type = element;
            }

            // Override known depth-texture/comparison-sampler names because Slang reflection omits
            // that distinction. Layouts must match the WGSL types patched by Slang.targets.
            // Writable storage cannot use Vertex visibility; mixed files choose Compute only. Put
            // fragment-write storage in a separate file until a shared Compute|Fragment case is
            // supported.
            var writeVisibility = (hasCompute ? ShaderStage.Compute : ShaderStage.Fragment) | extendedStages;
            var isRw = type.Access is "write" or "readWrite";
            var entry = type.Kind switch
            {
                "resource" when type.BaseShape == "accelerationStructure" => new BindGroupLayoutEntryDesc(
                    binding.Index, defaultVisibility, BindingResourceType.AccelerationStructure),
                "constantBuffer" => BuildConstantBufferEntry(p, binding, type, group, uniformBlocks, defaultVisibility),
                // The well-known names take the file's default visibility, not Fragment: a compute
                // tracer samples the shadow array and the pre-pass depth too, and an entry the
                // compute stage cannot see fails createComputePipeline — asynchronously, so the
                // dispatch is silently dropped rather than reported.
                "resource" when p.Name == ShadowTextureName => new BindGroupLayoutEntryDesc(
                    binding.Index, defaultVisibility, BindingResourceType.DepthTextureArray),
                "resource" when p.Name == PrepassDepthTextureName => new BindGroupLayoutEntryDesc(
                    binding.Index, defaultVisibility, BindingResourceType.UnfilterableFloatTexture),
                "resource" when p.Name is CaptureDepthTextureName or MotionDepthTextureName or HistoryDepthTextureName or SdfDepthTextureName or SdfConeStartsTextureName or SdfEyeDepthTextureName
                    or SdfFallbackSlotsTextureName => new BindGroupLayoutEntryDesc(
                    binding.Index, defaultVisibility, BindingResourceType.UnfilterableFloatTexture),
                // WTexture2D / RWTexture2D → WGSL texture_storage_2d<format, access>. The
                // [format("...")] attribute is REQUIRED: without it slangc silently defaults the
                // WGSL to rgba32float while reflecting no format at all, and a guessed layout
                // would mismatch the shader.
                "resource" when type.BaseShape == "texture2D" && isRw => new BindGroupLayoutEntryDesc(
                    binding.Index, writeVisibility, BindingResourceType.StorageTexture,
                    StorageFormat: ParseStorageFormat(p),
                    Access: type.Access == "readWrite" ? StorageTextureAccess.ReadWrite : StorageTextureAccess.WriteOnly),
                "resource" when type.BaseShape == "texture2D" => new BindGroupLayoutEntryDesc(
                    binding.Index, defaultVisibility, type.Array ? BindingResourceType.SampledTextureArray : BindingResourceType.SampledTexture),
                "resource" when type.BaseShape == "texture3D" && isRw => new BindGroupLayoutEntryDesc(
                    binding.Index, writeVisibility, BindingResourceType.StorageTexture3D,
                    StorageFormat: ParseStorageFormat(p),
                    Access: type.Access == "readWrite" ? StorageTextureAccess.ReadWrite : StorageTextureAccess.WriteOnly),
                "resource" when type.BaseShape == "texture3D" => new BindGroupLayoutEntryDesc(
                    binding.Index, defaultVisibility, BindingResourceType.SampledTexture3D),
                // RWStructuredBuffer<T> → WGSL var<storage, read_write>.
                "resource" when type.BaseShape == "structuredBuffer" && isRw => new BindGroupLayoutEntryDesc(
                    binding.Index, writeVisibility, BindingResourceType.StorageBuffer),
                // Read-only storage uses the file's visibility union, including Vertex for joint
                // palettes. Fragment-only visibility would reject skinned pipelines asynchronously.
                "resource" when type.BaseShape == "structuredBuffer" => new BindGroupLayoutEntryDesc(
                    binding.Index, defaultVisibility, BindingResourceType.ReadonlyStorageBuffer),
                "samplerState" when p.Name == ShadowSamplerName => new BindGroupLayoutEntryDesc(
                    binding.Index, defaultVisibility, BindingResourceType.ComparisonSampler),
                "samplerState" => new BindGroupLayoutEntryDesc(
                    binding.Index, defaultVisibility, BindingResourceType.Sampler),
                _ => throw new NotSupportedException(
                    $"Global shader parameter '{p.Name ?? "<unnamed>"}' has unsupported type kind " +
                    $"'{type.Kind}'{(type.BaseShape is null ? "" : $" (baseShape '{type.BaseShape}')")}. " +
                    "Supported: ConstantBuffer<T>, Texture2D, Texture3D, (RW)StructuredBuffer, (R)WTexture2D, (R)WTexture3D, SamplerState, " +
                    "RaytracingAccelerationStructure and arrays of them."),
            };
            if (count != 1)
            {
                if (entry.Type == BindingResourceType.UniformBuffer)
                    throw new NotSupportedException($"Global shader parameter '{p.Name ?? "<unnamed>"}' is an array of constant buffers.");
                entry = entry with { Count = count };
            }

            if (!groups.TryGetValue(group, out var entries))
            {
                entries = new List<BindGroupLayoutEntryDesc>();
                groups[group] = entries;
            }
            entries.Add(entry);
        }

        var groupDescs = new BindGroupLayoutDesc[groups.Count];
        var g = 0;
        foreach (var (groupIndex, entries) in groups)
        {
            entries.Sort(static (a, b) => a.Binding.CompareTo(b.Binding));
            groupDescs[g++] = new BindGroupLayoutDesc(groupIndex, entries.ToArray());
        }

        var layout = new PipelineLayoutDesc(groupDescs, Array.Empty<PushConstantRangeDesc>());
        return (layout, uniformBlocks.ToArray());
    }

    /// <summary>The element layout of every structured buffer whose element is a struct it can be derived for.</summary>
    private static StorageBlockDesc[] BuildStorageBlocks(SlangParameter[] parameters)
    {
        var blocks = new List<StorageBlockDesc>();
        foreach (var parameter in parameters)
        {
            if (parameter.Type is { Kind: "resource", BaseShape: "structuredBuffer", ResultType: { Kind: "struct" } element }
                && parameter.Binding is { } binding
                && StorageBlock(parameter.Name ?? $"sbuffer_{binding.Space ?? 0}_{binding.Index}", binding, element) is { } block)
            {
                blocks.Add(block);
            }
        }

        return blocks.ToArray();
    }

    /// <summary>The block for one struct element; null when a field reflects no offset or holds a type
    /// whose alignment is not derived.</summary>
    /// <remarks>Such a buffer still binds. Only a CPU mirror of it cannot be checked, and
    /// <see cref="ShaderMirror.Storage"/> says so when one is asked for.</remarks>
    private static StorageBlockDesc? StorageBlock(string name, SlangBinding binding, SlangTypeNode element)
    {
        if (element.Fields is not { Length: > 0 } source || AlignmentOf(element) is not { } alignment) return null;

        var fields = new UniformFieldDesc[source.Length];
        var structs = new Dictionary<string, UniformFieldDesc[]>(StringComparer.Ordinal);
        var end = 0u;
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i].Binding is not { Kind: "uniform", Offset: { } offset, Size: { } size }) return null;
            fields[i] = new UniformFieldDesc(source[i].Name, offset, size);
            end = Math.Max(end, offset + size);
            if (source[i].Type is { Kind: "struct", Fields: { } members } && StructFields(members) is { } nested)
                structs[source[i].Name] = nested;
        }

        var stride = (end + alignment - 1) / alignment * alignment;
        return new StorageBlockDesc(name, binding.Space ?? 0, binding.Index, stride, fields) { StructFields = structs };
    }

    /// <summary>A struct's fields at their offsets from its start; null when one reflects none.</summary>
    private static UniformFieldDesc[]? StructFields(SlangField[] members)
    {
        var fields = new UniformFieldDesc[members.Length];
        for (var i = 0; i < members.Length; i++)
        {
            if (members[i].Binding is not { Kind: "uniform", Offset: { } offset, Size: { } size }) return null;
            fields[i] = new UniformFieldDesc(members[i].Name, offset, size);
        }

        return fields;
    }

    /// <summary>WGSL's alignment of a reflected type, which rounds a struct's size up to its array
    /// stride; null for a type it is not derived for.</summary>
    /// <remarks>Slang reflects each field's offset and size but not the struct's stride. A Slang
    /// matrix is stored as rows of <c>columnCount</c> scalars, each row a WGSL column vector.</remarks>
    private static uint? AlignmentOf(SlangTypeNode type)
    {
        switch (type.Kind)
        {
            case "scalar":
                return type.ScalarType switch
                {
                    "float16" or "int16" or "uint16" => 2,
                    "float64" or "int64" or "uint64" => 8,
                    _ => 4,
                };
            case "vector" when type.ElementType is { } scalar:
                return VectorAlignment(type.ElementCount, scalar);
            case "matrix" when type.ElementType is { } scalar:
                return VectorAlignment(type.ColumnCount, scalar);
            case "array" when type.ElementType is { } item:
                return AlignmentOf(item);
            case "struct" when type.Fields is { Length: > 0 } fields:
                var widest = 0u;
                foreach (var field in fields)
                {
                    if (AlignmentOf(field.Type) is not { } alignment) return null;
                    widest = Math.Max(widest, alignment);
                }

                return widest;
            default:
                return null;
        }
    }

    private static uint? VectorAlignment(uint? components, SlangTypeNode scalar) =>
        AlignmentOf(scalar) is { } alignment ? (components == 2 ? 2u : 4u) * alignment : null;

    /// <summary>Map the GLSL image-format spelling of a storage texture's [format] attribute to
    /// the storage-capable engine formats. Missing attribute → throw: slangc would have silently
    /// defaulted the WGSL to rgba32float, and a guessed layout mismatches the shader.</summary>
    private static TextureFormat ParseStorageFormat(SlangParameter parameter) => parameter.Format switch
    {
        "rgba8" => TextureFormat.Rgba8Unorm,
        "rgba16f" => TextureFormat.Rgba16Float,
        "rgba32f" => TextureFormat.Rgba32Float,
        "r32f" => TextureFormat.R32Float,
        null => throw new NotSupportedException(
            $"Storage texture '{parameter.Name ?? "<unnamed>"}' has no [format(\"...\")] attribute. " +
            "Annotate it (e.g. [format(\"rgba16f\")]) — without the attribute slangc silently emits " +
            "rgba32float WGSL while reflecting no format, so the layout cannot be derived."),
        _ => throw new NotSupportedException(
            $"Storage texture '{parameter.Name ?? "<unnamed>"}' uses unsupported [format(\"{parameter.Format}\")]. " +
            "Supported: rgba8, rgba16f, rgba32f, r32f."),
    };

    private static BindGroupLayoutEntryDesc BuildConstantBufferEntry(
        SlangParameter parameter,
        SlangBinding binding,
        SlangTypeNode type,
        uint group,
        List<UniformBlockDesc> uniformBlocks,
        ShaderStage visibility)
    {
        // Total GPU size of the buffer contents lives on the element var layout's uniform binding.
        var sizeBytes = type.ElementVarLayout?.Binding is { Kind: "uniform" } elementBinding
            ? elementBinding.Size ?? 0
            : 0;
        if (sizeBytes == 0)
        {
            throw new InvalidOperationException(
                $"ConstantBuffer '{parameter.Name ?? "<unnamed>"}' has no elementVarLayout uniform size — " +
                "Slang reflection schema may have changed.");
        }

        // One flat field list: struct members with their reflected offsets; array members appear
        // once with Size = total (elementStride × count). Consumers validating mirror structs
        // match on (name, offset, size).
        var fields = Array.Empty<UniformFieldDesc>();
        if (type.ElementType?.Fields is { Length: > 0 } srcFields)
        {
            fields = new UniformFieldDesc[srcFields.Length];
            for (var i = 0; i < srcFields.Length; i++)
            {
                var f = srcFields[i];
                var fb = f.Binding;
                if (fb is not { Kind: "uniform" } || fb.Offset is null || fb.Size is null)
                {
                    throw new InvalidOperationException(
                        $"ConstantBuffer '{parameter.Name}' field '{f.Name}' has no uniform offset/size — " +
                        "Slang reflection schema may have changed.");
                }
                fields[i] = new UniformFieldDesc(f.Name, fb.Offset.Value, fb.Size.Value);
            }
        }

        uniformBlocks.Add(new UniformBlockDesc(
            parameter.Name ?? $"cbuffer_{group}_{binding.Index}",
            group,
            binding.Index,
            sizeBytes,
            fields));

        return new BindGroupLayoutEntryDesc(
            binding.Index,
            visibility,
            BindingResourceType.UniformBuffer,
            MinBufferSize: sizeBytes);
    }

    /// <summary>The Slang stage name of every entry point a SPIR-V module declares, from its execution model.</summary>
    private static Dictionary<string, string> SpirvStages(ReadOnlySpan<byte> spirv)
    {
        var stages = new Dictionary<string, string>(StringComparer.Ordinal);
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(spirv);
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            if (count == 0) break;
            if ((words[i] & 0xFFFF) == 15 && count > 3)
            {
                var name = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.Slice(i + 3, count - 3));
                var end = name.IndexOf((byte)0);
                var stage = words[i + 1] switch
                {
                    0 => "vertex",
                    4 => "fragment",
                    5 => "compute",
                    5364 => "amplification",
                    5365 => "mesh",
                    5313 => "raygeneration",
                    5315 => "anyhit",
                    5316 => "closesthit",
                    5317 => "miss",
                    _ => null,
                };
                if (stage is not null) stages[System.Text.Encoding.UTF8.GetString(end < 0 ? name : name[..end])] = stage;
            }
            i += count;
        }
        return stages;
    }

    private static ShaderStage ParseStage(string stage) => stage switch
    {
        "vertex" => ShaderStage.Vertex,
        "fragment" => ShaderStage.Fragment,
        "compute" => ShaderStage.Compute,
        "mesh" => ShaderStage.Mesh,
        "amplification" => ShaderStage.Task,
        "raygeneration" => ShaderStage.RayGeneration,
        "miss" => ShaderStage.Miss,
        "closesthit" => ShaderStage.ClosestHit,
        "anyhit" => ShaderStage.AnyHit,
        _ => throw new InvalidOperationException($"Unknown Slang stage '{stage}'."),
    };

    private static VertexBufferLayoutDesc[] ExtractVertexBuffers(SlangEntryPoint[] entryPoints)
    {
        SlangEntryPoint? vs = null;
        foreach (var ep in entryPoints)
        {
            if (string.Equals(ep.Stage, "vertex", StringComparison.Ordinal))
            {
                vs = ep;
                break;
            }
        }
        if (vs is null || vs.Parameters is null || vs.Parameters.Length == 0)
        {
            return Array.Empty<VertexBufferLayoutDesc>();
        }

        SlangParameter? vertexInput = null;
        foreach (var p in vs.Parameters)
        {
            if (p.Binding?.Kind == "varyingInput" && p.Type?.Kind == "struct")
            {
                vertexInput = p;
                break;
            }
        }
        if (vertexInput is null) return Array.Empty<VertexBufferLayoutDesc>();

        var fields = vertexInput.Type!.Fields ?? Array.Empty<SlangField>();
        var attributes = new VertexAttributeDesc[fields.Length];
        ulong offset = 0;
        for (var i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            var format = MapVertexFieldType(field.Type);
            var location = field.Binding?.Index
                ?? throw new InvalidOperationException(
                    $"Vertex field '{field.Name}' has no varyingInput binding — Slang reflection schema may have changed.");
            attributes[i] = new VertexAttributeDesc(location, format, offset);
            offset += VertexFormats.ByteSize(format);
        }

        return new[]
        {
            new VertexBufferLayoutDesc(
                Stride: offset,
                StepMode: VertexStepMode.Vertex,
                Attributes: attributes),
        };
    }

    private static VertexFormat MapVertexFieldType(SlangTypeNode? type)
    {
        if (type is null)
            throw new InvalidOperationException("Vertex field has no Slang type node.");

        return type.Kind switch
        {
            "vector" => MapVector(type),
            "scalar" => MapScalar(type.ScalarType, count: 1),
            _ => throw new InvalidOperationException(
                $"Unsupported vertex field kind '{type.Kind}'. Expected 'scalar' or 'vector'."),
        };
    }

    private static VertexFormat MapVector(SlangTypeNode vector)
    {
        var count = vector.ElementCount
            ?? throw new InvalidOperationException("Vector type missing 'elementCount'.");
        var elementScalar = vector.ElementType?.ScalarType
            ?? throw new InvalidOperationException("Vector type missing 'elementType.scalarType'.");
        return MapScalar(elementScalar, (int)count);
    }

    private static VertexFormat MapScalar(string? scalarType, int count) => (scalarType, count) switch
    {
        ("float32", 1) => VertexFormat.Float32,
        ("float32", 2) => VertexFormat.Float32x2,
        ("float32", 3) => VertexFormat.Float32x3,
        ("float32", 4) => VertexFormat.Float32x4,
        ("int32", 1) => VertexFormat.Sint32,
        ("int32", 2) => VertexFormat.Sint32x2,
        ("int32", 3) => VertexFormat.Sint32x3,
        ("int32", 4) => VertexFormat.Sint32x4,
        ("uint32", 1) => VertexFormat.Uint32,
        ("uint32", 2) => VertexFormat.Uint32x2,
        ("uint32", 3) => VertexFormat.Uint32x3,
        ("uint32", 4) => VertexFormat.Uint32x4,
        _ => throw new InvalidOperationException(
            $"Unsupported scalar type '{scalarType}' x {count} for vertex attribute."),
    };
}
