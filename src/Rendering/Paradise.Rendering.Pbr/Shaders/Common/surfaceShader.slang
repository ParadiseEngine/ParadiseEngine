// The surface-shader contract (#555). A surface shader is one file that includes this header and
// defines its surface:
//
//     #include "Common/surfaceShader.slang"
//
//     void surface(SurfaceInput input, inout PbrSurface s)
//     {
//         s.emissive += burn(input.worldPos);
//         s.baseColor.a *= dissolve(input.texcoord);
//     }
//
// s arrives as the stock surface (resolvePbrSurfaceUnmasked) and leaves to the stock lighting. Its
// base colour's alpha is the opacity: a PbrAlphaMode.Mask material is cut out where it falls below
// the material's cutoff, in every pass, and a Blend material blends by it.
//
// Optionally, a vertex hook, run on every vertex of every pass before the transform:
//
//     void displace(inout SurfaceVertex v)
//     {
//         v.position.y += wave(v.position.xz, v.time);
//     }
//
// It works in object space, after skinning, and may turn the normal and tangent too.
//
// The game writes no entry point, pass or instancing code: a SlangSurfaceShader item compiles the
// file into every pass's program (the templates under Surface/), and
// PbrRenderer.RegisterSurfaceShader(PbrSurfaceShader.Load(...)) registers them. The surface's own
// bindings are group-2 bindings from 7 up (MaterialResourceCache.StandardMaterialEntryCount), as
// for a whole program. In the depth, shadow and motion passes a surface and its vertex hook may
// read the material (group 2), `frame` and their inputs, not the lighting bindings.
#ifndef PARADISE_SURFACE_SHADER_SLANG
#define PARADISE_SURFACE_SHADER_SLANG

#include "pbrCore.slang"

/// What a surface sees of its fragment: interpolated world position, normal and tangent, texture
/// coordinates, object-space position and the face it is on.
typealias SurfaceInput = FragmentInput;

/// One vertex as the hook sees it, in object space. Fields are added with defaults, never removed.
struct SurfaceVertex
{
    float3 position;
    float3 normal;
    float4 tangent; // xyz direction, w bitangent sign
    float2 texcoord;
    /// The seconds (frame.time.x) of the frame the vertex is placed for: the previous frame's when
    /// motion vectors place it where it was.
    float time;
};

#endif // PARADISE_SURFACE_SHADER_SLANG
