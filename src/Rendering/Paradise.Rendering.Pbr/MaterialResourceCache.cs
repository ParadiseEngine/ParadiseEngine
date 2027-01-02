using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>An extra material binding that follows a frame target by name — the scene color a
/// refracting material samples, say — instead of holding a view handle that a resize retires.
/// The cache re-resolves it every frame and rebuilds the group only when the view changed;
/// while the target does not exist the binding is black, never dangling.</summary>
public readonly record struct MaterialTarget(uint Binding, string Target);

/// <summary>A material as a ray hit sees it: albedo, metallic and emissive factors, no textures.</summary>
public readonly record struct TraceSurface(Vector4 BaseColor, Vector3 Emissive, float Metallic);

/// <summary>Owns material uniform buffers, bind groups, default textures and shared texture uploads.</summary>
/// <remarks>Each material uses a 352-byte uniform block (<see cref="MaterialUniformsGpu"/>) and the standard group-2 bindings.
/// One with extension textures or feature data also uses the engine's reserved bindings, a second block
/// (<see cref="ExtendedMaterialUniformsGpu"/>) and ten textures, where the renderer draws it through an extended program.
/// One with <see cref="PbrMaterialDesc.DiffuseTransmission"/> has a block for it too (<see cref="DiffuseTransmissionUniformsGpu"/>),
/// and its texture where its program is extended as well: the translucent variants' reserved bindings.
/// Texture format and content form the sharing key: color, data and normal slots arrive in
/// different formats, and two payloads that agree on both are one GPU texture.</remarks>
public sealed partial class MaterialResourceCache : IDisposable
{
    private readonly IRenderer _renderer;
    private readonly BindGroupLayoutDesc _materialGroupLayout;
    private readonly SamplerHandle _sampler;
    private readonly TextureHandle _defaultWhite;
    private readonly TextureHandle _defaultNormal;
    // Format and content identify a texture independently of asset paths or containers.
    private readonly Dictionary<TextureKey, TextureEntry> _textureCache = new();
    // Released slots remain empty: an old primitive must never resolve to a different material.
    private readonly List<MaterialEntry?> _materials = [];
    private int _materialCount;
    // Materials with target-following entries, and the view each entry was last built with.
    private readonly Dictionary<int, TargetSet> _targets = new();
    private readonly GraphTextureRegistry? _registry;
    // Group-2 layouts of registered custom programs (PbrRenderer.RegisterMaterialProgram): the
    // standard seven entries plus that program's extras, in binding order.
    private readonly Dictionary<int, BindGroupLayoutDesc> _programGroup2Layouts = new();
    private readonly Dictionary<int, MaterialProgramOptions> _programOptions = new();
    // Surface shaders among them (PbrRenderer.RegisterSurfaceShader), and whether each has a vertex hook.
    private readonly Dictionary<int, bool> _surfaceDisplaces = new();
    // Those with a reproject hook, whose every material says something of its past.
    private readonly HashSet<int> _surfaceReprojects = [];
    // Each surface shader's depth and motion programs, which bind its materials' group too and so check their parameters.
    private readonly Dictionary<int, ShaderProgramDesc[]> _surfacePasses = new();
    // Each registered program's reflected uniform blocks, which material parameters are checked against.
    private readonly Dictionary<int, UniformBlockDesc[]> _programUniformBlocks = new();
    // Parameters of live materials changed since the last UploadParameters.
    private readonly List<MaterialParameters> _changedParameters = [];
    private bool _disposed;

    private readonly record struct TextureKey(TextureFormat Format, string ContentHash);

    private sealed class TextureEntry(TextureHandle handle)
    {
        public readonly TextureHandle Handle = handle;
        public int References = 1;
    }

    /// <param name="DepthGroup">The standard entries alone, in the stock layout the depth passes' cutout pipelines
    /// bind: valid for a cutout material of a custom program, whose own group holds its extras too.</param>
    /// <param name="DepthProgram">The surface-shader depth program the prepass and the shadow casters draw it with, where it is
    /// cut out by the surface's opacity or placed by its vertex hook, or the extended variant of one, the stock one included,
    /// where its features move the opacity that cuts it out; 0 where the stock depth programs draw it.</param>
    /// <param name="Featured">Whether the main pass draws it with the features' fragment entries of its extended variant.</param>
    /// <param name="CoverageFollowsCamera">Whether what it covers depends on the camera's position (parallax), in its shadow too.</param>
    /// <param name="Displaces">Whether its surface shader moves its vertices, in every pass.</param>
    /// <param name="ParameterBuffers">One for each block of <paramref name="Parameters"/>, which the material owns.</param>
    /// <param name="Variant">The variant of its program the main pass draws it with.</param>
    /// <param name="ExtendedUbo">The second block of a material whose variant binds the extended material; invalid for
    /// every other.</param>
    /// <param name="DiffuseTransmissionUbo">The block of a material whose variant is translucent; invalid for every other. With
    /// either block <paramref name="Group"/> holds reserved bindings, and <paramref name="DepthGroup"/> the program's base
    /// layout for the passes that have no variant.</param>
    private sealed record MaterialEntry(BufferHandle Ubo, BindGroupHandle Group, bool Blend, int ProgramId,
        BindGroupEntryDesc[] Entries, BindGroupLayoutDesc Layout, TextureKey[] Textures,
        TraceSurface Surface, bool Occluder, bool Reorderable, CullMode Cull, bool Cutout,
        BindGroupHandle DepthGroup = default, int DepthProgram = 0, bool Featured = false, bool CoverageFollowsCamera = false, bool Displaces = false,
        MaterialParameters? Parameters = null, BufferHandle[]? ParameterBuffers = null, BufferHandle ExtendedUbo = default,
        PbrMaterialVariant Variant = PbrMaterialVariant.Base, int Record = -1, PbrRecordReason NoRecord = PbrRecordReason.None,
        RecordParameterLayout? RecordParameters = null, BufferHandle DiffuseTransmissionUbo = default)
    {
        /// <summary>What the material was made from, which a moved texture's uniforms are worked out from again.</summary>
        public required PbrMaterialDesc Description { get; init; }

        /// <summary><c>ExtendedMaterialUniforms.textures</c> as it was made with.</summary>
        public uint ExtendedTextures { get; init; }

        /// <summary>What it says of its past, or null.</summary>
        public MaterialHistory? History { get; init; }

        /// <summary>Whether <see cref="Group"/> holds reserved bindings, so that the passes without a variant bind another.</summary>
        public bool BindsReserved => ExtendedUbo.IsValid || DiffuseTransmissionUbo.IsValid;

        /// <summary>Whether the depth passes draw it with its surface shader's extended depth program, which binds what the main
        /// pass does; the stock one binds a <see cref="DepthGroup"/> of its own.</summary>
        public bool SurfaceDepthVariant => ProgramId != 0 && DepthProgram != ProgramId && DepthProgram != 0;
    }

    /// <summary>The built-in group-2 entries every material carries: the material UBO, five
    /// textures and the shared sampler (bindings 0..6). Custom programs add theirs from 7 up.</summary>
    public const int StandardMaterialEntryCount = 7;

    /// <summary>The first group-2 binding the engine keeps for itself: a custom program's own are
    /// <see cref="StandardMaterialEntryCount"/> to the one before.</summary>
    public const int ReservedMaterialBindingStart = 32;

    /// <summary>The reserved binding of the block a translucent variant declares, <c>materialDiffuseTransmission</c>: after the
    /// extended block and its textures, <see cref="PbrMaterialTextures.DiffuseTransmission"/> the last of them.</summary>
    internal const uint DiffuseTransmissionBinding = ReservedMaterialBindingStart + 1 + PbrMaterialTextures.DiffuseTransmissionSlot + 1;

    /// <summary>Uploaded textures, each shared by every material slot with its format and content.</summary>
    public int TextureCount => _textureCache.Count;

    /// <summary>Number of live materials.</summary>
    public int MaterialCount => _materialCount;

    internal Func<bool>? IsFrameInProgress { private get; init; }

    /// <summary>The group-2 layout of a program's variant for a named material that wants it, or null where the program or the
    /// device does not offer it; a cache without a renderer has no variants.</summary>
    internal Func<int, PbrMaterialVariant, string?, BindGroupLayoutDesc?>? VariantMaterialGroup { private get; init; }

    /// <summary>Whether the depth passes have a program of a program's variant.</summary>
    internal Func<int, PbrMaterialVariant, bool>? HasDepthVariant { private get; init; }

    /// <summary>The group-2 layout of the built-in program's extended depth program.</summary>
    internal Func<BindGroupLayoutDesc>? CoverageGroup { private get; init; }

    /// <summary>Told the name of each material whose height map does nothing because it is triplanar.</summary>
    internal Action<string?>? ParallaxIgnored { private get; init; }

    /// <summary>Whether a program's variant has a program that reads its materials from their records
    /// (<see cref="MaterialPrograms.ReadsRecords"/>); a cache without it keeps no table.</summary>
    internal Func<int, PbrMaterialVariant, bool>? ReadsRecords { private get; init; }

    /// <summary>What a record holds of a program's own group-2 bindings, or null where they do not ride in one
    /// (<see cref="MaterialPrograms.RecordParametersOf"/>).</summary>
    internal Func<int, RecordParameterLayout?>? RecordParameters { private get; init; }

    /// <summary>The table of the materials the GPU-driven path draws from their records; null until one has a record.</summary>
    internal MaterialTable? Records { get; private set; }

    /// <summary>How many times a live material lost its record, which has the GPU-driven groups form again.</summary>
    internal int RecordsLost { get; private set; }

    /// <summary>Group 2 of the record programs, which <see cref="Records"/> is bound under.</summary>
    internal Func<BindGroupLayoutDesc>? RecordGroup { private get; init; }

    /// <summary>The table's bind group as <see cref="PrepareRecordGroup"/> last built it.</summary>
    internal BindGroupHandle RecordBindGroup { get; private set; }

    /// <summary>Builds the table's bind group if its textures or its buffer changed. Once a frame that draws from records,
    /// before recording.</summary>
    internal void PrepareRecordGroup() => RecordBindGroup = Records!.BindGroup(RecordGroup!());

    public MaterialResourceCache(IRenderer renderer, ShaderProgramDesc program, ushort maxAnisotropy = 16)
        : this(renderer, program, maxAnisotropy, registry: null)
    {
    }

    /// <param name="registry">Where <see cref="MaterialTarget"/> bindings resolve. Null forbids them.</param>
    internal MaterialResourceCache(IRenderer renderer, ShaderProgramDesc program, ushort maxAnisotropy, GraphTextureRegistry? registry)
    {
        _renderer = renderer;
        _registry = registry;
        _materialGroupLayout = FindGroup(program, 2);

        var samplerDesc = new SamplerDesc(
            "PbrMaterialSampler",
            SamplerAddressMode.Repeat, SamplerAddressMode.Repeat, SamplerAddressMode.Repeat,
            SamplerFilterMode.Linear, SamplerFilterMode.Linear, SamplerFilterMode.Linear,
            maxAnisotropy);
        try
        {
            _sampler = renderer.CreateSampler(in samplerDesc);
            // Defaults: white drives factor-only materials; normals use a flat tangent-space map.
            _defaultWhite = CreateSolidTexture("PbrDefaultWhite", 255, 255, 255, 255);
            _defaultNormal = CreateSolidTexture("PbrDefaultNormal", 128, 128, 255, 255);
        }
        catch (Exception error)
        {
            var cleanup = new ResourceCleanup();
            if (_defaultWhite.IsValid) cleanup.Release(_defaultWhite, renderer.DestroyTexture);
            if (_sampler.IsValid) cleanup.Release(_sampler, renderer.DestroySampler);
            cleanup.ThrowIfFailed(error);
            throw;
        }
    }

    /// <summary>Creates GPU resources from material parameters and independently resolved upload-ready textures.</summary>
    /// <remarks>Texture payloads are consumed synchronously, not retained. Shared uploads live until
    /// the last material releases them. Extra bindings remain caller-owned; target bindings follow
    /// named frame textures automatically. Asset I/O and texture decoding belong to loaders.</remarks>
    public int AddMaterial(in PbrMaterialDesc material, PbrMaterialTextures textures = default,
        int programId = 0, ReadOnlySpan<BindGroupEntryDesc> extraEntries = default,
        ReadOnlySpan<MaterialTarget> targets = default) =>
        CreateMaterial(in material, textures, programId, default, extraEntries, targets, parameters: null, parameterBuffers: []);

    /// <summary>Creates a material of a custom program whose own bindings <paramref name="parameters"/> supplies: the type the build
    /// generated for the program.</summary>
    /// <remarks>The parameters are checked against the program's reflection first (a surface shader's depth and motion programs'
    /// too, which bind the material's group as well), so a type generated from an older shader is refused, naming the field
    /// that differs. The material owns a uniform buffer for each of their blocks, written with their
    /// values now and with each change before a later frame, and released with it, which also frees the parameters for
    /// another material. A sampler left unset binds the material sampler. A texture left unset binds white, unless
    /// <paramref name="targets"/> or <paramref name="extraEntries"/> names its binding: the material then binds that instead
    /// (a frame target, say), and the property refuses a texture while it lives. Bindings the type does not hold (storage
    /// buffers, say) come from those too; they must not name a block, a sampler or a texture that is set.</remarks>
    /// <exception cref="InvalidOperationException">The parameters do not match the program, or already belong to a material.</exception>
    public int AddMaterial(in PbrMaterialDesc material, PbrMaterialTextures textures, int programId, MaterialParameters parameters,
        ReadOnlySpan<BindGroupEntryDesc> extraEntries = default, ReadOnlySpan<MaterialTarget> targets = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(parameters);
        if (programId == 0 || !_programGroup2Layouts.TryGetValue(programId, out var layout))
            throw new ArgumentException(
                $"{parameters.Layout.TypeName} need a custom material program; register it via PbrRenderer.RegisterMaterialProgram first.",
                nameof(programId));
        parameters.CheckAttachable();
        var declared = parameters.Layout;
        declared.Verify(layout, _programUniformBlocks[programId]);
        if (_surfacePasses.TryGetValue(programId, out var passes))
            foreach (var pass in passes) declared.Verify(pass, pass.Name ?? declared.ProgramName);
        var external = new bool[declared.Textures.Count];
        foreach (var entry in extraEntries)
            ClaimExternal(parameters, external, entry.Binding, $"Extra entry at binding {entry.Binding}", nameof(extraEntries));
        foreach (var target in targets)
            ClaimExternal(parameters, external, target.Binding, $"Target '{target.Target}' at slot {target.Binding}", nameof(targets));

        var buffers = new BufferHandle[declared.Blocks.Count];
        var entries = new List<BindGroupEntryDesc>(buffers.Length + declared.Textures.Count + declared.Samplers.Count);
        try
        {
            for (var block = 0; block < buffers.Length; block++)
            {
                var desc = new BufferDesc($"{declared.TypeName}[{_materials.Count}].{declared.Blocks[block].Name}", 0, BufferUsage.Uniform);
                buffers[block] = _renderer.CreateBufferWithData(in desc, parameters.Block(block));
                entries.Add(BindGroupEntryDesc.ForBuffer(declared.Blocks[block].Binding, buffers[block], 0, declared.Blocks[block].Size));
            }

            for (var slot = 0; slot < declared.Textures.Count; slot++)
                if (!external[slot]) entries.Add(ParameterTextureEntry(parameters, slot));
            for (var slot = 0; slot < declared.Samplers.Count; slot++)
                entries.Add(ParameterSamplerEntry(parameters, slot));
            var materialId = CreateMaterial(in material, textures, programId, CollectionsMarshal.AsSpan(entries), extraEntries, targets,
                parameters, buffers);
            parameters.Attach(this, materialId, external);
            return materialId;
        }
        catch (Exception error)
        {
            var cleanup = new ResourceCleanup();
            foreach (var buffer in buffers)
                if (buffer.IsValid) cleanup.Release(buffer, _renderer.DestroyBuffer);
            cleanup.ThrowIfFailed(error);
            throw;
        }
    }

    /// <summary>Lets an extra entry or a target bind an unset texture of <paramref name="parameters"/>, and refuses one that names
    /// anything else they set.</summary>
    private static void ClaimExternal(MaterialParameters parameters, bool[] external, uint binding, string what, string argument)
    {
        var declared = parameters.Layout;
        for (var slot = 0; slot < declared.Textures.Count; slot++)
        {
            if (declared.Textures[slot].Binding != binding) continue;
            if (parameters.Texture(slot).IsSet)
                throw new ArgumentException(
                    $"{what} names {declared.TypeName}.{declared.Textures[slot].Property} ('{declared.Textures[slot].Name}'), which is set; " +
                    "leave it unset to bind it this way.", argument);
            external[slot] = true;
            return;
        }

        if (declared.Owns(binding))
            throw new ArgumentException($"{what} names a binding {declared.TypeName} sets.", argument);
    }

    private BindGroupEntryDesc ParameterTextureEntry(MaterialParameters parameters, int slot)
    {
        var declared = parameters.Layout.Textures[slot];
        var texture = parameters.Texture(slot);
        if (texture.IsSet) return texture.Entry(declared.Binding);
        if (declared.Type == BindingResourceType.SampledTexture) return BindGroupEntryDesc.ForTexture(declared.Binding, _defaultWhite);
        throw new InvalidOperationException(
            $"{parameters.Layout.TypeName}.{declared.Property} ('{declared.Name}', a {declared.Type}) is not set; only a 2D texture defaults to white.");
    }

    private BindGroupEntryDesc ParameterSamplerEntry(MaterialParameters parameters, int slot)
    {
        var declared = parameters.Layout.Samplers[slot];
        var sampler = parameters.Sampler(slot);
        if (sampler.IsValid) return BindGroupEntryDesc.ForSampler(declared.Binding, sampler);
        if (declared.Type == BindingResourceType.Sampler) return BindGroupEntryDesc.ForSampler(declared.Binding, _sampler);
        throw new InvalidOperationException(
            $"{parameters.Layout.TypeName}.{declared.Property} ('{declared.Name}', a {declared.Type}) is not set; only a plain sampler defaults.");
    }

    /// <param name="parameterEntries">The entries of <paramref name="parameters"/>, whose buffers the material takes on success.</param>
    private int CreateMaterial(in PbrMaterialDesc material, PbrMaterialTextures textures, int programId,
        ReadOnlySpan<BindGroupEntryDesc> parameterEntries, ReadOnlySpan<BindGroupEntryDesc> extraEntries,
        ReadOnlySpan<MaterialTarget> targets, MaterialParameters? parameters, BufferHandle[] parameterBuffers)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(material);
        if (targets.Length > 0 && _registry is null)
            throw new InvalidOperationException("This material cache has no target registry; only a PbrRenderer's can bind targets.");

        var layout = _materialGroupLayout;
        if (programId != 0)
        {
            if (!_programGroup2Layouts.TryGetValue(programId, out layout!))
                throw new ArgumentException(
                    $"Unknown material program {programId}; register it via PbrRenderer.RegisterMaterialProgram first.",
                    nameof(programId));
        }
        var extraCount = parameterEntries.Length + extraEntries.Length + targets.Length;
        if (layout.Entries.Length != StandardMaterialEntryCount + extraCount)
            throw new ArgumentException(
                $"Material program {programId} declares {layout.Entries.Length - StandardMaterialEntryCount} extra " +
                $"group-2 binding(s), but {extraCount} extra entr{(extraCount == 1 ? "y was" : "ies were")} supplied.",
                nameof(extraEntries));

        // Extras in the layout's binding order, each taken from whichever list names its binding.
        var extras = new BindGroupEntryDesc[extraCount];
        var bound = new (MaterialTarget Target, TextureViewHandle Bound)[targets.Length];
        for (var i = 0; i < extraCount; i++)
        {
            var expected = layout.Entries[StandardMaterialEntryCount + i];
            var found = false;
            foreach (var entry in parameterEntries)
            {
                if (entry.Binding != expected.Binding) continue;
                extras[i] = entry;
                found = true;
                break;
            }
            foreach (var entry in extraEntries)
            {
                if (found || entry.Binding != expected.Binding) continue;
                // Kind-vs-type check here turns what would be a native CreateBindGroup validation
                // error (e.g. a sampler supplied where the shader declares a texture) into the
                // same clear ArgumentException the slot checks raise.
                if (!EntryKindMatches(entry.Kind, expected.Type))
                    throw new ArgumentException(
                        $"Extra entry at binding {expected.Binding} supplies a {entry.Kind}, " +
                        $"but material program {programId} declares a {expected.Type} there.",
                        nameof(extraEntries));
                extras[i] = entry;
                found = true;
                break;
            }
            for (var t = 0; t < targets.Length && !found; t++)
            {
                if (targets[t].Binding != expected.Binding) continue;
                if (!EntryKindMatches(BindGroupEntryKind.TextureView, expected.Type))
                    throw new ArgumentException(
                        $"Target '{targets[t].Target}' binds slot {expected.Binding}, but material program {programId} " +
                        $"declares a {expected.Type} there, not a texture.", nameof(targets));
                var view = ResolveTarget(targets[t].Target);
                extras[i] = BindGroupEntryDesc.ForTextureView(expected.Binding, view);
                bound[t] = (targets[t], view);
                found = true;
            }
            if (!found)
                throw new ArgumentException(
                    $"Material program {programId} declares binding {expected.Binding} in group 2, but no extra entry " +
                    "or target supplies it.", nameof(extraEntries));
        }

        var variant = PbrMaterialVariant.Base;
        var variantLayout = layout;
        foreach (var wanted in WantedVariants(material, textures, programId == 0))
        {
            if (VariantMaterialGroup?.Invoke(programId, wanted, material.Name) is not { } offered) continue;
            (variant, variantLayout) = (wanted, offered);
            break;
        }
        var isExtended = PbrMaterialVariants.BindsExtended(variant);
        var parallax = isExtended && textures.Height is { IsEmpty: false } && material.Height is { Steps: > 0, Scale: not 0f };
        if (parallax && material.Triplanar is not null)
        {
            parallax = false;
            ParallaxIgnored?.Invoke(material.Name);
        }
        var detail = (textures.DetailColor is { IsEmpty: false } && material.Detail is { ColorStrength: not 0f })
            || (textures.DetailNormal is { IsEmpty: false } && material.Detail is { NormalStrength: not 0f });
        var featured = isExtended && (detail || parallax || material.Triplanar is not null);
        // A variant without reserved bindings has the base layout, so one group serves every pass.
        var bindsReserved = variantLayout.Entries.Length > layout.Entries.Length;

        var uniforms = Uniforms(material);
        var uboDesc = new BufferDesc($"PbrMaterial[{_materials.Count}]", 0, BufferUsage.Uniform);
        var ubo = _renderer.CreateBufferWithData(in uboDesc, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
        var extendedUbo = default(BufferHandle);
        var diffuseTransmissionUbo = default(BufferHandle);
        var references = new List<TextureKey>(5);
        var group = default(BindGroupHandle);
        var depthGroup = default(BindGroupHandle);
        var materialId = _materials.Count;
        try
        {
            var baseColor = ResolveTexture(textures.BaseColor, _defaultWhite, references);
            var metallicRoughness = ResolveTexture(textures.MetallicRoughness, _defaultWhite, references);
            var normal = ResolveTexture(textures.Normal, _defaultNormal, references);
            var occlusion = ResolveTexture(textures.Occlusion, _defaultWhite, references);
            var emissive = ResolveTexture(textures.Emissive, _defaultWhite, references);

            var baseEntryCount = StandardMaterialEntryCount + extraCount;
            var entries = new BindGroupEntryDesc[variantLayout.Entries.Length];
            entries[0] = BindGroupEntryDesc.ForBuffer(0, ubo, 0, (ulong)System.Runtime.CompilerServices.Unsafe.SizeOf<MaterialUniformsGpu>());
            entries[1] = BindGroupEntryDesc.ForTexture(1, baseColor);
            entries[2] = BindGroupEntryDesc.ForSampler(2, _sampler);
            entries[3] = BindGroupEntryDesc.ForTexture(3, metallicRoughness);
            entries[4] = BindGroupEntryDesc.ForTexture(4, normal);
            entries[5] = BindGroupEntryDesc.ForTexture(5, occlusion);
            entries[6] = BindGroupEntryDesc.ForTexture(6, emissive);
            extras.CopyTo(entries, StandardMaterialEntryCount);
            if (isExtended)
            {
                var extended = ExtendedUniforms(material, textures);
                extendedUbo = _renderer.CreateBufferWithData(new BufferDesc($"PbrMaterialExtended[{materialId}]", 0, BufferUsage.Uniform),
                    MemoryMarshal.CreateReadOnlySpan(ref extended, 1));
            }
            if (PbrMaterialVariants.IsTranslucent(variant))
            {
                var transmission = DiffuseTransmissionUniforms(material);
                diffuseTransmissionUbo = _renderer.CreateBufferWithData(
                    new BufferDesc($"PbrMaterialDiffuseTransmission[{materialId}]", 0, BufferUsage.Uniform),
                    MemoryMarshal.CreateReadOnlySpan(ref transmission, 1));
            }
            for (var i = baseEntryCount; i < entries.Length; i++)
                entries[i] = ReservedEntry(variantLayout.Entries[i].Binding, extendedUbo, diffuseTransmissionUbo, textures, references);
            group = _renderer.CreateBindGroup(new BindGroupDesc($"PbrMaterialGroup[{materialId}]", variantLayout, entries));

            // Transmission needs the alpha-blend pipeline even for AlphaMode=Opaque materials.
            var blend = material.AlphaMode == PbrAlphaMode.Blend || material.TransmissionFactor > 0f;
            var opaque = !blend && material.AlphaMode == PbrAlphaMode.Opaque;
            // The depth passes cut out with the stock shaders where the program's cutout is the stock one, and with a
            // surface shader's own depth program where the surface decides.
            var surface = _surfaceDisplaces.TryGetValue(programId, out var displaces);
            var cutout = material.AlphaMode == PbrAlphaMode.Mask && !blend
                && (programId == 0 || surface || _programOptions[programId].StockAlphaCutout);
            var movesCoverage = cutout && isExtended && (parallax || material.Triplanar is not null)
                && HasDepthVariant?.Invoke(programId, variant) == true;
            if (movesCoverage && !surface)
            {
                depthGroup = CreateCoverageGroup(materialId, entries);
            }
            else if (bindsReserved)
            {
                if (surface || cutout) depthGroup = CreateBaseGroup(materialId, layout, entries);
            }
            else if (cutout && programId != 0 && !surface)
            {
                depthGroup = CreateBaseGroup(materialId, _materialGroupLayout, entries);
            }
            // A record holds the program's own bindings where a parameters type supplies them all and each has a place in it.
            var own = extraCount == 0 ? RecordParameterLayout.None
                : parameters is not null && extraEntries.IsEmpty && targets.IsEmpty ? RecordParameters?.Invoke(programId)
                : null;
            // The record programs draw what the GPU-driven path takes: opaque, not cut out, the stock vertices. A
            // translucent variant has none, so its material keeps its bind group.
            var noRecord = own is null ? PbrRecordReason.OwnBindings
                : opaque && !cutout && !displaces && ReadsRecords?.Invoke(programId, variant) == true ? PbrRecordReason.None
                : PbrRecordReason.NoRecordProgram;
            var record = noRecord == PbrRecordReason.None
                ? AddRecord(uniforms, material, textures, entries, isExtended ? baseEntryCount : -1, own!, parameters)
                : -1;
            if (noRecord == PbrRecordReason.None && record < 0) noRecord = PbrRecordReason.TableFull;
            var entry = new MaterialEntry(ubo, group, blend, programId, entries, variantLayout, references.ToArray(),
                new TraceSurface(material.BaseColorFactor, material.EmissiveFactor, material.MetallicFactor),
                opaque && (programId == 0 || _programOptions[programId].OpaqueCoverage),
                opaque && (programId == 0 || _programOptions[programId].AllowsOpaqueReordering),
                material.DoubleSided ? CullMode.None : CullMode.Back,
                cutout, depthGroup,
                // The extended variants share one depth program.
                movesCoverage ? MaterialPrograms.VariantId(programId, PbrMaterialVariant.Extended) : surface && (cutout || displaces) ? programId : 0,
                featured, movesCoverage && parallax, displaces, parameters, parameterBuffers, extendedUbo, variant, record, noRecord,
                record >= 0 ? own : null, diffuseTransmissionUbo)
            {
                Description = material,
                ExtendedTextures = isExtended ? ExtendedUniforms(material, textures).Textures : 0,
                History = material.History is not null || _surfaceReprojects.Contains(programId) ? new MaterialHistory(material, blend, _surfaceReprojects.Contains(programId)) : null,
            };
            if (bound.Length > 0) _targets.Add(materialId, new TargetSet(bound));
            _materials.Add(entry);
            _materialCount++;
            if (entry.History is not null) _histories++;
            return materialId;
        }
        catch (Exception error)
        {
            _targets.Remove(materialId);
            var cleanup = new ResourceCleanup();
            if (depthGroup.IsValid) cleanup.Release(depthGroup, _renderer.DestroyBindGroup);
            if (group.IsValid) cleanup.Release(group, _renderer.DestroyBindGroup);
            ReleaseTextures(references, ref cleanup);
            if (diffuseTransmissionUbo.IsValid) cleanup.Release(diffuseTransmissionUbo, _renderer.DestroyBuffer);
            if (extendedUbo.IsValid) cleanup.Release(extendedUbo, _renderer.DestroyBuffer);
            cleanup.Release(ubo, _renderer.DestroyBuffer);
            cleanup.ThrowIfFailed(error);
            throw;
        }
    }

    /// <summary>Gives a material the GPU-driven path can draw a record of what its bind group binds, or -1 when the table
    /// is full: it then draws through its bind group, as every material does on the CPU path.</summary>
    /// <param name="extendedStart">Where the reserved entries start in <paramref name="entries"/>, or -1 for a material whose
    /// variant binds none.</param>
    /// <param name="own">What the record holds of the program's own bindings, which <paramref name="parameters"/> supply.</param>
    private int AddRecord(in MaterialUniformsGpu uniforms, PbrMaterialDesc material, in PbrMaterialTextures textures,
        BindGroupEntryDesc[] entries, int extendedStart, RecordParameterLayout own, MaterialParameters? parameters)
    {
        Records ??= new MaterialTable(_renderer, _sampler, _defaultWhite);
        Span<TableTexture> handles = stackalloc TableTexture[MaterialTable.SlotsPerRecord];
        handles.Clear();
        handles[0] = entries[1].Texture;
        for (var i = 1; i < 5; i++) handles[i] = entries[2 + i].Texture;
        for (var slot = 0; slot < PbrMaterialTextures.ExtendedSlotCount; slot++)
            handles[5 + slot] = extendedStart >= 0 ? entries[extendedStart + 1 + slot].Texture
                : PbrMaterialTextures.IsExtendedNormal(slot) ? _defaultNormal : _defaultWhite;
        foreach (var binding in own.TextureBindings)
            handles[RecordParameterLayout.SlotOf(binding)] = OwnTexture(entries, binding);
        return Records.Add(uniforms, ExtendedUniforms(material, extendedStart >= 0 ? textures : default), handles, OwnBlock(parameters, own));
    }

    /// <summary>The texture a material's bind group binds at <paramref name="binding"/>, one of its program's own.</summary>
    private static TableTexture OwnTexture(BindGroupEntryDesc[] entries, uint binding)
    {
        for (var i = StandardMaterialEntryCount; i < entries.Length; i++)
            if (entries[i].Binding == binding) return new TableTexture(entries[i].Texture, entries[i].View);
        throw new InvalidOperationException($"The material binds nothing at group 2 binding {binding}.");
    }

    /// <summary>The bytes of the parameters' block a record holds: those its fields take.</summary>
    private static ReadOnlySpan<byte> OwnBlock(MaterialParameters? parameters, RecordParameterLayout own)
    {
        if (parameters is null || own.BlockBinding is not { } binding) return default;
        var blocks = parameters.Layout.Blocks;
        for (var block = 0; block < blocks.Count; block++)
            if (blocks[block].Binding == binding) return parameters.Block(block)[..own.BlockBytes];
        throw new InvalidOperationException($"{parameters.Layout.TypeName} holds no block at group 2 binding {binding}.");
    }

    /// <summary>The group the passes without an extended variant bind: the entries <paramref name="layout"/> holds, which come
    /// first in <paramref name="entries"/>.</summary>
    private BindGroupHandle CreateBaseGroup(int materialId, BindGroupLayoutDesc layout, BindGroupEntryDesc[] entries) =>
        _renderer.CreateBindGroup(new BindGroupDesc($"PbrMaterialDepthGroup[{materialId}]", layout,
            entries.AsMemory(0, layout.Entries.Length)));

    /// <summary>The group <c>depthCoverage.slang</c> binds: the standard entries, then the extended block and the height map, the
    /// first of the reserved ones and the last of the extended textures.</summary>
    private BindGroupHandle CreateCoverageGroup(int materialId, BindGroupEntryDesc[] entries) =>
        _renderer.CreateBindGroup(new BindGroupDesc($"PbrMaterialDepthGroup[{materialId}]", CoverageGroup!(), new[]
        {
            entries[0], entries[1], entries[2], entries[3], entries[4], entries[5], entries[6],
            EntryAt(entries, ReservedMaterialBindingStart) with { Binding = StandardMaterialEntryCount },
            EntryAt(entries, ReservedMaterialBindingStart + PbrMaterialTextures.ExtendedSlotCount) with { Binding = StandardMaterialEntryCount + 1 },
        }));

    private static BindGroupEntryDesc EntryAt(BindGroupEntryDesc[] entries, uint binding)
    {
        foreach (var entry in entries)
            if (entry.Binding == binding) return entry;
        throw new InvalidOperationException($"The material binds nothing at group 2 binding {binding}.");
    }

    /// <summary>The variants a material asks for, the one that draws the most of it first: it takes the first its program and
    /// the device offer, and the base program where they offer none. The one place that decides it.</summary>
    /// <remarks>A material draws through the narrowest that shades all it uses, since a lobe costs one that does not use it. Only
    /// the stock programs have the narrow ones: a surface shader may set a sheen on any material. Only they have the translucent
    /// ones too, which a material with <see cref="PbrMaterialDesc.DiffuseTransmission"/> asks for and no other does: another
    /// program's material asks for one first, so that the renderer says what it draws without.</remarks>
    internal static ReadOnlySpan<PbrMaterialVariant> WantedVariants(PbrMaterialDesc material, in PbrMaterialTextures textures, bool stock)
    {
        var translucent = material.DiffuseTransmission is not null;
        var extended = textures.ExtendedSlots != 0 || (translucent && textures.HasDiffuseTransmission)
            || material.Detail is not null || material.Height is not null || material.Triplanar is not null;
        // Diffuse transmission is no lobe: the translucent variants have it beside either set of them.
        const PbrMaterialExtensions coated = PbrMaterialExtensions.Specular | PbrMaterialExtensions.Ior | PbrMaterialExtensions.Clearcoat
            | PbrMaterialExtensions.DiffuseTransmission;
        var layers = material.Extensions == PbrMaterialExtensions.None ? 0 : (material.Extensions & ~coated) == 0 ? 1 : 2;
        if (!stock)
            return (translucent, extended, layers) switch
            {
                (true, true, _) => [PbrMaterialVariant.LayeredTranslucent, PbrMaterialVariant.Extended, PbrMaterialVariant.Layered],
                (true, false, _) => [PbrMaterialVariant.LayeredTranslucent, PbrMaterialVariant.Layered],
                (false, true, 0) => [PbrMaterialVariant.Extended],
                (false, true, _) => [PbrMaterialVariant.Extended, PbrMaterialVariant.Layered],
                (false, false, 0) => [],
                _ => [PbrMaterialVariant.Layered],
            };
        if (translucent)
            return (extended, layers) switch
            {
                (true, 2) => [PbrMaterialVariant.ExtendedTranslucent, PbrMaterialVariant.LayeredTranslucent],
                (true, _) => [PbrMaterialVariant.ExtendedCoatedTranslucent, PbrMaterialVariant.CoatedTranslucent],
                (false, 2) => [PbrMaterialVariant.LayeredTranslucent],
                _ => [PbrMaterialVariant.CoatedTranslucent],
            };
        return (extended, layers) switch
        {
            // An extension's texture scales a factor the material has without the extension: its specular's or transmission's.
            (true, 0) => (textures.ExtendedSlots & PbrMaterialTextures.ExtensionSlots) == 0
                ? [PbrMaterialVariant.ExtendedPlain] : [PbrMaterialVariant.ExtendedCoated],
            (true, 1) => [PbrMaterialVariant.ExtendedCoated, PbrMaterialVariant.Coated],
            (true, _) => [PbrMaterialVariant.Extended, PbrMaterialVariant.Layered],
            (false, 0) => [],
            (false, 1) => [PbrMaterialVariant.Coated],
            _ => [PbrMaterialVariant.Layered],
        };
    }

    /// <summary>What a material binds at one of the engine's reserved bindings, those its variant declares: a block, or the
    /// texture of the slot the binding stands for.</summary>
    private BindGroupEntryDesc ReservedEntry(uint binding, BufferHandle extendedUbo, BufferHandle diffuseTransmissionUbo,
        in PbrMaterialTextures textures, List<TextureKey> references)
    {
        if (binding == ReservedMaterialBindingStart)
            return BindGroupEntryDesc.ForBuffer(binding, extendedUbo, 0,
                (ulong)System.Runtime.CompilerServices.Unsafe.SizeOf<ExtendedMaterialUniformsGpu>());
        if (binding == DiffuseTransmissionBinding)
            return BindGroupEntryDesc.ForBuffer(binding, diffuseTransmissionUbo, 0,
                (ulong)System.Runtime.CompilerServices.Unsafe.SizeOf<DiffuseTransmissionUniformsGpu>());
        // A texture's slot is its binding's place after the extended block, and its bit's in ExtendedMaterialUniforms.textures.
        var slot = (int)binding - (ReservedMaterialBindingStart + 1);
        var fallback = PbrMaterialTextures.IsExtendedNormal(slot) ? _defaultNormal : _defaultWhite;
        return BindGroupEntryDesc.ForTexture(binding, ResolveTexture(textures.Extended(slot), fallback, references));
    }

    /// <summary>The block of a translucent material: glTF's defaults where the material does not use the extension.</summary>
    internal static DiffuseTransmissionUniformsGpu DiffuseTransmissionUniforms(PbrMaterialDesc material)
    {
        var transmission = material.DiffuseTransmission ?? s_noDiffuseTransmission;
        return new DiffuseTransmissionUniformsGpu
        {
            ColorFactor = transmission.ColorFactor,
            Factor = transmission.Factor,
            Uv = UvTransformGpu.From(transmission.UvTransform),
        };
    }

    /// <summary>The second block of an extended material: every member, neutral where the material does not set it.</summary>
    internal static ExtendedMaterialUniformsGpu ExtendedUniforms(PbrMaterialDesc material, in PbrMaterialTextures textures)
    {
        var clearcoat = material.Clearcoat ?? s_noClearcoat;
        var detail = material.Detail ?? s_noDetail;
        var height = material.Height ?? s_noHeight;
        var triplanar = material.Triplanar ?? s_noTriplanar;
        return new ExtendedMaterialUniformsGpu
        {
            ClearcoatUv = UvTransformGpu.From(clearcoat.UvTransform),
            ClearcoatNormalUv = UvTransformGpu.From(clearcoat.NormalUvTransform),
            SheenUv = UvTransformGpu.From((material.Sheen ?? s_noSheen).UvTransform),
            AnisotropyUv = UvTransformGpu.From((material.Anisotropy ?? s_noAnisotropy).UvTransform),
            SpecularUv = UvTransformGpu.From((material.Specular ?? s_noSpecular).UvTransform),
            IridescenceUv = UvTransformGpu.From((material.Iridescence ?? s_noIridescence).UvTransform),
            TransmissionUv = UvTransformGpu.From(material.TransmissionUvTransform),
            DetailUv = UvTransformGpu.From(detail.UvTransform),
            HeightUv = UvTransformGpu.From(height.UvTransform),
            Textures = textures.ExtendedSlots
                | (material.DiffuseTransmission is not null && textures.HasDiffuseTransmission ? 1u << PbrMaterialTextures.DiffuseTransmissionSlot : 0u),
            DetailColorStrength = detail.ColorStrength,
            DetailNormalStrength = detail.NormalStrength,
            HeightScale = height.Scale,
            HeightSteps = (uint)Math.Clamp(height.Steps, 0, PbrHeight.MaxSteps),
            Triplanar = material.Triplanar is null ? 0u : 1u,
            TriplanarScale = triplanar.Scale,
            TriplanarSharpness = triplanar.Sharpness,
        };
    }

    /// <summary>The material block a description fills: every member, with glTF's defaults for an extension it does not use.</summary>
    internal static MaterialUniformsGpu Uniforms(PbrMaterialDesc material)
    {
        var clearcoat = material.Clearcoat ?? s_noClearcoat;
        var sheen = material.Sheen ?? s_noSheen;
        var anisotropy = material.Anisotropy ?? s_noAnisotropy;
        var specular = material.Specular ?? s_noSpecular;
        var iridescence = material.Iridescence ?? s_noIridescence;
        return new MaterialUniformsGpu
        {
            BaseColorFactor = material.BaseColorFactor,
            MetallicFactor = material.MetallicFactor,
            RoughnessFactor = material.RoughnessFactor,
            NormalScale = material.NormalScale,
            OcclusionStrength = material.OcclusionStrength,
            EmissiveFactor = material.EmissiveFactor,
            TransmissionFactor = material.TransmissionFactor,
            AlphaCutoff = float.IsFinite(material.AlphaCutoff) ? material.AlphaCutoff : 0.5f,
            AlphaMasked = material.AlphaMode == PbrAlphaMode.Mask ? 1u : 0u,
            Extensions = (uint)material.Extensions,
            Ior = material.Ior ?? DefaultIor,
            BaseColorUv = UvTransformGpu.From(material.BaseColorUvTransform),
            MetallicRoughnessUv = UvTransformGpu.From(material.MetallicRoughnessUvTransform),
            NormalUv = UvTransformGpu.From(material.NormalUvTransform),
            OcclusionUv = UvTransformGpu.From(material.OcclusionUvTransform),
            EmissiveUv = UvTransformGpu.From(material.EmissiveUvTransform),
            ProcColorA = new Vector4(material.ProcColorA, 0f),
            ProcColorB = new Vector4(material.ProcColorB, 0f),
            ProcParams = new Vector4(material.ProcKind, material.ProcNoiseScale, material.ProcFlowSpeed, material.ProcEmissiveStrength),
            SheenColorFactor = sheen.ColorFactor,
            SheenRoughnessFactor = sheen.RoughnessFactor,
            SpecularColorFactor = specular.ColorFactor,
            SpecularFactor = specular.Factor,
            ClearcoatFactor = clearcoat.Factor,
            ClearcoatRoughnessFactor = clearcoat.RoughnessFactor,
            ClearcoatNormalScale = clearcoat.NormalScale,
            AnisotropyStrength = anisotropy.Strength,
            AnisotropyRotation = anisotropy.Rotation,
            IridescenceFactor = iridescence.Factor,
            IridescenceIor = iridescence.Ior,
            IridescenceThicknessMinimum = iridescence.ThicknessMinimum,
            IridescenceThicknessMaximum = iridescence.ThicknessMaximum,
        };
    }

    private const float DefaultIor = 1.5f;
    private static readonly PbrClearcoat s_noClearcoat = new();
    private static readonly PbrSheen s_noSheen = new();
    private static readonly PbrAnisotropy s_noAnisotropy = new();
    private static readonly PbrSpecular s_noSpecular = new();
    private static readonly PbrIridescence s_noIridescence = new();
    private static readonly PbrDiffuseTransmission s_noDiffuseTransmission = new();
    private static readonly PbrDetail s_noDetail = new() { ColorStrength = 0f, NormalStrength = 0f };
    private static readonly PbrHeight s_noHeight = new() { Scale = 0f };
    private static readonly PbrTriplanar s_noTriplanar = new();

    /// <summary>Releases a material and its owned resources, returning false for an unknown or released ID.</summary>
    /// <remarks>Remove instances using the material before releasing it; IDs are never reused.
    /// Extra binding resources remain caller-owned, and shared textures survive until their last material is released.
    /// Every owned resource is attempted before errors are reported; the ID remains retired even when cleanup fails.</remarks>
    public bool ReleaseMaterial(int materialId)
    {
        if (_disposed || (uint)materialId >= (uint)_materials.Count || _materials[materialId] is not { } material)
            return false;
        if (IsFrameInProgress?.Invoke() == true)
            throw new InvalidOperationException("Cannot release a material while a render frame is in progress.");
        var cleanup = new ResourceCleanup();
        ReleaseMaterial(materialId, material, ref cleanup);
        cleanup.ThrowIfFailed();
        return true;
    }

    private void ReleaseMaterial(int materialId, MaterialEntry material, ref ResourceCleanup cleanup)
    {
        // A throwing destroy may already have invalidated its handle; never retry a retired ID.
        _materials[materialId] = null;
        _materialCount--;
        _targets.Remove(materialId);
        if (material.DepthGroup.IsValid) cleanup.Release(material.DepthGroup, _renderer.DestroyBindGroup);
        cleanup.Release(material.Group, _renderer.DestroyBindGroup);
        cleanup.Release(material.Ubo, _renderer.DestroyBuffer);
        if (material.ExtendedUbo.IsValid) cleanup.Release(material.ExtendedUbo, _renderer.DestroyBuffer);
        if (material.DiffuseTransmissionUbo.IsValid) cleanup.Release(material.DiffuseTransmissionUbo, _renderer.DestroyBuffer);
        foreach (var buffer in material.ParameterBuffers ?? []) cleanup.Release(buffer, _renderer.DestroyBuffer);
        material.Parameters?.Detach();
        if (material.History is { } history)
        {
            _histories--;
            _shifted.Remove(history);
            if (history.StandardGroup.IsValid) cleanup.Release(history.StandardGroup, _renderer.DestroyBindGroup);
        }
        if (material.Record >= 0) Records!.Remove(material.Record);
        ReleaseTextures(material.Textures, ref cleanup);
    }

    /// <summary>The frame targets <paramref name="materialId"/> follows, by name. What a pass
    /// drawing the material reads.</summary>
    public ReadOnlySpan<string> TargetsOf(int materialId)
    {
        GetMaterial(materialId);
        return _targets.TryGetValue(materialId, out var set) ? set.Names : default;
    }

    private sealed class TargetSet((MaterialTarget Target, TextureViewHandle Bound)[] bound)
    {
        public (MaterialTarget Target, TextureViewHandle Bound)[] Bound = bound;
        public readonly string[] Names = Array.ConvertAll(bound, static b => b.Target.Target);
    }

    /// <summary>Re-resolve every target-following entry and rebuild the groups whose view changed:
    /// a resize recreated the target, or capture was switched on or off. Once per frame, before
    /// recording.</summary>
    internal void ResolveTargets()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var (materialId, set) in _targets)
        {
            var bound = set.Bound;
            (MaterialTarget Target, TextureViewHandle Bound)[]? updated = null;
            for (var t = 0; t < bound.Length; t++)
            {
                var view = ResolveTarget(bound[t].Target.Target);
                if (view == bound[t].Bound) continue;
                updated ??= ((MaterialTarget Target, TextureViewHandle Bound)[])bound.Clone();
                updated[t].Bound = view;
            }
            if (updated is null) continue;

            var material = GetMaterial(materialId);
            var entries = (BindGroupEntryDesc[])material.Entries.Clone();
            for (var t = 0; t < updated.Length; t++)
                for (var i = StandardMaterialEntryCount; i < entries.Length; i++)
                    if (entries[i].Binding == updated[t].Target.Binding)
                        entries[i] = BindGroupEntryDesc.ForTextureView(entries[i].Binding, updated[t].Bound);
            ReplaceGroup(materialId, material, entries);
            set.Bound = updated;
        }
    }

    // Missing targets bind opaque black (zero RGB, alpha one) rather than a retired view.
    private TextureViewHandle ResolveTarget(string name) =>
        _registry!.Contains(name) ? _registry.View(name) : _registry.View(_registry.Black);

    /// <summary>Replaces an extra material binding and rebuilds its bind group.</summary>
    /// <remarks>Use MaterialTarget for engine targets that should track resize automatically. For
    /// manually bound views, rebind from SceneColorCaptureFeature.ViewChanged; in-flight work
    /// retains the previous native group.</remarks>
    public void UpdateExtraEntry(int materialId, in BindGroupEntryDesc entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var material = GetMaterial(materialId);
        var entries = material.Entries;
        if (entry.Binding < StandardMaterialEntryCount)
            throw new ArgumentException(
                $"Binding {entry.Binding} is a standard material entry (0..{StandardMaterialEntryCount - 1}) — " +
                "only extra entries can be updated.", nameof(entry));
        if (material.Parameters?.Sets(entry.Binding) == true)
            throw new ArgumentException(
                $"Binding {entry.Binding} of material {materialId} belongs to its {material.Parameters.Layout.TypeName}; set it there.", nameof(entry));
        if (entry.Binding >= ReservedMaterialBindingStart)
            throw new ArgumentException(
                $"Binding {entry.Binding} is reserved for the engine ({ReservedMaterialBindingStart} and up); only a program's own entries can be updated.",
                nameof(entry));
        var index = -1;
        for (var i = StandardMaterialEntryCount; i < entries.Length; i++)
        {
            if (entries[i].Binding == entry.Binding) { index = i; break; }
        }
        if (index < 0)
            throw new ArgumentException(
                $"Material {materialId} has no extra entry at binding {entry.Binding}.", nameof(entry));
        var expected = material.Layout.Entries[index];
        if (!EntryKindMatches(entry.Kind, expected.Type))
            throw new ArgumentException(
                $"Extra entry at binding {entry.Binding} supplies a {entry.Kind}, but material program " +
                $"{material.ProgramId} declares a {expected.Type} there.", nameof(entry));

        var updated = (BindGroupEntryDesc[])entries.Clone();
        updated[index] = entry;
        ReplaceGroup(materialId, material, updated);
    }

    /// <summary>Writes every change to live materials' parameters since the last call to their storage: a changed block to its
    /// buffer, a changed texture or sampler into a rebuilt bind group.</summary>
    /// <remarks><see cref="PbrRenderer"/> calls it once a frame before recording; a cache used on its own calls it between frames.
    /// A block's upload allocates nothing. Parameters whose rebuild throws stay pending for the next call.</remarks>
    public void UploadParameters()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var done = 0;
        try
        {
            for (; done < _changedParameters.Count; done++)
            {
                var parameters = _changedParameters[done];
                if (!parameters.IsOwnedBy(this)) continue;
                var material = GetMaterial(parameters.MaterialId);
                var buffers = material.ParameterBuffers!;
                for (var block = 0; block < buffers.Length; block++)
                    if ((parameters.ChangedBlocks & (1u << block)) != 0)
                        _renderer.UpdateBuffer(buffers[block], 0, parameters.Block(block));
                if (parameters.ResourcesChanged) RebindParameterResources(parameters.MaterialId, material, parameters);
                if (material.Record >= 0) UpdateRecord(parameters.MaterialId, parameters);
                parameters.Uploaded();
            }
        }
        finally
        {
            _changedParameters.RemoveRange(0, done);
        }
    }

    internal void ParametersChanged(MaterialParameters parameters) => _changedParameters.Add(parameters);

    /// <summary>Writes a material's changed parameters into its record too, in place, so that the next frame reads them
    /// whichever way it draws the material.</summary>
    /// <remarks>A texture the table has no slot left for costs the material its record: it draws from its bind group from
    /// then on, which holds the texture, rather than from a record that does not.</remarks>
    private void UpdateRecord(int materialId, MaterialParameters parameters)
    {
        var material = GetMaterial(materialId);
        var own = material.RecordParameters!;
        var table = Records!;
        if (parameters.ChangedBlocks != 0 && own.BlockBinding is not null) table.SetParameters(material.Record, OwnBlock(parameters, own));
        if (!parameters.ResourcesChanged) return;
        foreach (var binding in own.TextureBindings)
        {
            if (table.SetTexture(material.Record, RecordParameterLayout.SlotOf(binding), OwnTexture(material.Entries, binding))) continue;
            table.Remove(material.Record);
            _materials[materialId] = material with { Record = -1, NoRecord = PbrRecordReason.TableFull, RecordParameters = null };
            RecordsLost++;
            return;
        }
    }

    private void RebindParameterResources(int materialId, MaterialEntry material, MaterialParameters parameters)
    {
        var entries = (BindGroupEntryDesc[])material.Entries.Clone();
        var layout = parameters.Layout;
        for (var i = StandardMaterialEntryCount; i < entries.Length; i++)
        {
            for (var slot = 0; slot < layout.Textures.Count; slot++)
                if (layout.Textures[slot].Binding == entries[i].Binding && !parameters.IsExternal(slot))
                    entries[i] = ParameterTextureEntry(parameters, slot);
            for (var slot = 0; slot < layout.Samplers.Count; slot++)
                if (layout.Samplers[slot].Binding == entries[i].Binding) entries[i] = ParameterSamplerEntry(parameters, slot);
        }

        ReplaceGroup(materialId, material, entries);
    }

    private void ReplaceGroup(int materialId, MaterialEntry material, BindGroupEntryDesc[] entries)
    {
        var rebuilt = _renderer.CreateBindGroup(new BindGroupDesc($"PbrMaterialGroup[{materialId}]", material.Layout, entries));
        var replaced = material with { Group = rebuilt, Entries = entries };
        // An extended surface material's base group holds the program's own entries too; other depth groups hold only the
        // standard ones, which nothing replaces.
        var rebuildsBase = material.BindsReserved && material.DepthGroup.IsValid && material.ProgramId != 0;
        if (rebuildsBase)
        {
            try
            {
                replaced = replaced with { DepthGroup = CreateBaseGroup(materialId, _programGroup2Layouts[material.ProgramId], entries) };
            }
            catch
            {
                _renderer.DestroyBindGroup(rebuilt);
                throw;
            }
        }
        _materials[materialId] = replaced;
        _renderer.DestroyBindGroup(material.Group);
        if (rebuildsBase) _renderer.DestroyBindGroup(material.DepthGroup);
    }

    /// <summary>The shader program a material draws with — 0 for the built-in PBR program.</summary>
    public int GetProgramId(int materialId) => GetMaterial(materialId).ProgramId;

    /// <summary>Whether the material draws through its program's extended variant, with its extension textures and feature
    /// data; see <see cref="PbrRenderer.SupportsExtendedMaterials"/>.</summary>
    public bool IsExtended(int materialId) => PbrMaterialVariants.BindsExtended(VariantOf(materialId));

    /// <summary>The variant of its program the main pass draws the material with.</summary>
    public PbrMaterialVariant VariantOf(int materialId) => GetMaterial(materialId).Variant;

    /// <summary>What the main pass draws the material with: its program, or a variant of it, and through which entries.</summary>
    internal int GetDrawProgramId(int materialId) => DrawProgramId(GetMaterial(materialId));

    private static int DrawProgramId(MaterialEntry material)
    {
        var programId = MaterialPrograms.VariantId(material.ProgramId, material.Variant);
        return material.Featured ? MaterialPrograms.FeaturedId(programId) : programId;
    }

    /// <summary>The material's record in <see cref="Records"/>; -1 for a material that has none.</summary>
    internal int RecordOf(int materialId) => GetMaterial(materialId).Record;

    /// <summary>The record the GPU-driven path draws the material from, or -1 where it binds the material's group and
    /// <paramref name="reason"/> says why: what kept it from a record when it was made, or that its program has no record
    /// program any more, as after a reload that came without one.</summary>
    internal int DrawRecordOf(int materialId, out PbrRecordReason reason)
    {
        var material = GetMaterial(materialId);
        reason = material.Record < 0 ? material.NoRecord
            : ReadsRecords?.Invoke(material.ProgramId, material.Variant) == true ? PbrRecordReason.None
            : PbrRecordReason.NoRecordProgram;
        return reason == PbrRecordReason.None ? material.Record : -1;
    }

    /// <param name="uniformBlocks">The program's reflected uniform blocks, which material parameters are checked against.</param>
    internal void RegisterProgramLayout(int programId, in BindGroupLayoutDesc group2Layout,
        MaterialProgramOptions options = default, UniformBlockDesc[]? uniformBlocks = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _programGroup2Layouts.Add(programId, group2Layout);
        _programOptions.Add(programId, options);
        _programUniformBlocks.Add(programId, uniformBlocks ?? []);
    }

    internal MaterialProgramOptions ProgramOptions(int programId) => _programOptions[programId];

    /// <summary>Throws unless <paramref name="group2Layout"/> is the group-2 layout <paramref name="programId"/>'s
    /// materials and their bind groups were built with, naming the first binding that differs.</summary>
    internal void RequireProgramLayout(int programId, BindGroupLayoutDesc group2Layout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var registered = _programGroup2Layouts[programId].Entries;
        var bindings = registered.Concat(group2Layout.Entries).Select(static entry => entry.Binding).Distinct().Order();
        foreach (var binding in bindings)
        {
            var expected = registered.FirstOrDefault(entry => entry.Binding == binding);
            var actual = group2Layout.Entries.FirstOrDefault(entry => entry.Binding == binding);
            if (expected == actual) continue;
            throw new InvalidOperationException(
                $"Material program {programId} cannot be replaced: group 2 binding {binding} reflects " +
                $"[{actual?.ToString() ?? "no such binding"}] but its materials were built with " +
                $"[{expected?.ToString() ?? "no such binding"}]. A replacement keeps the program's group-2 layout; " +
                "register a new program to change it.");
        }
    }

    internal bool ReleaseProgramLayout(int programId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_programGroup2Layouts.ContainsKey(programId)) return false;
        foreach (var material in _materials)
            if (material?.ProgramId == programId)
                throw new InvalidOperationException($"Material program {programId} still has live materials.");
        _programGroup2Layouts.Remove(programId);
        _programOptions.Remove(programId);
        _surfaceDisplaces.Remove(programId);
        _surfaceReprojects.Remove(programId);
        _surfacePasses.Remove(programId);
        _programUniformBlocks.Remove(programId);
        return true;
    }

    /// <summary>Whether any surface shader is registered, so that a pass prepares what draws by one need.</summary>
    internal bool HasSurfaceShaders => _surfaceDisplaces.Count > 0;

    /// <summary>Marks a registered program as a surface shader, whose materials the depth passes draw with its own
    /// programs where it displaces or cuts them out.</summary>
    /// <param name="passes">Its depth and motion programs, which material parameters are checked against as well.</param>
    /// <param name="reprojects">Whether it has the reproject hook, by which each of its materials says something of its past.</param>
    internal void RegisterSurfaceProgram(int programId, bool displaces, bool reprojects, ShaderProgramDesc[] passes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_programGroup2Layouts.ContainsKey(programId))
            throw new ArgumentException($"Material program {programId} has no registered layout.", nameof(programId));
        _surfaceDisplaces.Add(programId, displaces);
        if (reprojects) _surfaceReprojects.Add(programId);
        _surfacePasses.Add(programId, passes);
    }

    /// <summary>The surface shader whose own depth program draws the material in the prepass and the shadow
    /// casters, or the variant of one, which the built-in program has too; 0 where the stock depth programs draw it.</summary>
    internal int SurfaceDepthProgram(int materialId) => GetMaterial(materialId).DepthProgram;

    /// <summary>Whether what the material covers in a shadow changes as the camera moves.</summary>
    internal bool CoverageFollowsCamera(int materialId) => GetMaterial(materialId).CoverageFollowsCamera;

    /// <summary>Whether the material's surface shader moves its vertices, so that every pass places them with its
    /// own program and its bounds hold nothing.</summary>
    internal bool Displaces(int materialId) => GetMaterial(materialId).Displaces;

    internal bool PreservesMeshBounds(int materialId)
    {
        var programId = GetProgramId(materialId);
        return programId == 0 || _programOptions[programId].PreservesMeshBounds;
    }

    internal bool SupportsInstancing(int materialId)
    {
        var programId = GetProgramId(materialId);
        return programId == 0 || _programOptions[programId].InstancedVertexEntryPoint is not null;
    }

    internal bool AllowsOpaqueReordering(int materialId) => GetMaterial(materialId).Reorderable;

    /// <summary>What selects the main pass's pipeline for a draw of a reorderable opaque material: the program it draws
    /// with (<see cref="GetDrawProgramId"/>), the faces it culls, its winding and its vertex stream.</summary>
    /// <remarks>Whether the draw is instanced also selects a pipeline, and follows from the order.</remarks>
    internal long OpaquePipelineKey(int materialId, bool skinnedStream, bool mirrored)
    {
        var material = GetMaterial(materialId);
        var state = ((int)material.Cull << 2) | (mirrored ? 2 : 0) | (skinnedStream ? 1 : 0);
        return ((long)state << 32) | (uint)DrawProgramId(material);
    }

    private static bool EntryKindMatches(BindGroupEntryKind kind, BindingResourceType type) => type switch
    {
        BindingResourceType.UniformBuffer or BindingResourceType.StorageBuffer
            or BindingResourceType.ReadonlyStorageBuffer => kind == BindGroupEntryKind.Buffer,
        BindingResourceType.Sampler or BindingResourceType.ComparisonSampler => kind == BindGroupEntryKind.Sampler,
        _ => kind is BindGroupEntryKind.Texture or BindGroupEntryKind.TextureView,
    };

    /// <summary>A factor-only default material (used by procedural meshes and null slots).</summary>
    public int AddDefaultMaterial(Vector4 baseColorFactor, float metallic = 0f, float roughness = 0.8f)
    {
        var material = new PbrMaterialDesc
        {
            Name = "default",
            BaseColorFactor = baseColorFactor,
            MetallicFactor = metallic,
            RoughnessFactor = roughness,
        };
        return AddMaterial(in material);
    }

    public BindGroupHandle GetBindGroup(int materialId) => GetMaterial(materialId).Group;

    /// <summary>The group the prepass and the shadow casters bind, for the program <see cref="SurfaceDepthProgram"/> names: for a
    /// material <see cref="IsCutout"/> reports, its standard entries in the stock layout, whatever its program adds to them,
    /// with what moves its coverage where something does; for a surface shader's, its program's base layout, or the variant's.</summary>
    internal BindGroupHandle GetDepthBindGroup(int materialId)
    {
        var material = GetMaterial(materialId);
        return material.SurfaceDepthVariant || !material.DepthGroup.IsValid ? material.Group : material.DepthGroup;
    }

    /// <summary>The group a surface shader's motion and depth priming programs bind, which have no variant: its program's base
    /// layout, without the reserved entries of an extended material.</summary>
    internal BindGroupHandle GetBaseBindGroup(int materialId)
    {
        var material = GetMaterial(materialId);
        return material.DepthGroup.IsValid ? material.DepthGroup : material.Group;
    }

    public bool IsBlend(int materialId) => GetMaterial(materialId).Blend;

    /// <summary>Whether the material renders both sides of its triangles; see <see cref="PbrMaterialDesc.DoubleSided"/>.</summary>
    public bool IsDoubleSided(int materialId) => GetMaterial(materialId).Cull == CullMode.None;

    /// <summary>The faces every pass that shares the scene's visibility discards for this material.</summary>
    internal CullMode CullOf(int materialId) => GetMaterial(materialId).Cull;

    /// <summary>The faces <paramref name="draw"/> culls, wound for its model matrix.</summary>
    internal Facing FacingOf(in FrameDraw draw) => new(CullOf(draw.Primitive.MaterialId), draw.Mirrored);

    /// <summary>Whether depth and shadow passes cut the material out: an alpha-masked material on the stock program,
    /// on a custom one whose cutout is the stock one (<see cref="MaterialProgramOptions.StockAlphaCutout"/>), or on a
    /// surface shader, which cuts it out by its own opacity.</summary>
    public bool IsCutout(int materialId) => GetMaterial(materialId).Cutout;

    internal bool IsOccluder(int materialId) => GetMaterial(materialId).Occluder;

    /// <summary>Whether the material is registered and not released.</summary>
    internal bool IsLive(int materialId) =>
        !_disposed && (uint)materialId < (uint)_materials.Count && _materials[materialId] is not null;

    /// <summary>The factor-only surface the tracer shades a hit on this material with.</summary>
    public TraceSurface GetTraceSurface(int materialId) => GetMaterial(materialId).Surface;

    private MaterialEntry GetMaterial(int materialId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)materialId >= (uint)_materials.Count || _materials[materialId] is not { } material)
            throw new ArgumentException($"Material {materialId} is unknown or has been released.", nameof(materialId));
        return material;
    }

    private TextureHandle ResolveTexture(CompressedTextureData? payload, TextureHandle fallback, List<TextureKey> references)
    {
        // An absent or failed payload borrows a cache-owned default and holds no reference.
        if (payload is not { IsEmpty: false } texture) return fallback;

        // Share identical payloads across asset identities while keeping formats separate.
        var contentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(texture.Data));
        var key = new TextureKey(texture.Format, contentHash);
        if (_textureCache.TryGetValue(key, out var cached))
        {
            references.Add(key);
            cached.References++;
            return cached.Handle;
        }

        var desc = new TextureDesc(
            $"PbrTexture[{contentHash[^8..]},{texture.Format}]",
            (uint)texture.Width, (uint)texture.Height, 1,
            (uint)texture.MipLevels.Length, 1,
            TextureDimension.D2,
            texture.Format,
            TextureUsage.TextureBinding | TextureUsage.CopyDst);
        var handle = _renderer.CreateTexture(in desc);
        try
        {
            for (var level = 0; level < texture.MipLevels.Length; level++)
            {
                var mip = texture.MipLevels[level];
                _renderer.WriteTexture(
                    handle, (uint)level,
                    texture.Data.AsSpan(mip.Offset, mip.Length),
                    (uint)mip.BytesPerRow, (uint)mip.Rows,
                    (uint)mip.CopyWidth, (uint)mip.CopyHeight);
            }
        }
        catch (Exception error)
        {
            var cleanup = new ResourceCleanup();
            cleanup.Release(handle, _renderer.DestroyTexture);
            cleanup.ThrowIfFailed(error);
            throw;
        }

        _textureCache.Add(key, new TextureEntry(handle));
        references.Add(key);
        return handle;
    }

    private void ReleaseTextures(IEnumerable<TextureKey> references, ref ResourceCleanup cleanup)
    {
        foreach (var key in references)
        {
            var texture = _textureCache[key];
            if (--texture.References != 0) continue;
            _textureCache.Remove(key);
            cleanup.Release(texture.Handle, _renderer.DestroyTexture);
        }
    }

    private TextureHandle CreateSolidTexture(string name, byte r, byte g, byte b, byte a)
    {
        var desc = new TextureDesc(
            name, 1, 1, 1, 1, 1, TextureDimension.D2,
            TextureFormat.Rgba8Unorm, TextureUsage.TextureBinding | TextureUsage.CopyDst);
        var handle = _renderer.CreateTexture(in desc);
        try
        {
            _renderer.WriteTexture(handle, 0, [r, g, b, a], 4, 1, 1, 1);
            return handle;
        }
        catch (Exception error)
        {
            var cleanup = new ResourceCleanup();
            cleanup.Release(handle, _renderer.DestroyTexture);
            cleanup.ThrowIfFailed(error);
            throw;
        }
    }

    private static BindGroupLayoutDesc FindGroup(ShaderProgramDesc program, uint groupIndex)
    {
        foreach (var group in program.Layout.Groups)
        {
            if (group.GroupIndex == groupIndex) return group;
        }
        throw new InvalidOperationException($"PBR program reflects no bind group {groupIndex}.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (IsFrameInProgress?.Invoke() == true)
            throw new InvalidOperationException("Cannot dispose materials while a render frame is in progress.");
        _disposed = true;
        var cleanup = new ResourceCleanup();
        for (var materialId = 0; materialId < _materials.Count; materialId++)
            if (_materials[materialId] is { } material) ReleaseMaterial(materialId, material, ref cleanup);
        _materials.Clear();
        _textureCache.Clear();
        _targets.Clear();
        _programGroup2Layouts.Clear();
        _programOptions.Clear();
        _surfaceDisplaces.Clear();
        _surfaceReprojects.Clear();
        _surfacePasses.Clear();
        _programUniformBlocks.Clear();
        _changedParameters.Clear();
        Records?.Dispose();
        cleanup.Release(_defaultNormal, _renderer.DestroyTexture);
        cleanup.Release(_defaultWhite, _renderer.DestroyTexture);
        cleanup.Release(_sampler, _renderer.DestroySampler);
        cleanup.ThrowIfFailed();
    }
}
