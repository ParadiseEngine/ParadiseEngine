using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Paradise.ECS.Generators;

/// <summary>
/// Source generator for entity, chunk and world systems.
/// Generates IDs, constructors, dispatch methods, metadata and schedule setup.
/// </summary>
[Generator]
public class SystemGenerator : IIncrementalGenerator
{
    private const string IEntitySystemFullName = "Paradise.ECS.IEntitySystem";
    private const string IChunkSystemFullName = "Paradise.ECS.IChunkSystem";
    private const string IWorldSystemFullName = "Paradise.ECS.IWorldSystem";
    private const string ComponentAttributeFullName = "Paradise.ECS.ComponentAttribute";
    private const string DefaultConfigAttributeFullName = "Paradise.ECS.DefaultConfigAttribute";
    private const string SuppressGlobalUsingsAttributeFullName = "Paradise.ECS.SuppressGlobalUsingsAttribute";
    private const string SnapshotReadSystemsAttributeFullName = "Paradise.ECS.SnapshotReadSystemsAttribute";
    private const string QueryableAttributeFullName = "Paradise.ECS.QueryableAttribute";
    private const string IConfigFullName = "Paradise.ECS.IConfig";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var systemTypes = context.SyntaxProvider.CreateSyntaxProvider(
            predicate: static (node, _) => node is StructDeclarationSyntax { BaseList: not null },
            transform: static (ctx, _) => GetSystemInfo(ctx))
            .Where(static x => x is not null)
            .Select(static (x, _) => x!.Value);

        var componentCount = GeneratorUtilities.CreateRequiredComponentBitsProvider(context);

        var defaultConfig = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                DefaultConfigAttributeFullName,
                predicate: static (node, _) => node is StructDeclarationSyntax or ClassDeclarationSyntax,
                transform: static (ctx, _) => ExtractDefaultConfigFQN(ctx))
            .Where(static x => x is not null)
            .Collect();

        var suppressGlobalUsings = context.CompilationProvider
            .Select(static (compilation, _) =>
                compilation.Assembly.GetAttributes()
                    .Any(a => a.AttributeClass?.ToDisplayString() == SuppressGlobalUsingsAttributeFullName));

        // [assembly: SnapshotReadSystems] switches to the snapshot codegen path: read-only fields
        // bind to the read world passed to SystemSchedule.Run(world, readWorld).
        var snapshotReadSystems = context.CompilationProvider
            .Select(static (compilation, _) =>
                compilation.Assembly.GetAttributes()
                    .Any(a => a.AttributeClass?.ToDisplayString() == SnapshotReadSystemsAttributeFullName));

        // Collect [Queryable] types for resolving composition fields
        var queryableTypes = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                QueryableAttributeFullName,
                predicate: static (node, _) => node is StructDeclarationSyntax,
                transform: static (ctx, _) => GetQueryableLookupInfo(ctx))
            .Where(static x => x is not null)
            .Select(static (x, _) => x!.Value)
            .Collect();

        var collected = systemTypes.Collect()
            .Combine(componentCount)
            .Combine(defaultConfig)
            .Combine(suppressGlobalUsings)
            .Combine(queryableTypes)
            .Combine(snapshotReadSystems);

        context.RegisterSourceOutput(collected, static (ctx, data) =>
            GenerateSystemCode(ctx,
                data.Left.Left.Left.Left.Left,
                data.Left.Left.Left.Left.Right,
                data.Left.Left.Left.Right,
                data.Left.Left.Right,
                data.Left.Right,
                data.Right));
    }

    // ===================== Discovery =====================

    private static SystemInfo? GetSystemInfo(GeneratorSyntaxContext context)
    {
        if (context.Node is not StructDeclarationSyntax structSyntax)
            return null;

        var symbol = context.SemanticModel.GetDeclaredSymbol(structSyntax);
        if (symbol is not INamedTypeSymbol typeSymbol)
            return null;

        SystemKind? kind = null;
        foreach (var iface in typeSymbol.AllInterfaces)
        {
            var fqn = iface.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (fqn == "global::" + IEntitySystemFullName) kind = SystemKind.Entity;
            else if (fqn == "global::" + IChunkSystemFullName) kind = SystemKind.Chunk;
            else if (fqn == "global::" + IWorldSystemFullName) kind = SystemKind.World;
        }

        if (kind == null) return null;

        var fullyQualifiedName = GeneratorUtilities.GetFullyQualifiedName(typeSymbol);
        var isRefStruct = typeSymbol.IsRefLikeType;
        var isPartial = structSyntax.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword));
        var ns = GeneratorUtilities.GetNamespace(typeSymbol);
        var typeName = typeSymbol.Name;
        var containingTypes = GeneratorUtilities.GetContainingTypes(typeSymbol);

        // Analyze fields
        var fields = new List<SystemFieldInfo>();
        bool hasInvalidFields = false;
        foreach (var member in typeSymbol.GetMembers())
        {
            if (member is not IFieldSymbol field || field.IsStatic) continue;

            var fieldInfo = AnalyzeField(field);
            if (fieldInfo == null)
            {
                // Store error type info for potential queryable resolution later
                bool fieldIsRef = field.RefKind != RefKind.None;
                bool fieldIsRefReadOnly = fieldIsRef && IsRefReadOnlySyntax(field);
                string? errorTypeName = null;
                string? errorContainingTypeFqn = null;
                if (field.Type is IErrorTypeSymbol errorType)
                {
                    errorTypeName = errorType.Name;
                    errorContainingTypeFqn = TryGetErrorContainingTypeFqn(errorType);
                }

                hasInvalidFields = true;
                fields.Add(new SystemFieldInfo(
                    field.Name, FieldKind.Invalid, fieldIsRefReadOnly,
                    field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    null, ImmutableArray<QueryableComponentAccess>.Empty,
                    ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                    isRefField: fieldIsRef, errorTypeName: errorTypeName,
                    errorContainingTypeFqn: errorContainingTypeFqn,
                    isCurrentTick: HasCurrentTickAttribute(field),
                    isIgnoreTags: HasIgnoreTagsAttribute(field)));
            }
            else
            {
                fields.Add(fieldInfo.Value);
            }
        }

        // Read attributes on the system struct
        var afterSystems = new List<string>();
        var beforeSystems = new List<string>();
        var withoutComponents = new List<string>();
        var withAnyComponents = new List<string>();
        var requiredComponents = new List<string>();

        foreach (var attr in typeSymbol.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is not { IsGenericType: true }) continue;

            var metadataName = attrClass.OriginalDefinition.ToDisplayString();
            var typeArg = attrClass.TypeArguments.FirstOrDefault();
            if (typeArg is not INamedTypeSymbol typeArgNamed) continue;

            var typeArgFQN = GeneratorUtilities.GetFullyQualifiedName(typeArgNamed);

            if (metadataName.StartsWith("Paradise.ECS.AfterAttribute<", StringComparison.Ordinal))
                afterSystems.Add(typeArgFQN);
            else if (metadataName.StartsWith("Paradise.ECS.BeforeAttribute<", StringComparison.Ordinal))
                beforeSystems.Add(typeArgFQN);
            else if (metadataName.StartsWith("Paradise.ECS.WithoutAttribute<", StringComparison.Ordinal))
                withoutComponents.Add(typeArgFQN + ".TypeId");
            else if (metadataName.StartsWith("Paradise.ECS.WithAnyAttribute<", StringComparison.Ordinal))
                withAnyComponents.Add(typeArgFQN + ".TypeId");
            else if (metadataName.StartsWith("Paradise.ECS.WithManagedAttribute<", StringComparison.Ordinal))
                requiredComponents.AddRange(attrClass.TypeArguments.Select(t => GeneratorUtilities.GetFullyQualifiedName((INamedTypeSymbol)t) + ".SlotTypeId"));
            else if (metadataName.StartsWith("Paradise.ECS.WithoutManagedAttribute<", StringComparison.Ordinal))
                withoutComponents.AddRange(attrClass.TypeArguments.Select(t => GeneratorUtilities.GetFullyQualifiedName((INamedTypeSymbol)t) + ".SlotTypeId"));
            else if (metadataName.StartsWith("Paradise.ECS.WithManagedAnyAttribute<", StringComparison.Ordinal))
                withAnyComponents.AddRange(attrClass.TypeArguments.Select(t => GeneratorUtilities.GetFullyQualifiedName((INamedTypeSymbol)t) + ".SlotTypeId"));
        }

        return new SystemInfo(
            fullyQualifiedName,
            typeSymbol.Locations.FirstOrDefault() ?? Location.None,
            isRefStruct, isPartial, ns, typeName, containingTypes,
            kind.Value,
            fields.ToImmutableArray(),
            afterSystems.ToImmutableArray(),
            beforeSystems.ToImmutableArray(),
            withoutComponents.ToImmutableArray(),
            withAnyComponents.ToImmutableArray(),
            hasInvalidFields, requiredComponents.ToImmutableArray());
    }

    // ===================== Queryable Lookup =====================

    private static QueryableLookupInfo? GetQueryableLookupInfo(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol)
            return null;

        var fqn = GeneratorUtilities.GetFullyQualifiedName(typeSymbol);
        var containingTypes = GeneratorUtilities.GetContainingTypes(typeSymbol);
        var prefix = containingTypes.IsEmpty
            ? typeSymbol.Name
            : string.Join("", containingTypes.Select(ct => ct.Name)) + typeSymbol.Name;

        // Read the Singleton flag from [Queryable(Singleton = true)]
        bool isSingleton = false;
        foreach (var attr in ctx.Attributes)
        {
            foreach (var namedArg in attr.NamedArguments)
            {
                if (namedArg.Key == "Singleton" && namedArg.Value.Value is bool singleton)
                    isSingleton = singleton;
            }
        }

        // Collect With/Without/WithAny/Optional component info, and whether the queryable
        // filters rows by tag ([WithTag]/[WithoutTag]).
        var withComponents = new List<QueryableComponentAccess>();
        var withoutComponents = new List<string>();
        var withAnyComponents = new List<string>();
        var optionalComponents = new List<QueryableComponentAccess>();
        var isFiltered = false;

        foreach (var attr in typeSymbol.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is not { IsGenericType: true }) continue;

            var origName = attrClass.OriginalDefinition.Name;
            var origNs = attrClass.OriginalDefinition.ContainingNamespace?.ToDisplayString();
            if (origNs != "Paradise.ECS") continue;

            if (origName is "WithManagedAttribute" or "WithoutManagedAttribute" or "WithManagedAnyAttribute")
            {
                foreach (var managedType in attrClass.TypeArguments.OfType<INamedTypeSymbol>())
                {
                    var managedFqn = GeneratorUtilities.GetFullyQualifiedName(managedType);
                    if (origName == "WithManagedAttribute")
                        withComponents.Add(new QueryableComponentAccess(managedFqn, isReadOnly: true, queryOnly: true, isManaged: true));
                    else if (origName == "WithoutManagedAttribute")
                        withoutComponents.Add(managedFqn + ".SlotTypeId");
                    else
                        withAnyComponents.Add(managedFqn + ".SlotTypeId");
                }
                continue;
            }

            var typeArg = attrClass.TypeArguments.FirstOrDefault();
            if (typeArg is not INamedTypeSymbol compType) continue;

            var compFQN = GeneratorUtilities.GetFullyQualifiedName(compType);

            if (origName == "WithAttribute")
            {
                bool isReadOnly = false;
                bool queryOnly = false;
                foreach (var arg in attr.NamedArguments)
                {
                    if (arg.Key == "IsReadOnly" && arg.Value.Value is bool ro) isReadOnly = ro;
                    if (arg.Key == "QueryOnly" && arg.Value.Value is bool qo) queryOnly = qo;
                }
                withComponents.Add(new QueryableComponentAccess(compFQN, isReadOnly, queryOnly));
            }
            else if (origName == "OptionalAttribute")
            {
                bool isReadOnly = false;
                foreach (var arg in attr.NamedArguments)
                {
                    if (arg.Key == "IsReadOnly" && arg.Value.Value is bool ro) isReadOnly = ro;
                }
                optionalComponents.Add(new QueryableComponentAccess(compFQN, isReadOnly, queryOnly: false));
            }
            else if (origName == "WithoutAttribute")
            {
                withoutComponents.Add(compFQN + ".TypeId");
            }
            else if (origName == "WithAnyAttribute")
            {
                withAnyComponents.Add(compFQN + ".TypeId");
            }
            else if (origName is "WithTagAttribute" or "WithoutTagAttribute")
            {
                isFiltered = true;
            }
        }

        return new QueryableLookupInfo(
            prefix, fqn, isSingleton,
            withComponents.ToImmutableArray(),
            withoutComponents.ToImmutableArray(),
            withAnyComponents.ToImmutableArray(),
            optionalComponents.ToImmutableArray(),
            isFiltered);
    }

    /// <summary>
    /// Resolves fields whose generated queryable view types are not yet available to semantic analysis.
    /// These appear as error types because QueryableGenerator output isn't visible to SystemGenerator.
    /// Matches nested views (<c>PlayerAvatar.Entity</c>, <c>CameraFrame.Singleton</c>) via the
    /// containing queryable. Suffix names (<c>PlayerAvatarEntity</c>) still resolve if a
    /// project defines them; the generator no longer emits those aliases.
    /// </summary>
    private static SystemInfo ResolveQueryableFields(
        SystemInfo sys,
        Dictionary<string, QueryableLookupInfo> queryableLookup,
        Dictionary<string, QueryableLookupInfo> queryableByFqn)
    {
        bool anyResolved = false;
        var resolvedFields = new List<SystemFieldInfo>();

        foreach (var field in sys.Fields)
        {
            if (field.Kind != FieldKind.Invalid || field.ErrorTypeName == null)
            {
                resolvedFields.Add(field);
                continue;
            }

            if (TryResolveQueryableField(field, queryableLookup, queryableByFqn, out var matched, out var resolvedKind))
            {
                anyResolved = true;
                resolvedFields.Add(new SystemFieldInfo(
                    field.FieldName, resolvedKind, field.IsReadOnly,
                    field.TypeFQN, matched.FQN,
                    matched.WithComponents,
                    matched.WithoutComponents,
                    matched.WithAnyComponents,
                    queryableOptionalComponents: matched.OptionalComponents,
                    isRefField: true,
                    isCurrentTick: field.IsCurrentTick,
                    isIgnoreTags: field.IsIgnoreTags));
            }
            else
            {
                resolvedFields.Add(field);
            }
        }

        if (!anyResolved) return sys;

        bool hasInvalidFields = resolvedFields.Any(f => f.Kind == FieldKind.Invalid);
        return new SystemInfo(
            sys.FullyQualifiedName, sys.Location,
            sys.IsRefStruct, sys.IsPartial,
            sys.Namespace, sys.TypeName, sys.ContainingTypes,
            sys.Kind, resolvedFields.ToImmutableArray(),
            sys.AfterSystems, sys.BeforeSystems,
            sys.WithoutComponents, sys.WithAnyComponents,
            hasInvalidFields, sys.RequiredComponents);
    }

    private static bool TryResolveQueryableField(
        SystemFieldInfo field,
        Dictionary<string, QueryableLookupInfo> queryableLookup,
        Dictionary<string, QueryableLookupInfo> queryableByFqn,
        out QueryableLookupInfo matched,
        out FieldKind resolvedKind)
    {
        matched = default;
        resolvedKind = FieldKind.Invalid;
        var name = field.ErrorTypeName;
        if (name is null) return false;

        // Nested view: PlayerAvatar.Entity, CameraFrame.Singleton, ItemInstance.Segments, …
        if (field.ErrorContainingTypeFqn is not null
            && queryableByFqn.TryGetValue(field.ErrorContainingTypeFqn, out var nested)
            && TryGetNestedViewKind(name, nested.IsSingleton, out resolvedKind))
        {
            matched = nested;
            return true;
        }

        return TryGetAliasedViewKind(name, queryableLookup, out matched, out resolvedKind);
    }

    private static bool TryGetNestedViewKind(string viewName, bool isSingletonQueryable, out FieldKind kind)
    {
        kind = viewName switch
        {
            "ReadLookup" => FieldKind.CompositionReadLookup,
            "WriteLookup" => FieldKind.CompositionWriteLookup,
            "Entity" => FieldKind.CompositionData,
            "Chunk" => FieldKind.CompositionChunkData,
            "Segments" => FieldKind.CompositionSegments,
            "Singleton" when isSingletonQueryable => FieldKind.CompositionSingleton,
            _ => FieldKind.Invalid
        };
        return kind != FieldKind.Invalid;
    }

    private static bool TryGetAliasedViewKind(
        string name,
        Dictionary<string, QueryableLookupInfo> queryableLookup,
        out QueryableLookupInfo matched,
        out FieldKind resolvedKind)
    {
        matched = default;
        resolvedKind = FieldKind.Invalid;

        if (name.EndsWith("ReadLookup", StringComparison.Ordinal) && name.Length > 10)
        {
            var prefix = name.Substring(0, name.Length - 10);
            if (queryableLookup.TryGetValue(prefix, out matched))
            {
                resolvedKind = FieldKind.CompositionReadLookup;
                return true;
            }
        }
        else if (name.EndsWith("WriteLookup", StringComparison.Ordinal) && name.Length > 11)
        {
            var prefix = name.Substring(0, name.Length - 11);
            if (queryableLookup.TryGetValue(prefix, out matched))
            {
                resolvedKind = FieldKind.CompositionWriteLookup;
                return true;
            }
        }
        else if (name.EndsWith("Entity", StringComparison.Ordinal) && name.Length > 6)
        {
            var prefix = name.Substring(0, name.Length - 6);
            if (queryableLookup.TryGetValue(prefix, out matched))
            {
                resolvedKind = FieldKind.CompositionData;
                return true;
            }
        }
        else if (name.EndsWith("Segments", StringComparison.Ordinal) && name.Length > 8)
        {
            var prefix = name.Substring(0, name.Length - 8);
            if (queryableLookup.TryGetValue(prefix, out matched))
            {
                resolvedKind = FieldKind.CompositionSegments;
                return true;
            }
        }
        else if (name.EndsWith("Singleton", StringComparison.Ordinal) && name.Length > 9)
        {
            var prefix = name.Substring(0, name.Length - 9);
            if (queryableLookup.TryGetValue(prefix, out var singletonInfo) && singletonInfo.IsSingleton)
            {
                matched = singletonInfo;
                resolvedKind = FieldKind.CompositionSingleton;
                return true;
            }
        }
        else if (name.EndsWith("Chunk", StringComparison.Ordinal) && name.Length > 5)
        {
            var prefix = name.Substring(0, name.Length - 5);
            if (queryableLookup.TryGetValue(prefix, out matched))
            {
                resolvedKind = FieldKind.CompositionChunkData;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Containing queryable of a generated nested view (<c>PlayerAvatar.Entity</c>).
    /// Prefers the semantic containing type so nested classes/namespaces keep a real FQN;
    /// error types fall back to the display-string prefix.
    /// </summary>
    private static string? TryGetErrorContainingTypeFqn(IErrorTypeSymbol errorType)
    {
        if (errorType.ContainingType is INamedTypeSymbol containing
            && containing.TypeKind != Microsoft.CodeAnalysis.TypeKind.Error)
            return GeneratorUtilities.GetFullyQualifiedName(containing);

        var display = errorType.ToDisplayString();
        if (display.StartsWith("global::", StringComparison.Ordinal))
            display = display.Substring("global::".Length);
        var lastDot = display.LastIndexOf('.');
        return lastDot > 0 ? display.Substring(0, lastDot) : null;
    }

    // ===================== Field Analysis =====================

    private static SystemFieldInfo? AnalyzeField(IFieldSymbol field)
    {
        var fieldType = field.Type;
        bool isRef = field.RefKind != RefKind.None;
        bool isRefReadOnly = isRef && IsRefReadOnlySyntax(field);
        bool isCurrentTick = HasCurrentTickAttribute(field);
        bool isIgnoreTags = HasIgnoreTagsAttribute(field);

        var directManagedType = fieldType as INamedTypeSymbol;
        if (directManagedType is { IsGenericType: true } managedSpan &&
            managedSpan.ContainingNamespace.ToDisplayString() == "System" &&
            managedSpan.Name is "Span" or "ReadOnlySpan")
            directManagedType = managedSpan.TypeArguments[0] as INamedTypeSymbol;
        if (directManagedType != null && HasManagedComponentAttribute(directManagedType))
        {
            return new SystemFieldInfo(
                field.Name, FieldKind.InvalidManagedAccess, false,
                fieldType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                GeneratorUtilities.GetFullyQualifiedName(directManagedType),
                ImmutableArray<QueryableComponentAccess>.Empty,
                ImmutableArray<string>.Empty, ImmutableArray<string>.Empty);
        }

        // ref T or ref readonly T where T has [Component] or [Tag] attribute → InlineComponent
        if (isRef && fieldType is INamedTypeSymbol refNamedType)
        {
            if (HasComponentOrTagAttribute(refNamedType))
            {
                return new SystemFieldInfo(
                    field.Name, FieldKind.InlineComponent, isRefReadOnly,
                    fieldType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    GeneratorUtilities.GetFullyQualifiedName(refNamedType),
                    ImmutableArray<QueryableComponentAccess>.Empty,
                    ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                    isCurrentTick: isCurrentTick, isIgnoreTags: isIgnoreTags);
            }
        }

        // EntityCommandBuffer field → CommandBuffer
        if (!isRef && fieldType is INamedTypeSymbol namedType &&
            namedType.ToDisplayString() == "Paradise.ECS.EntityCommandBuffer")
        {
            return new SystemFieldInfo(
                field.Name, FieldKind.CommandBuffer, false,
                "global::Paradise.ECS.EntityCommandBuffer",
                null, ImmutableArray<QueryableComponentAccess>.Empty,
                ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                isCurrentTick: isCurrentTick, isIgnoreTags: isIgnoreTags);
        }

        // SystemEventWriter field → EventWriter (deferred event emission; off-entity, no masks)
        if (!isRef && fieldType is INamedTypeSymbol eventWriterType &&
            eventWriterType.ToDisplayString() == "Paradise.ECS.SystemEventWriter")
        {
            return new SystemFieldInfo(
                field.Name, FieldKind.EventWriter, false,
                "global::Paradise.ECS.SystemEventWriter",
                null, ImmutableArray<QueryableComponentAccess>.Empty,
                ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                isCurrentTick: isCurrentTick, isIgnoreTags: isIgnoreTags);
        }

        // SystemEventReader field → EventReader (reads last frame's events; off-entity, no masks)
        if (!isRef && fieldType is INamedTypeSymbol eventReaderType &&
            eventReaderType.ToDisplayString() == "Paradise.ECS.SystemEventReader")
        {
            return new SystemFieldInfo(
                field.Name, FieldKind.EventReader, false,
                "global::Paradise.ECS.SystemEventReader",
                null, ImmutableArray<QueryableComponentAccess>.Empty,
                ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                isCurrentTick: isCurrentTick, isIgnoreTags: isIgnoreTags);
        }

        // Entity field → EntityHandle (for entity systems)
        if (!isRef && fieldType is INamedTypeSymbol entityType &&
            entityType.ToDisplayString() == "Paradise.ECS.Entity")
        {
            return new SystemFieldInfo(
                field.Name, FieldKind.EntityHandle, false,
                "global::Paradise.ECS.Entity",
                null, ImmutableArray<QueryableComponentAccess>.Empty,
                ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                isCurrentTick: isCurrentTick, isIgnoreTags: isIgnoreTags);
        }

        // EntityComponentReader<T> / EntityComponentWriter<T> where T has [Component]:
        // arbitrary-entity access, dependency but not query filter.
        if (!isRef && fieldType is INamedTypeSymbol accessorType && accessorType.IsGenericType)
        {
            var accessorDefinition = accessorType.OriginalDefinition;
            bool isReader =
                accessorDefinition.Name == "EntityComponentReader" &&
                accessorDefinition.ContainingNamespace?.ToDisplayString() == "Paradise.ECS";
            bool isWriter =
                accessorDefinition.Name == "EntityComponentWriter" &&
                accessorDefinition.ContainingNamespace?.ToDisplayString() == "Paradise.ECS";

            // A managed singleton is a lookup bound to one entity: same slot access, masks and world binding.
            bool isManagedReader = accessorDefinition.Name is "ReadOnlyManagedLookup" or "ReadOnlyManagedSingleton" &&
                accessorDefinition.ContainingNamespace?.ToDisplayString() == "Paradise.ECS";
            bool isManagedWriter = accessorDefinition.Name is "ManagedLookup" or "ManagedSingleton" &&
                accessorDefinition.ContainingNamespace?.ToDisplayString() == "Paradise.ECS";
            if ((isManagedReader || isManagedWriter) &&
                accessorType.TypeArguments[0] is INamedTypeSymbol managedComponent &&
                HasManagedComponentAttribute(managedComponent))
            {
                return new SystemFieldInfo(
                    field.Name, isManagedReader ? FieldKind.ReadOnlyManagedLookup : FieldKind.ManagedLookup,
                    isManagedReader, accessorType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    GeneratorUtilities.GetFullyQualifiedName(managedComponent),
                    ImmutableArray<QueryableComponentAccess>.Empty,
                    ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                    isCurrentTick: isCurrentTick, isIgnoreTags: isIgnoreTags);
            }

            if ((isReader || isWriter) &&
                accessorType.TypeArguments[0] is INamedTypeSymbol componentType &&
                HasComponentOrTagAttribute(componentType))
            {
                return new SystemFieldInfo(
                    field.Name,
                    isReader ? FieldKind.EntityComponentReader : FieldKind.EntityComponentWriter,
                    isReader,
                    accessorType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    GeneratorUtilities.GetFullyQualifiedName(componentType),
                    ImmutableArray<QueryableComponentAccess>.Empty,
                    ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                    isCurrentTick: isCurrentTick, isIgnoreTags: isIgnoreTags);
            }
        }

        if (!isRef && fieldType is INamedTypeSymbol spanType && spanType.IsGenericType)
        {
            var origDef = spanType.OriginalDefinition;

            if (origDef.Name == "ReadOnlySpan" &&
                origDef.ContainingNamespace?.ToDisplayString() == "System" &&
                spanType.TypeArguments[0] is INamedTypeSymbol entitySpanArg &&
                entitySpanArg.ToDisplayString() == "Paradise.ECS.Entity")
            {
                return new SystemFieldInfo(
                    field.Name, FieldKind.EntitySpan, true,
                    "global::System.ReadOnlySpan<global::Paradise.ECS.Entity>",
                    null, ImmutableArray<QueryableComponentAccess>.Empty,
                    ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                    isCurrentTick: isCurrentTick, isIgnoreTags: isIgnoreTags);
            }

            if (origDef.Name == "Span" &&
                origDef.ContainingNamespace?.ToDisplayString() == "System" &&
                spanType.TypeArguments[0] is INamedTypeSymbol spanArg &&
                HasComponentOrTagAttribute(spanArg))
            {
                return new SystemFieldInfo(
                    field.Name, FieldKind.InlineSpan, false,
                    fieldType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    GeneratorUtilities.GetFullyQualifiedName(spanArg),
                    ImmutableArray<QueryableComponentAccess>.Empty,
                    ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                    isCurrentTick: isCurrentTick, isIgnoreTags: isIgnoreTags);
            }

            if (origDef.Name == "ReadOnlySpan" &&
                origDef.ContainingNamespace?.ToDisplayString() == "System" &&
                spanType.TypeArguments[0] is INamedTypeSymbol rosArg &&
                HasComponentOrTagAttribute(rosArg))
            {
                return new SystemFieldInfo(
                    field.Name, FieldKind.InlineSpan, true,
                    fieldType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    GeneratorUtilities.GetFullyQualifiedName(rosArg),
                    ImmutableArray<QueryableComponentAccess>.Empty,
                    ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                    isCurrentTick: isCurrentTick, isIgnoreTags: isIgnoreTags);
            }
        }

        return null;
    }

    private static bool HasCurrentTickAttribute(IFieldSymbol field) =>
        HasAttribute(field, "Paradise.ECS.CurrentTickAttribute");

    private static bool HasIgnoreTagsAttribute(IFieldSymbol field) =>
        HasAttribute(field, "Paradise.ECS.IgnoreTagsAttribute");

    private static bool HasAttribute(IFieldSymbol field, string fullName)
    {
        foreach (var attr in field.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == fullName)
                return true;
        }
        return false;
    }

    private static bool IsRefReadOnlySyntax(IFieldSymbol field)
    {
        foreach (var syntaxRef in field.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax() is VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax varDecl
                })
            {
                if (varDecl.Type is RefTypeSyntax refType)
                    return refType.ReadOnlyKeyword.IsKind(SyntaxKind.ReadOnlyKeyword);
            }
        }
        return false;
    }

    private static bool HasManagedComponentAttribute(INamedTypeSymbol type) =>
        type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Paradise.ECS.ManagedComponentAttribute");

    private static bool HasComponentOrTagAttribute(INamedTypeSymbol type)
    {
        foreach (var attr in type.GetAttributes())
        {
            var name = attr.AttributeClass?.ToDisplayString();
            if (name != null &&
                (name.StartsWith("Paradise.ECS.ComponentAttribute", StringComparison.Ordinal) ||
                 name.StartsWith("Paradise.ECS.TagAttribute", StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static string? ExtractDefaultConfigFQN(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol typeSymbol) return null;

        var iConfig = context.SemanticModel.Compilation.GetTypeByMetadataName(IConfigFullName);
        if (iConfig == null) return null;
        if (!typeSymbol.AllInterfaces.Contains(iConfig, SymbolEqualityComparer.Default)) return null;

        return GeneratorUtilities.GetFullyQualifiedName(typeSymbol);
    }

    // ===================== Code Generation =====================

    private static void GenerateSystemCode(
        SourceProductionContext context,
        ImmutableArray<SystemInfo> systems,
        int componentCount,
        ImmutableArray<string?> defaultConfigs,
        bool suppressGlobalUsings,
        ImmutableArray<QueryableLookupInfo> queryableTypes,
        bool snapshotReadSystems)
    {
        if (systems.IsEmpty) return;

        // Build queryable lookups: FQN for nested PlayerAvatar.Entity / CameraFrame.Singleton
        // field types, prefix for leftover suffix names if a project still defines them.
        var queryableLookup = new Dictionary<string, QueryableLookupInfo>(StringComparer.Ordinal);
        var queryableByFqn = new Dictionary<string, QueryableLookupInfo>(StringComparer.Ordinal);
        foreach (var q in queryableTypes)
        {
            queryableLookup[q.Prefix] = q;
            queryableByFqn[q.FQN] = q;
        }

        // Resolve error-type fields that match queryable patterns
        var sorted = systems
            .Select(s => ResolveQueryableFields(s, queryableLookup, queryableByFqn))
            .OrderBy(s => s.FullyQualifiedName, StringComparer.Ordinal)
            .ToList();

        // Determine concrete types
        var maskType = GeneratorUtilities.GetOptimalMaskType(componentCount);
        var configType = defaultConfigs.FirstOrDefault(c => c != null) ?? "Paradise.ECS.DefaultConfig";
        var configTypeFull = $"global::{configType}";

        // Validate
        foreach (var sys in sorted)
        {
            if (!sys.IsRefStruct)
                context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.SystemMustBeRefStruct, sys.Location, sys.FullyQualifiedName));
            if (!sys.IsPartial)
                context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.SystemMustBePartial, sys.Location, sys.FullyQualifiedName));

            foreach (var field in sys.Fields)
            {
                if (field.Kind == FieldKind.InvalidManagedAccess)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.ManagedComponentBatchAccessNotSupported, sys.Location, field.ComponentFQN));

                if (field.Kind == FieldKind.ManagedLookup && sys.Kind != SystemKind.World)
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.ManagedLookupRequiresWorldSystem, sys.Location, field.FieldName, sys.FullyQualifiedName));

                if (field.Kind == FieldKind.Invalid)
                {
                    // A TQueryable.Singleton field on a queryable that did not opt into
                    // Singleton = true gets a targeted diagnostic instead of the generic one.
                    if (TryGetNonSingletonQueryable(field, queryableLookup, queryableByFqn, out var nonSingletonFQN))
                        context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.SingletonFieldOnNonSingletonQueryable, sys.Location, field.FieldName, sys.FullyQualifiedName, nonSingletonFQN));
                    else
                        context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.SystemInvalidFieldType, sys.Location, field.FieldName, sys.FullyQualifiedName, field.TypeFQN));
                }

                // [CurrentTick] applies only to read-only fields that can bind to either world.
                if (field.IsCurrentTick && field.Kind != FieldKind.Invalid && !IsValidCurrentTickField(field))
                    context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.CurrentTickInvalidField, sys.Location, field.FieldName, sys.FullyQualifiedName));

                if (field.IsIgnoreTags && field.Kind != FieldKind.Invalid && !IsValidIgnoreTagsField(field))
                    context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.IgnoreTagsInvalidField, sys.Location, field.FieldName, sys.FullyQualifiedName));

                // IChunkSystem with entity-mode fields
                if (sys.Kind == SystemKind.Chunk && IsEntityModeField(field.Kind))
                    context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.ChunkSystemHasEntityFields, sys.Location, field.FieldName, sys.FullyQualifiedName));

                // IEntitySystem with chunk-mode fields
                if (sys.Kind == SystemKind.Entity && IsChunkModeField(field.Kind))
                    context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.EntitySystemHasChunkFields, sys.Location, field.FieldName, sys.FullyQualifiedName));

                // IWorldSystem only accepts whole-query fields, arbitrary-entity accessors,
                // command/event handles, and singletons. Segments are world-system only.
                // Singleton fields are valid on every system kind.
                bool worldFieldMismatch =
                    (sys.Kind == SystemKind.World && field.Kind is not (FieldKind.CompositionSegments or FieldKind.CompositionSingleton or FieldKind.CommandBuffer or FieldKind.EventWriter or FieldKind.EventReader or FieldKind.EntityComponentReader or FieldKind.EntityComponentWriter or FieldKind.ManagedLookup or FieldKind.ReadOnlyManagedLookup or FieldKind.CompositionReadLookup or FieldKind.CompositionWriteLookup or FieldKind.Invalid or FieldKind.InvalidManagedAccess)) ||
                    (sys.Kind != SystemKind.World && IsWorldModeField(field.Kind));
                if (worldFieldMismatch)
                    context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.WorldSystemInvalidField, sys.Location, field.FieldName, sys.FullyQualifiedName));

                if (IsDisallowedTagBatchClaim(field, queryableByFqn))
                {
                    var view = field.Kind == FieldKind.CompositionChunkData ? "Chunk" : "Segments";
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.TagFilterOnBatchClaim,
                        sys.Location, field.FieldName, sys.FullyQualifiedName,
                        field.ComponentFQN ?? field.TypeFQN, view));
                }
            }
        }

        // Filter to valid systems
        var valid = sorted.Where(s => s.IsRefStruct && s.IsPartial && !s.HasInvalidFields && !s.Fields.Any(f => f.Kind == FieldKind.InvalidManagedAccess)).ToList();
        valid = valid.Where(s =>
        {
            foreach (var f in s.Fields)
            {
                if (f.Kind == FieldKind.ManagedLookup && s.Kind != SystemKind.World) return false;
                if (f.IsCurrentTick && !IsValidCurrentTickField(f)) return false;
                if (f.IsIgnoreTags && !IsValidIgnoreTagsField(f)) return false;
                if (s.Kind == SystemKind.Chunk && IsEntityModeField(f.Kind)) return false;
                if (s.Kind == SystemKind.Entity && IsChunkModeField(f.Kind)) return false;
                if (s.Kind == SystemKind.World && f.Kind is not (FieldKind.CompositionSegments or FieldKind.CompositionSingleton or FieldKind.CommandBuffer or FieldKind.EventWriter or FieldKind.EventReader or FieldKind.EntityComponentReader or FieldKind.EntityComponentWriter or FieldKind.ManagedLookup or FieldKind.ReadOnlyManagedLookup or FieldKind.CompositionReadLookup or FieldKind.CompositionWriteLookup)) return false;
                if (s.Kind != SystemKind.World && IsWorldModeField(f.Kind)) return false;
                if (IsDisallowedTagBatchClaim(f, queryableByFqn)) return false;
            }
            return true;
        }).ToList();

        if (valid.Count == 0) return;

        // Assign IDs (alphabetical, no manual IDs for systems currently)
        var systemsWithIds = new List<(SystemInfo Info, int SystemId)>();
        for (int i = 0; i < valid.Count; i++)
            systemsWithIds.Add((valid[i], i));

        // Compute component access for each system
        var accessMap = new Dictionary<string, ComponentAccess>();
        foreach (var (info, id) in systemsWithIds)
            accessMap[info.FullyQualifiedName] = ComputeComponentAccess(info);

        // Build DAG for compile-time cycle detection only
        var fqnToId = systemsWithIds.ToDictionary(s => s.Info.FullyQualifiedName, s => s.SystemId);
        var (hasCycle, cycleMembers) = DetectCycles(systemsWithIds, fqnToId);

        if (hasCycle)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.SystemCyclicDependency,
                systemsWithIds[0].Info.Location,
                string.Join(", ", cycleMembers)));
            return;
        }

        // Generate per-system partials
        foreach (var (info, id) in systemsWithIds)
        {
            GeneratePerSystemPartial(context, info, id, maskType, configTypeFull, snapshotReadSystems);
        }

        // Generate SystemRegistry
        GenerateSystemRegistry(context, systemsWithIds, accessMap, fqnToId, snapshotReadSystems);

        // Generate the schedule factory, AddAll extension and optional global aliases.
        GenerateScheduleSetup(context, systemsWithIds, maskType, configTypeFull, suppressGlobalUsings);
    }

    // ===================== Component Access Computation =====================

    private static ComponentAccess ComputeComponentAccess(SystemInfo sys)
    {
        var allComponents = new HashSet<string>(sys.RequiredComponents);
        var readComponents = new HashSet<string>();
        var writeComponents = new HashSet<string>();
        var freshReadComponents = new HashSet<string>();
        var withoutComponents = new HashSet<string>(sys.WithoutComponents);
        var withAnyComponents = new HashSet<string>(sys.WithAnyComponents);

        foreach (var field in sys.Fields)
        {
            if (field.Kind is FieldKind.Invalid or FieldKind.CommandBuffer or FieldKind.EventWriter or FieldKind.EventReader or FieldKind.EntityHandle or FieldKind.EntitySpan) continue;

            if (field.Kind is FieldKind.EntityComponentReader or FieldKind.ReadOnlyManagedLookup)
            {
                if (field.ComponentFQN == null) continue;
                readComponents.Add(field.ComponentIdExpression);
                if (field.IsCurrentTick)
                    freshReadComponents.Add(field.ComponentIdExpression);
            }
            else if (field.Kind is FieldKind.EntityComponentWriter or FieldKind.ManagedLookup)
            {
                if (field.ComponentFQN == null) continue;
                readComponents.Add(field.ComponentIdExpression);
                writeComponents.Add(field.ComponentIdExpression);
            }
            else if (field.Kind is FieldKind.CompositionReadLookup or FieldKind.CompositionWriteLookup)
            {
                foreach (var comp in field.QueryableWithComponents)
                {
                    if (comp.QueryOnly) continue;
                    readComponents.Add(comp.ComponentIdExpression);
                    if (field.Kind == FieldKind.CompositionWriteLookup && !comp.IsReadOnly)
                        writeComponents.Add(comp.ComponentIdExpression);
                    else if (field.Kind == FieldKind.CompositionReadLookup && field.IsCurrentTick)
                        freshReadComponents.Add(comp.ComponentIdExpression);
                }
                foreach (var comp in field.QueryableOptionalComponents)
                {
                    readComponents.Add(comp.ComponentIdExpression);
                    if (field.Kind == FieldKind.CompositionWriteLookup && !comp.IsReadOnly)
                        writeComponents.Add(comp.ComponentIdExpression);
                    else if (field.Kind == FieldKind.CompositionReadLookup && field.IsCurrentTick)
                        freshReadComponents.Add(comp.ComponentIdExpression);
                }
            }

            if (field.Kind is FieldKind.InlineComponent or FieldKind.InlineSpan)
            {
                if (field.ComponentFQN == null) continue;
                allComponents.Add(field.ComponentIdExpression);
                readComponents.Add(field.ComponentIdExpression);
                if (!field.IsReadOnly)
                    writeComponents.Add(field.ComponentIdExpression);
                else if (field.IsCurrentTick)
                    freshReadComponents.Add(field.ComponentIdExpression);
            }
            else if (field.Kind is FieldKind.CompositionData or FieldKind.CompositionChunkData or FieldKind.CompositionSegments)
            {
                foreach (var comp in field.QueryableWithComponents)
                {
                    allComponents.Add(comp.ComponentIdExpression);
                    // QueryOnly components are used for filtering only — no data access
                    if (comp.QueryOnly) continue;
                    readComponents.Add(comp.ComponentIdExpression);
                    if (!field.IsReadOnly && !comp.IsReadOnly)
                        writeComponents.Add(comp.ComponentIdExpression);
                }
                // Optional components may be conditionally read/written at runtime,
                // so they must be included in access masks for conflict detection.
                foreach (var comp in field.QueryableOptionalComponents)
                {
                    readComponents.Add(comp.ComponentIdExpression);
                    if (!field.IsReadOnly && !comp.IsReadOnly)
                        writeComponents.Add(comp.ComponentIdExpression);
                }
                foreach (var c in field.QueryableWithoutComponents) withoutComponents.Add(c);
                foreach (var c in field.QueryableWithAnyComponents) withAnyComponents.Add(c);
            }
            else if (field.Kind is FieldKind.CompositionSingleton)
            {
                // Singleton components flow into the READ/WRITE masks (scheduling + snapshot
                // conflict detection) but NOT into the system's own query masks — the singleton
                // is world-level data resolved by its own query, not a per-entity filter.
                foreach (var comp in field.QueryableWithComponents)
                {
                    if (comp.QueryOnly) continue;
                    readComponents.Add(comp.ComponentIdExpression);
                    if (comp.IsReadOnly)
                    {
                        if (field.IsCurrentTick)
                            freshReadComponents.Add(comp.ComponentIdExpression);
                    }
                    else
                    {
                        writeComponents.Add(comp.ComponentIdExpression);
                    }
                }
                foreach (var comp in field.QueryableOptionalComponents)
                {
                    readComponents.Add(comp.ComponentIdExpression);
                    if (comp.IsReadOnly)
                    {
                        if (field.IsCurrentTick)
                            freshReadComponents.Add(comp.ComponentIdExpression);
                    }
                    else
                    {
                        writeComponents.Add(comp.ComponentIdExpression);
                    }
                }
            }
        }

        return new ComponentAccess(
            allComponents.ToImmutableArray(),
            readComponents.ToImmutableArray(),
            writeComponents.ToImmutableArray(),
            freshReadComponents.ToImmutableArray(),
            withoutComponents.ToImmutableArray(),
            withAnyComponents.ToImmutableArray());
    }

    // ===================== Compile-Time Cycle Detection =====================

    private static (bool HasCycle, List<string> CycleMembers) DetectCycles(
        List<(SystemInfo Info, int SystemId)> systems,
        Dictionary<string, int> fqnToId)
    {
        int n = systems.Count;
        var adj = new List<int>[n];
        var inDegree = new int[n];
        for (int i = 0; i < n; i++) adj[i] = new List<int>();

        // Explicit edges from [After<T>] / [Before<T>]
        foreach (var (info, id) in systems)
        {
            foreach (var afterFQN in info.AfterSystems)
            {
                if (fqnToId.TryGetValue(afterFQN, out var beforeId))
                {
                    adj[beforeId].Add(id);
                    inDegree[id]++;
                }
            }
            foreach (var beforeFQN in info.BeforeSystems)
            {
                if (fqnToId.TryGetValue(beforeFQN, out var afterId))
                {
                    adj[id].Add(afterId);
                    inDegree[afterId]++;
                }
            }
        }

        // Topological sort (Kahn's algorithm) — only checking for cycles
        var queue = new Queue<int>();
        for (int i = 0; i < n; i++)
            if (inDegree[i] == 0) queue.Enqueue(i);

        int visited = 0;
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            visited++;
            foreach (var succ in adj[node])
            {
                inDegree[succ]--;
                if (inDegree[succ] == 0) queue.Enqueue(succ);
            }
        }

        if (visited != n)
        {
            var cycleMembers = Enumerable.Range(0, n)
                .Where(i => inDegree[i] > 0)
                .Select(i => systems[i].Info.FullyQualifiedName)
                .ToList();
            return (true, cycleMembers);
        }

        return (false, new List<string>());
    }

    // ===================== Per-System Partial Generation =====================

    private static void GeneratePerSystemPartial(
        SourceProductionContext context,
        SystemInfo sys,
        int systemId,
        string maskType,
        string configType,
        bool snapshotReadSystems)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using Paradise.ECS;");
        sb.AppendLine();

        var hasNs = sys.Namespace != null;
        var baseIndent = hasNs ? "    " : "";
        if (hasNs)
        {
            sb.AppendLine($"namespace {sys.Namespace}");
            sb.AppendLine("{");
        }

        var indent = baseIndent;
        foreach (var ct in sys.ContainingTypes)
        {
            sb.AppendLine($"{indent}partial {ct.Keyword} {ct.Name}");
            sb.AppendLine($"{indent}{{");
            indent += "    ";
        }

        string dispatchInterface = sys.Kind == SystemKind.World
            ? $"global::Paradise.ECS.IWorldSystemRunner<{maskType}, {configType}>"
            : $"global::Paradise.ECS.ISystem<{maskType}, {configType}>";
        sb.AppendLine($"{indent}partial struct {sys.TypeName} : {dispatchInterface}");
        sb.AppendLine($"{indent}{{");

        // SystemId
        sb.AppendLine($"{indent}    /// <summary>The unique system ID assigned at compile time.</summary>");
        sb.AppendLine($"{indent}    static int global::Paradise.ECS.ISystem.SystemId => {systemId};");
        sb.AppendLine();

        // Metadata
        sb.AppendLine($"{indent}    /// <summary>The compile-time metadata for this system.</summary>");
        sb.AppendLine($"{indent}    static global::Paradise.ECS.SystemMetadata<{maskType}> {dispatchInterface}.Metadata");
        sb.AppendLine($"{indent}        => global::Paradise.ECS.SystemRegistry<{maskType}>.Metadata[{systemId}];");
        sb.AppendLine();

        // Constructor
        GenerateConstructor(sb, sys, indent + "    ", maskType, configType);
        sb.AppendLine();

        // Dispatch method
        if (sys.Kind == SystemKind.World)
            GenerateRunWorld(sb, sys, indent + "    ", maskType, configType, snapshotReadSystems);
        else
            GenerateRunChunk(sb, sys, indent + "    ", maskType, configType, snapshotReadSystems);

        sb.AppendLine($"{indent}}}");

        for (int i = sys.ContainingTypes.Length - 1; i >= 0; i--)
        {
            indent = baseIndent + new string(' ', i * 4);
            sb.AppendLine($"{indent}}}");
        }

        if (hasNs) sb.AppendLine("}");

        var filename = "System_" + sys.FullyQualifiedName.Replace(".", "_").Replace("+", "_") + ".g.cs";
        context.AddSource(filename, sb.ToString());
    }

    private static void GenerateConstructor(StringBuilder sb, SystemInfo sys, string indent, string maskType, string configType)
    {
        sb.AppendLine($"{indent}[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
        sb.Append($"{indent}internal {sys.TypeName}(");

        bool first = true;
        foreach (var field in sys.Fields)
        {
            if (field.Kind == FieldKind.Invalid) continue;
            if (!first) sb.Append(", ");
            first = false;

            switch (field.Kind)
            {
                case FieldKind.InlineComponent:
                    sb.Append($"ref {field.TypeFQN} {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.InlineSpan:
                    sb.Append($"{field.TypeFQN} {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.CompositionData:
                    sb.Append($"global::{field.ComponentFQN!.Replace("+", ".")}.Data<{maskType}, {configType}> {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.CompositionChunkData:
                    sb.Append($"global::{field.ComponentFQN!.Replace("+", ".")}.ChunkData<{maskType}, {configType}> {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.CompositionSegments:
                    sb.Append($"global::{field.ComponentFQN!.Replace("+", ".")}.Segments<{maskType}, {configType}> {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.CompositionSingleton:
                    sb.Append($"global::{field.ComponentFQN!.Replace("+", ".")}.Singleton<{maskType}, {configType}> {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.CommandBuffer:
                    sb.Append($"global::Paradise.ECS.EntityCommandBuffer {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.EventWriter:
                    sb.Append($"global::Paradise.ECS.SystemEventWriter {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.EventReader:
                    sb.Append($"global::Paradise.ECS.SystemEventReader {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.EntityHandle:
                    sb.Append($"global::Paradise.ECS.Entity {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.EntitySpan:
                    sb.Append($"global::System.ReadOnlySpan<global::Paradise.ECS.Entity> {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.EntityComponentReader:
                case FieldKind.EntityComponentWriter:
                case FieldKind.ManagedLookup:
                case FieldKind.ReadOnlyManagedLookup:
                    sb.Append($"{GetEntityAccessorFieldType(field)} {ToCamelCase(field.FieldName)}");
                    break;
                case FieldKind.CompositionReadLookup:
                case FieldKind.CompositionWriteLookup:
                    sb.Append($"{GetQueryableEntityAccessorFieldType(field, maskType, configType)} {ToCamelCase(field.FieldName)}");
                    break;
            }
        }

        sb.AppendLine(")");
        sb.AppendLine($"{indent}{{");

        foreach (var field in sys.Fields)
        {
            if (field.Kind == FieldKind.Invalid) continue;
            var paramName = ToCamelCase(field.FieldName);
            if (field.Kind is FieldKind.InlineComponent)
                sb.AppendLine($"{indent}    {field.FieldName} = ref {paramName};");
            else
                sb.AppendLine($"{indent}    {field.FieldName} = {paramName};");
        }

        sb.AppendLine($"{indent}}}");
    }

    /// <summary>Emits the world-system dispatcher: one RunWorld call per schedule run. Each
    /// queryable Segments field gets a per-chunk table built from its query; under
    /// [assembly: SnapshotReadSystems] a second table pairs chunks against the read world
    /// (SnapshotChunkPairing) so read-only components observe the previous tick.</summary>
    private static void GenerateRunWorld(StringBuilder sb, SystemInfo sys, string indent, string maskType, string configType, bool snapshotReadSystems)
    {
        sb.AppendLine($"{indent}/// <summary>Executes this system once over the whole world. Called by the scheduler.</summary>");
        sb.AppendLine($"{indent}static void global::Paradise.ECS.IWorldSystemRunner<{maskType}, {configType}>.RunWorld(");
        sb.AppendLine($"{indent}    global::Paradise.ECS.IWorld<{maskType}, {configType}> world,");
        sb.AppendLine($"{indent}    global::Paradise.ECS.IWorld<{maskType}, {configType}>? readWorld,");
        sb.AppendLine($"{indent}    global::Paradise.ECS.EntityCommandBuffer commands,");
        sb.AppendLine($"{indent}    global::Paradise.ECS.SystemEventWriter eventWriter)");
        sb.AppendLine($"{indent}{{");
        var body = indent + "    ";

        var segmentFields = sys.Fields.Where(f => f.Kind == FieldKind.CompositionSegments).ToList();
        for (int k = 0; k < segmentFields.Count; k++)
        {
            var field = segmentFields[k];
            var queryableFQN = $"global::{field.ComponentFQN!.Replace("+", ".")}";
            var varName = ToCamelCase(field.FieldName) + "Segments";

            sb.AppendLine($"{body}var __query{k} = world.ArchetypeRegistry.GetOrCreateQuery(global::Paradise.ECS.QueryableRegistry<{maskType}>.Descriptions[{queryableFQN}.QueryableId]);");
            sb.AppendLine($"{body}int __chunkCount{k} = 0;");
            sb.AppendLine($"{body}foreach (var __ci in __query{k}.Chunks) __chunkCount{k}++;");
            sb.AppendLine($"{body}global::System.Span<global::Paradise.ECS.ComponentSegment> __write{k} = __chunkCount{k} <= 64 ? stackalloc global::Paradise.ECS.ComponentSegment[__chunkCount{k}] : new global::Paradise.ECS.ComponentSegment[__chunkCount{k}];");
            if (snapshotReadSystems)
            {
                sb.AppendLine($"{body}global::System.Span<global::Paradise.ECS.ComponentSegment> __read{k} = __chunkCount{k} <= 64 ? stackalloc global::Paradise.ECS.ComponentSegment[__chunkCount{k}] : new global::Paradise.ECS.ComponentSegment[__chunkCount{k}];");
            }
            sb.AppendLine($"{body}{{");
            sb.AppendLine($"{body}    int __i = 0;");
            sb.AppendLine($"{body}    int __start = 0;");
            sb.AppendLine($"{body}    foreach (var __ci in __query{k}.Chunks)");
            sb.AppendLine($"{body}    {{");
            sb.AppendLine($"{body}        __write{k}[__i] = new global::Paradise.ECS.ComponentSegment(__ci.Handle, __ci.Archetype.Layout.DataPointer, __ci.EntityCount, __start);");
            if (snapshotReadSystems)
            {
                sb.AppendLine($"{body}        global::Paradise.ECS.SnapshotChunkPairing.Resolve(world, readWorld, __ci.Archetype.Id, __ci.ChunkIndex, __ci.Handle, __ci.EntityCount, out var __readManager, out var __readChunk);");
                sb.AppendLine($"{body}        global::System.Diagnostics.Debug.Assert(ReferenceEquals(__readManager, world.ChunkManager), \"World-system snapshot reads require read/write worlds created from the same SharedWorld (shared ChunkManager).\");");
                sb.AppendLine($"{body}        __read{k}[__i] = new global::Paradise.ECS.ComponentSegment(__readChunk, __ci.Archetype.Layout.DataPointer, __ci.EntityCount, __start);");
            }
            sb.AppendLine($"{body}        __start += __ci.EntityCount;");
            sb.AppendLine($"{body}        __i++;");
            sb.AppendLine($"{body}    }}");
            sb.AppendLine($"{body}}}");
            var readTable = snapshotReadSystems ? $"__read{k}" : $"__write{k}";
            sb.AppendLine($"{body}var {varName} = {queryableFQN}.Segments<{maskType}, {configType}>.Create(world.ChunkManager, world.EntityManager, __write{k}, {readTable});");
            sb.AppendLine();
        }

        GenerateSingletonResolution(sb, sys, body, maskType, configType, snapshotRead: snapshotReadSystems);

        sb.Append($"{body}var __system = new {GetGlobalFQN(sys)}(");
        bool first = true;
        int segmentIndex = 0;
        foreach (var field in sys.Fields)
        {
            if (field.Kind == FieldKind.Invalid) continue;
            if (!first) sb.Append(", ");
            first = false;

            if (field.Kind == FieldKind.CompositionSegments)
            {
                sb.Append($"{ToCamelCase(segmentFields[segmentIndex].FieldName)}Segments");
                segmentIndex++;
            }
            else if (field.Kind == FieldKind.CompositionSingleton)
            {
                sb.Append($"{ToCamelCase(field.FieldName)}Singleton");
            }
            else if (field.Kind == FieldKind.CommandBuffer)
            {
                sb.Append("commands");
            }
            else if (field.Kind == FieldKind.EventWriter)
            {
                sb.Append("eventWriter");
            }
            else if (field.Kind == FieldKind.EventReader)
            {
                sb.Append("new global::Paradise.ECS.SystemEventReader((readWorld ?? world).Events)");
            }
            else if (field.Kind is FieldKind.EntityComponentReader or FieldKind.EntityComponentWriter or FieldKind.ManagedLookup or FieldKind.ReadOnlyManagedLookup or FieldKind.CompositionReadLookup or FieldKind.CompositionWriteLookup)
            {
                sb.Append(GetEntityAccessorBinding(field, snapshotReadSystems, maskType, configType));
            }
        }
        sb.AppendLine(");");
        sb.AppendLine($"{body}__system.Execute();");
        sb.AppendLine($"{indent}}}");
    }

    private static void GenerateRunChunk(StringBuilder sb, SystemInfo sys, string indent, string maskType, string configType, bool snapshotReadSystems)
    {
        sb.AppendLine($"{indent}/// <summary>Executes this system over a single chunk. Called by the scheduler.</summary>");
        sb.AppendLine($"{indent}static void global::Paradise.ECS.ISystem<{maskType}, {configType}>.RunChunk(");
        sb.AppendLine($"{indent}    global::Paradise.ECS.IWorld<{maskType}, {configType}> world,");
        sb.AppendLine($"{indent}    global::Paradise.ECS.ChunkHandle chunk,");
        sb.AppendLine($"{indent}    global::Paradise.ECS.ChunkManager readChunkManager,");
        sb.AppendLine($"{indent}    global::Paradise.ECS.ChunkHandle readChunk,");
        sb.AppendLine($"{indent}    global::Paradise.ECS.IWorld<{maskType}, {configType}>? readWorld,");
        sb.AppendLine($"{indent}    global::Paradise.ECS.ImmutableArchetypeLayout<{maskType}, {configType}> layout,");
        sb.AppendLine($"{indent}    int entityCount,");
        sb.AppendLine($"{indent}    global::Paradise.ECS.EntityCommandBuffer commands,");
        sb.AppendLine($"{indent}    global::Paradise.ECS.SystemEventWriter eventWriter)");
        sb.AppendLine($"{indent}{{");

        // Classic component bindings use one world; snapshot codegen selects the paired read
        // source for ordinary read-only access and the write source for CurrentTick reads.
        if (sys.Kind == SystemKind.Entity)
        {
            if (snapshotReadSystems)
                GenerateSnapshotEntityModeRunChunk(sb, sys, indent + "    ", maskType, configType);
            else
                GenerateEntityModeRunChunk(sb, sys, indent + "    ", maskType, configType);
        }
        else
        {
            if (snapshotReadSystems)
                GenerateSnapshotChunkModeRunChunk(sb, sys, indent + "    ", maskType, configType);
            else
                GenerateChunkModeRunChunk(sb, sys, indent + "    ", maskType, configType);
        }

        sb.AppendLine($"{indent}}}");
    }

    /// <summary>Emits one <c>var xSingleton = ...Singleton.Resolve(world, ...)</c> statement per
    /// CompositionSingleton field: resolution happens ONCE per dispatch, before iteration, and
    /// asserts exactly one matching entity in the write world. Under snapshot-read codegen the
    /// read world is passed so read-only components bind to the previous tick — except for
    /// [CurrentTick] fields, which bind everything to the write world (fresh values).</summary>
    private static void GenerateSingletonResolution(StringBuilder sb, SystemInfo sys, string indent, string maskType, string configType, bool snapshotRead)
    {
        foreach (var field in sys.Fields)
        {
            if (field.Kind != FieldKind.CompositionSingleton) continue;
            var varName = ToCamelCase(field.FieldName) + "Singleton";
            var singletonType = $"global::{field.ComponentFQN!.Replace("+", ".")}.Singleton<{maskType}, {configType}>";
            var readArg = snapshotRead && !field.IsCurrentTick ? "readWorld" : "null";
            var ignoreArg = field.IsIgnoreTags ? ", ignoreTags: true" : "";
            sb.AppendLine($"{indent}var {varName} = {singletonType}.Resolve(world, {readArg}{ignoreArg});");
        }
    }

    private static void GenerateEntityModeRunChunk(StringBuilder sb, SystemInfo sys, string indent, string maskType, string configType)
    {
        var inlineFields = sys.Fields.Where(f => f.Kind == FieldKind.InlineComponent).ToList();
        var compositionFields = sys.Fields.Where(f => f.Kind == FieldKind.CompositionData).ToList();
        bool hasEntityHandle = sys.Fields.Any(f => f.Kind == FieldKind.EntityHandle);
        bool needsBytes = inlineFields.Count > 0 || hasEntityHandle;

        GenerateSingletonResolution(sb, sys, indent, maskType, configType, snapshotRead: false);

        if (needsBytes)
        {
            sb.AppendLine($"{indent}var bytes = world.ChunkManager.GetBytes(chunk);");
            foreach (var field in inlineFields)
            {
                var varName = ToCamelCase(field.FieldName) + "Span";
                sb.AppendLine($"{indent}var {varName} = bytes.GetSpan<{field.TypeFQN}>(layout.GetBaseOffset({field.TypeFQN}.TypeId), entityCount);");
            }
        }

        sb.AppendLine($"{indent}for (int __i = 0; __i < entityCount; __i++)");
        sb.AppendLine($"{indent}{{");

        // Row-level constraints the scheduler's archetype match cannot express: a queryable
        // declaring [WithTag<T>] yields only rows carrying it. Routed through QueryHelpers because
        // a static virtual with a default body resolves only through a constrained type parameter
        // — so this one line is emitted for every composition claim, and folds away for the ones
        // that declare no filter.
        foreach (var field in compositionFields)
        {
            if (field.IsIgnoreTags) continue;
            var filterType = $"global::{field.ComponentFQN!.Replace("+", ".")}.Data<{maskType}, {configType}>";
            sb.AppendLine($"{indent}    if (!global::Paradise.ECS.QueryHelpers.RowMatches<{filterType}, {maskType}, {configType}>(world.ChunkManager, layout, chunk, __i)) continue;");
        }

        // Extract entity handle if needed
        if (hasEntityHandle)
        {
            sb.AppendLine($"{indent}    int __entityId = global::Paradise.ECS.ImmutableArchetypeLayout<{maskType}, {configType}>.ReadEntityId(bytes, __i);");
            sb.AppendLine($"{indent}    var __entity = new global::Paradise.ECS.Entity(__entityId, world.EntityManager.GetLocation(__entityId).Version);");
        }

        // Create composition Data instances inside loop
        foreach (var field in compositionFields)
        {
            var varName = ToCamelCase(field.FieldName) + "Data";
            var dataType = $"global::{field.ComponentFQN!.Replace("+", ".")}.Data<{maskType}, {configType}>";
            sb.AppendLine($"{indent}    var {varName} = {dataType}.Create(world.ChunkManager, world.EntityManager, layout, chunk, __i);");
        }

        // Construct system
        sb.Append($"{indent}    var __system = new {GetGlobalFQN(sys)}(");
        bool first = true;
        foreach (var field in sys.Fields)
        {
            if (field.Kind == FieldKind.Invalid) continue;
            if (!first) sb.Append(", ");
            first = false;

            if (field.Kind == FieldKind.InlineComponent)
                sb.Append($"ref {ToCamelCase(field.FieldName)}Span[__i]");
            else if (field.Kind == FieldKind.CompositionData)
                sb.Append($"{ToCamelCase(field.FieldName)}Data");
            else if (field.Kind == FieldKind.CompositionSingleton)
                sb.Append($"{ToCamelCase(field.FieldName)}Singleton");
            else if (field.Kind == FieldKind.CommandBuffer)
                sb.Append("commands");
            else if (field.Kind == FieldKind.EventWriter)
                sb.Append("eventWriter");
            else if (field.Kind == FieldKind.EventReader)
                sb.Append("new global::Paradise.ECS.SystemEventReader((readWorld ?? world).Events)");
            else if (field.Kind is FieldKind.EntityComponentReader or FieldKind.EntityComponentWriter or FieldKind.ManagedLookup or FieldKind.ReadOnlyManagedLookup or FieldKind.CompositionReadLookup or FieldKind.CompositionWriteLookup)
                sb.Append(GetEntityAccessorBinding(field, snapshotReadSystems: false, maskType, configType));
            else if (field.Kind == FieldKind.EntityHandle)
                sb.Append("__entity");
        }
        sb.AppendLine(");");
        sb.AppendLine($"{indent}    __system.Execute();");
        sb.AppendLine($"{indent}}}");
    }

    /// <summary>Snapshot-mode entity dispatcher ([assembly: SnapshotReadSystems]): read-only
    /// inline fields bind to (readChunkManager, readChunk) — the immutable read world — while
    /// writable fields bind to the write world's chunk. Composition data binds PER COMPONENT
    /// (via CreateSnapshot), keeping ordinary reads separate from current writes.</summary>
    private static void GenerateSnapshotEntityModeRunChunk(StringBuilder sb, SystemInfo sys, string indent, string maskType, string configType)
    {
        var inlineFields = sys.Fields.Where(f => f.Kind == FieldKind.InlineComponent).ToList();
        var compositionFields = sys.Fields.Where(f => f.Kind == FieldKind.CompositionData).ToList();
        bool hasEntityHandle = sys.Fields.Any(f => f.Kind == FieldKind.EntityHandle);
        // Entity-id column comes from the write chunk (identical in both worlds after CopyFrom).
        // [CurrentTick] read-only fields bind to the WRITE chunk (fresh, same-tick values).
        bool needsBytes = inlineFields.Any(f => !f.IsReadOnly || f.IsCurrentTick) || hasEntityHandle;
        bool needsReadBytes = inlineFields.Any(f => f.IsReadOnly && !f.IsCurrentTick);

        GenerateSingletonResolution(sb, sys, indent, maskType, configType, snapshotRead: true);

        if (needsBytes)
            sb.AppendLine($"{indent}var bytes = world.ChunkManager.GetBytes(chunk);");
        if (needsReadBytes)
            sb.AppendLine($"{indent}var readBytes = readChunkManager.GetBytes(readChunk);");
        foreach (var field in inlineFields)
        {
            var varName = ToCamelCase(field.FieldName) + "Span";
            var source = field.IsReadOnly && !field.IsCurrentTick ? "readBytes" : "bytes";
            sb.AppendLine($"{indent}var {varName} = {source}.GetSpan<{field.TypeFQN}>(layout.GetBaseOffset({field.TypeFQN}.TypeId), entityCount);");
        }

        sb.AppendLine($"{indent}for (int __i = 0; __i < entityCount; __i++)");
        sb.AppendLine($"{indent}{{");

        // Same row filter as the classic path above — see the note there.
        foreach (var field in compositionFields)
        {
            if (field.IsIgnoreTags) continue;
            var filterType = $"global::{field.ComponentFQN!.Replace("+", ".")}.Data<{maskType}, {configType}>";
            sb.AppendLine($"{indent}    if (!global::Paradise.ECS.QueryHelpers.RowMatches<{filterType}, {maskType}, {configType}>(world.ChunkManager, layout, chunk, __i)) continue;");
        }

        if (hasEntityHandle)
        {
            sb.AppendLine($"{indent}    int __entityId = global::Paradise.ECS.ImmutableArchetypeLayout<{maskType}, {configType}>.ReadEntityId(bytes, __i);");
            sb.AppendLine($"{indent}    var __entity = new global::Paradise.ECS.Entity(__entityId, world.EntityManager.GetLocation(__entityId).Version);");
        }

        foreach (var field in compositionFields)
        {
            var varName = ToCamelCase(field.FieldName) + "Data";
            var dataType = $"global::{field.ComponentFQN!.Replace("+", ".")}.Data<{maskType}, {configType}>";
            // Per-component binding: the Data struct routes each read-only member to the read
            // chunk and each writable member to the write chunk.
            sb.AppendLine($"{indent}    var {varName} = {dataType}.CreateSnapshot(world.ChunkManager, layout, chunk, readChunkManager, readChunk, __i);");
        }

        sb.Append($"{indent}    var __system = new {GetGlobalFQN(sys)}(");
        bool first = true;
        foreach (var field in sys.Fields)
        {
            if (field.Kind == FieldKind.Invalid) continue;
            if (!first) sb.Append(", ");
            first = false;

            if (field.Kind == FieldKind.InlineComponent)
                sb.Append($"ref {ToCamelCase(field.FieldName)}Span[__i]");
            else if (field.Kind == FieldKind.CompositionData)
                sb.Append($"{ToCamelCase(field.FieldName)}Data");
            else if (field.Kind == FieldKind.CompositionSingleton)
                sb.Append($"{ToCamelCase(field.FieldName)}Singleton");
            else if (field.Kind == FieldKind.CommandBuffer)
                sb.Append("commands");
            else if (field.Kind == FieldKind.EventWriter)
                sb.Append("eventWriter");
            else if (field.Kind == FieldKind.EventReader)
                sb.Append("new global::Paradise.ECS.SystemEventReader((readWorld ?? world).Events)");
            else if (field.Kind is FieldKind.EntityComponentReader or FieldKind.EntityComponentWriter or FieldKind.ManagedLookup or FieldKind.ReadOnlyManagedLookup or FieldKind.CompositionReadLookup or FieldKind.CompositionWriteLookup)
                sb.Append(GetEntityAccessorBinding(field, snapshotReadSystems: true, maskType, configType));
            else if (field.Kind == FieldKind.EntityHandle)
                sb.Append("__entity");
        }
        sb.AppendLine(");");
        sb.AppendLine($"{indent}    __system.Execute();");
        sb.AppendLine($"{indent}}}");
    }

    /// <summary>Snapshot-mode chunk dispatcher: ReadOnlySpan fields bind to the read world;
    /// Span fields bind to the write world. Composition chunk data binds PER COMPONENT (via
    /// CreateSnapshot), keeping ordinary reads separate from current writes.</summary>
    private static void GenerateSnapshotChunkModeRunChunk(StringBuilder sb, SystemInfo sys, string indent, string maskType, string configType)
    {
        var inlineFields = sys.Fields.Where(f => f.Kind == FieldKind.InlineSpan).ToList();
        var compositionFields = sys.Fields.Where(f => f.Kind == FieldKind.CompositionChunkData).ToList();
        bool hasEntitySpan = sys.Fields.Any(f => f.Kind == FieldKind.EntitySpan);
        bool needsBytes = inlineFields.Any(f => !f.IsReadOnly) || hasEntitySpan;
        bool needsReadBytes = inlineFields.Any(f => f.IsReadOnly);

        GenerateSingletonResolution(sb, sys, indent, maskType, configType, snapshotRead: true);

        if (needsBytes)
            sb.AppendLine($"{indent}var bytes = world.ChunkManager.GetBytes(chunk);");
        if (needsReadBytes)
            sb.AppendLine($"{indent}var readBytes = readChunkManager.GetBytes(readChunk);");
        foreach (var field in inlineFields)
        {
            var compFQN = "global::" + field.ComponentFQN;
            var varName = ToCamelCase(field.FieldName) + "Span";
            var source = field.IsReadOnly ? "readBytes" : "bytes";
            sb.AppendLine($"{indent}var {varName} = {source}.GetSpan<{compFQN}>(layout.GetBaseOffset({compFQN}.TypeId), entityCount);");
        }

        if (hasEntitySpan)
        {
            sb.AppendLine($"{indent}global::System.Span<global::Paradise.ECS.Entity> __entitySpan = entityCount <= 256 ? stackalloc global::Paradise.ECS.Entity[entityCount] : new global::Paradise.ECS.Entity[entityCount];");
            sb.AppendLine($"{indent}for (int __i = 0; __i < entityCount; __i++)");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}    int __eid = global::Paradise.ECS.ImmutableArchetypeLayout<{maskType}, {configType}>.ReadEntityId(bytes, __i);");
            sb.AppendLine($"{indent}    __entitySpan[__i] = new global::Paradise.ECS.Entity(__eid, world.EntityManager.GetLocation(__eid).Version);");
            sb.AppendLine($"{indent}}}");
        }

        foreach (var field in compositionFields)
        {
            var varName = ToCamelCase(field.FieldName) + "ChunkData";
            var chunkDataType = $"global::{field.ComponentFQN!.Replace("+", ".")}.ChunkData<{maskType}, {configType}>";
            // Per-component binding: read-only spans come from the read chunk, writable spans
            // from the write chunk.
            sb.AppendLine($"{indent}var {varName} = {chunkDataType}.CreateSnapshot(world.ChunkManager, layout, chunk, readChunkManager, readChunk, entityCount);");
        }

        sb.Append($"{indent}var __system = new {GetGlobalFQN(sys)}(");
        bool first = true;
        foreach (var field in sys.Fields)
        {
            if (field.Kind == FieldKind.Invalid) continue;
            if (!first) sb.Append(", ");
            first = false;

            if (field.Kind == FieldKind.InlineSpan)
            {
                if (field.IsReadOnly)
                    sb.Append($"(global::System.ReadOnlySpan<global::{field.ComponentFQN}>){ToCamelCase(field.FieldName)}Span");
                else
                    sb.Append($"{ToCamelCase(field.FieldName)}Span");
            }
            else if (field.Kind == FieldKind.CompositionChunkData)
            {
                sb.Append($"{ToCamelCase(field.FieldName)}ChunkData");
            }
            else if (field.Kind == FieldKind.CompositionSingleton)
            {
                sb.Append($"{ToCamelCase(field.FieldName)}Singleton");
            }
            else if (field.Kind == FieldKind.CommandBuffer)
            {
                sb.Append("commands");
            }
            else if (field.Kind == FieldKind.EventWriter)
            {
                sb.Append("eventWriter");
            }
            else if (field.Kind == FieldKind.EventReader)
            {
                sb.Append("new global::Paradise.ECS.SystemEventReader((readWorld ?? world).Events)");
            }
            else if (field.Kind is FieldKind.EntityComponentReader or FieldKind.EntityComponentWriter or FieldKind.ManagedLookup or FieldKind.ReadOnlyManagedLookup or FieldKind.CompositionReadLookup or FieldKind.CompositionWriteLookup)
            {
                sb.Append(GetEntityAccessorBinding(field, snapshotReadSystems: true, maskType, configType));
            }
            else if (field.Kind == FieldKind.EntitySpan)
            {
                sb.Append("(global::System.ReadOnlySpan<global::Paradise.ECS.Entity>)__entitySpan");
            }
        }
        sb.AppendLine(");");
        sb.AppendLine($"{indent}__system.ExecuteChunk();");
    }

    private static void GenerateChunkModeRunChunk(StringBuilder sb, SystemInfo sys, string indent, string maskType, string configType)
    {
        var inlineFields = sys.Fields.Where(f => f.Kind == FieldKind.InlineSpan).ToList();
        var compositionFields = sys.Fields.Where(f => f.Kind == FieldKind.CompositionChunkData).ToList();
        bool hasEntitySpan = sys.Fields.Any(f => f.Kind == FieldKind.EntitySpan);
        bool needsBytes = inlineFields.Count > 0 || hasEntitySpan;

        GenerateSingletonResolution(sb, sys, indent, maskType, configType, snapshotRead: false);

        if (needsBytes)
        {
            sb.AppendLine($"{indent}var bytes = world.ChunkManager.GetBytes(chunk);");
            foreach (var field in inlineFields)
            {
                var compFQN = "global::" + field.ComponentFQN;
                var varName = ToCamelCase(field.FieldName) + "Span";
                sb.AppendLine($"{indent}var {varName} = bytes.GetSpan<{compFQN}>(layout.GetBaseOffset({compFQN}.TypeId), entityCount);");
            }
        }

        // Build entity span if needed
        if (hasEntitySpan)
        {
            sb.AppendLine($"{indent}global::System.Span<global::Paradise.ECS.Entity> __entitySpan = entityCount <= 256 ? stackalloc global::Paradise.ECS.Entity[entityCount] : new global::Paradise.ECS.Entity[entityCount];");
            sb.AppendLine($"{indent}for (int __i = 0; __i < entityCount; __i++)");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}    int __eid = global::Paradise.ECS.ImmutableArchetypeLayout<{maskType}, {configType}>.ReadEntityId(bytes, __i);");
            sb.AppendLine($"{indent}    __entitySpan[__i] = new global::Paradise.ECS.Entity(__eid, world.EntityManager.GetLocation(__eid).Version);");
            sb.AppendLine($"{indent}}}");
        }

        // Create composition ChunkData instances
        foreach (var field in compositionFields)
        {
            var varName = ToCamelCase(field.FieldName) + "ChunkData";
            var chunkDataType = $"global::{field.ComponentFQN!.Replace("+", ".")}.ChunkData<{maskType}, {configType}>";
            sb.AppendLine($"{indent}var {varName} = {chunkDataType}.Create(world.ChunkManager, world.EntityManager, layout, chunk, entityCount);");
        }

        // Construct system
        sb.Append($"{indent}var __system = new {GetGlobalFQN(sys)}(");
        bool first = true;
        foreach (var field in sys.Fields)
        {
            if (field.Kind == FieldKind.Invalid) continue;
            if (!first) sb.Append(", ");
            first = false;

            if (field.Kind == FieldKind.InlineSpan)
            {
                if (field.IsReadOnly)
                    sb.Append($"(global::System.ReadOnlySpan<global::{field.ComponentFQN}>){ToCamelCase(field.FieldName)}Span");
                else
                    sb.Append($"{ToCamelCase(field.FieldName)}Span");
            }
            else if (field.Kind == FieldKind.CompositionChunkData)
            {
                sb.Append($"{ToCamelCase(field.FieldName)}ChunkData");
            }
            else if (field.Kind == FieldKind.CompositionSingleton)
            {
                sb.Append($"{ToCamelCase(field.FieldName)}Singleton");
            }
            else if (field.Kind == FieldKind.CommandBuffer)
            {
                sb.Append("commands");
            }
            else if (field.Kind == FieldKind.EventWriter)
            {
                sb.Append("eventWriter");
            }
            else if (field.Kind == FieldKind.EventReader)
            {
                sb.Append("new global::Paradise.ECS.SystemEventReader((readWorld ?? world).Events)");
            }
            else if (field.Kind is FieldKind.EntityComponentReader or FieldKind.EntityComponentWriter or FieldKind.ManagedLookup or FieldKind.ReadOnlyManagedLookup or FieldKind.CompositionReadLookup or FieldKind.CompositionWriteLookup)
            {
                sb.Append(GetEntityAccessorBinding(field, snapshotReadSystems: false, maskType, configType));
            }
            else if (field.Kind == FieldKind.EntitySpan)
            {
                sb.Append("(global::System.ReadOnlySpan<global::Paradise.ECS.Entity>)__entitySpan");
            }
        }
        sb.AppendLine(");");
        sb.AppendLine($"{indent}__system.ExecuteChunk();");
    }

    // ===================== SystemRegistry Generation =====================

    private static void GenerateSystemRegistry(
        SourceProductionContext context,
        List<(SystemInfo Info, int SystemId)> systems,
        Dictionary<string, ComponentAccess> accessMap,
        Dictionary<string, int> fqnToId,
        bool snapshotReadSystems)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Paradise.ECS;");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Registry containing metadata for all system types.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("/// <typeparam name=\"TMask\">The component mask type implementing IBitSet.</typeparam>");
        sb.AppendLine("public static class SystemRegistry<TMask>");
        sb.AppendLine("    where TMask : unmanaged, global::Paradise.ECS.IBitSet<TMask>");
        sb.AppendLine("{");
        sb.AppendLine($"    private static readonly global::Paradise.ECS.SystemMetadata<TMask>[] s_metadata;");
        sb.AppendLine();
        sb.AppendLine($"    /// <summary>Gets the metadata for all registered systems, indexed by SystemId.</summary>");
        sb.AppendLine($"    public static global::System.ReadOnlySpan<global::Paradise.ECS.SystemMetadata<TMask>> Metadata => s_metadata;");
        sb.AppendLine();
        sb.AppendLine($"    /// <summary>Gets the total number of registered systems.</summary>");
        sb.AppendLine($"    public static int Count => {systems.Count};");
        sb.AppendLine();

        sb.AppendLine("    static SystemRegistry()");
        sb.AppendLine("    {");
        sb.AppendLine($"        s_metadata = new global::Paradise.ECS.SystemMetadata<TMask>[{systems.Count}];");
        sb.AppendLine();

        foreach (var (info, id) in systems)
        {
            var access = accessMap[info.FullyQualifiedName];
            sb.AppendLine($"        // {info.FullyQualifiedName} (SystemId = {id})");

            sb.Append($"        var readMask{id} = ");
            GenerateMask(sb, access.ReadComponents);
            sb.AppendLine(";");

            sb.Append($"        var writeMask{id} = ");
            GenerateMask(sb, access.WriteComponents);
            sb.AppendLine(";");

            sb.Append($"        var freshReadMask{id} = ");
            GenerateMask(sb, access.FreshReadComponents);
            sb.AppendLine(";");

            sb.Append($"        var allMask{id} = ");
            GenerateMask(sb, access.AllComponents);
            sb.AppendLine(";");

            sb.Append($"        var noneMask{id} = ");
            GenerateMask(sb, access.WithoutComponents);
            sb.AppendLine(";");

            sb.Append($"        var anyMask{id} = ");
            GenerateMask(sb, access.WithAnyComponents);
            sb.AppendLine(";");

            // Compute AfterSystemIds: normalize [After<T>] + reverse [Before<T>] into this system
            var afterIds = ComputeAfterSystemIds(info, systems, fqnToId);

            sb.AppendLine($"        s_metadata[{id}] = new global::Paradise.ECS.SystemMetadata<TMask>");
            sb.AppendLine($"        {{");
            sb.AppendLine($"            SystemId = {id},");
            sb.AppendLine($"            TypeName = \"{info.FullyQualifiedName}\",");
            sb.AppendLine($"            ReadMask = readMask{id},");
            sb.AppendLine($"            WriteMask = writeMask{id},");
            sb.AppendLine($"            FreshReadMask = freshReadMask{id},");
            if (snapshotReadSystems)
                sb.AppendLine("            SnapshotReads = true,");
            sb.AppendLine($"            QueryDescription = (global::Paradise.ECS.HashedKey<global::Paradise.ECS.ImmutableQueryDescription<TMask>>)new global::Paradise.ECS.ImmutableQueryDescription<TMask>(allMask{id}, noneMask{id}, anyMask{id}),");
            if (afterIds.Count > 0)
                sb.AppendLine($"            AfterSystemIds = global::System.Collections.Immutable.ImmutableArray.Create({string.Join(", ", afterIds)}),");
            else
                sb.AppendLine($"            AfterSystemIds = global::System.Collections.Immutable.ImmutableArray<int>.Empty,");
            sb.AppendLine($"        }};");
            sb.AppendLine();
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        context.AddSource("SystemRegistry.g.cs", sb.ToString());
    }

    /// <summary>
    /// Computes the AfterSystemIds for a given system by collecting:
    /// 1. Direct [After&lt;T&gt;] attributes on this system → T's ID
    /// 2. Reverse [Before&lt;T&gt;] attributes on other systems where T == this system → other system's ID
    /// </summary>
    private static List<int> ComputeAfterSystemIds(
        SystemInfo targetInfo,
        List<(SystemInfo Info, int SystemId)> allSystems,
        Dictionary<string, int> fqnToId)
    {
        var afterIds = new HashSet<int>();

        // Direct [After<T>] on this system
        foreach (var afterFQN in targetInfo.AfterSystems)
        {
            if (fqnToId.TryGetValue(afterFQN, out var depId))
                afterIds.Add(depId);
        }

        // Reverse [Before<T>] from other systems targeting this system
        foreach (var (otherInfo, otherId) in allSystems)
        {
            foreach (var beforeFQN in otherInfo.BeforeSystems)
            {
                if (beforeFQN == targetInfo.FullyQualifiedName)
                    afterIds.Add(otherId);
            }
        }

        return afterIds.OrderBy(x => x).ToList();
    }

    private static void GenerateMask(StringBuilder sb, ImmutableArray<string> components)
    {
        if (components.IsEmpty)
        {
            sb.Append("TMask.Empty");
            return;
        }
        sb.Append("TMask.Empty");
        foreach (var comp in components)
            sb.Append($".Set(global::{comp})");
    }

    // ===================== Schedule Setup Generation =====================

    private static void GenerateScheduleSetup(
        SourceProductionContext context,
        List<(SystemInfo Info, int SystemId)> systems,
        string maskType,
        string configType,
        bool suppressGlobalUsings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        var scheduleType = $"global::Paradise.ECS.SystemSchedule<{maskType}, {configType}>";
        var builderType = $"global::Paradise.ECS.SystemScheduleBuilder<{maskType}, {configType}>";
        var worldType = $"global::Paradise.ECS.IWorld<{maskType}, {configType}>";

        // Non-generic SystemSchedule class that delegates to the generic Create
        sb.AppendLine("namespace Paradise.ECS;");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Provides a convenient entry point for creating system schedules.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("public static class SystemSchedule");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>Creates a schedule builder. The schedule holds no world — every run");
        sb.AppendLine("    /// names one: Run(world), or Run(world, readWorld) for snapshot mode.</summary>");
        sb.AppendLine($"    public static {builderType} Create()");
        sb.AppendLine($"        => {scheduleType}.Create();");
        sb.AppendLine("}");
        sb.AppendLine();

        // AddAll extension method
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Extension methods for <see cref=\"SystemScheduleBuilder{TMask, TConfig}\"/>.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("public static class SystemScheduleBuilderExtensions");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>Adds all registered systems to the schedule.</summary>");
        sb.AppendLine($"    public static {builderType} AddAll(");
        sb.AppendLine($"        this {builderType} builder)");
        sb.AppendLine("    {");
        sb.Append("        return builder");
        foreach (var (info, _) in systems)
        {
            sb.AppendLine();
            string addMethod = info.Kind == SystemKind.World ? "AddWorld" : "Add";
            sb.Append($"            .{addMethod}<{GetGlobalFQN(info)}>()");
        }
        sb.AppendLine(";");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        context.AddSource("SystemScheduleSetup.g.cs", sb.ToString());

        // Global using aliases
        if (!suppressGlobalUsings)
        {
            var aliasSb = new StringBuilder();
            aliasSb.AppendLine("// <auto-generated/>");
            aliasSb.AppendLine();
            aliasSb.AppendLine($"global using SystemRegistry = global::Paradise.ECS.SystemRegistry<{maskType}>;");
            aliasSb.AppendLine($"global using SystemScheduleBuilder = {builderType};");
            context.AddSource("SystemAliases.g.cs", aliasSb.ToString());
        }
    }

    // ===================== Helpers =====================

    private static string GetGlobalFQN(SystemInfo sys)
    {
        return "global::" + sys.FullyQualifiedName.Replace("+", ".");
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        if (name.StartsWith("_", StringComparison.Ordinal) && name.Length > 1)
            name = name.Substring(1);
        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }

    private static string GetEntityAccessorFieldType(SystemFieldInfo field)
    {
        if (field.Kind is FieldKind.ManagedLookup or FieldKind.ReadOnlyManagedLookup)
            return field.TypeFQN;
        var typeName = field.Kind switch
        {
            FieldKind.EntityComponentReader => "EntityComponentReader",
            _ => "EntityComponentWriter"
        };
        return $"global::Paradise.ECS.{typeName}<global::{field.ComponentFQN}>";
    }

    private static string GetQueryableEntityAccessorFieldType(SystemFieldInfo field, string maskType, string configType)
    {
        var typeName = field.Kind == FieldKind.CompositionReadLookup ? "ReadLookup" : "WriteLookup";
        return $"global::{field.ComponentFQN}.{typeName}<{maskType}, {configType}>";
    }

    private static string GetEntityAccessorBinding(
        SystemFieldInfo field,
        bool snapshotReadSystems,
        string maskType,
        string configType)
    {
        if (field.Kind is FieldKind.CompositionReadLookup or FieldKind.CompositionWriteLookup)
        {
            var queryableSource = field.Kind == FieldKind.CompositionReadLookup && snapshotReadSystems && !field.IsCurrentTick
                ? "(readWorld ?? world)"
                : "world";
            var accessorName = field.Kind == FieldKind.CompositionReadLookup ? "ReadLookup" : "WriteLookup";
            if (field.Kind == FieldKind.CompositionWriteLookup && snapshotReadSystems)
                queryableSource += ", readWorld";
            var ignoreArg = field.IsIgnoreTags ? ", ignoreTags: true" : "";
            return $"new global::{field.ComponentFQN}.{accessorName}<{maskType}, {configType}>({queryableSource}{ignoreArg})";
        }

        var source = field.Kind is FieldKind.EntityComponentReader or FieldKind.ReadOnlyManagedLookup && snapshotReadSystems && !field.IsCurrentTick
            ? "(readWorld ?? world)"
            : "world";
        if (field.Kind is FieldKind.ManagedLookup or FieldKind.ReadOnlyManagedLookup)
            source = $"(global::Paradise.ECS.IManagedWorld){source}";
        return $"new {GetEntityAccessorFieldType(field)}({source})";
    }

    // ===================== Data Structures =====================

    private enum SystemKind { Entity, Chunk, World }

    private enum FieldKind { InlineComponent, InlineSpan, CompositionData, CompositionChunkData, CompositionSegments, CompositionSingleton, CommandBuffer, EventWriter, EventReader, EntityHandle, EntitySpan, EntityComponentReader, EntityComponentWriter, CompositionReadLookup, CompositionWriteLookup, ManagedLookup, ReadOnlyManagedLookup, InvalidManagedAccess, Invalid }

    private static bool IsEntityModeField(FieldKind kind) =>
        kind is FieldKind.InlineComponent or FieldKind.CompositionData or FieldKind.EntityHandle;

    private static bool IsChunkModeField(FieldKind kind) =>
        kind is FieldKind.InlineSpan or FieldKind.CompositionChunkData or FieldKind.EntitySpan;

    private static bool IsWorldModeField(FieldKind kind) =>
        kind is FieldKind.CompositionSegments;

    /// <summary>Chunk/Segments of a [WithTag]/[WithoutTag] queryable, with no [IgnoreTags]
    /// on the field — PECS3012. Lookups, entity-mode claims and singletons honor the filter
    /// and are not this case.</summary>
    private static bool IsDisallowedTagBatchClaim(
        SystemFieldInfo field,
        Dictionary<string, QueryableLookupInfo> queryableByFqn)
    {
        if (field.Kind is not (FieldKind.CompositionSegments or FieldKind.CompositionChunkData))
            return false;
        if (field.IsIgnoreTags)
            return false;
        if (field.ComponentFQN is null || !queryableByFqn.TryGetValue(field.ComponentFQN, out var queryable))
            return false;
        return queryable.IsFiltered;
    }

    /// <summary>[IgnoreTags] is valid on every queryable view a system can claim: Chunk,
    /// Segments (where it also silences PECS3012), Entity, Singleton, ReadLookup and
    /// WriteLookup. Everything else is PECS3013.</summary>
    private static bool IsValidIgnoreTagsField(SystemFieldInfo field) =>
        field.Kind is FieldKind.CompositionChunkData
            or FieldKind.CompositionSegments
            or FieldKind.CompositionData
            or FieldKind.CompositionSingleton
            or FieldKind.CompositionReadLookup
            or FieldKind.CompositionWriteLookup;

    /// <summary>[CurrentTick] is valid on inline `ref readonly T` component fields,
    /// arbitrary-entity readers, and TQueryable.Singleton composition fields; everything else is
    /// PECS3011.</summary>
    private static bool IsValidCurrentTickField(SystemFieldInfo field) =>
        (field.Kind == FieldKind.InlineComponent && field.IsReadOnly) ||
        field.Kind is FieldKind.EntityComponentReader or FieldKind.ReadOnlyManagedLookup ||
        field.Kind == FieldKind.CompositionReadLookup ||
        field.Kind == FieldKind.CompositionSingleton;

    /// <summary>True when an unresolved field is a Singleton view of a KNOWN
    /// queryable that is not marked [Queryable(Singleton = true)].</summary>
    private static bool TryGetNonSingletonQueryable(
        SystemFieldInfo field,
        Dictionary<string, QueryableLookupInfo> queryableLookup,
        Dictionary<string, QueryableLookupInfo> queryableByFqn,
        out string queryableFQN)
    {
        queryableFQN = "";
        var name = field.ErrorTypeName;
        if (name is null) return false;

        if (name == "Singleton"
            && field.ErrorContainingTypeFqn is not null
            && queryableByFqn.TryGetValue(field.ErrorContainingTypeFqn, out var nested)
            && !nested.IsSingleton)
        {
            queryableFQN = nested.FQN;
            return true;
        }

        if (!name.EndsWith("Singleton", StringComparison.Ordinal) || name.Length <= 9)
            return false;
        var prefix = name.Substring(0, name.Length - 9);
        if (!queryableLookup.TryGetValue(prefix, out var info) || info.IsSingleton)
            return false;
        queryableFQN = info.FQN;
        return true;
    }

    private readonly struct QueryableComponentAccess
    {
        public string ComponentFQN { get; }
        public bool IsReadOnly { get; }
        public bool QueryOnly { get; }

        public string ComponentIdExpression { get; }

        public QueryableComponentAccess(string componentFQN, bool isReadOnly, bool queryOnly, bool isManaged = false)
        {
            ComponentFQN = componentFQN;
            ComponentIdExpression = componentFQN + (isManaged ? ".SlotTypeId" : ".TypeId");
            IsReadOnly = isReadOnly;
            QueryOnly = queryOnly;
        }
    }

    private readonly struct QueryableLookupInfo
    {
        public string Prefix { get; }
        public string FQN { get; }
        public bool IsSingleton { get; }
        public ImmutableArray<QueryableComponentAccess> WithComponents { get; }
        public ImmutableArray<string> WithoutComponents { get; }
        public ImmutableArray<string> WithAnyComponents { get; }
        public ImmutableArray<QueryableComponentAccess> OptionalComponents { get; }
        public bool IsFiltered { get; }

        public QueryableLookupInfo(
            string prefix, string fqn, bool isSingleton,
            ImmutableArray<QueryableComponentAccess> withComponents,
            ImmutableArray<string> withoutComponents,
            ImmutableArray<string> withAnyComponents,
            ImmutableArray<QueryableComponentAccess> optionalComponents,
            bool isFiltered = false)
        {
            Prefix = prefix;
            FQN = fqn;
            IsSingleton = isSingleton;
            WithComponents = withComponents;
            WithoutComponents = withoutComponents;
            WithAnyComponents = withAnyComponents;
            OptionalComponents = optionalComponents;
            IsFiltered = isFiltered;
        }
    }

    private readonly struct SystemFieldInfo
    {
        public string FieldName { get; }
        public FieldKind Kind { get; }
        public bool IsReadOnly { get; }
        public string TypeFQN { get; }
        public string? ComponentFQN { get; }
        public string ComponentIdExpression => ComponentFQN +
            (Kind is FieldKind.ManagedLookup or FieldKind.ReadOnlyManagedLookup ? ".SlotTypeId" : ".TypeId");
        public ImmutableArray<QueryableComponentAccess> QueryableWithComponents { get; }
        public ImmutableArray<string> QueryableWithoutComponents { get; }
        public ImmutableArray<string> QueryableWithAnyComponents { get; }
        public ImmutableArray<QueryableComponentAccess> QueryableOptionalComponents { get; }
        public bool IsRefField { get; }
        public string? ErrorTypeName { get; }
        public string? ErrorContainingTypeFqn { get; }
        public bool IsCurrentTick { get; }
        public bool IsIgnoreTags { get; }

        public SystemFieldInfo(
            string fieldName, FieldKind kind, bool isReadOnly, string typeFQN,
            string? componentFQN,
            ImmutableArray<QueryableComponentAccess> queryableWithComponents,
            ImmutableArray<string> queryableWithoutComponents,
            ImmutableArray<string> queryableWithAnyComponents,
            ImmutableArray<QueryableComponentAccess> queryableOptionalComponents = default,
            bool isRefField = false,
            string? errorTypeName = null,
            string? errorContainingTypeFqn = null,
            bool isCurrentTick = false,
            bool isIgnoreTags = false)
        {
            FieldName = fieldName;
            Kind = kind;
            IsReadOnly = isReadOnly;
            TypeFQN = typeFQN;
            ComponentFQN = componentFQN;
            QueryableWithComponents = queryableWithComponents;
            QueryableWithoutComponents = queryableWithoutComponents;
            QueryableWithAnyComponents = queryableWithAnyComponents;
            QueryableOptionalComponents = queryableOptionalComponents.IsDefault ? ImmutableArray<QueryableComponentAccess>.Empty : queryableOptionalComponents;
            IsRefField = isRefField;
            ErrorTypeName = errorTypeName;
            ErrorContainingTypeFqn = errorContainingTypeFqn;
            IsCurrentTick = isCurrentTick;
            IsIgnoreTags = isIgnoreTags;
        }
    }

    private readonly struct SystemInfo
    {
        public string FullyQualifiedName { get; }
        public Location Location { get; }
        public bool IsRefStruct { get; }
        public bool IsPartial { get; }
        public string? Namespace { get; }
        public string TypeName { get; }
        public ImmutableArray<ContainingTypeInfo> ContainingTypes { get; }
        public SystemKind Kind { get; }
        public ImmutableArray<SystemFieldInfo> Fields { get; }
        public ImmutableArray<string> AfterSystems { get; }
        public ImmutableArray<string> BeforeSystems { get; }
        public ImmutableArray<string> WithoutComponents { get; }
        public ImmutableArray<string> WithAnyComponents { get; }
        public bool HasInvalidFields { get; }
        public ImmutableArray<string> RequiredComponents { get; }

        public SystemInfo(
            string fullyQualifiedName, Location location,
            bool isRefStruct, bool isPartial,
            string? ns, string typeName,
            ImmutableArray<ContainingTypeInfo> containingTypes,
            SystemKind kind,
            ImmutableArray<SystemFieldInfo> fields,
            ImmutableArray<string> afterSystems,
            ImmutableArray<string> beforeSystems,
            ImmutableArray<string> withoutComponents,
            ImmutableArray<string> withAnyComponents,
            bool hasInvalidFields,
            ImmutableArray<string> requiredComponents)
        {
            FullyQualifiedName = fullyQualifiedName;
            Location = location;
            IsRefStruct = isRefStruct;
            IsPartial = isPartial;
            Namespace = ns;
            TypeName = typeName;
            ContainingTypes = containingTypes;
            Kind = kind;
            Fields = fields;
            AfterSystems = afterSystems;
            BeforeSystems = beforeSystems;
            WithoutComponents = withoutComponents;
            WithAnyComponents = withAnyComponents;
            HasInvalidFields = hasInvalidFields;
            RequiredComponents = requiredComponents;
        }
    }

    private readonly struct ComponentAccess
    {
        public ImmutableArray<string> AllComponents { get; }
        public ImmutableArray<string> ReadComponents { get; }
        public ImmutableArray<string> WriteComponents { get; }
        public ImmutableArray<string> FreshReadComponents { get; }
        public ImmutableArray<string> WithoutComponents { get; }
        public ImmutableArray<string> WithAnyComponents { get; }

        public ComponentAccess(
            ImmutableArray<string> allComponents,
            ImmutableArray<string> readComponents,
            ImmutableArray<string> writeComponents,
            ImmutableArray<string> freshReadComponents,
            ImmutableArray<string> withoutComponents,
            ImmutableArray<string> withAnyComponents)
        {
            AllComponents = allComponents;
            ReadComponents = readComponents;
            WriteComponents = writeComponents;
            FreshReadComponents = freshReadComponents;
            WithoutComponents = withoutComponents;
            WithAnyComponents = withAnyComponents;
        }
    }
}
