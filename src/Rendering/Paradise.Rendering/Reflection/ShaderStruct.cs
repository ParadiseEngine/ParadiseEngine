using System.Runtime.CompilerServices;

namespace Paradise.Rendering;

/// <summary>A struct the build generated from a shader's (<c>SlangShaderStructs</c>), with the layout it was generated from.</summary>
public interface IShaderStruct
{
    /// <summary>The shader struct's fields at the offsets Slang reflected, in the shader's order.</summary>
    static abstract UniformFieldDesc[] ShaderFields { get; }
}

/// <summary>Checks that a program's buffer holds the generated struct the CPU fills it with.</summary>
/// <remarks>A generated struct cannot disagree with the shader it came from. What can is the buffer it is written to, and a
/// program compiled from other sources than the struct: a game's material shader, or one built against an older engine.
/// A struct written by hand is checked field by field with <see cref="ShaderMirror"/>.</remarks>
public static class ShaderStruct
{
    /// <summary>Checks that the constant buffer <paramref name="blockName"/> is laid out as <typeparamref name="T"/>.</summary>
    /// <exception cref="InvalidOperationException">The program reflects no such block, or lays it out otherwise.</exception>
    public static void VerifyUniform<T>(ShaderProgramDesc program, string blockName)
        where T : unmanaged, IShaderStruct
    {
        ArgumentNullException.ThrowIfNull(program);
        foreach (var block in program.UniformBlocks)
        {
            if (!string.Equals(block.Name, blockName, StringComparison.Ordinal)) continue;
            Verify<T>($"Uniform block '{blockName}'", block.Fields, block.SizeBytes);
            return;
        }

        throw new InvalidOperationException($"The program reflects no uniform block named '{blockName}'.");
    }

    /// <summary>Checks that an element of the structured buffer <paramref name="bufferName"/> is laid out as <typeparamref name="T"/>.</summary>
    /// <exception cref="InvalidOperationException">The program reflects no such buffer of structs, or lays its element out otherwise.</exception>
    public static void VerifyStorage<T>(ShaderProgramDesc program, string bufferName)
        where T : unmanaged, IShaderStruct
    {
        ArgumentNullException.ThrowIfNull(program);
        foreach (var block in program.StorageBlocks)
        {
            if (!string.Equals(block.Name, bufferName, StringComparison.Ordinal)) continue;
            Verify<T>($"Storage buffer '{bufferName}'", block.Fields, block.ElementStride);
            return;
        }

        throw new InvalidOperationException(
            $"The program reflects no structured buffer named '{bufferName}' whose element is a struct with a derivable layout.");
    }

    private static void Verify<T>(string what, UniformFieldDesc[] reflected, uint reflectedSize)
        where T : unmanaged, IShaderStruct
    {
        var expected = T.ShaderFields;
        for (var i = 0; i < Math.Max(expected.Length, reflected.Length); i++)
        {
            var ours = i < expected.Length ? expected[i] : null;
            var theirs = i < reflected.Length ? reflected[i] : null;
            if (ours != theirs)
                throw new InvalidOperationException(
                    $"{what} field {i}: {typeof(T).Name} holds {Describe(ours)} but the shader reflects {Describe(theirs)}.");
        }

        var size = (uint)Unsafe.SizeOf<T>();
        if (size != reflectedSize)
            throw new InvalidOperationException($"{what}: {typeof(T).Name} is {size} bytes but the shader reflects {reflectedSize}.");
    }

    private static string Describe(UniformFieldDesc? field) =>
        field is null ? "no such field" : $"'{field.Name}'@{field.Offset}+{field.Size}";
}
