using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Test;

/// <summary>What <see cref="ShaderStruct"/> refuses: a buffer that does not hold the generated struct it is written with.</summary>
public class ShaderStructTests
{
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct Light : IShaderStruct
    {
        [FieldOffset(0)] public Vector4 Sphere;
        [FieldOffset(16)] public uint Slot;

        static UniformFieldDesc[] IShaderStruct.ShaderFields => [new("sphere", 0, 16), new("slot", 16, 4)];
    }

    private static readonly UniformFieldDesc[] s_fields = [new("sphere", 0, 16), new("slot", 16, 4)];

    private static ShaderProgramDesc Program(UniformFieldDesc[] fields, uint size = 32) => new([], new PipelineLayoutDesc([], []), [])
    {
        UniformBlocks = [new UniformBlockDesc("light", 0, 0, size, fields)],
        StorageBlocks = [new StorageBlockDesc("lights", 0, 1, size, fields)],
    };

    [Test]
    public async Task a_buffer_laid_out_as_the_struct_passes()
    {
        var program = Program(s_fields);
        await Assert.That(() => ShaderStruct.VerifyUniform<Light>(program, "light")).ThrowsNothing();
        await Assert.That(() => ShaderStruct.VerifyStorage<Light>(program, "lights")).ThrowsNothing();
    }

    [Test]
    public async Task a_field_that_moved_was_renamed_or_is_missing_is_named()
    {
        await Assert.That(() => ShaderStruct.VerifyUniform<Light>(Program([s_fields[0], new("slot", 20, 4)]), "light"))
            .Throws<InvalidOperationException>().WithMessageContaining("Uniform block 'light' field 1: Light holds 'slot'@16+4 but the shader reflects 'slot'@20+4");
        await Assert.That(() => ShaderStruct.VerifyStorage<Light>(Program([s_fields[0], new("bit", 16, 4)]), "lights"))
            .Throws<InvalidOperationException>().WithMessageContaining("Storage buffer 'lights' field 1");
        await Assert.That(() => ShaderStruct.VerifyUniform<Light>(Program([s_fields[0]]), "light"))
            .Throws<InvalidOperationException>().WithMessageContaining("the shader reflects no such field");
        await Assert.That(() => ShaderStruct.VerifyUniform<Light>(Program([.. s_fields, new("extra", 20, 4)]), "light"))
            .Throws<InvalidOperationException>().WithMessageContaining("Light holds no such field");
    }

    [Test]
    public async Task another_size_or_a_buffer_the_program_lacks_is_refused()
    {
        await Assert.That(() => ShaderStruct.VerifyStorage<Light>(Program(s_fields, size: 48), "lights"))
            .Throws<InvalidOperationException>().WithMessageContaining("Light is 32 bytes but the shader reflects 48");
        await Assert.That(() => ShaderStruct.VerifyUniform<Light>(Program(s_fields), "lights"))
            .Throws<InvalidOperationException>().WithMessageContaining("no uniform block named 'lights'");
        await Assert.That(() => ShaderStruct.VerifyStorage<Light>(Program(s_fields), "light"))
            .Throws<InvalidOperationException>().WithMessageContaining("no structured buffer named 'light'");
    }
}
