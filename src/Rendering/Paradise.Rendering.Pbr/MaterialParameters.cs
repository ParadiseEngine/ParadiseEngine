using System.Diagnostics.CodeAnalysis;

namespace Paradise.Rendering.Pbr;

/// <summary>The values of a custom material program's own group-2 bindings: the base of the type the build generates for a
/// program whose <c>SlangShader</c> item says <c>MaterialParameters="true"</c>.</summary>
/// <remarks>
/// <para>The generated type holds each uniform block as a blittable struct at the reflected offsets and sets it through checked
/// properties; textures and samplers are properties too. It knows nothing of where the bytes go: the material cache it is
/// added to owns that storage, a uniform buffer a block, created by <see cref="MaterialResourceCache.AddMaterial(in PbrMaterialDesc, PbrMaterialTextures, int, MaterialParameters, ReadOnlySpan{BindGroupEntryDesc}, ReadOnlySpan{MaterialTarget})"/>
/// and destroyed with the material, and, where the GPU-driven path draws the material from its record (#604), the record as
/// well: its block's bytes and a slot of the table for each of its textures.</para>
/// <para>Setting a property allocates nothing. Once the parameters belong to a material, a change is uploaded before the next
/// frame is recorded (<see cref="MaterialResourceCache.UploadParameters"/>), to the buffer and to the record in place; a texture
/// or sampler change rebuilds the material's bind group then. Use them from the thread that renders, like the cache.</para>
/// </remarks>
public abstract class MaterialParameters
{
    private readonly MaterialTexture[] _textures;
    // Unset textures the material binds from a target or an extra entry instead, while it lives.
    private readonly bool[] _external;
    private readonly SamplerHandle[] _samplers;
    private MaterialResourceCache? _owner;
    private uint _changedBlocks;
    private bool _resourcesChanged;
    private bool _queued;

    protected MaterialParameters(MaterialParameterLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        Layout = layout;
        _textures = new MaterialTexture[layout.Textures.Count];
        _external = new bool[layout.Textures.Count];
        _samplers = new SamplerHandle[layout.Samplers.Count];
    }

    /// <summary>The layout the type was generated from.</summary>
    public MaterialParameterLayout Layout { get; }

    /// <summary>The material these parameters belong to, or -1 before they are added to one and after it is released.</summary>
    public int MaterialId { get; private set; } = -1;

    /// <summary>Whether the parameters belong to a live material.</summary>
    public bool IsAttached => _owner is not null;

    /// <summary>The bytes of uniform block <paramref name="block"/> (in <see cref="MaterialParameterLayout.Blocks"/> order), as the
    /// shader reads them.</summary>
    protected abstract ReadOnlySpan<byte> BlockBytes(int block);

    internal ReadOnlySpan<byte> Block(int block) => BlockBytes(block);

    /// <summary>Records that uniform block <paramref name="block"/> changed, for the next upload.</summary>
    protected void BlockChanged(int block)
    {
        _changedBlocks |= 1u << block;
        Queue();
    }

    protected MaterialTexture GetTexture(int slot) => _textures[slot];

    /// <exception cref="ArgumentException">The texture cannot be sampled by the shader's binding; names the property.</exception>
    /// <exception cref="InvalidOperationException">The material binds a target or an extra entry there instead.</exception>
    protected void SetTexture(int slot, MaterialTexture texture)
    {
        var declared = Layout.Textures[slot];
        if (_external[slot])
            throw new InvalidOperationException(
                $"{Layout.TypeName}.{declared.Property} ('{declared.Name}') is bound by material {MaterialId}'s target or extra entry; " +
                "release the material to set it.");
        if (texture.IsSet && texture.Refusal(declared.Type) is { } refusal)
            throw new ArgumentException(
                $"{Layout.TypeName}.{declared.Property} ('{declared.Name}', a {declared.Type}) refuses the texture: {refusal}.", nameof(texture));
        if (_textures[slot] == texture) return;
        _textures[slot] = texture;
        _resourcesChanged = true;
        Queue();
    }

    protected SamplerHandle GetSampler(int slot) => _samplers[slot];

    protected void SetSampler(int slot, SamplerHandle sampler)
    {
        if (_samplers[slot] == sampler) return;
        _samplers[slot] = sampler;
        _resourcesChanged = true;
        Queue();
    }

    /// <summary>Refuses a value outside a field's declared <c>[Range]</c>.</summary>
    [DoesNotReturn]
    protected static void ThrowOutOfRange(string property, double value, double minimum, double maximum) =>
        throw new ArgumentOutOfRangeException(nameof(value), value,
            $"{property} is declared [Range({minimum}, {maximum})] in the shader.");

    internal MaterialTexture Texture(int slot) => _textures[slot];

    internal bool IsExternal(int slot) => _external[slot];

    /// <summary>Whether the parameters set binding <paramref name="binding"/> of their material: a block, a sampler, or a
    /// texture no target or extra entry binds.</summary>
    internal bool Sets(uint binding)
    {
        for (var slot = 0; slot < _textures.Length; slot++)
            if (Layout.Textures[slot].Binding == binding) return !_external[slot];
        return Layout.Owns(binding);
    }

    internal SamplerHandle Sampler(int slot) => _samplers[slot];

    /// <summary>Checks that the parameters may join a material: they belong to none, and each block is as large as its layout.</summary>
    /// <exception cref="InvalidOperationException">Says which.</exception>
    internal void CheckAttachable()
    {
        if (_owner is not null)
            throw new InvalidOperationException($"These {Layout.TypeName} already belong to material {MaterialId}; give each material its own.");
        for (var block = 0; block < Layout.Blocks.Count; block++)
        {
            if (BlockBytes(block).Length != Layout.Blocks[block].Size)
                throw new InvalidOperationException(
                    $"{Layout.TypeName} block '{Layout.Blocks[block].Name}' holds {BlockBytes(block).Length} bytes but its layout says {Layout.Blocks[block].Size}.");
        }
    }

    /// <summary>Joins a material, whose storage holds the current values, and which binds <paramref name="external"/>'s
    /// textures itself.</summary>
    internal void Attach(MaterialResourceCache owner, int materialId, ReadOnlySpan<bool> external)
    {
        _owner = owner;
        MaterialId = materialId;
        external.CopyTo(_external);
        Uploaded();
    }

    internal void Detach()
    {
        _owner = null;
        MaterialId = -1;
        _queued = false;
        Array.Clear(_external);
    }

    /// <summary>The blocks changed since the last upload, one bit each.</summary>
    internal uint ChangedBlocks => _changedBlocks;

    /// <summary>Whether a texture or sampler changed since the last upload.</summary>
    internal bool ResourcesChanged => _resourcesChanged;

    /// <summary>Records that the owner's storage holds every change.</summary>
    internal void Uploaded()
    {
        _changedBlocks = 0;
        _resourcesChanged = false;
        _queued = false;
    }

    internal bool IsOwnedBy(MaterialResourceCache owner) => ReferenceEquals(_owner, owner);

    private void Queue()
    {
        if (_queued || _owner is null) return;
        _queued = true;
        _owner.ParametersChanged(this);
    }
}
