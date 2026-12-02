using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Gives Slang's SPIR-V the vertex and instance index semantics its WGSL has, and the non-uniform
/// descriptor decorations drivers need.</summary>
/// <remarks>WGSL's <c>instance_index</c> and <c>vertex_index</c> include the draw's first instance and base vertex,
/// and the engine's shaders rely on it: GPU-driven groups index their slice of the visible list through
/// <c>SV_InstanceID</c>. For SPIR-V, Slang gives them Direct3D's meaning instead, subtracting the
/// <c>BaseInstance</c> and <c>BaseVertex</c> built-ins. This turns those two inputs into private variables that
/// hold zero, so the subtraction leaves Vulkan's <c>InstanceIndex</c> and <c>VertexIndex</c>, which match WGSL,
/// and drops the <c>DrawParameters</c> capability when nothing else needs it.
/// <para>For <c>NonUniformResourceIndex</c>, Slang decorates the access chain into a descriptor array but not the
/// descriptor loaded through it, which is the operand Vulkan requires the decoration on: a driver that honours
/// the rule to the letter (lavapipe does) reads every lane's descriptor from one lane. The decoration is carried
/// to the loads, copies and sampled images made from a decorated object.</para></remarks>
internal static class SpirvPatcher
{
    private const uint Magic = 0x07230203;
    private const ushort OpCapability = 17;
    private const ushort OpExtension = 10;
    private const ushort OpTypePointer = 32;
    private const ushort OpConstantNull = 46;
    private const ushort OpVariable = 59;
    private const ushort OpDecorate = 71;
    private const ushort OpLoad = 61;
    private const ushort OpCopyObject = 83;
    private const ushort OpSampledImage = 86;
    private const ushort OpImage = 100;
    private const uint DecorationNonUniform = 5300;
    private const uint DecorationBuiltIn = 11;
    private const uint BuiltInBaseVertex = 4424;
    private const uint BuiltInBaseInstance = 4425;
    private const uint BuiltInDrawIndex = 4426;
    private const uint CapabilityDrawParameters = 4427;
    private const uint StorageInput = 1;
    private const uint StoragePrivate = 6;

    /// <summary>The patched module, or <paramref name="spirv"/> itself when it needs no change.</summary>
    public static ReadOnlyMemory<byte> Patch(ReadOnlyMemory<byte> spirv)
    {
        if (spirv.Length % 4 != 0 || spirv.Length < 20) throw new ArgumentException("SPIR-V must be whole words with a header.", nameof(spirv));
        if (MemoryMarshal.Cast<byte, uint>(spirv.Span)[0] != Magic) throw new ArgumentException("Not a little-endian SPIR-V module.", nameof(spirv));
        return PropagateNonUniform(ZeroDrawParameters(spirv));
    }

    /// <summary>Carries <c>NonUniform</c> from each decorated object to what is loaded, copied or sampled through it.</summary>
    private static ReadOnlyMemory<byte> PropagateNonUniform(ReadOnlyMemory<byte> spirv)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv.Span);
        var nonUniform = new HashSet<uint>();
        var firstDecoration = -1;
        for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
        {
            if ((ushort)words[i] != OpDecorate || words[i] >> 16 < 3 || words[i + 2] != DecorationNonUniform) continue;
            nonUniform.Add(words[i + 1]);
            if (firstDecoration < 0) firstDecoration = i;
        }
        if (firstDecoration < 0) return spirv;

        var added = new List<uint>();
        bool changed;
        do
        {
            changed = false;
            for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
            {
                var op = (ushort)words[i];
                var count = words[i] >> 16;
                var decorated = op switch
                {
                    OpLoad or OpCopyObject or OpImage when count >= 4 => nonUniform.Contains(words[i + 3]),
                    OpSampledImage when count >= 5 => nonUniform.Contains(words[i + 3]) || nonUniform.Contains(words[i + 4]),
                    _ => false,
                };
                if (decorated && nonUniform.Add(words[i + 2]))
                {
                    added.Add(words[i + 2]);
                    changed = true;
                }
            }
        }
        while (changed);
        if (added.Count == 0) return spirv;

        var output = new uint[words.Length + added.Count * 3];
        words[..firstDecoration].CopyTo(output);
        var at = firstDecoration;
        foreach (var id in added)
        {
            output[at++] = (3u << 16) | OpDecorate;
            output[at++] = id;
            output[at++] = DecorationNonUniform;
        }
        words[firstDecoration..].CopyTo(output.AsSpan(at));
        return MemoryMarshal.AsBytes(output.AsSpan()).ToArray();
    }

    /// <summary>Replaces the <c>BaseVertex</c> and <c>BaseInstance</c> inputs with private zeros.</summary>
    private static ReadOnlyMemory<byte> ZeroDrawParameters(ReadOnlyMemory<byte> spirv)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv.Span);

        var targets = new HashSet<uint>();
        var drawIndex = false;
        for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
        {
            if ((ushort)words[i] != OpDecorate || words[i] >> 16 < 4 || words[i + 2] != DecorationBuiltIn) continue;
            if (words[i + 3] is BuiltInBaseVertex or BuiltInBaseInstance) targets.Add(words[i + 1]);
            else if (words[i + 3] == BuiltInDrawIndex) drawIndex = true;
        }
        if (targets.Count == 0) return spirv;

        // Pointer type of each target variable, and the pointee those pointers name.
        var variableType = new Dictionary<uint, uint>();
        var pointee = new Dictionary<uint, uint>();
        for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
        {
            var op = (ushort)words[i];
            if (op == OpVariable && targets.Contains(words[i + 2])) variableType[words[i + 2]] = words[i + 1];
            else if (op == OpTypePointer && words[i + 2] == StorageInput) pointee[words[i + 1]] = words[i + 3];
        }

        var bound = words[3];
        var privatePointer = new Dictionary<uint, uint>();
        var nullConstant = new Dictionary<uint, uint>();
        foreach (var inputPointer in variableType.Values)
        {
            if (privatePointer.ContainsKey(inputPointer)) continue;
            privatePointer[inputPointer] = bound++;
            nullConstant[inputPointer] = bound++;
        }

        var output = new List<uint>(words.Length + 8 * privatePointer.Count);
        for (var i = 0; i < 5; i++) output.Add(words[i]);
        output[3] = bound;
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            var op = (ushort)words[i];
            if (op == OpDecorate && count >= 4 && words[i + 2] == DecorationBuiltIn && targets.Contains(words[i + 1]))
            {
                i += count;
                continue;
            }
            if (op == OpCapability && words[i + 1] == CapabilityDrawParameters && !drawIndex)
            {
                i += count;
                continue;
            }
            if (op == OpExtension && !drawIndex && ExtensionName(words.Slice(i + 1, count - 1)) == "SPV_KHR_shader_draw_parameters")
            {
                i += count;
                continue;
            }
            if (op == OpVariable && targets.Contains(words[i + 2]))
            {
                var inputPointer = words[i + 1];
                output.Add((5u << 16) | OpVariable);
                output.Add(privatePointer[inputPointer]);
                output.Add(words[i + 2]);
                output.Add(StoragePrivate);
                output.Add(nullConstant[inputPointer]);
                i += count;
                continue;
            }
            for (var w = 0; w < count; w++) output.Add(words[i + w]);
            if (op == OpTypePointer && privatePointer.TryGetValue(words[i + 1], out var replacement))
            {
                output.Add((4u << 16) | OpTypePointer);
                output.Add(replacement);
                output.Add(StoragePrivate);
                output.Add(pointee[words[i + 1]]);
                output.Add((3u << 16) | OpConstantNull);
                output.Add(pointee[words[i + 1]]);
                output.Add(nullConstant[words[i + 1]]);
            }
            i += count;
        }

        return MemoryMarshal.AsBytes(output.ToArray().AsSpan()).ToArray();
    }

    private static string ExtensionName(ReadOnlySpan<uint> operands)
    {
        var bytes = MemoryMarshal.AsBytes(operands);
        var end = bytes.IndexOf((byte)0);
        return System.Text.Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }
}
