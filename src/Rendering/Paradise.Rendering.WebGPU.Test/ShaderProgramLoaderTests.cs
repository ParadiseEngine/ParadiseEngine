using System;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>Checks shader loading against build-generated reflection and explicit unsupported inputs.</summary>
/// <remarks>Slang.targets embeds triangle.slang's WGSL and reflection JSON in the test assembly.
/// The reflected vertex layout must preserve its float2 position, float3 color and 20-byte stride.</remarks>
public class ShaderProgramLoaderTests
{
    [Test]
    public async Task triangle_reflection_round_trips_to_expected_vertex_layout()
    {
        var assembly = typeof(ShaderProgramLoaderTests).Assembly;
        var program = ShaderProgramLoader.Load(assembly, "Shaders.triangle");

        // Two modules: vertex + fragment. The loader carries both in the program record so the
        // pipeline build can pick the right entry point per stage.
        await Assert.That(program.Modules.Length).IsEqualTo(2);

        ShaderModuleDesc? vs = null;
        ShaderModuleDesc? fs = null;
        foreach (var m in program.Modules)
        {
            if (m.Stage == ShaderStage.Vertex) vs = m;
            if (m.Stage == ShaderStage.Fragment) fs = m;
        }
        await Assert.That(vs).IsNotNull();
        await Assert.That(fs).IsNotNull();
        await Assert.That(vs!.EntryPoint).IsEqualTo("vs_main");
        await Assert.That(fs!.EntryPoint).IsEqualTo("fs_main");

        // Vertex layout MUST come from reflection — assert the shape that triangle.slang declares.
        await Assert.That(program.VertexBuffers.Length).IsEqualTo(1);
        var vb = program.VertexBuffers[0];
        await Assert.That(vb.StepMode).IsEqualTo(VertexStepMode.Vertex);
        await Assert.That(vb.Stride).IsEqualTo(20ul);  // float2 + float3 = 8 + 12

        await Assert.That(vb.Attributes.Length).IsEqualTo(2);
        await Assert.That(vb.Attributes[0].ShaderLocation).IsEqualTo(0u);
        await Assert.That(vb.Attributes[0].Format).IsEqualTo(VertexFormat.Float32x2);
        await Assert.That(vb.Attributes[0].Offset).IsEqualTo(0ul);
        await Assert.That(vb.Attributes[1].ShaderLocation).IsEqualTo(1u);
        await Assert.That(vb.Attributes[1].Format).IsEqualTo(VertexFormat.Float32x3);
        await Assert.That(vb.Attributes[1].Offset).IsEqualTo(8ul);
    }

    [Test]
    public async Task wgsl_module_source_is_non_empty()
    {
        var assembly = typeof(ShaderProgramLoaderTests).Assembly;
        var program = ShaderProgramLoader.Load(assembly, "Shaders.triangle");
        await Assert.That(program.Modules[0].Wgsl.Length).IsGreaterThan(0);
        await Assert.That(program.Modules[0].Wgsl).Contains("@vertex");
    }

    [Test]
    public async Task two_loads_produce_modules_with_identical_wgsl_and_distinct_records()
    {
        // Repeated loads must preserve the (WGSL, entry point, stage) content key so native shader
        // caching can reuse modules.
        var assembly = typeof(ShaderProgramLoaderTests).Assembly;
        var p1 = ShaderProgramLoader.Load(assembly, "Shaders.triangle");
        var p2 = ShaderProgramLoader.Load(assembly, "Shaders.triangle");
        await Assert.That(ReferenceEquals(p1, p2)).IsFalse();
        await Assert.That(p1.Modules.Length).IsEqualTo(p2.Modules.Length);
        for (var i = 0; i < p1.Modules.Length; i++)
        {
            await Assert.That(p1.Modules[i].Wgsl).IsEqualTo(p2.Modules[i].Wgsl);
            await Assert.That(p1.Modules[i].EntryPoint).IsEqualTo(p2.Modules[i].EntryPoint);
            await Assert.That(p1.Modules[i].Stage).IsEqualTo(p2.Modules[i].Stage);
        }
    }

    [Test]
    [Arguments("pushed", "pushConstantBuffer", "constantBuffer", null)]
    [Arguments("cubeTex", "descriptorTableSlot", "resource", "textureCube")]
    public async Task build_program_desc_rejects_unsupported_global_parameters(
        string name, string bindingKind, string typeKind, string? baseShape)
    {
        // Unsupported bindings and resource shapes must fail rather than disappear from the layout.
        var reflection = new SlangReflection(
            EntryPoints: Array.Empty<SlangEntryPoint>(),
            Parameters: new[]
            {
                new SlangParameter(
                    Name: name,
                    Binding: new SlangBinding(Kind: bindingKind, Index: 0, Count: null),
                    Type: new SlangTypeNode(Kind: typeKind, Name: null, Fields: null, ElementCount: null,
                        ElementType: null, ScalarType: null, BaseShape: baseShape),
                    SemanticName: null),
            });

        await Assert.That(() => ShaderProgramLoader.BuildProgramDesc("// no wgsl\n", reflection))
            .Throws<NotSupportedException>();
    }

    [Test]
    public async Task build_program_desc_maps_3d_textures_to_3d_sampled_and_storage_entries()
    {
        static SlangParameter Volume(string name, uint index, string? access, string? format) => new(
            Name: name,
            Binding: new SlangBinding(Kind: "descriptorTableSlot", Index: index, Count: null),
            Type: new SlangTypeNode(Kind: "resource", Name: null, Fields: null, ElementCount: null,
                ElementType: null, ScalarType: null, BaseShape: "texture3D", Access: access),
            SemanticName: null,
            Format: format);
        var reflection = new SlangReflection(
            EntryPoints: [new SlangEntryPoint(Name: "computeMain", Stage: "compute", Parameters: null)],
            Parameters: [Volume("history", 0, null, null), Volume("output", 1, "write", "rgba16f")]);

        var entries = ShaderProgramLoader.BuildProgramDesc("// no wgsl\n", reflection).Layout.Groups[0].Entries;

        await Assert.That(entries[0].Type).IsEqualTo(BindingResourceType.SampledTexture3D);
        await Assert.That(entries[1].Type).IsEqualTo(BindingResourceType.StorageTexture3D);
        await Assert.That(entries[1].StorageFormat).IsEqualTo(TextureFormat.Rgba16Float);
        await Assert.That(entries[1].Access).IsEqualTo(StorageTextureAccess.WriteOnly);
        await Assert.That(entries[1].Visibility).IsEqualTo(ShaderStage.Compute);
    }

    [Test]
    public async Task build_program_desc_accepts_varying_input_and_output()
    {
        // Sibling positive-case: an entry point whose parameters are pure varyingInput /
        // varyingOutput (the triangle shape) loads cleanly without tripping the binding guard.
        var reflection = new SlangReflection(EntryPoints: new[]
        {
            new SlangEntryPoint(
                Name: "vs_main",
                Stage: "vertex",
                Parameters: new[]
                {
                    new SlangParameter(
                        Name: "input",
                        Binding: new SlangBinding(Kind: "varyingInput", Index: 0, Count: 1),
                        Type: new SlangTypeNode(Kind: "struct", Name: "VsIn", Fields: Array.Empty<SlangField>(), ElementCount: null, ElementType: null, ScalarType: null),
                        SemanticName: null),
                    new SlangParameter(
                        Name: "output",
                        Binding: new SlangBinding(Kind: "varyingOutput", Index: 0, Count: 1),
                        Type: new SlangTypeNode(Kind: "struct", Name: "VsOut", Fields: Array.Empty<SlangField>(), ElementCount: null, ElementType: null, ScalarType: null),
                        SemanticName: null),
                }),
        });

        var program = ShaderProgramLoader.BuildProgramDesc("// no wgsl\n", reflection);
        await Assert.That(program.Modules.Length).IsEqualTo(1);
        await Assert.That(program.Layout.Groups.Length).IsEqualTo(0);
        await Assert.That(program.Layout.PushConstants.Length).IsEqualTo(0);
    }
}
