using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Paradise.BT.Generators;

namespace Paradise.BT.Generators.Test;

/// <summary>Compiles generated blackboards with CSharpGeneratorDriver to verify emitted code and ref safety.</summary>
public sealed class BindingGeneratorTests
{
    /// <summary>Stubs BT/ECS symbols, including a Segments property whose indexer returns a chunk reference.</summary>
    private const string Prelude = """
        using System;

        namespace Paradise.BT
        {
            public enum NodeState { Success, Failure, Running }

            public interface IBehaviorTree { }

            public interface IBlackboard
            {
                bool HasData<T>() where T : struct;
                T GetData<T>() where T : struct;
                void SetData<T>(T value) where T : struct;
            }

            public interface IBlackboardFor<TTree> : IBlackboard { }

            public interface INode
            {
                NodeState Tick<TBehaviorTree, TBlackboard>(int index, TBehaviorTree blob, TBlackboard bb)
                    where TBehaviorTree : struct, IBehaviorTree, allows ref struct
                    where TBlackboard : struct, IBlackboard, allows ref struct;
            }

            [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true)]
            public sealed class ReadsAttribute<T> : Attribute where T : struct { }

            [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true)]
            public sealed class WritesAttribute<T> : Attribute where T : struct { }

            [AttributeUsage(AttributeTargets.Struct)]
            public sealed class BuilderAttribute : Attribute
            {
                public BuilderAttribute(string? name = null) { }
            }

            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
            public sealed class BehaviorTreeBindingAttribute : Attribute
            {
                public Type[]? Also { get; set; }
            }
        }

        namespace Paradise.BT.Builder
        {
            public abstract class BTreeNode { }

            public class LeafNode<T> : BTreeNode where T : struct, Paradise.BT.INode
            {
                public LeafNode() { }
                public LeafNode(T data) { }
            }

            public interface IBehaviorTreeBuilder
            {
                static abstract BTreeNode Build();
            }

            public interface IBehaviorTreeBuilder<TArgs>
            {
                static abstract BTreeNode Build(TArgs args);
            }
        }

        namespace Paradise.ECS
        {
            public interface IComponent { }

            [AttributeUsage(AttributeTargets.Struct)]
            public sealed class ComponentAttribute : Attribute { }

            [AttributeUsage(AttributeTargets.Struct)]
            public sealed class QueryableAttribute : Attribute { public bool Singleton { get; set; } }

            // `where T : struct`, not `unmanaged, IComponent` as the real one: in a real
            // compilation the ECS generator supplies `: IComponent`, and there is no generator
            // here to do it. Nothing in BindingGenerator reads this constraint.
            [AttributeUsage(AttributeTargets.Struct, AllowMultiple = true)]
            public sealed class WithAttribute<T> : Attribute where T : struct
            {
                public bool IsReadOnly { get; set; }
                public bool QueryOnly { get; set; }
                public string? Name { get; set; }
            }

            public readonly ref struct ComponentSegments<T> where T : struct
            {
                public ref T this[int index] => throw new NotImplementedException();
            }

            public readonly ref struct ReadOnlyComponentSegments<T> where T : struct
            {
                public ref readonly T this[int index] => throw new NotImplementedException();
            }
        }
        """;

    /// <summary>A queryable granting WorldTransform read-only and ChaseIntent writable, plus the
    /// hand-written Segments the real QueryableGenerator would emit.</summary>
    /// <remarks>Stunned models the interface-only shape of a referenced component, but is declared in this fixture compilation.</remarks>
    private const string World = """
        namespace Game
        {
            // Declared as ShiningPie declares them: the [Component] ATTRIBUTE and no interface,
            // because in a real build `: IComponent` comes from the ECS generator's output — which
            // this generator cannot see. Getting this stub wrong is exactly why the first version
            // of these tests passed while the real game put every component in the extras.
            [Paradise.ECS.Component] public struct WorldTransform { public float X; }
            [Paradise.ECS.Component] public struct ChaseIntent { public float X; }

            /// A component from a REFERENCED assembly: already compiled, so the interface is real
            /// metadata and the attribute may sit on a partial this compilation never sees.
            public struct Stunned : Paradise.ECS.IComponent { public bool Value; }

            /// A plain struct, NOT a component: it must land in the extras, not the row.
            public struct Decision { public bool Strike; }

            [Paradise.ECS.Queryable]
            [Paradise.ECS.With<WorldTransform>(IsReadOnly = true)]
            [Paradise.ECS.With<ChaseIntent>]
            public readonly ref partial struct Pack
            {
                public readonly ref struct Segments
                {
                    public Paradise.ECS.ReadOnlyComponentSegments<WorldTransform> WorldTransform
                        => throw new System.NotImplementedException();

                    public Paradise.ECS.ComponentSegments<ChaseIntent> ChaseIntent
                        => throw new System.NotImplementedException();
                }
            }
        }
        """;

    [Test]
    public async Task Binds_Components_And_Extras_And_The_Result_Compiles()
    {
        var (diagnostics, sources, compileErrors) = Run(Prelude + World + """
            namespace Game
            {
                [Paradise.BT.Reads<WorldTransform>]
                [Paradise.BT.Reads<ChaseIntent>]
                [Paradise.BT.Writes<Decision>]
                public struct SeekNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                    {
                        bb.SetData(bb.GetData<Decision>() with { Strike = true });
                        _ = bb.GetData<ChaseIntent>().X + bb.GetData<WorldTransform>().X;
                        return Paradise.BT.NodeState.Success;
                    }
                }

                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new SeekNode(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();

        string generated = string.Join("\n", sources);

        // Components bind read-only; writable non-components bind directly to caller storage.
        await Assert.That(generated).Contains("ref readonly global::Game.WorldTransform _worldTransform;");
        await Assert.That(generated).Contains("ref global::Game.Decision decision");

        // A ref-struct blackboard can hold the generated component references.
        await Assert.That(generated).Contains("public readonly ref struct EnemyTreeBlackboard");

        // Read-only access is held by `ref readonly`, so SetData on it has nowhere to go.
        await Assert.That(generated).Contains("is bound read-only");

        // Check the generated source for compiler errors, including ref-safety errors.
        await Assert.That(compileErrors).IsEmpty();
    }

    /// <summary>Components bind read-only by value — there is no claim to write through, so a
    /// component write is refused outright. The tree writes conclusions the caller applies.</summary>
    [Test]
    public async Task Writing_A_Component_Is_Refused()
    {
        var (diagnostics, _, _) = Run(Prelude + World + """
            namespace Game
            {
                [Paradise.BT.Writes<WorldTransform>]
                public struct ShoveNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                        => Paradise.BT.NodeState.Success;
                }

                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new ShoveNode(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("PBT0008");
        await Assert.That(diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .Contains("read-only by value");
    }

    /// <summary>There is no claims list to be absent from: any component a node reads simply
    /// binds read-only. The union of the nodes' access IS the contract.</summary>
    [Test]
    public async Task Reading_Any_Component_Binds_It_Read_Only()
    {
        var (diagnostics, sources, compileErrors) = Run(Prelude + World + """
            namespace Game
            {
                [Paradise.BT.Reads<Stunned>]
                public struct CheckNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                        => Paradise.BT.NodeState.Success;
                }

                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new CheckNode(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compileErrors).IsEmpty();
        await Assert.That(string.Join("\n", sources))
            .Contains("ref readonly global::Game.Stunned");
    }

    [Test]
    public async Task A_Tree_Whose_Nodes_Declare_Nothing_Emits_An_Empty_Binding()
    {
        var (diagnostics, sources, compileErrors) = Run(Prelude + World + """
            namespace Game
            {
                public struct PlainNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                        => Paradise.BT.NodeState.Success;
                }

                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new PlainNode(); return null!; }
                }
            }
            """);

        // Structure-only nodes are the normal case and are not an error.
        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compileErrors).IsEmpty();
        await Assert.That(string.Join("\n", sources)).Contains("This tree touches nothing");
    }

    /// <summary>Uses BehaviorTreeBinding.Also to include a node hidden behind a factory return type.</summary>
    [Test]
    public async Task Also_Binds_A_Node_The_Tree_Never_Names()
    {
        var (diagnostics, sources, compileErrors) = Run(Prelude + World + """
            namespace Game
            {
                [Paradise.BT.Reads<Decision>]
                public struct TimerNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                        => Paradise.BT.NodeState.Success;
                }

                [Paradise.BT.BehaviorTreeBinding(Also = new[] { typeof(TimerNode) })]
                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    // Deliberately never mentions TimerNode: a factory would have built it.
                    public static Paradise.BT.Builder.BTreeNode Build() => null!;
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compileErrors).IsEmpty();

        // TimerNode only READS Decision, so it arrives as a Bind parameter rather than an extra.
        await Assert.That(string.Join("\n", sources)).Contains("in global::Game.Decision decision");
    }

    /// <summary>Collects undeclared access from local node bodies and unions it with metadata declarations.</summary>
    [Test]
    public async Task A_Node_That_Declares_Nothing_Is_Read_From_Its_Body()
    {
        var (diagnostics, sources, compileErrors) = Run(Prelude + World + """
            namespace Game
            {
                public struct SilentNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                    {
                        // Never declared, only performed.
                        _ = bb.GetData<WorldTransform>().X;
                        bb.SetData(bb.GetData<Decision>() with { Strike = true });
                        return Paradise.BT.NodeState.Success;
                    }
                }

                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new SilentNode(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compileErrors).IsEmpty();

        string generated = string.Join("\n", sources);
        await Assert.That(generated).Contains("ref readonly global::Game.WorldTransform _worldTransform;");
        await Assert.That(generated).Contains("ref global::Game.Decision decision");
    }

    /// <summary>
    /// A component write discovered in a node body is rejected just like an explicitly declared write.
    /// </summary>
    [Test]
    public async Task A_Component_Write_Is_Checked_Even_When_Only_The_Body_Says_So()
    {
        var (diagnostics, _, _) = Run(Prelude + World + """
            namespace Game
            {
                public struct ShoveNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                    {
                        bb.SetData(bb.GetData<WorldTransform>() with { X = 1f });
                        return Paradise.BT.NodeState.Success;
                    }
                }

                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new ShoveNode(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics.Select(d => d.Id)).Contains("PBT0008");
    }

    /// <summary>Finds a DSL node through its builder's generic base type.</summary>
    [Test]
    public async Task A_Tree_Built_With_The_Builder_Dsl_Binds()
    {
        var (diagnostics, sources, compileErrors) = Run(Prelude + World + """
            namespace Game
            {
                public struct HiddenNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                    {
                        bb.SetData(bb.GetData<Decision>() with { Strike = true });
                        return Paradise.BT.NodeState.Success;
                    }
                }

                /// The generated builder shape: the node is a type argument on the base.
                public sealed class Hidden : Paradise.BT.Builder.LeafNode<HiddenNode> { }

                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new Hidden(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compileErrors).IsEmpty();
        await Assert.That(string.Join("\n", sources)).Contains("ref global::Game.Decision decision");
    }

    /// <summary>Resolves builders awaiting generation by name from their Builder declarations.</summary>
    /// <remarks>Generators cannot see each other's output in the same compilation.</remarks>
    [Test]
    public async Task A_Builder_Generated_Beside_The_Tree_Is_Recovered_By_Name()
    {
        var (diagnostics, sources, _) = Run(expectUnresolvedNames: true, source: Prelude + World + """
            namespace Game
            {
                [Paradise.BT.Builder]
                public struct HiddenNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                    {
                        bb.SetData(bb.GetData<Decision>() with { Strike = true });
                        return Paradise.BT.NodeState.Success;
                    }
                }

                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    // `Hidden` does not exist yet — the other generator emits it.
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new Hidden(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(string.Join("\n", sources)).Contains("ref global::Game.Decision decision");
    }

    /// <summary>Two nodes in different namespaces generate builders of the same name; each tree binds the
    /// access of the one its scope names, whether through a using, a relative or a global qualifier (#349).</summary>
    [Test]
    public async Task Same_Named_Builders_Resolve_By_The_Scope_That_Names_Them()
    {
        static string FleeNode(string data) => $$"""
                [Paradise.BT.Builder]
                public struct FleeNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                    {
                        bb.SetData(bb.GetData<{{data}}>());
                        return Paradise.BT.NodeState.Success;
                    }
                }
            """;

        var (diagnostics, sources, _) = Run(expectUnresolvedNames: true, source: Prelude + World + $$"""
            namespace Game.North
            {
                public struct NorthOnly { public int X; }
            {{FleeNode("NorthOnly")}}
            }

            namespace Game.South
            {
                public struct SouthOnly { public int X; }
            {{FleeNode("SouthOnly")}}
            }

            namespace Game.Trees
            {
                using Game.South.Builder;

                public struct ImportedTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new Flee(); return null!; }
                }
            }

            namespace Game
            {
                public struct QualifiedTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new North.Builder.Flee(); return null!; }
                }

                public struct GlobalTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new global::Game.South.Builder.Flee(); return null!; }
                }
            }

            namespace Game.North
            {
                public struct NestedTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new Builder.Flee(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        string Blackboard(string tree) => sources.Single(s => s.Contains($"ref struct {tree}Blackboard"));

        await Assert.That(Blackboard("ImportedTree")).Contains("global::Game.South.SouthOnly");
        await Assert.That(Blackboard("ImportedTree")).DoesNotContain("NorthOnly");
        await Assert.That(Blackboard("QualifiedTree")).Contains("global::Game.North.NorthOnly");
        await Assert.That(Blackboard("QualifiedTree")).DoesNotContain("SouthOnly");
        await Assert.That(Blackboard("GlobalTree")).Contains("global::Game.South.SouthOnly");
        await Assert.That(Blackboard("GlobalTree")).DoesNotContain("NorthOnly");
        await Assert.That(Blackboard("NestedTree")).Contains("global::Game.North.NorthOnly");
        await Assert.That(Blackboard("NestedTree")).DoesNotContain("SouthOnly");
    }

    /// <summary>A name two usings import in the same scope is C#'s ambiguity error: neither node's access is bound.</summary>
    [Test]
    public async Task A_Builder_Name_Two_Usings_Import_Binds_Neither()
    {
        var (diagnostics, sources, _) = Run(expectUnresolvedNames: true, source: Prelude + World + """
            namespace Game.North
            {
                public struct NorthOnly { public int X; }
                [Paradise.BT.Builder]
                public struct FleeNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                    {
                        bb.SetData(bb.GetData<NorthOnly>());
                        return Paradise.BT.NodeState.Success;
                    }
                }
            }

            namespace Game.South
            {
                public struct SouthOnly { public int X; }
                [Paradise.BT.Builder]
                public struct FleeNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                    {
                        bb.SetData(bb.GetData<SouthOnly>());
                        return Paradise.BT.NodeState.Success;
                    }
                }
            }

            namespace Game.Trees
            {
                using Game.North.Builder;
                using Game.South.Builder;

                public struct AmbiguousTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new Flee(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        string generated = sources.Single(s => s.Contains("ref struct AmbiguousTreeBlackboard"));
        await Assert.That(generated).DoesNotContain("NorthOnly");
        await Assert.That(generated).DoesNotContain("SouthOnly");
    }

    /// <summary>A builder node in namespace <paramref name="ns"/> reading and writing <paramref name="data"/>,
    /// declared beside it.</summary>
    private static string BuilderNodeIn(string ns, string node, string data) => $$"""
        namespace {{ns}}
        {
            public struct {{data}} { public int X; }

            [Paradise.BT.Builder]
            public struct {{node}} : Paradise.BT.INode
            {
                public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                    int index, TBehaviorTree blob, TBlackboard bb)
                    where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                    where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                {
                    bb.SetData(bb.GetData<{{data}}>());
                    return Paradise.BT.NodeState.Success;
                }
            }
        }

        """;

    /// <summary>A dotted namespace declaration is searched segment by segment, as C# does: inside
    /// <c>namespace Game.UI</c>, <c>North.Builder.Flee</c> reaches <c>Game.North</c>'s builder before the root
    /// <c>North</c>'s.</summary>
    [Test]
    public async Task A_Qualified_Builder_Name_Searches_Each_Segment_Of_A_Dotted_Namespace()
    {
        var (diagnostics, sources, _) = Run(expectUnresolvedNames: true, source: Prelude + World
            + BuilderNodeIn("Game.North", "FleeNode", "GameNorthOnly")
            + BuilderNodeIn("North", "FleeNode", "RootNorthOnly") + """
            namespace Game.UI
            {
                public struct DottedTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new North.Builder.Flee(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        string generated = sources.Single(s => s.Contains("ref struct DottedTreeBlackboard"));
        await Assert.That(generated).Contains("global::Game.North.GameNorthOnly");
        await Assert.That(generated).DoesNotContain("RootNorthOnly");
    }

    /// <summary>A using inside a namespace resolves relative to it: inside <c>Game.North</c>,
    /// <c>using Builder;</c> imports <c>Game.North.Builder</c>.</summary>
    [Test]
    public async Task A_Relative_Using_Imports_The_Builder_Namespace_Its_Namespace_Holds()
    {
        var (diagnostics, sources, _) = Run(expectUnresolvedNames: true, source: Prelude + World
            + BuilderNodeIn("Game.North", "FleeNode", "NorthOnly")
            + BuilderNodeIn("Game.South", "FleeNode", "SouthOnly") + """
            namespace Game.North
            {
                using Builder;

                public struct RelativeTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new Flee(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        string generated = sources.Single(s => s.Contains("ref struct RelativeTreeBlackboard"));
        await Assert.That(generated).Contains("global::Game.North.NorthOnly");
        await Assert.That(generated).DoesNotContain("SouthOnly");
    }

    /// <summary>A builder declared in the enclosing namespace hides one a using imports, as in C#.</summary>
    [Test]
    public async Task A_Builder_In_The_Enclosing_Namespace_Wins_Over_An_Imported_One()
    {
        var (diagnostics, sources, _) = Run(expectUnresolvedNames: true, source: Prelude + World
            + BuilderNodeIn("Game.North", "FleeNode", "NorthOnly")
            + BuilderNodeIn("Game.South", "FleeNode", "SouthOnly") + """
            namespace Game.North.Builder
            {
                using Game.South.Builder;

                public struct MemberTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new Flee(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        string generated = sources.Single(s => s.Contains("ref struct MemberTreeBlackboard"));
        await Assert.That(generated).Contains("global::Game.North.NorthOnly");
        await Assert.That(generated).DoesNotContain("SouthOnly");
    }

    /// <summary>A global using in another file imports a builder namespace into every file.</summary>
    [Test]
    public async Task A_Global_Using_In_Another_File_Imports_A_Builder_Namespace()
    {
        var (diagnostics, sources, _) = Run(
            Prelude + World
                + BuilderNodeIn("Game.North", "FleeNode", "NorthOnly")
                + BuilderNodeIn("Game.South", "FleeNode", "SouthOnly") + """
                namespace Game.Trees
                {
                    public struct GlobalUsingTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                    {
                        public static Paradise.BT.Builder.BTreeNode Build() { _ = new Flee(); return null!; }
                    }
                }
                """,
            expectUnresolvedNames: true,
            "global using Game.South.Builder;");

        await Assert.That(diagnostics).IsEmpty();
        string generated = sources.Single(s => s.Contains("ref struct GlobalUsingTreeBlackboard"));
        await Assert.That(generated).Contains("global::Game.South.SouthOnly");
        await Assert.That(generated).DoesNotContain("NorthOnly");
    }

    /// <summary>The middle of a qualifier names a namespace: <c>South</c> in <c>Game.South.Builder.Flee</c> must
    /// not recover a lone <c>South</c> builder generated elsewhere.</summary>
    [Test]
    public async Task A_Namespace_In_A_Qualifier_Recovers_No_Builder()
    {
        var (diagnostics, sources, _) = Run(expectUnresolvedNames: true, source: Prelude + World
            + BuilderNodeIn("Game.South", "FleeNode", "SouthOnly")
            + BuilderNodeIn("Game.Other", "SouthNode", "Stray")
            + BuilderNodeIn("Game.Elsewhere", "BuilderNode", "AlsoStray") + """
            namespace Game.Trees
            {
                public struct PathTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new Game.South.Builder.Flee(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        string generated = sources.Single(s => s.Contains("ref struct PathTreeBlackboard"));
        await Assert.That(generated).Contains("global::Game.South.SouthOnly");
        await Assert.That(generated).DoesNotContain("Stray");
    }

    /// <summary>Finds factory-created nodes through concrete builder return types without annotations.</summary>
    [Test]
    public async Task A_Factory_Returning_A_Builder_Needs_No_Annotation()
    {
        var (diagnostics, sources, compileErrors) = Run(Prelude + World + """
            namespace Game
            {
                public struct HiddenNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                    {
                        bb.SetData(bb.GetData<Decision>() with { Strike = true });
                        return Paradise.BT.NodeState.Success;
                    }
                }

                public sealed class Hidden : Paradise.BT.Builder.LeafNode<HiddenNode> { }

                public static class Nodes
                {
                    // No [Builds<T>]: the return type already says it.
                    public static Hidden Hidden() => new();
                }

                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() => Nodes.Hidden();
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compileErrors).IsEmpty();
        await Assert.That(string.Join("\n", sources)).Contains("ref global::Game.Decision decision");
    }

    /// <summary>Disambiguates same-named data types and escapes keyword identifiers in generated code.</summary>
    [Test]
    public async Task Colliding_And_Keyword_Type_Names_Still_Compile()
    {
        var (diagnostics, sources, compileErrors) = Run(Prelude + World + """
            namespace North { public struct Target { public float X; } }
            namespace South { public struct Target { public float X; } }
            namespace Game
            {
                public struct Event { public int Id; }

                public struct BusyNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                    {
                        bb.SetData(bb.GetData<North.Target>());
                        bb.SetData(bb.GetData<South.Target>());
                        bb.SetData(bb.GetData<Event>());
                        return Paradise.BT.NodeState.Success;
                    }
                }

                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() { _ = new BusyNode(); return null!; }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compileErrors).IsEmpty();

        string generated = string.Join("\n", sources);
        await Assert.That(generated).Contains("_target_North");
        await Assert.That(generated).Contains("_target_South");
        await Assert.That(generated).Contains("@event");
    }

    /// <summary>Binding hint names are namespace-qualified too: two same-named tree types in
    /// different namespaces must both emit rather than killing the generator.</summary>
    [Test]
    public async Task Same_Named_Trees_In_Two_Namespaces_Both_Emit()
    {
        var (diagnostics, sources, compileErrors) = Run(Prelude + World + """
            namespace North
            {
                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() => null!;
                }
            }

            namespace South
            {
                public struct EnemyTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() => null!;
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compileErrors).IsEmpty();
        await Assert.That(sources.Length).IsEqualTo(2);
    }

    /// <summary>Reads body-scanned NodeAccess metadata from a separately compiled node assembly.</summary>
    [Test]
    public async Task A_Referenced_Nodes_Access_Arrives_Through_Generated_Metadata()
    {
        const string nodesSource = """

            namespace Paradise.BT
            {
                [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
                public sealed class NodeAccessAttribute : Attribute
                {
                    public NodeAccessAttribute(Type node) { }
                    public Type[]? Reads { get; set; }
                    public Type[]? Writes { get; set; }
                }

                [AttributeUsage(AttributeTargets.Constructor | AttributeTargets.Method)]
                public sealed class RequireNamedArgumentsAttribute : Attribute { }

                public static class NodeTypeRegistry
                {
                    public static int Register<T>() where T : unmanaged, INode => 0;
                }
            }

            namespace Game
            {
                /// An extra, not a component — read only by ClockNode's BODY, in this assembly.
                public struct Pulse { public int Ticks; }

                [System.Runtime.InteropServices.Guid("C0FFEE00-1234-4ABC-8DEF-000000000001")]
                [Paradise.BT.Builder]
                public struct ClockNode : Paradise.BT.INode
                {
                    public Paradise.BT.NodeState Tick<TBehaviorTree, TBlackboard>(
                        int index, TBehaviorTree blob, TBlackboard bb)
                        where TBehaviorTree : struct, Paradise.BT.IBehaviorTree, allows ref struct
                        where TBlackboard : struct, Paradise.BT.IBlackboard, allows ref struct
                        => bb.GetData<Pulse>().Ticks > 0
                            ? Paradise.BT.NodeState.Success
                            : Paradise.BT.NodeState.Failure;
                }
            }
            """;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var runtimeReferences = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
            .ToImmutableArray();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true);

        var nodesCompilation = CSharpCompilation.Create(
            "ExternalNodesAssembly",
            [CSharpSyntaxTree.ParseText(Prelude + nodesSource, parseOptions)],
            runtimeReferences,
            options);

        CSharpGeneratorDriver.Create(new BTreeNodeGenerator())
            .WithUpdatedParseOptions(parseOptions)
            .RunGeneratorsAndUpdateCompilation(nodesCompilation, out Compilation nodesOutput, out _);

        using var image = new System.IO.MemoryStream();
        Microsoft.CodeAnalysis.Emit.EmitResult emitted = nodesOutput.Emit(image);
        await Assert.That(emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(emitted.Success).IsTrue();

        const string treeSource = """
            namespace Game
            {
                public struct ClockTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                {
                    public static Paradise.BT.Builder.BTreeNode Build() => new Game.Builder.Clock();
                }
            }
            """;

        var treeCompilation = CSharpCompilation.Create(
            "TreeAssembly",
            [CSharpSyntaxTree.ParseText(treeSource, parseOptions)],
            runtimeReferences.Add(MetadataReference.CreateFromImage(image.ToArray())),
            options);

        var inputErrors = treeCompilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        await Assert.That(inputErrors).IsEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver
            .Create(new BindingGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            treeCompilation, out Compilation treeOutput, out _);
        GeneratorDriverRunResult result = driver.GetRunResult();

        await Assert.That(result.Diagnostics).IsEmpty();

        var generatedTrees = treeOutput.SyntaxTrees.Except(treeCompilation.SyntaxTrees).ToImmutableArray();
        var compileErrors = treeOutput.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error
                && d.Location.SourceTree is not null
                && generatedTrees.Contains(d.Location.SourceTree))
            .ToImmutableArray();
        await Assert.That(compileErrors).IsEmpty();

        // Pulse reached the blackboard without an explicit node-access declaration in source.
        await Assert.That(string.Join("\n", result.Results
                .SelectMany(r => r.GeneratedSources)
                .Select(s => s.SourceText.ToString())))
            .Contains("global::Game.Pulse");
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<string> Sources,
        ImmutableArray<Diagnostic> CompileErrors) Run(
            string source, bool expectUnresolvedNames = false, params string[] otherFiles)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "BindingGeneratorTestAssembly",
            [CSharpSyntaxTree.ParseText(source, parseOptions),
                .. otherFiles.Select(f => CSharpSyntaxTree.ParseText(f, parseOptions))],
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

        // Reject invalid stubs, except CS0246/CS0234 for builders and Builder namespaces awaiting another generator's output.
        var inputErrors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error
                && !(expectUnresolvedNames && d.Id is "CS0246" or "CS0234"))
            .ToImmutableArray();
        if (inputErrors.Length > 0)
        {
            throw new InvalidOperationException(
                "The test source does not compile, so the generator was never given valid input:\n"
                + string.Join("\n", inputErrors.Select(d => d.ToString())));
        }

        GeneratorDriver driver = CSharpGeneratorDriver
            .Create(new BindingGenerator())
            .WithUpdatedParseOptions(parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation, out Compilation output, out _);

        GeneratorDriverRunResult result = driver.GetRunResult();

        // The input was checked above; report diagnostics located in generated trees from the combined compilation.
        var generatedTrees = output.SyntaxTrees.Except(compilation.SyntaxTrees).ToImmutableArray();
        var compileErrors = output.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error
                && d.Location.SourceTree is not null
                && generatedTrees.Contains(d.Location.SourceTree))
            .ToImmutableArray();

        return (
            result.Diagnostics,
            result.Results.SelectMany(r => r.GeneratedSources)
                .Select(s => s.SourceText.ToString())
                .ToImmutableArray(),
            compileErrors);
    }

    /// <summary>Uses the tree symbol's full name so nested trees remain valid IBlackboardFor arguments.</summary>
    [Test]
    public async Task A_Nested_Tree_Gets_A_Correctly_Qualified_Blackboard_Marker()
    {
        var (diagnostics, sources, compileErrors) = Run(Prelude + World + """
            namespace Game
            {
                public static class Outer
                {
                    public struct InnerTree : Paradise.BT.Builder.IBehaviorTreeBuilder
                    {
                        public static Paradise.BT.Builder.BTreeNode Build() => null!;
                    }
                }
            }
            """);

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compileErrors).IsEmpty();
        await Assert.That(string.Join("\n", sources))
            .Contains("IBlackboardFor<global::Game.Outer.InnerTree>");
    }

}
