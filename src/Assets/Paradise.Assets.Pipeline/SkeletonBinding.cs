using Paradise.Animation;
using Paradise.Assets.Mesh;

namespace Paradise.Assets.Pipeline;

/// <summary>Binds a model's skin or clip to a skeleton cooked from another model, matching joints by name.</summary>
/// <remarks>
/// This is ozz's own rule for a skeleton shared across files (<c>gltf2ozz</c> importing animations
/// against an existing skeleton): names and hierarchy must agree, and nothing is retargeted. A skin
/// joint the skeleton lacks, a matched joint whose parent differs, or a name that picks no single
/// joint is a problem, because skinning against it would be silently wrong. A skeleton joint the
/// clip's model lacks holds the skeleton's rest pose and an animated node the skeleton lacks is
/// dropped; both are legitimate (a face rig an animation pack does not drive), so they are a note.
/// </remarks>
internal static class SkeletonBinding
{
    private const int ListedNames = 12;

    /// <summary>The skin's palette re-indexed to <paramref name="skeletonArchive"/>'s joints, or null with the reasons added to <paramref name="problems"/>.</summary>
    /// <param name="model">The model the mesh was cooked from; its skin's joints index <see cref="CookedGlb.Skeleton"/>.</param>
    /// <param name="skeletonPath">The skeleton document, as messages name it.</param>
    /// <remarks>A skinned draw's node keeps its joint when the skeleton has a joint of that name, and is −1 (the model's origin) otherwise.</remarks>
    public static MeshData? Mesh(MeshData mesh, CookedGlb model, ReadOnlySpan<byte> skeletonArchive, string skeletonPath, List<string> problems)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(model);
        var skin = mesh.Skin ?? throw new ArgumentException("A rigid mesh has no skin to bind.", nameof(mesh));
        var own = JointTree.Read(model.Skeleton ?? throw new ArgumentException("A skinned model has a skeleton.", nameof(model)));
        var skeleton = JointTree.Read(skeletonArchive);
        var before = problems.Count;

        var joints = new int[skin.Joints.Length];
        for (var slot = 0; slot < joints.Length; slot++)
        {
            var joint = skin.Joints[slot];
            var name = own.Names[joint];
            if (name.Length == 0)
            {
                problems.Add($"skin joint {slot} has no name, so nothing matches it to a joint of skeleton '{skeletonPath}'");
            }
            else if (own.Count(name) > 1)
            {
                problems.Add($"the model has {own.Count(name)} joints named '{name}', so its skin joint '{name}' matches no one joint of skeleton '{skeletonPath}'");
            }
            else if (skeleton.Count(name) == 0)
            {
                problems.Add($"skin joint '{name}' is not a joint of skeleton '{skeletonPath}'");
            }
            else if (skeleton.Count(name) > 1)
            {
                problems.Add($"skeleton '{skeletonPath}' has {skeleton.Count(name)} joints named '{name}', so skin joint '{name}' matches no one of them");
            }

            joints[slot] = skeleton.Find(name);
        }

        CheckParents(own, skeleton, AncestorsOrSelf(own, skin.Joints), skin.Joints.ToHashSet(), skeletonPath, problems);
        if (problems.Count > before) return null;

        var draws = mesh.Draws
            .Select(draw => draw.SkinIndex < 0 || draw.NodeIndex < 0 ? draw : draw with { NodeIndex = skeleton.Find(own.Names[draw.NodeIndex]) })
            .ToList();
        return mesh with { Draws = draws, Skin = skin with { Joints = joints } };
    }

    /// <summary>The clip's channels re-addressed to <paramref name="skeletonArchive"/>'s joints, or null with the reasons added to <paramref name="problems"/>.</summary>
    /// <param name="rootMotionJoint">The clip's root-motion joint in <paramref name="model"/>'s skeleton, or <see cref="AnimationBlob.NoRootMotion"/>.</param>
    /// <param name="boundRootMotionJoint">That joint in the shared skeleton.</param>
    /// <param name="note">The skeleton joints the model lacks and the animated nodes the skeleton lacks, or null when every joint matched.</param>
    public static ClipData? Clip(ClipData clip, int rootMotionJoint, CookedGlb model, ReadOnlySpan<byte> skeletonArchive, string skeletonPath, List<string> problems, out int boundRootMotionJoint, out string? note)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(model);
        var own = JointTree.Read(model.Skeleton ?? throw new ArgumentException("A model with clips has a skeleton.", nameof(model)));
        var skeleton = JointTree.Read(skeletonArchive);
        var before = problems.Count;
        boundRootMotionJoint = AnimationBlob.NoRootMotion;
        note = null;

        var bound = new Dictionary<int, int>();
        var dropped = new List<string>();
        foreach (var joint in clip.Channels.Select(channel => channel.Joint).Distinct().Order())
        {
            if ((uint)joint >= (uint)own.Names.Length)
            {
                problems.Add($"clip '{clip.Name}' animates joint {joint}, outside its model's {own.Names.Length}-joint tree");
                continue;
            }

            var name = own.Names[joint];
            if (name.Length == 0 || skeleton.Count(name) == 0)
            {
                dropped.Add(name.Length == 0 ? $"#{joint}" : name);
            }
            else if (skeleton.Count(name) > 1)
            {
                problems.Add($"skeleton '{skeletonPath}' has {skeleton.Count(name)} joints named '{name}', so clip '{clip.Name}''s track for it matches no one of them");
            }
            else if (own.Count(name) > 1)
            {
                problems.Add($"the model has {own.Count(name)} joints named '{name}', so clip '{clip.Name}' would drive skeleton joint '{name}' from several");
            }
            else
            {
                bound.Add(joint, skeleton.Find(name));
            }
        }

        var matched = new HashSet<int>(bound.Keys);
        if (rootMotionJoint != AnimationBlob.NoRootMotion)
        {
            var name = own.Names[rootMotionJoint];
            if (name.Length > 0 && own.Count(name) == 1 && skeleton.Count(name) == 1) boundRootMotionJoint = skeleton.Find(name);
            else problems.Add($"clip '{clip.Name}' takes its root motion from joint '{name}', which does not match one joint of skeleton '{skeletonPath}'");
            matched.Add(rootMotionJoint);
        }

        CheckParents(own, skeleton, AncestorsOrSelf(own, matched), matched, skeletonPath, problems);
        if (problems.Count > before) return null;

        var resting = skeleton.Names.Where(name => name.Length > 0 && own.Count(name) == 0).ToList();
        var notes = new List<string>();
        if (resting.Count > 0) notes.Add($"skeleton joints the model lacks hold their rest pose: {List(resting)}");
        if (dropped.Count > 0) notes.Add($"animated nodes skeleton '{skeletonPath}' lacks are dropped: {List(dropped)}");
        if (notes.Count > 0) note = $"clip '{clip.Name}': {string.Join("; ", notes)}";

        var channels = clip.Channels
            .Where(channel => bound.ContainsKey(channel.Joint))
            .Select(channel => channel with { Joint = bound[channel.Joint] })
            .ToList();
        return clip with { Channels = channels };
    }

    /// <summary>Each matched joint's parent must be the joint of the same name, or both roots: a name is not a rig, its place in the tree is.</summary>
    /// <param name="joints">The joints a binding depends on and every ancestor of each.</param>
    /// <param name="named">The joints whose names the caller already required to be unique on both sides, so a repeated name is not reported twice.</param>
    /// <remarks>An ancestor whose name repeats on either side is a problem: comparing parents by name cannot tell which of the joints it is, so the chain above it would go unchecked. One the skeleton lacks is caught by its child's parent check.</remarks>
    private static void CheckParents(JointTree own, JointTree skeleton, IEnumerable<int> joints, IReadOnlySet<int> named, string skeletonPath, List<string> problems)
    {
        foreach (var joint in joints)
        {
            var name = own.Names[joint];
            if (name.Length == 0 || skeleton.Count(name) == 0) continue;
            if (own.Count(name) > 1 || skeleton.Count(name) > 1)
            {
                if (!named.Contains(joint))
                {
                    problems.Add($"ancestor joint '{name}' occurs {own.Count(name)} time(s) in the model and {skeleton.Count(name)} in skeleton '{skeletonPath}', so its place in the rig cannot be matched by name");
                }

                continue;
            }

            var ownParent = own.ParentName(joint);
            var skeletonParent = skeleton.ParentName(skeleton.Find(name));
            if (ownParent == skeletonParent) continue;

            problems.Add($"joint '{name}' has parent {Spell(ownParent)} in the model but {Spell(skeletonParent)} in skeleton '{skeletonPath}'; matching names alone do not make the same rig");
        }

        static string Spell(string? parent) => parent is null ? "none (a root)" : $"'{parent}'";
    }

    /// <summary>The joints and every ancestor of each, parents first: the chain a joint's model-space transform composes.</summary>
    private static SortedSet<int> AncestorsOrSelf(JointTree tree, IEnumerable<int> joints)
    {
        var chain = new SortedSet<int>();
        foreach (var joint in joints)
        {
            var at = joint;
            while (at >= 0 && chain.Add(at)) at = tree.Parents[at];
        }

        return chain;
    }

    private static string List(IReadOnlyList<string> names)
        => names.Count <= ListedNames
            ? string.Join(", ", names.Select(name => $"'{name}'"))
            : $"{string.Join(", ", names.Take(ListedNames).Select(name => $"'{name}'"))} and {names.Count - ListedNames} more";

    /// <summary>A cooked skeleton's names and parents, with how often each name occurs.</summary>
    private sealed class JointTree
    {
        private readonly Dictionary<string, int> _first = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        private JointTree(string[] names, short[] parents)
        {
            Names = names;
            Parents = parents;
            for (var joint = 0; joint < names.Length; joint++)
            {
                _first.TryAdd(names[joint], joint);
                _counts[names[joint]] = _counts.GetValueOrDefault(names[joint]) + 1;
            }
        }

        public string[] Names { get; }

        public short[] Parents { get; }

        public static JointTree Read(ReadOnlySpan<byte> archive)
        {
            using var skeleton = OzzArchive.ReadSkeleton(archive);
            ref var joints = ref skeleton.Value;
            var names = new string[joints.JointCount];
            var parents = new short[joints.JointCount];
            for (var joint = 0; joint < names.Length; joint++)
            {
                names[joint] = joints.Names[joint].ToString();
                parents[joint] = joints.Parents[joint];
            }

            return new JointTree(names, parents);
        }

        public int Count(string name) => name.Length == 0 ? 0 : _counts.GetValueOrDefault(name);

        /// <summary>The joint of a name that occurs exactly once, else −1.</summary>
        public int Find(string name) => Count(name) == 1 ? _first[name] : -1;

        public string? ParentName(int joint) => Parents[joint] < 0 ? null : Names[Parents[joint]];
    }
}
