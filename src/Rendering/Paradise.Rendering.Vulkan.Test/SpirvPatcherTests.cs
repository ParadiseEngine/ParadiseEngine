using System.Runtime.InteropServices;
using Paradise.Rendering.Vulkan.Internal;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>The rewrites Slang's SPIR-V gets before a module is created, checked on the compiled fixtures.</summary>
public class SpirvPatcherTests
{
    private const ushort OpDecorate = 71;
    private const ushort OpLoad = 61;
    private const uint DecorationBuiltIn = 11;
    private const uint DecorationNonUniform = 5300;

    private static uint[] Words(ReadOnlyMemory<byte> spirv) => MemoryMarshal.Cast<byte, uint>(spirv.Span).ToArray();

    private static ReadOnlyMemory<byte> Spirv(string shader) => VulkanTest.Load(shader).Modules[0].Spirv!.Bytes;

    private static IEnumerable<(ushort Op, uint[] Operands)> Instructions(uint[] words)
    {
        for (var i = 5; i < words.Length; i += (int)(words[i] >> 16))
            yield return ((ushort)words[i], words[(i + 1)..(i + (int)(words[i] >> 16))]);
    }

    [Test]
    public async Task base_instance_and_base_vertex_become_zero()
    {
        var patched = Words(SpirvPatcher.Patch(Spirv("instancedColumns")));
        var builtIns = Instructions(patched).Where(i => i.Op == OpDecorate && i.Operands[1] == DecorationBuiltIn).Select(i => i.Operands[2]).ToList();
        await Assert.That(builtIns).DoesNotContain(4424u);
        await Assert.That(builtIns).DoesNotContain(4425u);
    }

    [Test]
    public async Task a_descriptor_loaded_through_a_non_uniform_index_is_non_uniform()
    {
        var original = Words(Spirv("bindless"));
        var patched = Words(SpirvPatcher.Patch(Spirv("bindless")));
        HashSet<uint> NonUniform(uint[] words) =>
            [.. Instructions(words).Where(i => i.Op == OpDecorate && i.Operands[1] == DecorationNonUniform).Select(i => i.Operands[0])];
        var before = NonUniform(original);
        var after = NonUniform(patched);
        var loads = Instructions(patched).Where(i => i.Op == OpLoad && before.Contains(i.Operands[2])).Select(i => i.Operands[1]).ToList();

        await Assert.That(loads).IsNotEmpty();
        foreach (var load in loads) await Assert.That(after).Contains(load);
        await Assert.That(after.IsSupersetOf(before)).IsTrue();
    }

    [Test]
    public async Task a_module_needing_neither_rewrite_is_returned_as_it_is()
    {
        var spirv = Spirv("subgroups");
        await Assert.That(SpirvPatcher.Patch(spirv).Equals(spirv)).IsTrue();
    }
}
