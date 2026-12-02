using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>A null-terminated UTF-8 string array in native memory, for the name lists device creation passes.</summary>
internal sealed unsafe class NativeStrings : IDisposable
{
    private readonly byte** _pointers;

    public NativeStrings(IReadOnlyList<string> strings)
    {
        Count = (uint)strings.Count;
        _pointers = (byte**)NativeMemory.AllocZeroed((nuint)Math.Max(1, strings.Count), (nuint)sizeof(byte*));
        for (var i = 0; i < strings.Count; i++) _pointers[i] = Allocate(strings[i]);
    }

    public uint Count { get; }

    public byte** Pointers => _pointers;

    /// <summary>A null-terminated UTF-8 copy the caller frees with <see cref="NativeMemory.Free"/>.</summary>
    public static byte* Allocate(string text)
    {
        var length = Encoding.UTF8.GetByteCount(text);
        var bytes = (byte*)NativeMemory.Alloc((nuint)length + 1);
        Encoding.UTF8.GetBytes(text, new Span<byte>(bytes, length));
        bytes[length] = 0;
        return bytes;
    }

    public static string Read(byte* text) => Marshal.PtrToStringUTF8((nint)text) ?? string.Empty;

    public void Dispose()
    {
        for (var i = 0; i < (int)Count; i++) NativeMemory.Free(_pointers[i]);
        NativeMemory.Free(_pointers);
    }
}
