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
// And, optionally, what it knows of its own past, for temporal antialiasing and the temporal upscaler:
//
//     void reproject(SurfaceInput input, inout SurfaceHistory history)
//     {
//         history.previousTexcoord += speed * (frame.time.x - history.previousTime); // a sign that scrolls
//         history.reactivity = flickers(input.texcoord) ? 1.0 : 0.0;                 // and a lamp on it that flickers
//     }
//
// It runs in a pass of its own, for this surface's pixels alone, and never in the main pass.
//
// The game writes no entry point, pass or instancing code: a SlangSurfaceShader item compiles the
// file into every pass's program (the templates under Surface/), and
// PbrRenderer.RegisterSurfaceShader(PbrSurfaceShader.Load(...)) registers them. The surface's own
// bindings are group-2 bindings from 7 up (MaterialResourceCache.StandardMaterialEntryCount), as
// for a whole program. In the depth, shadow and motion passes a surface and its hooks may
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

/// What a surface knows of the previous frame at one of its fragments, which a reproject hook may change. Fields are added
/// with defaults, never removed.
struct SurfaceHistory
{
    /// How little of earlier frames belongs to what is shown here: 0 keeps the history, 1 shows this frame alone. Starts at the
    /// material's (PbrHistory.Reactivity).
    float reactivity;
    /// The mesh's texture coordinate at which the previous frame showed what this fragment shows. Starts at the fragment's own, or
    /// where the material's texture shift had it.
    float2 previousTexcoord;
    /// The same as a place in the world, for a pattern that is laid out there; use one of the two. The surface is taken where it is
    /// now: its own motion is known. Starts at the fragment's.
    float3 previousWorldPos;
    /// The seconds (frame.time.x) of the previous frame.
    float previousTime;
};

#endif // PARADISE_SURFACE_SHADER_SLANG
