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

        context.RegisterSourceOutput(
            bindings.Collect().Combine(builders.Collect()),
            static (spc, data) => Emit(spc, data.Left, data.Right));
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
            ITypeSymbol? resolved = ctx.SemanticModel.GetSymbolInfo(ts, ct).Symbol as ITypeSymbol
                ?? ctx.SemanticModel.GetTypeInfo(ts, ct).Type;

            if (resolved is not INamedTypeSymbol t || t.TypeKind == TypeKind.Error)
            {
                // Local generated builders are unresolved until other generators finish; recover them by
                // name in the scope that names them. The left of a qualified name is a namespace.
                if (ts is SimpleNameSyntax simple && !(ts.Parent is QualifiedNameSyntax q && q.Left == ts))
                {
                    unresolved.Add(UnresolvedName.At(simple, ctx.SemanticModel.Compilation));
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
        ImmutableArray<BuilderModel> builders)
    {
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
                if (name.Resolve(builders) is { } builder)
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

    /// <summary>A type name the tree used that did not resolve, with the namespaces C# would search for it.</summary>
    /// <remarks>
    /// Two nodes in different namespaces can generate builders of the same name; matching by name alone bound
    /// whichever came first, and with it the wrong node's access. Each level holds the namespaces of one lookup
    /// scope, innermost first, joined by ';': an enclosing namespace with the usings declared in it, then the file's
    /// and the compilation's global usings. A qualified name instead tries its qualifier against each enclosing
    /// namespace in turn.
    /// </remarks>
    private readonly struct UnresolvedName : System.IEquatable<UnresolvedName>
    {
        public readonly string Name;
        public readonly ImmutableArray<string> Levels;

        private UnresolvedName(string name, ImmutableArray<string> levels)
        {
            Name = name;
            Levels = levels;
        }

        public static UnresolvedName At(SimpleNameSyntax name, Compilation compilation)
        {
            var levels = ImmutableArray.CreateBuilder<string>();
            string? qualifier = name.Parent switch
            {
                QualifiedNameSyntax q when q.Right == name => q.Left.ToString(),
                AliasQualifiedNameSyntax a when a.Name == name => "global::",
                _ => null,
            };

            if (qualifier is not null && qualifier.StartsWith("global::", System.StringComparison.Ordinal))
            {
                levels.Add(qualifier.Substring("global::".Length));
                return new UnresolvedName(name.Identifier.ValueText, levels.ToImmutable());
            }

            foreach (BaseNamespaceDeclarationSyntax declaration in name.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
            {
                string enclosing = FullName(declaration);
                levels.Add(qualifier is null
                    ? string.Join(";", new[] { enclosing }.Concat(Imports(declaration.Usings)))
                    : enclosing + "." + qualifier);
            }

            if (qualifier is not null)
            {
                levels.Add(qualifier);
            }
            else
            {
                var imports = new List<string> { string.Empty };
                if (name.SyntaxTree.GetRoot() is CompilationUnitSyntax unit)
                {
                    imports.AddRange(Imports(unit.Usings));
                }

                foreach (SyntaxTree tree in compilation.SyntaxTrees)
                {
                    if (tree != name.SyntaxTree && tree.GetRoot() is CompilationUnitSyntax other)
                    {
                        imports.AddRange(Imports(other.Usings.Where(u => u.GlobalKeyword.Text.Length > 0)));
                    }
                }

                levels.Add(string.Join(";", imports));
            }

            return new UnresolvedName(name.Identifier.ValueText, levels.ToImmutable());
        }

        /// <summary>The builder this name names: the only one in the innermost scope that has any.</summary>
        /// <remarks>
        /// Two in one scope is C#'s own ambiguity error, so neither is taken. Where no scope has one, a builder is
        /// still taken when it is the only one of that name in the compilation, so no other node can be meant.
        /// </remarks>
        public BuilderModel? Resolve(ImmutableArray<BuilderModel> builders)
        {
            foreach (string level in Levels)
            {
                string[] namespaces = level.Split(';');
                BuilderModel? match = null;
                int count = 0;
                foreach (BuilderModel builder in builders)
                {
                    if (builder.Name == Name && System.Array.IndexOf(namespaces, builder.Namespace) >= 0)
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

        private static string FullName(BaseNamespaceDeclarationSyntax declaration)
        {
            var parts = new List<string>();
            for (SyntaxNode? node = declaration; node is not null; node = node.Parent)
            {
                if (node is BaseNamespaceDeclarationSyntax ns)
                {
                    parts.Insert(0, ns.Name.ToString());
                }
            }

            return string.Join(".", parts);
        }

        private static IEnumerable<string> Imports(IEnumerable<UsingDirectiveSyntax> usings)
        {
            foreach (UsingDirectiveSyntax directive in usings)
            {
                if (directive.Alias is null && directive.StaticKeyword.Text.Length == 0 && directive.Name is not null)
                {
                    string imported = directive.Name.ToString();
                    yield return imported.StartsWith("global::", System.StringComparison.Ordinal)
                        ? imported.Substring("global::".Length)
                        : imported;
                }
            }
        }

        public bool Equals(UnresolvedName other) => Name == other.Name && Levels.SequenceEqual(other.Levels);

        public override bool Equals(object? obj) => obj is UnresolvedName other && Equals(other);

        public override int GetHashCode() => Name.GetHashCode();
    }
}
