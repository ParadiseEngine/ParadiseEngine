using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

/// <summary>What a live material says of its past (<see cref="PbrHistory"/>), and how far its textures were moved.</summary>
/// <param name="reprojects">Whether its surface shader has a reproject hook, which may say where its picture was.</param>
internal sealed class MaterialHistory(PbrMaterialDesc description, bool blend, bool reprojects)
{
    /// <summary>The reactivity the surface history starts from; negative for the opacity.</summary>
    public float Reactivity { get; } = description.History?.Reactivity is { } given ? float.IsNaN(given) ? 0f : Math.Clamp(given, 0f, 1f)
        : blend && description.History?.FollowsSurface != true ? -1f : 0f;

    /// <summary>Whether the history moves with the surface.</summary>
    public bool Follows { get; } = !blend || description.History?.FollowsSurface == true;

    public bool Blend { get; } = blend;

    /// <summary>Whether the surface says where its history is, and not only how far to trust it: a picture that moves over it, or a blended
    /// surface that is followed. Any other leaves that to the motion vectors.</summary>
    public bool Places => Follows && (Blend || reprojects || _moved);

    private bool _moved;

    public Vector2 Shift
    {
        get;
        set
        {
            field = value;
            _moved = true;
        }
    }

    /// <summary><see cref="Shift"/> in the last frame that was submitted.</summary>
    public Vector2 PreviousShift;

    /// <summary>The material's standard entries in the stock layout, where no other group of it is that.</summary>
    public BindGroupHandle StandardGroup;

    /// <summary>What takes a mesh's texture coordinate to where the previous frame showed the same texels.</summary>
    /// <remarks>A shift that wraps by whole repeats of the base color moved by what is left of it.</remarks>
    public Vector2 TexcoordMotion
    {
        get
        {
            var back = PreviousShift - Shift;
            if (back == Vector2.Zero || description.Triplanar is not null) return Vector2.Zero;
            var transform = description.BaseColorUvTransform.ToMatrix();
            if (!Matrix3x2.Invert(transform, out var inverse)) return back;
            var texels = Vector2.TransformNormal(back, transform);
            return Vector2.TransformNormal(texels - new Vector2(MathF.Round(texels.X), MathF.Round(texels.Y)), inverse);
        }
    }
}

public sealed partial class MaterialResourceCache
{
    // Materials whose textures were moved since the last submitted frame.
    private readonly List<MaterialHistory> _shifted = [];
    private int _histories;

    /// <summary>Whether any live material says something of its past, so that a frame without one looks for none.</summary>
    internal bool HasHistories => _histories > 0;

    /// <summary>What the material says of its past; null for one that says nothing.</summary>
    internal MaterialHistory? HistoryOf(int materialId) => GetMaterial(materialId).History;

    /// <summary>Moves a material's picture over its meshes, as a scrolling sign or a conveyor belt does: every texture of it, by
    /// <paramref name="shift"/> in the meshes' texture coordinates from where its description puts them.</summary>
    /// <remarks>Call between frames, in each frame that the picture moves. Temporal antialiasing and the temporal upscaler follow the
    /// move, so the picture gathers detail as a moving object does; the first call makes the material one that says something of its
    /// past, as <see cref="PbrMaterialDesc.History"/> does. A shift may wrap by whole repeats of the base color texture, and should
    /// before it grows large. A <see cref="PbrMaterialDesc.Triplanar"/> material does not read texture coordinates and stays. A
    /// program of a game's own moves as far as it reads its textures through the material's transforms.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The shift is not finite.</exception>
    /// <exception cref="InvalidOperationException">A frame is being rendered.</exception>
    public void SetTextureShift(int materialId, Vector2 shift)
    {
        var material = GetMaterial(materialId);
        if (!float.IsFinite(shift.X) || !float.IsFinite(shift.Y)) throw new ArgumentOutOfRangeException(nameof(shift), shift, "A texture shift is finite.");
        if (IsFrameInProgress?.Invoke() == true) throw new InvalidOperationException("Move a material's textures between frames.");
        if (material.History is not { } history)
        {
            if (shift == Vector2.Zero) return;
            history = new MaterialHistory(material.Description, material.Blend, reprojects: false);
            material = material with { History = history };
            _materials[materialId] = material;
            _histories++;
        }
        if (history.Shift == shift) return;
        if (history.Shift == history.PreviousShift) _shifted.Add(history);
        history.Shift = shift;

        var moved = Shifted(material.Description, shift);
        var uniforms = Uniforms(moved);
        _renderer.UpdateBuffer<MaterialUniformsGpu>(material.Ubo, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
        var extended = ExtendedUniforms(moved, default);
        extended.Textures = material.ExtendedTextures;
        if (material.ExtendedUbo.IsValid)
            _renderer.UpdateBuffer<ExtendedMaterialUniformsGpu>(material.ExtendedUbo, 0, MemoryMarshal.CreateReadOnlySpan(ref extended, 1));
        if (material.DiffuseTransmissionUbo.IsValid)
        {
            var transmission = DiffuseTransmissionUniforms(moved);
            _renderer.UpdateBuffer<DiffuseTransmissionUniformsGpu>(material.DiffuseTransmissionUbo, 0, MemoryMarshal.CreateReadOnlySpan(ref transmission, 1));
        }
        if (material.Record >= 0) Records!.SetUniforms(material.Record, uniforms, extended);
    }

    /// <summary>Whether a cut-out material's coverage moved with its textures since the last submitted frame.</summary>
    internal bool CoverageShifted(int materialId) =>
        GetMaterial(materialId) is { Cutout: true, History: { } history } && history.Shift != history.PreviousShift;

    /// <summary>A frame was submitted: where its textures were is where the next one's move from.</summary>
    internal void FrameSubmitted()
    {
        foreach (var history in _shifted) history.PreviousShift = history.Shift;
        _shifted.Clear();
    }

    /// <summary>The group the surface history's pass binds as its material: the surface shader's own base layout, or the standard
    /// entries alone for <paramref name="stock"/>, the stock program that draws every other material.</summary>
    internal BindGroupHandle GetHistoryBindGroup(int materialId, bool stock)
    {
        var material = GetMaterial(materialId);
        if (!stock) return GetBaseBindGroup(materialId);
        if (material.ProgramId == 0 && !material.BindsReserved) return material.Group;
        var history = material.History!;
        if (!history.StandardGroup.IsValid) history.StandardGroup = CreateBaseGroup(materialId, _materialGroupLayout, material.Entries);
        return history.StandardGroup;
    }

    private static PbrMaterialDesc Shifted(PbrMaterialDesc material, Vector2 shift)
    {
        PbrUvTransform Move(PbrUvTransform transform) =>
            transform with { Offset = transform.Offset - Vector2.TransformNormal(shift, transform.ToMatrix()) };
        return material with
        {
            BaseColorUvTransform = Move(material.BaseColorUvTransform),
            MetallicRoughnessUvTransform = Move(material.MetallicRoughnessUvTransform),
            NormalUvTransform = Move(material.NormalUvTransform),
            OcclusionUvTransform = Move(material.OcclusionUvTransform),
            EmissiveUvTransform = Move(material.EmissiveUvTransform),
            TransmissionUvTransform = Move(material.TransmissionUvTransform),
            Clearcoat = material.Clearcoat is { } coat ? coat with { UvTransform = Move(coat.UvTransform), NormalUvTransform = Move(coat.NormalUvTransform) } : null,
            Sheen = material.Sheen is { } sheen ? sheen with { UvTransform = Move(sheen.UvTransform) } : null,
            Anisotropy = material.Anisotropy is { } anisotropy ? anisotropy with { UvTransform = Move(anisotropy.UvTransform) } : null,
            Specular = material.Specular is { } specular ? specular with { UvTransform = Move(specular.UvTransform) } : null,
            Iridescence = material.Iridescence is { } iridescence ? iridescence with { UvTransform = Move(iridescence.UvTransform) } : null,
            DiffuseTransmission = material.DiffuseTransmission is { } transmission ? transmission with { UvTransform = Move(transmission.UvTransform) } : null,
            Detail = material.Detail is { } detail ? detail with { UvTransform = Move(detail.UvTransform) } : null,
            Height = material.Height is { } height ? height with { UvTransform = Move(height.UvTransform) } : null,
        };
    }
}
