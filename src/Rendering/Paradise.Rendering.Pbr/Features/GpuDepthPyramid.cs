using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>The hierarchical depth the GPU-driven path's second occlusion phase tests against.</summary>
/// <remarks>Level 0 holds the farthest depth of each 8-pixel tile of the frame's depth, as
/// <c>occlusionDepth.slang</c> reduces it; every further level keeps the farthest of 2x2 texels below
/// it, down to one texel. The levels lie end to end in one buffer of floats.</remarks>
internal sealed class GpuDepthPyramid : IDisposable, IEngineProgramUser
{
    private const string TileProgram = "Shaders.occlusionDepth";
    private const string LevelProgram = "Shaders.gpuDepthPyramid";

    [StructLayout(LayoutKind.Sequential)]
    private struct TileUniformsGpu
    {
        public Vector4 Screen;
        public Vector4 Counts;
    }

    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private struct LevelGpu
    {
        public uint SourceOffset;
        public uint SourceWidth;
        public uint SourceHeight;
        private readonly uint _padding0;
        public uint TargetOffset;
        public uint TargetWidth;
        public uint TargetHeight;
    }

    private readonly IRenderer _renderer;
    private readonly BindGroupLayoutDesc _tileGroup;
    private readonly BindGroupLayoutDesc _levelGroup;
    private ComputePipelineHandle _tiles;
    private ComputePipelineHandle _level;
    private readonly BufferHandle _tileUniforms;
    private readonly uint _levelStride;
    private BufferHandle _levelUniforms;
    private BindGroupHandle[] _levelGroups = [];
    private LevelGpu[] _levels = [];
    private uint _width;
    private uint _height;

    public GpuDepthPyramid(IRenderer renderer, EnginePrograms shaders)
    {
        _renderer = renderer;
        var tiles = shaders.Load(TileProgram);
        var tileUniforms = default(TileUniformsGpu);
        ShaderMirror.Uniform(tiles, "occlusion", ref tileUniforms)
            .Field("screen", ref tileUniforms.Screen)
            .Field("counts", ref tileUniforms.Counts)
            .End();
        var level = shaders.Load(LevelProgram);
        var levelUniforms = default(LevelGpu);
        ShaderMirror.Uniform(level, "level", ref levelUniforms)
            .Field("source", ref levelUniforms.SourceOffset, trailingPadding: 12)
            .Field("target", ref levelUniforms.TargetOffset, trailingPadding: 12)
            .End();
        _tileGroup = ShaderPrograms.FindGroup(tiles, 0);
        _levelGroup = ShaderPrograms.FindGroup(level, 0);
        _tiles = renderer.CreateComputePipeline(tiles, "reduceDepth");
        _level = renderer.CreateComputePipeline(level, "reduceLevel");
        _tileUniforms = renderer.CreateBuffer(new BufferDesc("PbrGpuDepthTileUniforms",
            (ulong)Unsafe.SizeOf<TileUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        _levelStride = Math.Max(renderer.UniformBufferOffsetAlignment, (uint)Unsafe.SizeOf<LevelGpu>());
    }

    public void ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name == TileProgram)
        {
            _renderer.DestroyComputePipeline(_tiles);
            _tiles = _renderer.CreateComputePipeline(program, "reduceDepth");
        }
        else if (name == LevelProgram)
        {
            _renderer.DestroyComputePipeline(_level);
            _level = _renderer.CreateComputePipeline(program, "reduceLevel");
        }
    }

    public BufferHandle Buffer { get; private set; }
    public ulong Bytes { get; private set; }

    /// <summary>Level 0's texels across and down: one per 8-pixel tile.</summary>
    public uint TilesX { get; private set; }
    public uint TilesY { get; private set; }

    public int LevelCount { get; private set; }

    /// <summary>Lays the pyramid out for a frame of this size; a new size replaces the buffer.</summary>
    public void Ensure(uint width, uint height)
    {
        if (Buffer.IsValid && width == _width && height == _height) return;
        DestroySized();
        _width = width;
        _height = height;
        TilesX = (width + Visibility.TileSize - 1) / Visibility.TileSize;
        TilesY = (height + Visibility.TileSize - 1) / Visibility.TileSize;
        var levels = new List<LevelGpu>();
        uint offset = 0, levelWidth = TilesX, levelHeight = TilesY;
        while (true)
        {
            var size = levelWidth * levelHeight;
            if (levelWidth == 1 && levelHeight == 1) { offset += size; break; }
            var next = new LevelGpu
            {
                SourceOffset = offset, SourceWidth = levelWidth, SourceHeight = levelHeight,
                TargetOffset = offset + size, TargetWidth = (levelWidth + 1) / 2, TargetHeight = (levelHeight + 1) / 2,
            };
            levels.Add(next);
            offset += size;
            levelWidth = next.TargetWidth;
            levelHeight = next.TargetHeight;
        }
        _levels = [.. levels];
        LevelCount = _levels.Length + 1;
        Bytes = (ulong)offset * sizeof(float);
        Buffer = _renderer.CreateBuffer(new BufferDesc("PbrGpuDepthPyramid", Bytes, BufferUsage.Storage | BufferUsage.CopySrc));
        var tileUniforms = new TileUniformsGpu { Screen = new Vector4(width, height, TilesX, TilesY) };
        _renderer.UpdateBuffer<TileUniformsGpu>(_tileUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref tileUniforms, 1));
        if (_levels.Length == 0) return;
        var staging = new byte[_levels.Length * _levelStride];
        for (var i = 0; i < _levels.Length; i++) MemoryMarshal.Write(staging.AsSpan(i * (int)_levelStride), in _levels[i]);
        _levelUniforms = _renderer.CreateBufferWithData<byte>(new BufferDesc("PbrGpuDepthPyramidLevels", 0, BufferUsage.Uniform), staging);
        _levelGroups = new BindGroupHandle[_levels.Length];
        for (var i = 0; i < _levels.Length; i++)
            _levelGroups[i] = _renderer.CreateBindGroup(new BindGroupDesc("PbrGpuDepthPyramidLevel", _levelGroup, new[]
            {
                BindGroupEntryDesc.ForBuffer(0, _levelUniforms, (ulong)i * _levelStride, (ulong)Unsafe.SizeOf<LevelGpu>()),
                BindGroupEntryDesc.ForBuffer(1, Buffer, 0, Bytes),
            }));
    }

    /// <summary>Declares the compute pass that builds the pyramid from <paramref name="depth"/> into <paramref name="pyramid"/>.</summary>
    public void Declare(FrameGraph graph, GraphTexture depth, GraphBuffer pyramid, RenderPassEvent when, int offset) =>
        graph.AddComputePass("GpuDriven.DepthPyramid", when, offset)
            .BindGroup(0, "PbrGpuDepthTiles", _tileGroup,
            [
                GraphBinding.Buffer(0, _tileUniforms, 0, (ulong)Unsafe.SizeOf<TileUniformsGpu>()),
                GraphBinding.Texture(1, depth),
                GraphBinding.TrackedBuffer(2, pyramid, 0, Bytes, write: true),
            ])
            .Record(this, Record);

    private static void Record(GpuDepthPyramid self, ref PassRecording pass, int _)
    {
        ref var encoder = ref pass.Encoder;
        encoder.SetComputePipeline(self._tiles);
        pass.SetBindGroup(0);
        encoder.Dispatch(new DispatchCommand((self.TilesX * self.TilesY + 63) / 64, 1, 1));
        if (self._levels.Length == 0) return;
        encoder.SetComputePipeline(self._level);
        for (var i = 0; i < self._levels.Length; i++)
        {
            ref readonly var level = ref self._levels[i];
            encoder.SetBindGroup(0, self._levelGroups[i]);
            encoder.Dispatch(new DispatchCommand((level.TargetWidth + 7) / 8, (level.TargetHeight + 7) / 8, 1));
        }
    }

    private void DestroySized()
    {
        foreach (var group in _levelGroups)
            if (group.IsValid) _renderer.DestroyBindGroup(group);
        _levelGroups = [];
        if (_levelUniforms.IsValid) _renderer.DestroyBuffer(_levelUniforms);
        if (Buffer.IsValid) _renderer.DestroyBuffer(Buffer);
        _levelUniforms = default;
        Buffer = default;
    }

    public void Dispose()
    {
        DestroySized();
        _renderer.DestroyComputePipeline(_tiles);
        _renderer.DestroyComputePipeline(_level);
        _renderer.DestroyBuffer(_tileUniforms);
    }
}
