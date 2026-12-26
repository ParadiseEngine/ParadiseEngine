using System.Numerics;
using System.Text.Json;
using Paradise.Assets.Gltf.Json;

namespace Paradise.Assets.Gltf;

/// <summary>Decodes GLB triangle meshes, materials, node hierarchies, skins and LINEAR/STEP animation channels.</summary>
/// <remarks>
/// Sparse accessors, external geometry buffers and directly loaded data-URI images are unsupported.
/// Image reads require KTX2 payloads, embedded in the BIN chunk or supplied by an external resolver;
/// <see cref="ReadGeometry(ReadOnlyMemory{byte})"/> skips image payloads for source-asset cooking.
/// </remarks>
public static class GltfSceneReader
{
    /// <summary>Embedded-only: every image must live in the GLB's BIN chunk. External-URI images throw.</summary>
    public static GltfAsset Read(ReadOnlyMemory<byte> glb) => Read(glb, null);

    /// <summary>
    /// Reads a GLB, resolving external image URIs through <paramref name="externalImageResolver"/>.
    /// </summary>
    /// <remarks>
    /// The resolver receives a percent-decoded URI and controls path resolution and containment.
    /// A missing resolver rejects external images; resolved image bytes must be KTX2.
    /// </remarks>
    public static GltfAsset Read(ReadOnlyMemory<byte> glb, Func<string, byte[]>? externalImageResolver)
        => Read(glb, externalImageResolver, readImages: true, generateTangents: true);

    /// <summary>Everything but the images, which come back as empty entries: what the asset pipeline cooks from, where textures are documents of their own and the KTX2 contract does not apply to the source GLB.</summary>
    public static GltfAsset ReadGeometry(ReadOnlyMemory<byte> glb) => Read(glb, null, readImages: false, generateTangents: true);

    /// <summary><see cref="ReadGeometry(ReadOnlyMemory{byte})"/>, computing the tangents a primitive lacks or, for a caller that reads what the GLB holds and not its vertices, leaving them at their defaults.</summary>
    public static GltfAsset ReadGeometry(ReadOnlyMemory<byte> glb, bool generateTangents) =>
        Read(glb, null, readImages: false, generateTangents);

    private static GltfAsset Read(
        ReadOnlyMemory<byte> glb, Func<string, byte[]>? externalImageResolver, bool readImages, bool generateTangents)
    {
        var container = GlbContainer.Parse(glb);
        var root = JsonSerializer.Deserialize(container.Json.Span, GltfJsonContext.Default.GltfRoot)
            ?? throw new InvalidDataException("GLB JSON chunk deserialized to null.");
        var bin = container.Bin;

        var images = readImages
            ? ReadImages(root, bin, externalImageResolver)
            : Enumerable.Repeat(new GltfImageData([]), (root.Images ?? []).Length).ToArray();
        var materials = ReadMaterials(root);
        var meshes = ReadMeshes(root, bin, generateTangents);
        var instances = BakeInstances(root);
        var nodes = ReadNodeHierarchy(root);
        var skins = ReadSkins(root, bin);
        var animations = ReadAnimations(root, bin);

        return new GltfAsset(instances, meshes, materials, images, nodes, skins, animations);
    }

    // images

    private static GltfImageData[] ReadImages(GltfRoot root, ReadOnlyMemory<byte> bin, Func<string, byte[]>? externalImageResolver)
    {
        var srcImages = root.Images ?? [];
        var images = new GltfImageData[srcImages.Length];
        for (var i = 0; i < srcImages.Length; i++)
        {
            var src = srcImages[i];
            if (src.BufferView is not { } viewIndex)
            {
                images[i] = ReadExternalImage(i, src, externalImageResolver);
                continue;
            }

            var views = root.BufferViews
                ?? throw new InvalidDataException("glTF references a bufferView but declares none.");
            if ((uint)viewIndex >= (uint)views.Length)
                throw new InvalidDataException($"Image {i} bufferView {viewIndex} out of range.");
            var view = views[viewIndex];

            // Same embedded-buffer contract the accessor path enforces: an image bufferView
            // targeting an external buffer must throw, not silently slice the BIN chunk.
            var buffers = root.Buffers
                ?? throw new InvalidDataException($"Image {i} references buffer {view.Buffer} but glTF declares none.");
            if ((uint)view.Buffer >= (uint)buffers.Length)
                throw new InvalidDataException($"Image {i} buffer {view.Buffer} out of range ({buffers.Length} declared).");
            if (buffers[view.Buffer].Uri is not null)
                throw new NotSupportedException(
                    $"Image {i} lives in an external buffer ('{buffers[view.Buffer].Uri}') — the contract embeds " +
                    "everything in the GLB BIN chunk.");

            var offset = view.ByteOffset ?? 0;
            if (offset < 0 || view.ByteLength < 0 || offset + view.ByteLength > bin.Length)
                throw new InvalidDataException($"Image {i} bufferView exceeds the BIN chunk.");

            var bytes = bin.Slice(offset, view.ByteLength).ToArray();
            if (!IsKtx2(bytes))
            {
                // Magic sniff beats mimeType: the encode pass rewrites images in place and can
                // leave a stale mimeType, and the magic is what the decoder actually faces. The
                // contract is KTX2-only — PNG/JPEG here means the asset never went through it.
                throw new NotSupportedException(
                    $"Image {i} is {DescribeImageMagic(bytes)}, but the contract requires KTX2 for every " +
                    "texture (KHR_texture_basisu). Encode this GLB's textures with `ktx create` " +
                    "(GlbTextureWorkflows.ConvertEmbeddedTextures, or the asset build) before loading it.");
            }
            images[i] = new GltfImageData(bytes);
        }
        return images;
    }

    // An image with no bufferView is an external file URI (the external-KTX2 layout). Resolve it
    // via the caller-supplied resolver (which reads the sidecar relative to the GLB) and enforce
    // the same KTX2-only contract as the embedded path. data-URIs are out of scope.
    private static GltfImageData ReadExternalImage(int i, GltfImage src, Func<string, byte[]>? resolver)
    {
        if (src.Uri is not { } uri)
            throw new InvalidDataException($"Image {i} has neither a bufferView nor a uri.");
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException(
                $"Image {i} is a data-URI — only embedded bufferView images and external file URIs are supported.");
        if (resolver is null)
            throw new NotSupportedException(
                $"Image {i} has no bufferView (uri '{uri}') — external-URI images require an image resolver, " +
                "but this GLB is being read without one (embedded-only mode).");

        // glTF uris are percent-encoded per the spec (e.g. a space becomes %20) — decode before
        // handing off so the resolver sees the literal sidecar name, not the escaped form.
        var bytes = resolver(Uri.UnescapeDataString(uri));
        if (!IsKtx2(bytes))
            throw new NotSupportedException(
                $"External image {i} ('{uri}') is {DescribeImageMagic(bytes)}, but the contract requires KTX2 for " +
                "every texture (KHR_texture_basisu).");
        return new GltfImageData(bytes);
    }

    private static bool IsKtx2(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> ktx2Magic = [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];
        return bytes.Length >= ktx2Magic.Length && bytes[..ktx2Magic.Length].SequenceEqual(ktx2Magic);
    }

    private static string DescribeImageMagic(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == (byte)'P' && bytes[2] == (byte)'N' && bytes[3] == (byte)'G')
            return "PNG";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "JPEG";
        return "an unrecognized format";
    }

    // materials

    private static GltfMaterialData[] ReadMaterials(GltfRoot root)
    {
        var srcMaterials = root.Materials ?? [];
        var materials = new GltfMaterialData[srcMaterials.Length];
        for (var i = 0; i < srcMaterials.Length; i++)
        {
            var src = srcMaterials[i];
            var pbr = src.PbrMetallicRoughness;

            var baseColor = pbr?.BaseColorFactor is { Length: 4 } bc
                ? new Vector4(bc[0], bc[1], bc[2], bc[3])
                : Vector4.One;
            var emissive = src.EmissiveFactor is { Length: 3 } em
                ? new Vector3(em[0], em[1], em[2])
                : Vector3.Zero;

            var extensions = src.Extensions;
            materials[i] = new GltfMaterialData(
                Name: src.Name,
                BaseColorFactor: baseColor,
                MetallicFactor: pbr?.MetallicFactor ?? 1f,
                RoughnessFactor: pbr?.RoughnessFactor ?? 1f,
                EmissiveFactor: emissive,
                NormalScale: src.NormalTexture?.Scale ?? 1f,
                OcclusionStrength: src.OcclusionTexture?.Strength ?? 1f,
                TransmissionFactor: src.Extensions?.Transmission?.TransmissionFactor ?? 0f,
                AlphaMode: src.AlphaMode switch
                {
                    null or "OPAQUE" => GltfAlphaMode.Opaque,
                    "MASK" => GltfAlphaMode.Mask,
                    "BLEND" => GltfAlphaMode.Blend,
                    var other => throw new InvalidDataException($"Material {i} has unknown alphaMode '{other}'."),
                },
                AlphaCutoff: src.AlphaCutoff ?? 0.5f,
                DoubleSided: src.DoubleSided,
                BaseColorImage: ResolveImage(root, pbr?.BaseColorTexture?.Index),
                MetallicRoughnessImage: ResolveImage(root, pbr?.MetallicRoughnessTexture?.Index),
                NormalImage: ResolveImage(root, src.NormalTexture?.Index),
                OcclusionImage: ResolveImage(root, src.OcclusionTexture?.Index),
                EmissiveImage: ResolveImage(root, src.EmissiveTexture?.Index),
                BaseColorUvTransform: UvTransform(pbr?.BaseColorTexture?.Extensions))
            {
                MetallicRoughnessUvTransform = UvTransform(pbr?.MetallicRoughnessTexture?.Extensions),
                NormalUvTransform = UvTransform(src.NormalTexture?.Extensions),
                OcclusionUvTransform = UvTransform(src.OcclusionTexture?.Extensions),
                EmissiveUvTransform = UvTransform(src.EmissiveTexture?.Extensions),
                Clearcoat = extensions?.Clearcoat is { } clearcoat
                    ? new GltfClearcoat(clearcoat.ClearcoatFactor ?? 0f, clearcoat.ClearcoatRoughnessFactor ?? 0f,
                        clearcoat.ClearcoatNormalTexture?.Scale ?? 1f)
                    {
                        Texture = Use(clearcoat.ClearcoatTexture),
                        RoughnessTexture = Use(clearcoat.ClearcoatRoughnessTexture),
                        NormalTexture = UseAt(clearcoat.ClearcoatNormalTexture?.Index, clearcoat.ClearcoatNormalTexture?.Extensions),
                    }
                    : null,
                Sheen = extensions?.Sheen is { } sheen
                    ? new GltfSheen(Vector3Or(sheen.SheenColorFactor, Vector3.Zero), sheen.SheenRoughnessFactor ?? 0f)
                    {
                        ColorTexture = Use(sheen.SheenColorTexture),
                        RoughnessTexture = Use(sheen.SheenRoughnessTexture),
                    }
                    : null,
                Anisotropy = extensions?.Anisotropy is { } anisotropy
                    ? new GltfAnisotropy(anisotropy.AnisotropyStrength ?? 0f, anisotropy.AnisotropyRotation ?? 0f)
                    {
                        Texture = Use(anisotropy.AnisotropyTexture),
                    }
                    : null,
                Specular = extensions?.Specular is { } specular
                    ? new GltfSpecular(specular.SpecularFactor ?? 1f, Vector3Or(specular.SpecularColorFactor, Vector3.One))
                    {
                        Texture = Use(specular.SpecularTexture),
                        ColorTexture = Use(specular.SpecularColorTexture),
                    }
                    : null,
                Ior = extensions?.Ior is { } ior ? ior.Ior ?? 1.5f : null,
                Iridescence = extensions?.Iridescence is { } iridescence
                    ? new GltfIridescence(iridescence.IridescenceFactor ?? 0f, iridescence.IridescenceIor ?? 1.3f,
                        iridescence.IridescenceThicknessMinimum ?? 100f, iridescence.IridescenceThicknessMaximum ?? 400f)
                    {
                        Texture = Use(iridescence.IridescenceTexture),
                        ThicknessTexture = Use(iridescence.IridescenceThicknessTexture),
                    }
                    : null,
                DiffuseTransmission = extensions?.DiffuseTransmission is { } diffuseTransmission
                    ? new GltfDiffuseTransmission(diffuseTransmission.DiffuseTransmissionFactor ?? 0f,
                        Vector3Or(diffuseTransmission.DiffuseTransmissionColorFactor, Vector3.One))
                    {
                        Texture = Use(diffuseTransmission.DiffuseTransmissionTexture),
                        ColorTexture = Use(diffuseTransmission.DiffuseTransmissionColorTexture),
                    }
                    : null,
                TransmissionTexture = Use(extensions?.Transmission?.TransmissionTexture),
            };
        }
        return materials;

        GltfTextureUse? Use(GltfTextureRef? texture) => UseAt(texture?.Index, texture?.Extensions);

        GltfTextureUse? UseAt(int? texture, GltfTextureRefExtensions? extensions) =>
            texture is null ? null : new GltfTextureUse(ResolveImage(root, texture), UvTransform(extensions));
    }

    private static GltfUvTransform UvTransform(GltfTextureRefExtensions? extensions) =>
        extensions?.Transform is { } t
            ? new GltfUvTransform(
                t.Offset is { Length: 2 } o ? new Vector2(o[0], o[1]) : Vector2.Zero,
                t.Scale is { Length: 2 } s ? new Vector2(s[0], s[1]) : Vector2.One,
                t.Rotation ?? 0f)
            : GltfUvTransform.Identity;

    private static Vector3 Vector3Or(float[]? values, Vector3 fallback) =>
        values is { Length: 3 } v ? new Vector3(v[0], v[1], v[2]) : fallback;

    /// <summary>Texture index → image index, preferring the KHR_texture_basisu source (where
    /// the pipeline declares every KTX2 it writes) over the base source. −1 when absent.</summary>
    private static int ResolveImage(GltfRoot root, int? textureIndex)
    {
        if (textureIndex is not { } ti) return -1;
        var textures = root.Textures
            ?? throw new InvalidDataException("Material references a texture but glTF declares none.");
        if ((uint)ti >= (uint)textures.Length)
            throw new InvalidDataException($"Texture index {ti} out of range ({textures.Length} declared).");
        var texture = textures[ti];
        var image = texture.Extensions?.Basisu?.Source ?? texture.Source
            ?? throw new InvalidDataException($"Texture {ti} has neither a source nor a KHR_texture_basisu source.");

        var imageCount = root.Images?.Length ?? 0;
        if ((uint)image >= (uint)imageCount)
            throw new InvalidDataException($"Texture {ti} image {image} out of range ({imageCount} declared).");
        return image;
    }

    // meshes

    private static GltfMeshData[] ReadMeshes(GltfRoot root, ReadOnlyMemory<byte> bin, bool generateTangents)
    {
        var srcMeshes = root.Meshes ?? [];
        var meshes = new GltfMeshData[srcMeshes.Length];
        for (var m = 0; m < srcMeshes.Length; m++)
        {
            var srcPrimitives = srcMeshes[m].Primitives ?? [];
            var primitives = new GltfPrimitive[srcPrimitives.Length];
            for (var p = 0; p < srcPrimitives.Length; p++)
            {
                primitives[p] = ReadPrimitive(root, bin, srcPrimitives[p], m, p, generateTangents);
            }
            meshes[m] = new GltfMeshData(srcMeshes[m].Name, primitives);
        }
        return meshes;
    }

    private static GltfPrimitive ReadPrimitive(
        GltfRoot root, ReadOnlyMemory<byte> bin, GltfPrimitiveJson primitive, int meshIndex, int primitiveIndex,
        bool generateTangents)
    {
        const int TrianglesMode = 4;
        if ((primitive.Mode ?? TrianglesMode) != TrianglesMode)
            throw new NotSupportedException(
                $"Mesh {meshIndex} primitive {primitiveIndex} has mode {primitive.Mode} — only TRIANGLES (4) is supported.");

        var attributes = primitive.Attributes
            ?? throw new InvalidDataException($"Mesh {meshIndex} primitive {primitiveIndex} has no attributes.");
        if (!attributes.TryGetValue("POSITION", out var positionAccessor))
            throw new InvalidDataException($"Mesh {meshIndex} primitive {primitiveIndex} has no POSITION attribute.");

        // Allocation ordering matters: every accessor's byte range is validated against its
        // bufferView BEFORE any array is sized from its count — the raw JSON count is untrusted
        // metadata, and a tiny GLB declaring count=200000000 must fail the range check, not
        // trigger a multi-GB allocation. The validated count is bounded by the BIN chunk size.
        var count = AccessorReader.GetValidatedFloatCount(root, bin, positionAccessor, 3);
        var hasNormals = attributes.TryGetValue("NORMAL", out var normalAccessor);
        if (hasNormals)
            RequireMatchingCount(
                AccessorReader.GetValidatedFloatCount(root, bin, normalAccessor, 3),
                count, meshIndex, primitiveIndex, "NORMAL");
        var hasTexCoords = attributes.TryGetValue("TEXCOORD_0", out var uvAccessor);
        if (hasTexCoords)
            RequireMatchingCount(
                AccessorReader.GetValidatedFloatCount(root, bin, uvAccessor, 2),
                count, meshIndex, primitiveIndex, "TEXCOORD_0");
        var hasTangents = attributes.TryGetValue("TANGENT", out var tangentAccessor);
        if (hasTangents)
            RequireMatchingCount(
                AccessorReader.GetValidatedFloatCount(root, bin, tangentAccessor, 4),
                count, meshIndex, primitiveIndex, "TANGENT");

        var positions = new float[count * 3];
        AccessorReader.ReadFloats(root, bin, positionAccessor, 3, positions);

        var normals = new float[count * 3];
        if (hasNormals)
        {
            AccessorReader.ReadFloats(root, bin, normalAccessor, 3, normals);
        }

        var uvs = new float[count * 2];
        if (hasTexCoords)
        {
            AccessorReader.ReadFloats(root, bin, uvAccessor, 2, uvs);
        }

        var tangents = new float[count * 4];
        if (hasTangents)
        {
            AccessorReader.ReadFloats(root, bin, tangentAccessor, 4, tangents);
        }

        var isotropic = !hasTangents && IsAnisotropicWithoutNormalMap(root, primitive.Material);
        var vertices = new float[count * GltfPrimitive.FloatsPerVertex];
        for (var i = 0; i < count; i++)
        {
            var w = i * GltfPrimitive.FloatsPerVertex;
            vertices[w + 0] = positions[i * 3 + 0];
            vertices[w + 1] = positions[i * 3 + 1];
            vertices[w + 2] = positions[i * 3 + 2];
            if (hasNormals)
            {
                vertices[w + 3] = normals[i * 3 + 0];
                vertices[w + 4] = normals[i * 3 + 1];
                vertices[w + 5] = normals[i * 3 + 2];
            }
            else
            {
                vertices[w + 4] = 1f; // default +Y — flat-lit rather than black
            }
            vertices[w + 6] = uvs[i * 2 + 0];
            vertices[w + 7] = uvs[i * 2 + 1];
            if (hasTangents)
            {
                vertices[w + 8] = tangents[i * 4 + 0];
                vertices[w + 9] = tangents[i * 4 + 1];
                vertices[w + 10] = tangents[i * 4 + 2];
                vertices[w + 11] = tangents[i * 4 + 3];
            }
            else
            {
                // default +X tangent, +1 handedness: harmless without a normal map, but an anisotropic highlight would
                // follow it, so that surface gets none and draws isotropic. GltfTangents replaces both where it can.
                vertices[w + 8] = isotropic ? 0f : 1f;
                vertices[w + 11] = 1f;
            }
        }

        var indices = primitive.Indices is { } indexAccessor
            ? AccessorReader.ReadIndices(root, bin, indexAccessor)
            : BuildSequentialIndices(count);
        foreach (var index in indices)
        {
            if (index >= (uint)count)
                throw new InvalidDataException(
                    $"Mesh {meshIndex} primitive {primitiveIndex} index {index} exceeds vertex count {count}.");
        }

        // Skinned primitives carry a SEPARATE joints/weights stream (the base interleaved
        // layout is unchanged, so rigid uploads and the CPU skinner share it). JOINTS_0 is
        // raw (non-normalized) u8/u16 indices read as floats; WEIGHTS_0 is float or
        // normalized u8/u16.
        float[]? jointsWeights = null;
        if (attributes.TryGetValue("JOINTS_0", out var jointsAccessor) &&
            attributes.TryGetValue("WEIGHTS_0", out var weightsAccessor))
        {
            RequireMatchingCount(
                AccessorReader.GetValidatedFloatCount(root, bin, jointsAccessor, 4),
                count, meshIndex, primitiveIndex, "JOINTS_0");
            RequireMatchingCount(
                AccessorReader.GetValidatedFloatCount(root, bin, weightsAccessor, 4),
                count, meshIndex, primitiveIndex, "WEIGHTS_0");
            var joints = new float[count * 4];
            var weights = new float[count * 4];
            AccessorReader.ReadFloats(root, bin, jointsAccessor, 4, joints);
            AccessorReader.ReadFloats(root, bin, weightsAccessor, 4, weights);
            jointsWeights = new float[count * GltfPrimitive.SkinFloatsPerVertex];
            for (var i = 0; i < count; i++)
            {
                var w = i * GltfPrimitive.SkinFloatsPerVertex;
                jointsWeights[w + 0] = joints[i * 4 + 0];
                jointsWeights[w + 1] = joints[i * 4 + 1];
                jointsWeights[w + 2] = joints[i * 4 + 2];
                jointsWeights[w + 3] = joints[i * 4 + 3];
                jointsWeights[w + 4] = weights[i * 4 + 0];
                jointsWeights[w + 5] = weights[i * 4 + 1];
                jointsWeights[w + 6] = weights[i * 4 + 2];
                jointsWeights[w + 7] = weights[i * 4 + 3];
            }
        }

        // Without normals glTF has the primitive flat shaded, a normal per face, which this reader does not make:
        // it keeps the default normal and tangent.
        var generatesTangents = generateTangents && !hasTangents && hasNormals && hasTexCoords
            && ReadsTangents(root, primitive.Material);
        if (generatesTangents)
        {
            GltfTangents.Generate(ref vertices, indices, ref jointsWeights, new Vector4(isotropic ? 0f : 1f, 0f, 0f, 1f));
        }

        return new GltfPrimitive(
            vertices, indices, primitive.Material ?? -1, hasNormals, hasTexCoords, hasTangents,
            jointsWeights)
        {
            HasGeneratedTangents = generatesTangents,
        };
    }

    private static GltfMaterial? MaterialAt(GltfRoot root, int? materialIndex) =>
        materialIndex is { } index && root.Materials is { } materials && (uint)index < (uint)materials.Length
            ? materials[index]
            : null;

    private static bool IsAnisotropicWithoutNormalMap(GltfRoot root, int? materialIndex) =>
        MaterialAt(root, materialIndex) is { Extensions.Anisotropy: not null, NormalTexture: null };

    /// <summary>Whether the material shades in the tangent frame: a normal map, a clear coat normal map or anisotropy.</summary>
    private static bool ReadsTangents(GltfRoot root, int? materialIndex) =>
        MaterialAt(root, materialIndex) is { } material
        && (material.NormalTexture is not null
            || material.Extensions?.Anisotropy is not null
            || material.Extensions?.Clearcoat?.ClearcoatNormalTexture is not null);

    private static void RequireMatchingCount(
        int count, int expected, int meshIndex, int primitiveIndex, string attribute)
    {
        if (count != expected)
            throw new InvalidDataException(
                $"Mesh {meshIndex} primitive {primitiveIndex} attribute {attribute} has {count} elements " +
                $"but POSITION has {expected}.");
    }

    private static uint[] BuildSequentialIndices(int count)
    {
        var indices = new uint[count];
        for (var i = 0; i < indices.Length; i++) indices[i] = (uint)i;
        return indices;
    }

    // scene graph

    private static GltfMeshInstance[] BakeInstances(GltfRoot root)
    {
        var nodes = root.Nodes ?? [];
        var scenes = root.Scenes ?? [];
        if (scenes.Length == 0)
        {
            return [];
        }

        var sceneIndex = root.Scene ?? 0;
        if ((uint)sceneIndex >= (uint)scenes.Length)
            throw new InvalidDataException($"Default scene {sceneIndex} out of range ({scenes.Length} declared).");

        // Iterative traversal avoids stack overflow on deep valid trees. The node-count budget
        // bounds cyclic or repeated traversal, but does not prove that every child has one parent.
        var instances = new List<GltfMeshInstance>();
        var pending = new Stack<(int NodeIndex, Matrix4x4 ParentWorld)>();
        var sceneRoots = scenes[sceneIndex].Nodes ?? [];
        for (var i = sceneRoots.Length - 1; i >= 0; i--)
        {
            pending.Push((sceneRoots[i], Matrix4x4.Identity));
        }

        var visitBudget = nodes.Length;
        while (pending.Count > 0)
        {
            var (nodeIndex, parentWorld) = pending.Pop();
            if ((uint)nodeIndex >= (uint)nodes.Length)
                throw new InvalidDataException($"Node index {nodeIndex} out of range ({nodes.Length} declared).");
            if (visitBudget-- <= 0)
                throw new InvalidDataException(
                    "Scene visits more nodes than the glTF declares — the node graph has a cycle or a " +
                    "shared child, but glTF node graphs must be trees.");

            var node = nodes[nodeIndex];
            // Row-vector convention: world = local × parent. glTF's column-major matrix loads
            // byte-identically into System.Numerics' row-major storage (the classic transpose
            // duality), so no element shuffling happens anywhere.
            var world = LocalMatrix(node, nodeIndex) * parentWorld;

            if (node.Mesh is { } meshIndex)
            {
                var meshCount = root.Meshes?.Length ?? 0;
                if ((uint)meshIndex >= (uint)meshCount)
                    throw new InvalidDataException($"Node {nodeIndex} mesh {meshIndex} out of range ({meshCount} declared).");
                instances.Add(new GltfMeshInstance(meshIndex, world, node.Name, nodeIndex, node.Skin ?? -1));
            }

            var children = node.Children ?? [];
            for (var i = children.Length - 1; i >= 0; i--)
            {
                pending.Push((children[i], world)); // reversed push keeps document order
            }
        }
        return instances.ToArray();
    }

    // animation data

    /// <summary>Reads rest-pose TRS for every node, decomposing matrix-form transforms when possible.</summary>
    /// <remarks>A failed decomposition preserves translation and falls back to identity rotation and unit scale.</remarks>
    private static GltfNodeData[] ReadNodeHierarchy(GltfRoot root)
    {
        var nodes = root.Nodes ?? [];
        var parents = new int[nodes.Length];
        Array.Fill(parents, -1);
        for (var i = 0; i < nodes.Length; i++)
        {
            foreach (var child in nodes[i].Children ?? [])
            {
                if ((uint)child < (uint)parents.Length) parents[child] = i;
            }
        }

        var result = new GltfNodeData[nodes.Length];
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            Vector3 translation;
            Quaternion rotation;
            Vector3 scale;
            if (node.Matrix is { Length: 16 })
            {
                var m = LocalMatrix(node, i);
                if (!Matrix4x4.Decompose(m, out scale, out rotation, out translation))
                {
                    translation = m.Translation;
                    rotation = Quaternion.Identity;
                    scale = Vector3.One;
                }
            }
            else
            {
                translation = node.Translation is { Length: 3 } t ? new Vector3(t[0], t[1], t[2]) : Vector3.Zero;
                rotation = node.Rotation is { Length: 4 } r ? new Quaternion(r[0], r[1], r[2], r[3]) : Quaternion.Identity;
                scale = node.Scale is { Length: 3 } sc ? new Vector3(sc[0], sc[1], sc[2]) : Vector3.One;
            }
            result[i] = new GltfNodeData(node.Name, parents[i], translation, rotation, scale);
        }
        return result;
    }

    private static GltfSkinData[] ReadSkins(GltfRoot root, ReadOnlyMemory<byte> bin)
    {
        var skinsJson = root.Skins ?? [];
        var skins = new GltfSkinData[skinsJson.Length];
        var nodeCount = root.Nodes?.Length ?? 0;
        for (var s = 0; s < skinsJson.Length; s++)
        {
            var skin = skinsJson[s];
            var joints = skin.Joints ?? [];
            foreach (var joint in joints)
            {
                if ((uint)joint >= (uint)nodeCount)
                    throw new InvalidDataException($"Skin {s} joint node {joint} out of range ({nodeCount} declared).");
            }
            var inverseBind = new Matrix4x4[joints.Length];
            if (skin.InverseBindMatrices is { } ibmAccessor)
            {
                var floats = new float[joints.Length * 16];
                var actual = AccessorReader.GetValidatedFloatCount(root, bin, ibmAccessor, 16);
                if (actual != joints.Length)
                    throw new InvalidDataException(
                        $"Skin {s} has {joints.Length} joints but {actual} inverse bind matrices.");
                AccessorReader.ReadFloats(root, bin, ibmAccessor, 16, floats);
                for (var i = 0; i < joints.Length; i++)
                {
                    // glTF column-major → System.Numerics row-major storage: byte-identical
                    // under the row-vector convention (same transpose duality as node matrices).
                    inverseBind[i] = new Matrix4x4(
                        floats[i * 16 + 0], floats[i * 16 + 1], floats[i * 16 + 2], floats[i * 16 + 3],
                        floats[i * 16 + 4], floats[i * 16 + 5], floats[i * 16 + 6], floats[i * 16 + 7],
                        floats[i * 16 + 8], floats[i * 16 + 9], floats[i * 16 + 10], floats[i * 16 + 11],
                        floats[i * 16 + 12], floats[i * 16 + 13], floats[i * 16 + 14], floats[i * 16 + 15]);
                }
            }
            else
            {
                Array.Fill(inverseBind, Matrix4x4.Identity);
            }
            skins[s] = new GltfSkinData(skin.Name, joints, inverseBind);
        }
        return skins;
    }

    private static GltfAnimationData[] ReadAnimations(GltfRoot root, ReadOnlyMemory<byte> bin)
    {
        var animationsJson = root.Animations ?? [];
        var animations = new GltfAnimationData[animationsJson.Length];
        var nodeCount = root.Nodes?.Length ?? 0;
        for (var a = 0; a < animationsJson.Length; a++)
        {
            var anim = animationsJson[a];
            var samplers = anim.Samplers ?? [];
            var channelsJson = anim.Channels ?? [];
            var channels = new List<GltfAnimationChannelData>(channelsJson.Length);
            foreach (var channel in channelsJson)
            {
                // Channels without a node target (or with unsupported paths like "weights" —
                // morph targets) are skipped, not fatal: the rest of the clip still plays.
                if (channel.Target?.Node is not { } node || (uint)node >= (uint)nodeCount) continue;
                var path = channel.Target.Path switch
                {
                    "translation" => GltfAnimationPath.Translation,
                    "rotation" => GltfAnimationPath.Rotation,
                    "scale" => GltfAnimationPath.Scale,
                    _ => (GltfAnimationPath?)null,
                };
                if (path is null) continue;
                if ((uint)channel.Sampler >= (uint)samplers.Length)
                    throw new InvalidDataException($"Animation {a} channel references sampler {channel.Sampler} out of range.");
                var sampler = samplers[channel.Sampler];
                var interpolation = sampler.Interpolation ?? "LINEAR";
                if (interpolation == "CUBICSPLINE")
                    throw new InvalidDataException(
                        $"Animation '{anim.Name}' uses CUBICSPLINE interpolation, which is not supported — " +
                        "re-export with linear keys.");

                var keyCount = AccessorReader.GetValidatedFloatCount(root, bin, sampler.Input, 1);
                var componentCount = path == GltfAnimationPath.Rotation ? 4 : 3;
                var valueCount = AccessorReader.GetValidatedFloatCount(root, bin, sampler.Output, componentCount);
                if (valueCount != keyCount)
                    throw new InvalidDataException(
                        $"Animation '{anim.Name}': sampler has {keyCount} keys but {valueCount} values.");
                var times = new float[keyCount];
                var values = new float[keyCount * componentCount];
                AccessorReader.ReadFloats(root, bin, sampler.Input, 1, times);
                AccessorReader.ReadFloats(root, bin, sampler.Output, componentCount, values);
                channels.Add(new GltfAnimationChannelData(
                    node, path.Value, interpolation == "STEP", times, values));
            }
            animations[a] = new GltfAnimationData(anim.Name, channels.ToArray());
        }
        return animations;
    }

    private static Matrix4x4 LocalMatrix(GltfNode node, int nodeIndex)
    {
        if (node.Matrix is { } m)
        {
            if (m.Length != 16)
                throw new InvalidDataException($"Node {nodeIndex} matrix has {m.Length} elements, expected 16.");
            return new Matrix4x4(
                m[0], m[1], m[2], m[3],
                m[4], m[5], m[6], m[7],
                m[8], m[9], m[10], m[11],
                m[12], m[13], m[14], m[15]);
        }

        var scale = node.Scale is { Length: 3 } s ? new Vector3(s[0], s[1], s[2]) : Vector3.One;
        var rotation = node.Rotation is { Length: 4 } r ? new Quaternion(r[0], r[1], r[2], r[3]) : Quaternion.Identity;
        var translation = node.Translation is { Length: 3 } t ? new Vector3(t[0], t[1], t[2]) : Vector3.Zero;

        // glTF composes column-vector M = T·R·S; in row-vector convention that is S·R·T.
        return Matrix4x4.CreateScale(scale)
            * Matrix4x4.CreateFromQuaternion(rotation)
            * Matrix4x4.CreateTranslation(translation);
    }
}
