namespace Paradise.Rendering.Pbr;

/// <summary>The faces a draw culls, and whether its model matrix mirrors it.</summary>
/// <remarks>A mirroring model matrix (negative determinant) reverses its triangles' winding, so a
/// mirrored draw winds its front faces clockwise; culling and <c>SV_IsFrontFace</c> then still
/// describe its outside.</remarks>
internal readonly record struct Facing(CullMode Cull, bool Mirrored)
{
    public FrontFace FrontFace => Mirrored ? FrontFace.Clockwise : FrontFace.CounterClockwise;

    /// <summary>The facing for a pass that reads no <c>SV_IsFrontFace</c>: drawn without culling, a
    /// mirrored draw needs no pipeline of its own.</summary>
    public Facing DepthOnly => Cull == CullMode.None ? default : this;
}

/// <summary>Indexes a pass's pipeline table by skinning and <see cref="Facing"/>.</summary>
/// <remarks>The one place that knows how many cull modes exist; a test pins <see cref="CullModes"/>
/// to the enum, so adding a member fails there rather than indexing past a table.</remarks>
internal static class PipelineVariants
{
    /// <summary>The members of <see cref="CullMode"/>, valued 0 to this minus one.</summary>
    public const int CullModes = 3;

    /// <summary>Every cull mode, unmirrored and mirrored.</summary>
    public const int Facings = 2 * CullModes;

    /// <summary>Rigid and skinned, each in every facing.</summary>
    public const int Count = 2 * Facings;

    public static int FacingIndex(Facing facing) => (facing.Mirrored ? CullModes : 0) + (int)facing.Cull;

    public static int Index(bool skinned, Facing facing) => (skinned ? Facings : 0) + FacingIndex(facing);

    public static bool IsSkinned(int variant) => variant >= Facings;

    public static Facing Facing(int variant)
    {
        var facing = variant % Facings;
        return new Facing((CullMode)(facing % CullModes), facing >= CullModes);
    }
}
