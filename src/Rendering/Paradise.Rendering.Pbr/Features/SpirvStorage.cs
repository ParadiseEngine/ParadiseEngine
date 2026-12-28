using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

/// <summary>What a SPIR-V module says of a storage buffer that Slang's reflection does not.</summary>
internal static class SpirvStorage
{
    private const uint Magic = 0x07230203;
    private const int OpTypeRuntimeArray = 29;
    private const int OpTypeStruct = 30;
    private const int OpTypePointer = 32;
    private const int OpVariable = 59;
    private const int OpDecorate = 71;
    private const uint ArrayStride = 6;
    private const uint Binding = 33;
    private const uint DescriptorSet = 34;

    /// <summary>The stride of the elements of the structured buffer at <paramref name="set"/>, <paramref name="binding"/>:
    /// what the module indexes it by. Null where the module declares none there.</summary>
    /// <remarks>Slang's reflection gives each field's offset and no stride, and leaves out an offset a field was given with
    /// <c>[[vk::offset]]</c>, which the module's decorations hold.</remarks>
    public static uint? ElementStride(ReadOnlySpan<byte> spirv, uint set, uint binding)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirv);
        if (words.Length < 5 || words[0] != Magic) return null;
        var sets = new Dictionary<uint, uint>();
        var bindings = new Dictionary<uint, uint>();
        var strides = new Dictionary<uint, uint>();
        var variableTypes = new Dictionary<uint, uint>();
        var pointees = new Dictionary<uint, uint>();
        var firstMembers = new Dictionary<uint, uint>();
        var runtimeArrays = new HashSet<uint>();
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            if (count == 0 || i + count > words.Length) return null;
            var operands = words.Slice(i + 1, count - 1);
            switch ((int)(words[i] & 0xFFFF))
            {
                case OpDecorate when operands.Length >= 3 && operands[1] == DescriptorSet:
                    sets[operands[0]] = operands[2];
                    break;
                case OpDecorate when operands.Length >= 3 && operands[1] == Binding:
                    bindings[operands[0]] = operands[2];
                    break;
                case OpDecorate when operands.Length >= 3 && operands[1] == ArrayStride:
                    strides[operands[0]] = operands[2];
                    break;
                case OpTypeRuntimeArray when operands.Length >= 2:
                    runtimeArrays.Add(operands[0]);
                    break;
                case OpTypeStruct when operands.Length >= 2:
                    firstMembers[operands[0]] = operands[1];
                    break;
                case OpTypePointer when operands.Length >= 3:
                    pointees[operands[0]] = operands[2];
                    break;
                case OpVariable when operands.Length >= 3:
                    variableTypes[operands[1]] = operands[0];
                    break;
            }
            i += count;
        }

        foreach (var (variable, pointer) in variableTypes)
        {
            if (!sets.TryGetValue(variable, out var itsSet) || itsSet != set) continue;
            if (!bindings.TryGetValue(variable, out var itsBinding) || itsBinding != binding) continue;
            if (pointees.TryGetValue(pointer, out var block) && firstMembers.TryGetValue(block, out var elements)
                && runtimeArrays.Contains(elements) && strides.TryGetValue(elements, out var stride))
                return stride;
        }

        return null;
    }
}
