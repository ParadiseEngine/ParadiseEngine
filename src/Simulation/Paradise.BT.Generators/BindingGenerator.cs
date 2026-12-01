using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Paradise.BT.Generators;

/// <summary>Generates a blackboard and Bind method from each tree's combined node access.</summary>
/// <remarks>Components bind read-only by value; writes report PBT0008.
/// Components are recognized by ECS attribute/interface names without referencing the ECS assembly.</remarks>
[Generator]
public sealed class BindingGenerator : IIncrementalGenerator
{
    private const string TreeBuilderInterfaceName = "IBehaviorTreeBuilder";
    private const string TreeBuilderInterfaceNamespace = "Paradise.BT.Builder";
    private const string BindingAttributeFullName = "Paradise.BT.BehaviorTreeBindingAttribute";
    private const string NodeDataInterface = "Paradise.BT.INode";
    private const string ComponentInterface = "Paradise.ECS.IComponent";
    private const string BlackboardInterface = "Paradise.BT.IBlackboard";

    private static readonly DiagnosticDescriptor s_componentWriteUnsupported = new(
        id: "PBT0008",
        title: "Node writes a component",
        messageFormat: "Node '{0}' writes component '{1}'. Components bind read-only by value, so "
            + "the write could not reach the chunk — write a conclusion the caller applies instead.",
        category: "Paradise.BT.Generators",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var bindings = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) =>
                    node is TypeDeclarationSyntax { BaseList.Types.Count: > 0 },
                transform: static (ctx, ct) => GetBinding(ctx, ct))
            .Where(static b => b.HasValue)
            .Select(static (b, _) => b!.Value);

        // Recover local builders by name: this generator cannot see BTreeNodeGenerator's output.
        var builders = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) =>
                    BTreeNodeGenerator.IsStructDeclaration(node)
                    && ((TypeDeclarationSyntax)node) is { AttributeLists.Count: > 0, BaseList.Types.Count: > 0 },
                transform: static (ctx, ct) => GetBuilder(ctx, ct))
            .Where(static b => b.HasValue)
            .Select(static (b, _) => b!.Value);

        // Global usings come from every file, so they are gathered on their own and applied where builders are
        // matched: baked into each binding, another file's change would not refresh it.
        var globalUsings = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => node is UsingDirectiveSyntax u && u.GlobalKeyword.Text.Length > 0,
                transform: static (ctx, _) => UnresolvedName.Imported((UsingDirectiveSyntax)ctx.Node))
            .Where(static n => n is not null)
            .Select(static (n, _) => n!)
            .Collect();

        context.RegisterSourceOutput(
            bindings.Collect().Combine(builders.Collect()).Combine(globalUsings),
            static (spc, data) => Emit(spc, data.Left.Left, data.Left.Right, data.Right));
    }


    /// <summary>Collects node access from its body and metadata.</summary>
    /// <remarks>Referenced nodes have no source here, so their access must be read from symbols.</remarks>
    private static ImmutableArray<Access> CollectAccess(
        INamedTypeSymbol symbol, Compilation compilation, System.Threading.CancellationToken ct)
    {
        var access = ImmutableArray.CreateBuilder<Access>();
        ScanBody(symbol, compilation, access, ct);
        foreach (var attr in symbol.GetAttributes())
        {
            INamedTypeSymbol? ac = attr.AttributeClass;
            if (ac is null
                || !ac.IsGenericType
                || ac.ContainingNamespace?.ToDisplayString() != "Paradise.BT")
            {
                continue;
            }

            AccessKind kind;
            switch (ac.Name)
            {
                case "ReadsAttribute":
                    kind = AccessKind.Read;
                    break;
                case "WritesAttribute":
                    kind = AccessKind.Write;
                    break;
                default:
                    continue;
            }

            ITypeSymbol t = ac.TypeArguments[0];
            access.Add(new Access(
                symbol.Name, t.ToDisplayString(), t.Name, kind, IsComponent(t)));
        }

        // Read body-scanned access published by the declaring assembly; duplicate access merges per type.
        foreach (AttributeData attr in symbol.ContainingAssembly.GetAttributes())
        {
            ct.ThrowIfCancellationRequested();
            if (attr.AttributeClass?.ToDisplayString() != "Paradise.BT.NodeAccessAttribute"
                || attr.ConstructorArguments.Length != 1
                || attr.ConstructorArguments[0].Value is not INamedTypeSymbol node
                || !SymbolEqualityComparer.Default.Equals(node, symbol))
            {
                continue;
            }

            foreach (System.Collections.Generic.KeyValuePair<string, TypedConstant> named
                in attr.NamedArguments)
            {
                AccessKind kind;
                switch (named.Key)
                {
                    case "Reads":
                        kind = AccessKind.Read;
                        break;
                    case "Writes":
                        kind = AccessKind.Write;
                        break;
                    default:
                        continue;
                }

                if (named.Value.Values.IsDefault)
                {
                    continue;
                }

                foreach (TypedConstant value in named.Value.Values)
                {
                    if (value.Value is ITypeSymbol t)
                    {
                        access.Add(new Access(
                            symbol.Name, t.ToDisplayString(), t.Name, kind, IsComponent(t)));
                    }
                }
            }
        }

        return access.ToImmutable();
    }

    /// <summary>Resolves the name and access of a builder that BTreeNodeGenerator will emit.</summary>
    /// <remarks>Uses its shared suffix rule when the Builder attribute does not override the name.</remarks>
    private static BuilderModel? GetBuilder(
        GeneratorSyntaxContext ctx, System.Threading.CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ctx.SemanticModel.GetDeclaredSymbol((TypeDeclarationSyntax)ctx.Node, ct)
                is not INamedTypeSymbol symbol
            || !Implements(symbol, NodeDataInterface))
        {
            return null;
        }

        string? name = null;
        bool isBuilder = false;
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != "Paradise.BT.BuilderAttribute")
            {
                continue;
            }

            isBuilder = true;
            foreach (TypedConstant argument in attr.ConstructorArguments)
            {
                if (argument.Type?.SpecialType == SpecialType.System_String
                    && argument.Value is string given)
                {
                    name = given;
                }
            }
        }

        if (!isBuilder)
        {
            return null;
        }

        name ??= BTreeNodeGenerator.StripNodeSuffix(symbol.Name);

        // BTreeNodeGenerator emits the builder into the node's namespace plus ".Builder".
        string builderNamespace = symbol.ContainingNamespace.IsGlobalNamespace
            ? "Paradise.BT.Builder"
            : symbol.ContainingNamespace.ToDisplayString() + ".Builder";

        return new BuilderModel(
            name, builderNamespace, CollectAccess(symbol, ctx.SemanticModel.Compilation, ct));
    }

    /// <summary>Collects GetData reads and SetData writes from locally declared node bodies.</summary>
    /// <remarks>Referenced nodes use metadata instead; explicit attributes supplement access hidden behind helpers.</remarks>
    private static void ScanBody(
        INamedTypeSymbol symbol,
        Compilation compilation,
        ImmutableArray<Access>.Builder access,
        System.Threading.CancellationToken ct)
    {
        foreach (SyntaxReference reference in symbol.DeclaringSyntaxReferences)
        {
            ct.ThrowIfCancellationRequested();
            SyntaxNode declaration = reference.GetSyntax(ct);
            SemanticModel model = compilation.GetSemanticModel(declaration.SyntaxTree);

            foreach (InvocationExpressionSyntax invocation in
                declaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                ct.ThrowIfCancellationRequested();
                if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol target
                    || target.ContainingType?.ToDisplayString() != BlackboardInterface
                    || target.TypeArguments.Length != 1)
                {
                    continue;
                }

                AccessKind kind;
                switch (target.Name)
                {
                    case "GetData":
                        kind = AccessKind.Read;
                        break;
                    case "SetData":
                        kind = AccessKind.Write;
                        break;
                    default:
                        // HasData asks whether something is there and is answerable for any T,
                        // so it is not a claim on anything.
                        continue;
                }

                ITypeSymbol t = target.TypeArguments[0];

                // `GetData<T>()` where T is the node's own type parameter names no component and
                // cannot be resolved to a field.
                if (t is ITypeParameterSymbol || t.TypeKind == TypeKind.Error)
                {
                    continue;
                }

                access.Add(new Access(
                    symbol.Name, t.ToDisplayString(), t.Name, kind, IsComponent(t)));
            }
        }
    }

    private static BindingModel? GetBinding(
        GeneratorSyntaxContext ctx, System.Threading.CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var decl = (TypeDeclarationSyntax)ctx.Node;
        if (ctx.SemanticModel.GetDeclaredSymbol(decl, ct) is not INamedTypeSymbol symbol
            || !BuildsATree(symbol))
        {
            return null;
        }

        // Scan all type mentions, including typeof and generic arguments; extra mentions may widen access.
        var access = ImmutableArray.CreateBuilder<Access>();
        var unresolved = ImmutableArray.CreateBuilder<UnresolvedName>();
        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (TypeSyntax ts in decl.DescendantNodes().OfType<TypeSyntax>())
        {
            ct.ThrowIfCancellationRequested();

            // Resolve type-position names through GetSymbolInfo; use GetTypeInfo for inferred types.
            ISymbol? named = ctx.SemanticModel.GetSymbolInfo(ts, ct).Symbol;
            if (named is INamespaceSymbol)
            {
                continue;
            }

            ITypeSymbol? resolved = named as ITypeSymbol ?? ctx.SemanticModel.GetTypeInfo(ts, ct).Type;

            if (resolved is not INamedTypeSymbol t || t.TypeKind == TypeKind.Error)
            {
                // Local generated builders are unresolved until other generators finish; recover them by
                // name in the scope that names them. Any part of a qualifier names a namespace, not a builder.
                if (ts is SimpleNameSyntax simple && !UnresolvedName.IsQualifierPart(simple))
                {
                    unresolved.Add(UnresolvedName.At(simple, ctx.SemanticModel, ct));
                }

                continue;
            }

            // The builder's generic base carries its node type into the binding scan.
            INamedTypeSymbol? node = Implements(t, NodeDataInterface) ? t : BuiltNodeOf(t);

            if (node is not null && seen.Add(node.ToDisplayString()))
            {
                access.AddRange(CollectAccess(node, ctx.SemanticModel.Compilation, ct));
            }
        }

        // Concrete factory return types preserve node identity, including across assemblies.
        // Use BehaviorTreeBinding.Also when a factory returns only BTreeNode.
        foreach (InvocationExpressionSyntax invocation in
            decl.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            ct.ThrowIfCancellationRequested();
            if (ctx.SemanticModel.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol factory)
            {
                continue;
            }

            // Follow the node type carried by a concrete builder return type.
            if (factory.ReturnType is INamedTypeSymbol returned
                && BuiltNodeOf(returned) is INamedTypeSymbol returnedNode
                && seen.Add(returnedNode.ToDisplayString()))
            {
                access.AddRange(CollectAccess(returnedNode, ctx.SemanticModel.Compilation, ct));
            }

        }

        // Also entries supply node types hidden behind factories whose return types erase node identity.
        foreach (AttributeData bindingAttr in symbol.GetAttributes())
        {
            if (bindingAttr.AttributeClass?.ToDisplayString() != BindingAttributeFullName)
            {
                continue;
            }

            foreach (var named in bindingAttr.NamedArguments)
            {
                if (named.Key != "Also" || named.Value.Kind != TypedConstantKind.Array)
                {
                    continue;
                }

                foreach (TypedConstant entry in named.Value.Values)
                {
                    if (entry.Value is INamedTypeSymbol also
                        && Implements(also, NodeDataInterface)
                        && seen.Add(also.ToDisplayString()))
                    {
                        access.AddRange(CollectAccess(also, ctx.SemanticModel.Compilation, ct));
                    }
                }
            }
        }

        string ns = symbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : symbol.ContainingNamespace.ToDisplayString();

        return new BindingModel(
            ns,
            symbol.Name,
            symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            access.ToImmutable(),
            unresolved.ToImmutable(),
            decl.Identifier.GetLocation());
    }

    /// <summary>A tree type is one implementing <c>IBehaviorTreeBuilder</c> (either arity), by
    /// name — the interface lives in Paradise.BT.Builder, which this generator does not
    /// reference.</summary>
    private static bool BuildsATree(INamedTypeSymbol symbol)
    {
        foreach (INamedTypeSymbol i in symbol.AllInterfaces)
        {
            if (i.Name == TreeBuilderInterfaceName
                && i.ContainingNamespace?.ToDisplayString() == TreeBuilderInterfaceNamespace)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Recognizes ECS components by their attribute or implemented interface.</summary>
    /// <remarks>Local interfaces may still await generation; referenced components already carry them.</remarks>
    private static bool IsComponent(ITypeSymbol type)
    {
        foreach (AttributeData attr in type.GetAttributes())
        {
            INamedTypeSymbol? ac = attr.AttributeClass;
            if (ac?.Name == "ComponentAttribute"
                && ac.ContainingNamespace?.ToDisplayString() == "Paradise.ECS")
            {
                return true;
            }
        }

        return Implements(type, ComponentInterface);
    }

    /// <summary>Finds the node type carried by a builder's generic base, or returns null.</summary>
    private static INamedTypeSymbol? BuiltNodeOf(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (current.TypeArguments.Length == 1
                && current.ContainingNamespace?.ToDisplayString() == "Paradise.BT.Builder"
                && current.TypeArguments[0] is INamedTypeSymbol node
                && Implements(node, NodeDataInterface))
            {
                return node;
            }
        }

        return null;
    }

    private static bool Implements(ITypeSymbol type, string interfaceFullName)
    {
        foreach (INamedTypeSymbol i in type.AllInterfaces)
        {
            if (i.ToDisplayString() == interfaceFullName)
            {
                return true;
            }
        }

        return false;
    }


    private static void Emit(
        SourceProductionContext spc,
        ImmutableArray<BindingModel> bindings,
        ImmutableArray<BuilderModel> builders,
        ImmutableArray<string> globalUsings)
    {
        var builderNamespaces = new HashSet<string>(
            builders.Select(b => b.Namespace), System.StringComparer.Ordinal);

        foreach (BindingModel binding in bindings)
        {
            // Union the access of every node in the tree. A type both read and written is a write:
            // the stricter claim is the one that has to hold.
            var merged = new Dictionary<string, Access>(System.StringComparer.Ordinal);
            bool refused = false;

            // A name the tree used that resolved to nothing is very likely a builder generated
            // for a node declared here; recover its access from the table.
            var resolvedAccess = binding.Access.ToBuilder();
            foreach (UnresolvedName name in binding.Unresolved)
            {
                if (name.Resolve(builders, builderNamespaces, globalUsings) is { } builder)
                {
                    resolvedAccess.AddRange(builder.Access);
                }
            }

            foreach (Access a in resolvedAccess)
            {
                // A component binds read-only by value — there is no claim to write through, and
                // the union IS the contract, so the one rule left is that a write cannot land.
                if (a.IsComponent && a.Kind == AccessKind.Write)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        s_componentWriteUnsupported, binding.Location, a.DeclaringNode, a.TypeName));
                    refused = true;
                    continue;
                }

                if (!merged.TryGetValue(a.TypeFqn, out Access existing)
                    || (existing.Kind == AccessKind.Read && a.Kind == AccessKind.Write))
                {
                    merged[a.TypeFqn] = a;
                }
            }

            if (refused)
            {
                continue;
            }

            ImmutableArray<Access> access = merged.Values
                .OrderBy(a => a.TypeName, System.StringComparer.Ordinal)
                .ThenBy(a => a.TypeFqn, System.StringComparer.Ordinal)
                .ToImmutableArray();

            // Namespace-qualified for the same reason as BTreeNodeGenerator's hints: a duplicate
            // hint name throws inside Roslyn and drops every binding in the compilation.
            string hint = binding.Namespace.Length == 0
                ? $"{binding.ClassName}.Binding.g.cs"
                : $"{binding.Namespace.Replace('.', '_')}_{binding.ClassName}.Binding.g.cs";
            spc.AddSource(hint, Render(binding, access));
        }
    }

    private static string Render(BindingModel binding, ImmutableArray<Access> access)
    {
        Dictionary<string, string> identifiers = NameIdentifiers(access);
        string FieldOf(Access a) => "_" + identifiers[a.TypeFqn];
        string ParamOf(Access a)
        {
            string name = identifiers[a.TypeFqn];

            // A data type named `Event` yields the parameter `event` — escape any keyword.
            return Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(name)
                != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None
                ? "@" + name
                : name;
        }

        string bb = binding.ClassName + "Blackboard";

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (binding.Namespace.Length > 0)
        {
            sb.AppendLine("namespace " + binding.Namespace + ";");
            sb.AppendLine();
        }

        sb.AppendLine("/// <summary>" + binding.ClassName + "'s blackboard holds its nodes' combined data access.</summary>");
        sb.AppendLine("///");
        sb.AppendLine("/// <remarks>Holds references to caller storage: read-only data uses");
        sb.AppendLine("/// <c>ref readonly</c> and writable data uses <c>ref</c>, so SetData updates the caller's");
        sb.AppendLine("/// storage. GetData returns a value copy; modifying that copy requires SetData to write it back.");
        sb.AppendLine("/// ECS components bind read-only; writable conclusions can be applied by the caller.");
        sb.AppendLine("///");
        sb.AppendLine("/// This ref struct is passed by value to the virtual machine, preserving its borrowed references.");
        sb.AppendLine("/// The by-value parameter avoids ref-safety conflicts between the tree and blackboard");
        sb.AppendLine("/// arguments when both views contain references to caller-owned storage.");
        sb.AppendLine("/// </remarks>");
        sb.AppendLine(
            "public readonly ref struct " + bb
            + " : global::Paradise.BT.IBlackboardFor<" + binding.TreeFqn + ">");
        sb.AppendLine("{");
        foreach (Access a in access)
        {
            string modifier = a.Kind == AccessKind.Write ? "ref" : "ref readonly";
            sb.AppendLine("    private readonly " + modifier + " global::" + a.TypeFqn + " " + FieldOf(a) + ";");
        }

        if (access.Length == 0)
        {
            sb.AppendLine("    // This tree touches nothing.");
        }

        sb.AppendLine();

        var ctorParams = access.Select(a =>
            (a.Kind == AccessKind.Write ? "ref global::" : "in global::") + a.TypeFqn + " " + ParamOf(a));
        sb.AppendLine("    public " + bb + "(" + string.Join(", ", ctorParams) + ")");
        sb.AppendLine("    {");
        foreach (Access a in access)
        {
            sb.AppendLine("        " + FieldOf(a) + " = ref " + ParamOf(a) + ";");
        }

        sb.AppendLine("    }");
        sb.AppendLine();

        sb.AppendLine("    /// <summary>");
        sb.AppendLine("    /// Binds caller storage to this tree's data contract; named arguments make each binding explicit.");
        sb.AppendLine("    /// Parameters are ordered by type name, so changing node access can change their order.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine("    public static " + bb + " Bind(" + string.Join(", ", ctorParams) + ")");
        sb.AppendLine("        => new(" + string.Join(
            ", ",
            access.Select(a => (a.Kind == AccessKind.Write ? "ref " : "in ") + ParamOf(a))) + ");");
        sb.AppendLine();

        sb.AppendLine("    public bool HasData<T>() where T : struct");
        if (access.Length == 0)
        {
            sb.AppendLine("        => false;");
        }
        else
        {
            sb.AppendLine("        => " + string.Join(
                "\n        || ",
                access.Select(a => "typeof(T) == typeof(global::" + a.TypeFqn + ")")) + ";");
        }

        sb.AppendLine();

        sb.AppendLine("    public T GetData<T>() where T : struct");
        sb.AppendLine("    {");
        foreach (Access a in access)
        {
            sb.AppendLine("        if (typeof(T) == typeof(global::" + a.TypeFqn + "))");
            sb.AppendLine("        {");
            sb.AppendLine("            global::" + a.TypeFqn + " value = " + FieldOf(a) + ";");
            sb.AppendLine("            return global::System.Runtime.CompilerServices.Unsafe"
                + ".As<global::" + a.TypeFqn + ", T>(ref value);");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        sb.AppendLine("        throw Missing<T>();");
        sb.AppendLine("    }");
        sb.AppendLine();

        sb.AppendLine("    public void SetData<T>(T value) where T : struct");
        sb.AppendLine("    {");
        foreach (Access a in access.Where(a => a.Kind == AccessKind.Write))
        {
            sb.AppendLine("        if (typeof(T) == typeof(global::" + a.TypeFqn + "))");
            sb.AppendLine("        {");
            sb.AppendLine("            " + FieldOf(a)
                + " = global::System.Runtime.CompilerServices.Unsafe"
                + ".As<T, global::" + a.TypeFqn + ">(ref value);");
            sb.AppendLine("            return;");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        // Readonly bindings must reject writes that bypass the compile-time diagnostics.
        foreach (Access a in access.Where(a => a.Kind != AccessKind.Write))
        {
            sb.AppendLine("        if (typeof(T) == typeof(global::" + a.TypeFqn + "))");
            sb.AppendLine("        {");
            sb.AppendLine("            throw new global::System.InvalidOperationException(");
            sb.AppendLine("                \"'" + a.TypeName + "' is bound read-only: no node declares [Writes<\"");
            sb.AppendLine("                + \"" + a.TypeName + ">], so the caller passed it by `in`.\");");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        sb.AppendLine("        throw Missing<T>();");
        sb.AppendLine("    }");
        sb.AppendLine();

        sb.AppendLine("    private static global::System.Collections.Generic.KeyNotFoundException Missing<T>()");
        sb.AppendLine("        => new(");
        sb.AppendLine("            $\"" + bb + " carries no '{typeof(T).FullName}'. It carries exactly what the \"");
        sb.AppendLine("            + \"nodes in " + binding.ClassName
            + " declare with [Reads<T>] / [Writes<T>]; declare it there.\");");
        sb.AppendLine("}");

        return sb.ToString();
    }

    /// <summary>Maps fully qualified access types to identifiers, adding namespace suffixes for name collisions.</summary>
    private static Dictionary<string, string> NameIdentifiers(ImmutableArray<Access> access)
    {
        var map = new Dictionary<string, string>(System.StringComparer.Ordinal);
        foreach (var group in access.GroupBy(
            a => char.ToLowerInvariant(a.TypeName[0]) + a.TypeName.Substring(1),
            System.StringComparer.Ordinal))
        {
            var members = group.ToList();
            if (members.Count == 1)
            {
                map[members[0].TypeFqn] = group.Key;
                continue;
            }

            foreach (Access a in members)
            {
                string ns = a.TypeFqn.Length > a.TypeName.Length + 1
                    ? a.TypeFqn.Substring(0, a.TypeFqn.Length - a.TypeName.Length - 1).Replace('.', '_')
                    : "global";
                map[a.TypeFqn] = group.Key + "_" + ns;
            }
        }

        return map;
    }


    private enum AccessKind
    {
        Read,
        Write,
    }

    // Explicit equality supports netstandard2.0 and compares ImmutableArray contents for incremental caching.
    private readonly struct Access : System.IEquatable<Access>
    {
        /// <summary>The node that declared it — carried so a diagnostic can name the culprit.</summary>
        public readonly string DeclaringNode;
        public readonly string TypeFqn;
        public readonly string TypeName;
        public readonly AccessKind Kind;
        public readonly bool IsComponent;

        public Access(
            string declaringNode, string typeFqn, string typeName, AccessKind kind, bool isComponent)
        {
            DeclaringNode = declaringNode;
            TypeFqn = typeFqn;
            TypeName = typeName;
            Kind = kind;
            IsComponent = isComponent;
        }

        public bool Equals(Access other) =>
            DeclaringNode == other.DeclaringNode
            && TypeFqn == other.TypeFqn
            && TypeName == other.TypeName
            && Kind == other.Kind
            && IsComponent == other.IsComponent;

        public override bool Equals(object? obj) => obj is Access other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = TypeFqn.GetHashCode();
                hash = (hash * 31) + (int)Kind;
                hash = (hash * 31) + (IsComponent ? 1 : 0);
                return hash;
            }
        }
    }

    private readonly struct BuilderModel : System.IEquatable<BuilderModel>
    {
        public readonly string Name;

        /// <summary>The namespace the generated builder class is emitted into.</summary>
        public readonly string Namespace;
        public readonly ImmutableArray<Access> Access;

        public BuilderModel(string name, string ns, ImmutableArray<Access> access)
        {
            Name = name;
            Namespace = ns;
            Access = access;
        }

        public bool Equals(BuilderModel other) =>
            Name == other.Name && Namespace == other.Namespace && Access.SequenceEqual(other.Access);

        public override bool Equals(object? obj) => obj is BuilderModel other && Equals(other);

        public override int GetHashCode() => Name.GetHashCode();
    }

    private readonly struct BindingModel : System.IEquatable<BindingModel>
    {
        public readonly string Namespace;
        public readonly string ClassName;

        /// <summary>The tree symbol's fully qualified name for IBlackboardFor.</summary>
        /// <remarks>Namespace/name concatenation would misidentify nested and generic trees.</remarks>
        public readonly string TreeFqn;

        /// <summary>Every access every node in this tree declares, already resolved. Flattened
        /// rather than grouped per node: nothing downstream needs the grouping, and each entry
        /// remembers its own <see cref="Access.DeclaringNode"/>.</summary>
        public readonly ImmutableArray<Access> Access;

        /// <summary>Names the tree used that resolved to nothing — most often a builder generated
        /// for a node declared here, which this generator cannot see.</summary>
        public readonly ImmutableArray<UnresolvedName> Unresolved;
        public readonly Location Location;

        public BindingModel(
            string ns,
            string className,
            string treeFqn,
            ImmutableArray<Access> access,
            ImmutableArray<UnresolvedName> unresolved,
            Location location)
        {
            Namespace = ns;
            ClassName = className;
            TreeFqn = treeFqn;
            Access = access;
            Unresolved = unresolved;
            Location = location;
        }

        public bool Equals(BindingModel other) =>
            Namespace == other.Namespace
            && ClassName == other.ClassName
            && TreeFqn == other.TreeFqn
            && Access.SequenceEqual(other.Access)
            && Unresolved.SequenceEqual(other.Unresolved);

        public override bool Equals(object? obj) => obj is BindingModel other && Equals(other);

        public override int GetHashCode() => ClassName.GetHashCode();
    }

    /// <summary>A type name the tree used that did not resolve, with the scopes C# would search for it.</summary>
    /// <remarks>
    /// Two nodes in different namespaces can generate builders of the same name; matching by name alone bound
    /// whichever came first, and with it the wrong node's access. Lookup follows C#'s order, innermost first: each
    /// enclosing namespace (a dotted declaration such as <c>namespace Game.UI</c> counts once per segment), then
    /// the usings declared with it, and last the file's usings and the compilation's global usings. A qualified
    /// name instead tries its qualifier against each enclosing namespace in turn.
    ///
    /// Each level is one scope: its imports joined by ';', each import the namespaces it may name joined by '|',
    /// innermost first. A relative using such as <c>using Builder;</c> may name a namespace only another generator
    /// emits, so which one it names is settled where the builders are known.
    /// </remarks>
    private readonly struct UnresolvedName : System.IEquatable<UnresolvedName>
    {
        public readonly string Name;
        public readonly ImmutableArray<string> Levels;

        /// <summary>Whether the last level is the compilation unit's, which the global usings join.</summary>
        public readonly bool TakesGlobalUsings;

        private UnresolvedName(string name, ImmutableArray<string> levels, bool takesGlobalUsings)
        {
            Name = name;
            Levels = levels;
            TakesGlobalUsings = takesGlobalUsings;
        }

        /// <summary>Whether a name is part of a qualifier, such as <c>North</c> or <c>Builder</c> in
        /// <c>North.Builder.Flee</c>: those name namespaces, never a builder.</summary>
        public static bool IsQualifierPart(SimpleNameSyntax name)
        {
            SyntaxNode node = name;
            while (true)
            {
                switch (node.Parent)
                {
                    case QualifiedNameSyntax q:
                        if (q.Left == node)
                        {
                            return true;
                        }

                        node = q;
                        break;
                    case AliasQualifiedNameSyntax a:
                        if (a.Alias == node)
                        {
                            return true;
                        }

                        node = a;
                        break;
                    default:
                        return false;
                }
            }
        }

        /// <summary>The namespace a compilation unit's using imports, or null for an alias or a static using.</summary>
        public static string? Imported(UsingDirectiveSyntax directive) =>
            directive.Alias is null && directive.StaticKeyword.Text.Length == 0 && directive.Name is not null
                ? Dotted(directive.Name, out _)
                : null;

        public static UnresolvedName At(
            SimpleNameSyntax name, SemanticModel model, System.Threading.CancellationToken ct)
        {
            string text = name.Identifier.ValueText;
            var levels = ImmutableArray.CreateBuilder<string>();

            // `global::Flee` names the global namespace, where no builder is emitted.
            if (name.Parent is AliasQualifiedNameSyntax alias && alias.Name == name)
            {
                return new UnresolvedName(text, levels.ToImmutable(), false);
            }

            List<(string Namespace, BaseNamespaceDeclarationSyntax? Declaration)> enclosing = Enclosing(name);

            if (name.Parent is QualifiedNameSyntax q && q.Right == name)
            {
                string qualifier = Dotted(q.Left, out bool global);
                if (!global)
                {
                    foreach ((string ns, _) in enclosing)
                    {
                        levels.Add(ns + "." + qualifier);
                    }
                }

                levels.Add(qualifier);
                return new UnresolvedName(text, levels.ToImmutable(), false);
            }

            for (int i = 0; i < enclosing.Count; i++)
            {
                // A namespace's own members come before the usings declared in it.
                levels.Add(enclosing[i].Namespace);
                if (enclosing[i].Declaration is { } declaration)
                {
                    var imports = new List<string>();
                    foreach (UsingDirectiveSyntax directive in declaration.Usings)
                    {
                        if (Relative(directive, enclosing, i, model, ct) is { } import)
                        {
                            imports.Add(import);
                        }
                    }

                    if (imports.Count > 0)
                    {
                        levels.Add(string.Join(";", imports));
                    }
                }
            }

            // The global namespace holds no builder; the compilation unit's usings follow it. Global usings, this
            // file's among them, join where builders are matched.
            var fileImports = new List<string>();
            if (name.SyntaxTree.GetRoot(ct) is CompilationUnitSyntax unit)
            {
                foreach (UsingDirectiveSyntax directive in unit.Usings)
                {
                    if (directive.GlobalKeyword.Text.Length == 0 && Imported(directive) is { } import)
                    {
                        fileImports.Add(import);
                    }
                }
            }

            levels.Add(string.Join(";", fileImports));
            return new UnresolvedName(text, levels.ToImmutable(), true);
        }

        /// <summary>The builder this name names: the only one in the innermost scope that has any.</summary>
        /// <remarks>
        /// Two in one scope is C#'s own ambiguity error, so neither is taken. Where no scope has one, a builder is
        /// still taken when it is the only one of that name in the compilation, so no other node can be meant.
        /// </remarks>
        public BuilderModel? Resolve(
            ImmutableArray<BuilderModel> builders,
            HashSet<string> builderNamespaces,
            ImmutableArray<string> globalUsings)
        {
            for (int i = 0; i < Levels.Length; i++)
            {
                var namespaces = new HashSet<string>(System.StringComparer.Ordinal);
                foreach (string import in Levels[i].Split(';'))
                {
                    if (Named(import, builderNamespaces) is { } ns)
                    {
                        namespaces.Add(ns);
                    }
                }

                if (TakesGlobalUsings && i == Levels.Length - 1)
                {
                    namespaces.UnionWith(globalUsings);
                }

                BuilderModel? match = null;
                int count = 0;
                foreach (BuilderModel builder in builders)
                {
                    if (builder.Name == Name && namespaces.Contains(builder.Namespace))
                    {
                        match = builder;
                        count++;
                    }
                }

                if (count > 0)
                {
                    return count == 1 ? match : null;
                }
            }

            BuilderModel? only = null;
            foreach (BuilderModel builder in builders)
            {
                if (builder.Name != Name)
                {
                    continue;
                }

                if (only is not null)
                {
                    return null;
                }

                only = builder;
            }

            return only;
        }

        /// <summary>The namespace an import names: the innermost of its candidates a builder is emitted into.</summary>
        /// <remarks>The candidates already stop at the namespace the using binds today, so none further out is
        /// taken: only a generated namespace further in can still come between.</remarks>
        private static string? Named(string import, HashSet<string> builderNamespaces)
        {
            foreach (string candidate in import.Split('|'))
            {
                if (builderNamespaces.Contains(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        /// <summary>The namespaces a using declared in <paramref name="enclosing"/>[<paramref name="at"/>] may
        /// name, innermost first, as C# resolves it in the namespace that declares it.</summary>
        private static string? Relative(
            UsingDirectiveSyntax directive,
            List<(string Namespace, BaseNamespaceDeclarationSyntax? Declaration)> enclosing,
            int at,
            SemanticModel model,
            System.Threading.CancellationToken ct)
        {
            if (directive.Alias is not null || directive.StaticKeyword.Text.Length > 0 || directive.Name is null)
            {
                return null;
            }

            string target = Dotted(directive.Name, out bool global);
            if (global)
            {
                return target;
            }

            // A namespace that already exists is the one it binds today; one further out cannot be meant.
            string? bound = model.GetSymbolInfo(directive.Name, ct).Symbol is INamespaceSymbol existing
                ? (existing.IsGlobalNamespace ? string.Empty : existing.ToDisplayString())
                : null;

            var candidates = new List<string>();
            for (int j = at; j < enclosing.Count; j++)
            {
                string candidate = enclosing[j].Namespace + "." + target;
                candidates.Add(candidate);
                if (candidate == bound)
                {
                    return string.Join("|", candidates);
                }
            }

            candidates.Add(target);
            return string.Join("|", candidates);
        }

        /// <summary>Every namespace enclosing a node, innermost first, one per segment of a dotted declaration;
        /// each with the declaration whose usings it carries, on that declaration's innermost segment.</summary>
        private static List<(string Namespace, BaseNamespaceDeclarationSyntax? Declaration)> Enclosing(SyntaxNode node)
        {
            var chain = new List<(string Namespace, BaseNamespaceDeclarationSyntax? Declaration)>();
            string current = string.Empty;
            foreach (BaseNamespaceDeclarationSyntax declaration in
                node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse())
            {
                string[] segments = Dotted(declaration.Name, out _).Split('.');
                for (int i = 0; i < segments.Length; i++)
                {
                    current = current.Length == 0 ? segments[i] : current + "." + segments[i];
                    chain.Add((current, i == segments.Length - 1 ? declaration : null));
                }
            }

            chain.Reverse();
            return chain;
        }

        /// <summary>A name's dotted text without trivia or <c>global::</c>, which sets <paramref name="global"/>.</summary>
        private static string Dotted(NameSyntax name, out bool global)
        {
            switch (name)
            {
                case QualifiedNameSyntax q:
                    string left = Dotted(q.Left, out global);
                    return left + "." + q.Right.Identifier.ValueText;
                case AliasQualifiedNameSyntax a:
                    global = a.Alias.Identifier.ValueText == "global";
                    return a.Name.Identifier.ValueText;
                case SimpleNameSyntax s:
                    global = false;
                    return s.Identifier.ValueText;
                default:
                    global = false;
                    return name.ToString();
            }
        }

        public bool Equals(UnresolvedName other) =>
            Name == other.Name
            && TakesGlobalUsings == other.TakesGlobalUsings
            && Levels.SequenceEqual(other.Levels);

        public override bool Equals(object? obj) => obj is UnresolvedName other && Equals(other);

        public override int GetHashCode() => Name.GetHashCode();
    }
}
