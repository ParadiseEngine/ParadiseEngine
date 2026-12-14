using System.Numerics;

namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary>What <see cref="StressScene.Build"/> made: the scene, its skinned characters, and the bytes its geometry holds.</summary>
internal sealed record StressSceneContent(PbrScene Scene, Characters? Characters, (long Vertices, long Indices) GeometryBytes);

/// <summary>The skinned characters of the stress scene, each swaying with a phase of its own, so every frame
/// uploads a new pose for each of them as a game's animation would.</summary>
internal sealed class Characters(PbrInstance[] instances)
{
    private readonly Matrix4x4[] _palette = new Matrix4x4[StressScene.CharacterJoints];

    public int Count => instances.Length;

    public void Pose(PbrRenderer pbr, float seconds)
    {
        for (var c = 0; c < instances.Length; c++)
        {
            var bend = 0.02f * MathF.Sin(seconds * 2.3f + c * 0.37f);
            var twist = 0.015f * MathF.Cos(seconds * 1.7f + c * 0.61f);
            var parent = Matrix4x4.Identity;
            for (var j = 0; j < _palette.Length; j++)
            {
                var pivot = new Vector3(0f, j * StressScene.CharacterHeight / (_palette.Length - 1), 0f);
                // Row vectors: the joint's own bend about its rest pivot, then its parent's.
                parent = Matrix4x4.CreateRotationZ(bend, pivot) * Matrix4x4.CreateRotationX(twist, pivot) * parent;
                _palette[j] = parent;
            }
            pbr.SetJointPalette(instances[c].JointOffset, _palette);
        }
    }
}
