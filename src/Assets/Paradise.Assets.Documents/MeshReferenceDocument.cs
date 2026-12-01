using Paradise.Authoring;

using Zio;

namespace Paradise.Assets.Documents;

/// <summary>The model part represented by a <see cref="MeshReferenceDocument"/>.</summary>
public enum MeshSlot
{
    Mesh,
    Skeleton,
    Clip,
    /// <summary>A mesh with a skin: cooked like <see cref="Mesh"/>, and bound to the skeleton its palette indexes.</summary>
    SkinnedMesh,
}

/// <summary>Names a model's geometry, skeleton or animation clip for cooking at the document's own path.</summary>
/// <remarks>
/// Tool-owned <c>*.mesh</c>, <c>*.skinnedmesh</c>, <c>*.skeleton</c> and <c>*.anim</c> documents
/// carry the identities referenced by prefabs. The model source may be GLB, glTF or a converted
/// DCC file; the pipeline reads each through its GLB representation without rewriting the source.
/// A clip is named by its glTF animation name; when the GLB no longer has that name, the
/// <see cref="Hash"/> of the clip's cooked data finds the same clip under a new name, and the
/// animation index is the last tiebreak: the name is what an animator means, the hash is what the
/// data is, the index is what the file guarantees. Tool-written and never hand-edited, which is
/// why <c>extract</c> may overwrite one that disagrees with the GLB without a conflict rule.
/// A skinned mesh is its own KIND, not a mesh with a flag: its palette indexes one skeleton's
/// joints, so the document names that <see cref="Skeleton"/>, and a game's authoring accepts a
/// <c>.skinnedmesh</c> where a rig is required and a <c>.mesh</c> where one is not — the picker
/// cannot offer the wrong one and <c>verify</c> refuses it before a build. The GLB decides which
/// is minted; an author never does.
/// A clip may name a <see cref="Skeleton"/> too, and a skinned mesh may name one of another model:
/// that skeleton is then an avatar the part binds to by joint name, so a rig authored once drives
/// every character and animation pack that shares its joint names.
/// </remarks>
/// <param name="Hash">SHA-256 of the part's cooked bytes as of the last extract; a clip renamed in the DCC is found by it.</param>
/// <param name="Skeleton">The <c>.skeleton</c> document a <see cref="MeshSlot.SkinnedMesh"/>'s palette is bound to, required for that slot; for a <see cref="MeshSlot.Clip"/>, the skeleton its tracks are cooked against, absent for its own model's; absent for every other slot.</param>
/// <param name="Asset">Which model of a source holding several (a <c>.blend</c>'s asset collections) the part is of; null for a source that is one model.</param>
public sealed record MeshReferenceDocument(AssetReference Source, MeshSlot Slot, string? Name = null, int? Index = null, string? Hash = null, AssetReference? Skeleton = null, ModelAsset? Asset = null)
{
    public const int SchemaVersion = 1;

    public const string MeshSuffix = ".mesh";
    public const string SkinnedMeshSuffix = ".skinnedmesh";
    public const string SkeletonSuffix = ".skeleton";
    public const string ClipSuffix = ".anim";

    /// <summary>The suffix a document of <paramref name="slot"/> is written under.</summary>
    public static string SuffixOf(MeshSlot slot) => slot switch
    {
        MeshSlot.Mesh => MeshSuffix,
        MeshSlot.SkinnedMesh => SkinnedMeshSuffix,
        MeshSlot.Skeleton => SkeletonSuffix,
        MeshSlot.Clip => ClipSuffix,
        _ => throw new ArgumentOutOfRangeException(nameof(slot)),
    };

    /// <summary>Whether the slot is geometry the build cooks to a mesh blob — rigid or skinned.</summary>
    public static bool IsGeometry(MeshSlot slot) => slot is MeshSlot.Mesh or MeshSlot.SkinnedMesh;

    private static readonly string[] s_knownKeys = ["schema_version", "source", "asset", "slot", "name", "index", "hash", "skeleton"];

    public static bool IsMeshReferencePath(UPath path)
        => SlotOf(path) is not null;

    /// <summary>The slot a path's extension stands for, or null for a path that is not a mesh reference.</summary>
    public static MeshSlot? SlotOf(UPath path) => path.GetExtensionWithDot()?.ToLowerInvariant() switch
    {
        MeshSuffix => MeshSlot.Mesh,
        SkinnedMeshSuffix => MeshSlot.SkinnedMesh,
        SkeletonSuffix => MeshSlot.Skeleton,
        ClipSuffix => MeshSlot.Clip,
        _ => null,
    };

    /// <summary>The slot as the document spells it, for a message that quotes the file.</summary>
    public static string Spell(MeshSlot slot) => slot switch
    {
        MeshSlot.Mesh => "mesh",
        MeshSlot.SkinnedMesh => "skinnedmesh",
        MeshSlot.Skeleton => "skeleton",
        MeshSlot.Clip => "clip",
        _ => throw new ArgumentOutOfRangeException(nameof(slot)),
    };

    /// <exception cref="FormatException">Not a readable mesh reference; the message names the problem.</exception>
    public static MeshReferenceDocument Parse(string toml, string sourceName)
    {
        ArgumentNullException.ThrowIfNull(toml);
        ArgumentNullException.ThrowIfNull(sourceName);

        Exception Fail(string problem) => new FormatException($"{sourceName}: {problem}");
        var table = TomlDocumentReader.Parse(toml, Fail);
        TomlDocumentReader.RejectUnknownKeys(table, "at the document root", s_knownKeys, Fail);

        var version = TomlDocumentReader.RequireInteger(table, "schema_version", "at the document root", Fail);
        if (version != SchemaVersion) throw Fail($"declares schema_version = {version}, which this build cannot read (supports {SchemaVersion})");

        var source = TomlDocumentReader.OptionalTable(table, "source", "at the document root", Fail)
            ?? throw Fail("must declare 'source', the GLB it names, as { guid, path }");
        var reference = AssetReferenceCodec.Read(TomlDocumentReader.ToCanonicalValue(source, "in 'source'", Fail), "'source'", Fail)
            ?? throw Fail("'source' must be an asset reference { guid, path }");

        var slotText = TomlDocumentReader.RequireString(table, "slot", "at the document root", Fail);
        var slot = slotText switch
        {
            "mesh" => MeshSlot.Mesh,
            "skinnedmesh" => MeshSlot.SkinnedMesh,
            "skeleton" => MeshSlot.Skeleton,
            "clip" => MeshSlot.Clip,
            _ => throw Fail($"names slot '{slotText}', which is not one of mesh, skinnedmesh, skeleton, clip"),
        };

        var name = TomlDocumentReader.OptionalString(table, "name", "at the document root", Fail);
        int? index = null;
        if (table.ContainsKey("index"))
        {
            var value = TomlDocumentReader.RequireInteger(table, "index", "at the document root", Fail);
            if (value < 0 || value > int.MaxValue) throw Fail($"'index' is {value}, which is not a glTF index");
            index = (int)value;
        }

        var hash = TomlDocumentReader.OptionalString(table, "hash", "at the document root", Fail);
        if (slot == MeshSlot.Clip && name is null && index is null) throw Fail("a clip names its animation by 'name' or 'index'");
        if (slot != MeshSlot.Clip && (name is not null || index is not null)) throw Fail($"a {slotText} carries no 'name' or 'index'; a GLB has one of each");

        AssetReference? skeleton = null;
        if (TomlDocumentReader.OptionalTable(table, "skeleton", "at the document root", Fail) is { } skeletonTable)
        {
            skeleton = AssetReferenceCodec.Read(TomlDocumentReader.ToCanonicalValue(skeletonTable, "in 'skeleton'", Fail), "'skeleton'", Fail)
                ?? throw Fail("'skeleton' must be an asset reference { guid, path }");
        }

        if (slot == MeshSlot.SkinnedMesh && skeleton is null) throw Fail("a skinnedmesh names the 'skeleton' document its palette is bound to, as { guid, path }");
        if (slot is not (MeshSlot.SkinnedMesh or MeshSlot.Clip) && skeleton is not null) throw Fail($"a {slotText} carries no 'skeleton'; only a skinnedmesh or a clip is bound to one");

        ModelAsset? asset = null;
        if (TomlDocumentReader.OptionalTable(table, "asset", "at the document root", Fail) is { } assetTable)
        {
            asset = ModelAsset.Read(assetTable, Fail);
        }

        return new MeshReferenceDocument(reference, slot, name, index, hash, skeleton, asset);
    }

    public static MeshReferenceDocument Load(IFileSystem fileSystem, UPath path)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        return Parse(fileSystem.ReadAllText(path), path.FullName);
    }

    public string Write() => CanonicalTomlWriter.WriteString(ToTable());

    public byte[] WriteBytes() => CanonicalTomlWriter.WriteBytes(ToTable());

    private CanonicalTomlTable ToTable()
    {
        var table = new CanonicalTomlTable
        {
            { "schema_version", (long)SchemaVersion },
            { "source", AssetReferenceCodec.Write(Source) },
        };
        if (Asset is not null) table.Add("asset", Asset.Write());
        table.Add("slot", Spell(Slot));
        if (Name is not null) table.Add("name", Name);
        if (Index is { } index) table.Add("index", (long)index);
        if (Hash is not null) table.Add("hash", Hash);
        if (Skeleton is not null) table.Add("skeleton", AssetReferenceCodec.Write(Skeleton));
        return table;
    }
}
