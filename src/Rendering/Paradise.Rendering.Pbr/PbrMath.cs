using System.Numerics;

namespace Paradise.Rendering.Pbr;

/// <summary>Camera and projection math using System.Numerics row-vector conventions.</summary>
/// <remarks>Coordinates are right-handed, Y-up and −Z-forward; matrices compose as world × view ×
/// projection. The projection factories use WebGPU's [0, 1] depth range, near at 0. The renderer
/// draws the camera with <see cref="ReverseDepth"/> applied, so its depth buffers hold 1 at the
/// near plane and 0 at the far plane. See PbrUniforms for the raw-byte upload convention.</remarks>
public static class PbrMath
{
    /// <summary>Maps clip z to w − z, which reverses device depth to 1 at near and 0 at far.</summary>
    public static Matrix4x4 ReverseZ { get; } = new(
        1f, 0f, 0f, 0f,
        0f, 1f, 0f, 0f,
        0f, 0f, -1f, 0f,
        0f, 0f, 1f, 1f);

    /// <summary>The reversed-Z form of a [0, 1] projection, as the renderer draws the camera.</summary>
    /// <remarks>Floating-point depth is densest near zero, which a perspective divide spends on
    /// distance once the far plane sits there, so distant coplanar-looking surfaces stop fighting.
    /// Use it with a depth buffer cleared to 0 and a Greater test.</remarks>
    public static Matrix4x4 ReverseDepth(in Matrix4x4 projection) => projection * ReverseZ;

    /// <summary>Right-handed perspective, depth [0,1]. <paramref name="fovYRadians"/> vertical.</summary>
    public static Matrix4x4 Perspective(float fovYRadians, float aspect, float near, float far) =>
        Matrix4x4.CreatePerspectiveFieldOfView(fovYRadians, aspect, near, far);

    /// <summary>Right-handed orthographic, depth [0,1]. <paramref name="verticalSize"/> is the
    /// FULL vertical extent in world units (Godot's OrthographicSize convention: total height).</summary>
    public static Matrix4x4 Orthographic(float verticalSize, float aspect, float near, float far) =>
        Matrix4x4.CreateOrthographic(verticalSize * aspect, verticalSize, near, far);

    public static Matrix4x4 LookAt(Vector3 eye, Vector3 target, Vector3 up) =>
        Matrix4x4.CreateLookAt(eye, target, up);

    /// <summary>Right-handed off-center orthographic projection (WebGPU clip-Z [0,1]) — used to fit
    /// a directional light's shadow frustum to an asymmetric scene box in light space.</summary>
    public static Matrix4x4 OrthographicOffCenter(float left, float right, float bottom, float top, float near, float far) =>
        Matrix4x4.CreateOrthographicOffCenter(left, right, bottom, top, near, far);

    public static Matrix4x4 ViewProjection(in Matrix4x4 view, in Matrix4x4 projection) =>
        view * projection;

    /// <summary>Builds the GPU normal matrix, falling back to the model when singular.</summary>
    /// <remarks>Numerics row-major bytes are read column-major by the shader; uploading
    /// transpose(inverse(model)) preserves the required inverse-transpose after that
    /// reinterpretation.</remarks>
    public static Matrix4x4 NormalMatrix(in Matrix4x4 model) =>
        Matrix4x4.Invert(model, out var inverse) ? Matrix4x4.Transpose(inverse) : model;

    /// <summary>Unproject a screen pixel to a world-space ray. <paramref name="screen"/> is in
    /// pixels with the origin at the TOP-LEFT (window convention); the viewport maps to NDC
    /// x∈[−1,1] right, y∈[−1,1] up.</summary>
    /// <remarks>Takes a [0, 1] projection with near at 0, as authored, not its
    /// <see cref="ReverseDepth"/> form.</remarks>
    public static bool TryScreenPointToRay(
        Vector2 screen, Vector2 viewportSize, in Matrix4x4 viewProjection,
        out Vector3 origin, out Vector3 direction)
    {
        origin = default;
        direction = default;
        if (viewportSize.X <= 0 || viewportSize.Y <= 0) return false;
        if (!Matrix4x4.Invert(viewProjection, out var inverse)) return false;

        var ndc = new Vector2(
            screen.X / viewportSize.X * 2f - 1f,
            1f - screen.Y / viewportSize.Y * 2f);

        var near = Vector4.Transform(new Vector4(ndc.X, ndc.Y, 0f, 1f), inverse);
        var far = Vector4.Transform(new Vector4(ndc.X, ndc.Y, 1f, 1f), inverse);
        if (MathF.Abs(near.W) < 1e-12f || MathF.Abs(far.W) < 1e-12f) return false;

        var nearPoint = new Vector3(near.X, near.Y, near.Z) / near.W;
        var farPoint = new Vector3(far.X, far.Y, far.Z) / far.W;
        var span = farPoint - nearPoint;
        var length = span.Length();
        if (length < 1e-12f) return false;

        origin = nearPoint;
        direction = span / length;
        return true;
    }
}
