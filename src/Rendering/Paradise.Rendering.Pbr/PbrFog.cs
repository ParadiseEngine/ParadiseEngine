using System.Numerics;

namespace Paradise.Rendering.Pbr;

/// <summary>Height fog with participating-medium scattering along each camera ray.</summary>
/// <remarks>Integrated in a froxel grid unless <see cref="Integration"/> asks for the per-pixel march.</remarks>
public sealed record PbrFog
{
    public bool Enabled { get; set; }
    public float Density { get; set; } = 0.02f;
    public float HeightFalloff { get; set; } = 0.1f;
    public float BaseHeight { get; set; }

    /// <summary>The height below which neither height fog nor local volumes hold fog, or null for none.</summary>
    /// <remarks>Fog integrates to opaque depth, so a ray through a blended medium boundary such as water
    /// would otherwise gather fog from the bed below it, where height fog is densest. Set it to the
    /// water level.</remarks>
    public float? FloorHeight { get; set; }

    public Vector3 Color { get; set; } = new(0.4f, 0.5f, 0.6f);
    public float StartDistance { get; set; }
    public float MaxDistance { get; set; } = 100f;
    /// <summary>Samples along each pixel's ray under <see cref="PbrFogIntegration.RayMarch"/>, clamped to 1–128.</summary>
    public int Steps { get; set; } = 32;
    public bool LightScattering { get; set; } = true;
    public float Anisotropy { get; set; } = 0.2f;
    public Vector3 Albedo { get; set; } = new(0.9f);

    /// <summary>Whether each pixel reads a shared froxel grid, the default, or marches its own ray.</summary>
    public PbrFogIntegration Integration { get; set; } = PbrFogIntegration.Froxels;

    /// <summary>The froxel grid's cells across, down and in depth, when <see cref="Integration"/> is
    /// <see cref="PbrFogIntegration.Froxels"/>. Each axis is clamped to 1–512.</summary>
    public PbrFroxelGrid Froxels { get; set; } = PbrFroxelGrid.Default;

    /// <summary>How much of each froxel's last value carries into the next frame, in [0, 0.98].</summary>
    /// <remarks>Cells sample a different point inside themselves every frame, and the blend averages
    /// those samples, hiding the grid's low resolution. Zero samples cell centres with no history.
    /// Higher values smooth more and let lighting changes trail for longer.</remarks>
    public float TemporalBlend { get; set; } = 0.9f;
}

/// <summary>How fog is integrated along camera rays.</summary>
public enum PbrFogIntegration
{
    /// <summary>A compute pass lights a camera-aligned grid spanning StartDistance..MaxDistance, a
    /// second accumulates it front to back, and each pixel reads it once: the cost follows the grid,
    /// not the resolution.</summary>
    Froxels,

    /// <summary>Each pixel marches <see cref="PbrFog.Steps"/> samples to the surface it sees: exact
    /// box clipping and per-pixel shadows, at a cost that grows with resolution.</summary>
    RayMarch,
}

/// <summary>Cells of the froxel grid: columns across the screen, rows down it and slices in depth.</summary>
public readonly record struct PbrFroxelGrid(int Width, int Height, int Depth)
{
    /// <summary>160×90×64, a 16:9 screen in 64 depth slices.</summary>
    public static PbrFroxelGrid Default => new(160, 90, 64);
}

/// <summary>An additive local fog density in a transformed unit box, from -0.5 to +0.5 on each axis.</summary>
/// <remarks>A frame's fog holds the first volumes of <see cref="PbrScene.FogVolumes"/> up to
/// <see cref="PbrRenderer.FogVolumeBudget"/>; the rest are counted in <see cref="PbrRenderer.LastDroppedFogVolumes"/>.</remarks>
public sealed record PbrFogVolume
{
    /// <summary>The most volumes any frame's fog holds, whatever its <see cref="PbrRenderer.FogVolumeBudget"/>. No
    /// table or buffer is sized by it.</summary>
    public const int MaxPerScene = 1024;

    public Matrix4x4 Transform { get; set; } = Matrix4x4.Identity;
    public float Density { get; set; } = 0.2f;
    public Vector3 Albedo { get; set; } = Vector3.One;
}

/// <summary>Reference equations for extinction and anisotropic volume scattering.</summary>
public static class FogMath
{
    public static float Transmittance(float density, float distance) =>
        MathF.Exp(-MathF.Max(density, 0f) * MathF.Max(distance, 0f));

    public static float HenyeyGreenstein(float cosine, float anisotropy)
    {
        var g = Math.Clamp(anisotropy, -0.95f, 0.95f);
        var denominator = 1f + g * g - 2f * g * Math.Clamp(cosine, -1f, 1f);
        return (1f - g * g) / (4f * MathF.PI * MathF.Pow(denominator, 1.5f));
    }
}
