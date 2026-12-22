using System.Runtime.InteropServices;

namespace Paradise.Rendering;

/// <summary>A shader's <c>int2</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public record struct Int2(int X, int Y);

/// <summary>A shader's <c>int3</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public record struct Int3(int X, int Y, int Z);

/// <summary>A shader's <c>int4</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public record struct Int4(int X, int Y, int Z, int W);

/// <summary>A shader's <c>uint2</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public record struct UInt2(uint X, uint Y);

/// <summary>A shader's <c>uint3</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public record struct UInt3(uint X, uint Y, uint Z);

/// <summary>A shader's <c>uint4</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public record struct UInt4(uint X, uint Y, uint Z, uint W);
