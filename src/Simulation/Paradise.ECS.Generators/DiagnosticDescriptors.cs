using Microsoft.CodeAnalysis;

namespace Paradise.ECS.Generators;

/// <summary>Diagnostic descriptors for ECS generation and access analysis.</summary>
internal static class DiagnosticDescriptors
{
    /// <summary>PECS001: Component must be an unmanaged struct.</summary>
    public static readonly DiagnosticDescriptor ComponentNotUnmanaged = new(
        id: "PECS001",
        title: "Component must be unmanaged",
        messageFormat: "Type '{0}' marked with [Component] must be an unmanaged struct",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Component types must be unmanaged structs to be stored efficiently in ECS chunks.");

    /// <summary>PECS002: Component count exceeds built-in capacity.</summary>
    public static readonly DiagnosticDescriptor ComponentCountExceedsBuiltIn = new(
        id: "PECS002",
        title: "Component count exceeds built-in capacity",
        messageFormat: "Project has {0} components which exceeds built-in Bit1024 capacity. Generating custom {1} storage type.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The number of component types exceeds the largest built-in bit storage type (Bit1024). A custom storage type will be generated.");

    /// <summary>PECS003: Component must be a struct.</summary>
    public static readonly DiagnosticDescriptor ComponentMustBeStruct = new(
        id: "PECS003",
        title: "Component must be a struct",
        messageFormat: "Type '{0}' marked with [Component] must be a struct, not a class or record class",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Component types must be value types (structs) for efficient storage.");

    // PECS004 (invalid component GUID format) was retired: identity now comes from
    // [System.Runtime.InteropServices.Guid], whose argument the compiler already validates with CS0591.

    /// <summary>PECS005: Component nested in generic type.</summary>
    public static readonly DiagnosticDescriptor UnsupportedContainingType = new(
        id: "PECS005",
        title: "Component nested in generic type",
        messageFormat: "Component '{0}' is nested inside '{1}' which is {2}. Components cannot be nested inside generic types.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Component types cannot be nested inside generic types because the source generator cannot infer type parameters.");

    /// <summary>PECS006: Component type ID exceeds maximum limit.</summary>
    public static readonly DiagnosticDescriptor ComponentIdExceedsLimit = new(
        id: "PECS006",
        title: "Component type ID exceeds maximum",
        messageFormat: "Component '{0}' has ID {1} which exceeds the maximum allowed component type ID of {2}",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Component type IDs must not exceed the maximum limit imposed by the archetype graph edge key packing (11 bits = 2047).");

    /// <summary>PECS007: Too many components - exceeds maximum component type ID.</summary>
    public static readonly DiagnosticDescriptor TooManyComponents = new(
        id: "PECS007",
        title: "Too many components",
        messageFormat: "Project has {0} components which would result in IDs exceeding the maximum allowed component type ID of {1}",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The total number of components (including manual ID assignments) must not exceed the maximum component type ID limit imposed by the archetype graph edge key packing.");

    /// <summary>PECS008: Disposable ref struct must be disposed.</summary>
    public static readonly DiagnosticDescriptor DisposableRefStructNotDisposed = new(
        id: "PECS008",
        title: "Disposable ref struct must be disposed",
        messageFormat: "Disposable ref struct '{0}' must be disposed before going out of scope. Use a 'using' statement or call Dispose() explicitly.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Ref structs with a Dispose method manage resources that must be released. Failing to dispose them can lead to resource leaks such as unreleased chunk borrows.");

    /// <summary>PECS009: Multiple types marked as DefaultConfig.</summary>
    public static readonly DiagnosticDescriptor MultipleDefaultConfigs = new(
        id: "PECS009",
        title: "Multiple DefaultConfig attributes",
        messageFormat: "Multiple types marked with [DefaultConfig]: {0}. Only one type is allowed.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Only one type can be marked with [DefaultConfig] per assembly.");

    /// <summary>PECS010: Type marked with DefaultConfig doesn't implement IConfig.</summary>
    public static readonly DiagnosticDescriptor DefaultConfigInvalidType = new(
        id: "PECS010",
        title: "DefaultConfig type must implement IConfig",
        messageFormat: "Type '{0}' is marked with [DefaultConfig] but does not implement IConfig",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Types marked with [DefaultConfig] must implement the IConfig interface.");

    /// <summary>PECS011: Queryable must be a ref struct.</summary>
    public static readonly DiagnosticDescriptor QueryableMustBeRefStruct = new(
        id: "PECS011",
        title: "Queryable must be ref struct",
        messageFormat: "Type '{0}' marked with [Queryable] must be a ref struct",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Queryable types must be ref structs for safe iteration over entity data.");

    /// <summary>PECS012: Queryable must be partial.</summary>
    public static readonly DiagnosticDescriptor QueryableMustBePartial = new(
        id: "PECS012",
        title: "Queryable must be partial",
        messageFormat: "Type '{0}' marked with [Queryable] must be partial",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Queryable types must be partial so the generator can implement IQueryable interface members.");

    /// <summary>PECS013: Duplicate component type in queryable attributes.</summary>
    public static readonly DiagnosticDescriptor DuplicateComponentInQueryable = new(
        id: "PECS013",
        title: "Duplicate component in queryable",
        messageFormat: "Component '{0}' appears multiple times in queryable '{1}' attributes ({2})",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Each component type should only appear once across With, Without, and Any attributes in a queryable.");

    /// <summary>PECS014: Duplicate manual Queryable ID.</summary>
    public static readonly DiagnosticDescriptor DuplicateQueryableId = new(
        id: "PECS014",
        title: "Duplicate queryable ID",
        messageFormat: "Queryable ID {0} is used by multiple types: {1}",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Each manual Queryable ID must be unique. Multiple queryables with the same ID will cause incorrect query behavior.");

    /// <summary>PECS015: Duplicate manual Component ID.</summary>
    public static readonly DiagnosticDescriptor DuplicateComponentId = new(
        id: "PECS015",
        title: "Duplicate component ID",
        messageFormat: "Component ID {0} is used by multiple types: {1}",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Each manual Component ID must be unique. Multiple components with the same ID will cause data corruption.");

    /// <summary>PECS016: Component is empty (zero size).</summary>
    public static readonly DiagnosticDescriptor ComponentIsEmpty = new(
        id: "PECS016",
        title: "Component is empty",
        messageFormat: "Component '{0}' has no instance fields (zero size). Consider using [Tag] instead for marker types.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Empty components (zero size) should typically be tags. Use [Tag] for marker types that don't store data.");

    /// <summary>PECS017: [WithTag&lt;T&gt;] and [WithoutTag&lt;T&gt;] on the same queryable for the same T.</summary>
    public static readonly DiagnosticDescriptor ConflictingTagFilters = new(
        id: "PECS017",
        title: "Conflicting tag filters",
        messageFormat: "Queryable '{0}' declares both [WithTag<{1}>] and [WithoutTag<{1}>] — that matches nothing",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A tag cannot be both required and excluded on the same queryable. Drop one of the attributes.");

    // ===== Tag-related diagnostics =====

    /// <summary>PECS020: Tag must be an unmanaged struct.</summary>
    public static readonly DiagnosticDescriptor TagNotUnmanaged = new(
        id: "PECS020",
        title: "Tag must be unmanaged",
        messageFormat: "Type '{0}' marked with [Tag] must be an unmanaged struct",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Tag types must be unmanaged structs.");

    /// <summary>PECS021: Tag must be empty (no instance fields).</summary>
    public static readonly DiagnosticDescriptor TagHasFields = new(
        id: "PECS021",
        title: "Tag must be empty",
        messageFormat: "Type '{0}' marked with [Tag] must not have instance fields. Tags are marker types only.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Tag types must be empty marker structs with no instance fields. Use [Component] for data-carrying types.");

    // PECS022 (invalid tag GUID format) was retired alongside PECS004, for the same reason.

    /// <summary>PECS023: Tag nested in generic type.</summary>
    public static readonly DiagnosticDescriptor UnsupportedTagContainingType = new(
        id: "PECS023",
        title: "Tag nested in generic type",
        messageFormat: "Tag '{0}' is nested inside '{1}' which is {2}. Tags cannot be nested inside generic types.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Tag types cannot be nested inside generic types because the source generator cannot infer type parameters.");

    /// <summary>PECS024: Tag ID exceeds maximum limit.</summary>
    public static readonly DiagnosticDescriptor TagIdExceedsLimit = new(
        id: "PECS024",
        title: "Tag ID exceeds maximum",
        messageFormat: "Tag '{0}' has ID {1} which exceeds the maximum allowed tag ID of {2}",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Tag IDs must not exceed the maximum limit.");

    /// <summary>PECS025: Too many tags.</summary>
    public static readonly DiagnosticDescriptor TooManyTags = new(
        id: "PECS025",
        title: "Too many tags",
        messageFormat: "Project has {0} tags which would result in IDs exceeding the maximum allowed tag ID of {1}",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The total number of tags must not exceed the maximum tag ID limit.");

    /// <summary>PECS026: Duplicate manual Tag ID.</summary>
    public static readonly DiagnosticDescriptor DuplicateTagId = new(
        id: "PECS026",
        title: "Duplicate tag ID",
        messageFormat: "Tag ID {0} is used by multiple types: {1}",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Each manual Tag ID must be unique. Multiple tags with the same ID will cause incorrect behavior.");

    // ===== Managed component diagnostics: PECS030-PECS039 =====

    public static readonly DiagnosticDescriptor ManagedComponentMustBePartialClass = new(
        "PECS030", "Managed component must be a partial class",
        "Managed component '{0}' must be a partial class with partial containing types; use [Component] for structs",
        "Paradise.ECS", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ManagedComponentCloneRequired = new(
        "PECS031", "Managed clone policy requires a clone implementation",
        "Managed component '{0}' uses Snapshot = Clone and must implement IManagedClone<{0}>",
        "Paradise.ECS", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ManagedComponentMustBeSealed = new(
        "PECS032", "Managed component must be sealed",
        "Managed component '{0}' must be sealed",
        "Paradise.ECS", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ManagedSlotComponentReserved = new(
        "PECS033", "Managed slot components are reserved",
        "Component '{0}' is a generated managed slot; use [ManagedComponent] to author a managed type and [WithManaged<T>] to query it",
        "Paradise.ECS", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ManagedComponentBatchAccessNotSupported = new(
        "PECS034", "Managed components do not support batch access",
        "Managed component '{0}' cannot be accessed through a batch or span; use ManagedLookup<T> or ReadOnlyManagedLookup<T>",
        "Paradise.ECS", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateComponentGuid = new(
        "PECS035", "Duplicate component GUID",
        "Component GUID '{0}' is used by multiple types: {1}",
        "Paradise.ECS", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ManagedComponentInvalidGuid = new(
        "PECS036", "Managed component GUID is invalid",
        "Managed component '{0}' declares an invalid GUID '{1}'",
        "Paradise.ECS", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ManagedLookupRequiresWorldSystem = new(
        "PECS037", "Writable managed lookups and singletons require a world system",
        "Writable managed field '{0}' in system '{1}' requires IWorldSystem because managed stores are owner-thread-only",
        "Paradise.ECS", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ManagedComponentInvalidSnapshot = new(
        "PECS038", "Managed snapshot policy is invalid",
        "Managed component '{0}' declares unsupported snapshot policy {1}; use Reference, Clone, or Skip",
        "Paradise.ECS", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ManagedComponentMustBeAccessible = new(
        "PECS039", "Managed component must be accessible to its registry",
        "Managed component '{0}' and its containing types must be accessible from the assembly's generated registry",
        "Paradise.ECS", DiagnosticSeverity.Error, isEnabledByDefault: true);

    // ===== System-related diagnostics =====

    /// <summary>PECS3001: System must be partial.</summary>
    public static readonly DiagnosticDescriptor SystemMustBePartial = new(
        id: "PECS3001",
        title: "System must be partial",
        messageFormat: "Type '{0}' implements IEntitySystem/IChunkSystem but is not partial",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "System types must be partial so the generator can implement RunChunk and constructor.");

    /// <summary>PECS3002: System must be ref struct.</summary>
    public static readonly DiagnosticDescriptor SystemMustBeRefStruct = new(
        id: "PECS3002",
        title: "System must be ref struct",
        messageFormat: "Type '{0}' implements IEntitySystem/IChunkSystem but is not a ref struct",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "System types must be ref structs for safe component access via ref fields.");

    /// <summary>PECS3003: Cyclic dependency detected in system DAG.</summary>
    public static readonly DiagnosticDescriptor SystemCyclicDependency = new(
        id: "PECS3003",
        title: "Cyclic system dependency",
        messageFormat: "Cyclic dependency detected in system execution order involving: {0}",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "System execution order contains a cycle from [After]/[Before] attributes. Remove the cycle to enable scheduling.");

    /// <summary>PECS3004: Invalid field type in system.</summary>
    public static readonly DiagnosticDescriptor SystemInvalidFieldType = new(
        id: "PECS3004",
        title: "Invalid system field type",
        messageFormat: "Field '{0}' in system '{1}' has unsupported type '{2}'. Expected a [Component] struct, Span<T>, ReadOnlySpan<T>, or Queryable Data/ChunkData.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "System fields must be component types, spans of components, or queryable data types.");

    /// <summary>PECS3005: Duplicate system ID.</summary>
    public static readonly DiagnosticDescriptor DuplicateSystemId = new(
        id: "PECS3005",
        title: "Duplicate system ID",
        messageFormat: "System ID {0} is used by multiple types: {1}",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Each system must have a unique ID. Duplicate IDs prevent correct scheduling.");

    /// <summary>PECS3006: IChunkSystem has entity-mode fields.</summary>
    public static readonly DiagnosticDescriptor ChunkSystemHasEntityFields = new(
        id: "PECS3006",
        title: "IChunkSystem has entity-mode fields",
        messageFormat: "Field '{0}' in IChunkSystem '{1}' uses ref component type. Use Span<T>/ReadOnlySpan<T> or ChunkData instead.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "IChunkSystem fields must use Span<T>/ReadOnlySpan<T> for inline mode or ChunkData for composition mode.");

    /// <summary>PECS3007: IEntitySystem has chunk-mode fields.</summary>
    public static readonly DiagnosticDescriptor EntitySystemHasChunkFields = new(
        id: "PECS3007",
        title: "IEntitySystem has chunk-mode fields",
        messageFormat: "Field '{0}' in IEntitySystem '{1}' uses Span<T>/ReadOnlySpan<T>. Use ref T/ref readonly T or Data instead.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "IEntitySystem fields must use ref T/ref readonly T for inline mode or Data for composition mode.");

    /// <summary>PECS3009: IWorldSystem has invalid fields.</summary>
    public static readonly DiagnosticDescriptor WorldSystemInvalidField = new(
        id: "PECS3009",
        title: "Invalid world-system field",
        messageFormat: "Field '{0}' in system '{1}' is invalid: IWorldSystem fields must be queryable Segments (TQueryable.Segments), queryable Singleton (TQueryable.Singleton), arbitrary-entity accessors, command/event handles, and Segments fields are only valid on IWorldSystem",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "World systems access components through whole-query segment views, singletons, or arbitrary-entity accessors; per-entity refs, spans, Entity handles, and Data/ChunkData composition belong to IEntitySystem/IChunkSystem.");

    /// <summary>PECS3010: TQueryable.Singleton field on a queryable not marked Singleton = true.</summary>
    public static readonly DiagnosticDescriptor SingletonFieldOnNonSingletonQueryable = new(
        id: "PECS3010",
        title: "Queryable is not a singleton",
        messageFormat: "Field '{0}' in system '{1}' uses singleton access, but queryable '{2}' is not marked [Queryable(Singleton = true)]",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A TQueryable.Singleton system field requires the queryable to opt in via [Queryable(Singleton = true)], which generates the Singleton composition type and enforces exactly-one-entity resolution.");

    /// <summary>PECS3011: [CurrentTick] on an unsupported field kind.</summary>
    public static readonly DiagnosticDescriptor CurrentTickInvalidField = new(
        id: "PECS3011",
        title: "Invalid [CurrentTick] field",
        messageFormat: "Field '{0}' in system '{1}' has [CurrentTick] but is not an inline 'ref readonly' component field, an arbitrary-entity reader, or a TQueryable.Singleton field",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[CurrentTick] marks a read-only field as a fresh (write-world) read under [assembly: SnapshotReadSystems]. It applies only to inline 'ref readonly T' component fields, EntityComponentReader<T> fields, and TQueryable.Singleton composition fields; writable fields already see fresh values and other injection kinds have no fresh-read binding.");

    /// <summary>PECS3012: Chunk or Segments claim of a tag-filtered queryable, without [IgnoreTags].</summary>
    public static readonly DiagnosticDescriptor TagFilterOnBatchClaim = new(
        id: "PECS3012",
        title: "Tag filter does not apply to Chunk or Segments",
        messageFormat: "Field '{0}' in system '{1}' claims queryable '{2}' as {3}, but that queryable filters by tag and {3} cannot skip rows — mark the field with [IgnoreTags]",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[WithTag]/[WithoutTag] are row filters. They run on query iteration, singleton resolve, entity-mode claims, and lookups unless the field is marked [IgnoreTags]. TQueryable.Chunk and TQueryable.Segments hand out positional spans; skipping a row would misalign them, so a tag-filtered queryable claimed that way is an error unless the field carries [IgnoreTags] — which acknowledges the filter will not run, and that the system must test EntityTags itself. Only queryables declared in the current compilation are diagnosed; a tag-filtered queryable from a referenced assembly is not.");

    /// <summary>PECS3013: [IgnoreTags] on a field that is not a queryable view.</summary>
    public static readonly DiagnosticDescriptor IgnoreTagsInvalidField = new(
        id: "PECS3013",
        title: "Invalid [IgnoreTags] field",
        messageFormat: "Field '{0}' in system '{1}' has [IgnoreTags] but is not a TQueryable.Chunk, TQueryable.Segments, TQueryable.Entity, TQueryable.Singleton, TQueryable.ReadLookup or TQueryable.WriteLookup field",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[IgnoreTags] skips the queryable's [WithTag]/[WithoutTag] filter on that field. On Chunk and Segments it also silences PECS3012, because those views cannot apply a row filter. On Entity, Singleton, ReadLookup and WriteLookup the filter otherwise runs. Other injection kinds have no tag filter to skip.");

    /// <summary>PECS3014: A system mutates an object borrowed from a managed component.</summary>
    public static readonly DiagnosticDescriptor ManagedComponentMutationInSystem = new(
        id: "PECS3014",
        title: "System mutates a managed component object in place",
        messageFormat: "In-place mutation of managed component '{0}' in system '{1}' may affect shared objects or snapshots; prefer replacing the value through a declared writer or command buffer",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Managed component objects can be shared by systems and snapshots. Replace values through declared write access or deferred commands, or explicitly configure this warning when shared mutation is intentional.");

    /// <summary>PECS3015: An assembly forbids managed component access in its ECS systems.</summary>
    public static readonly DiagnosticDescriptor ManagedComponentAccessForbiddenInSystem = new(
        id: "PECS3015",
        title: "Managed component access is forbidden in systems",
        messageFormat: "Managed component '{0}' cannot be used in system '{1}' because this assembly has [ForbidManagedComponentsInSystems]",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "With [assembly: ForbidManagedComponentsInSystems], entity, chunk, and world systems cannot declare or access managed components, including lookups, query claims, or deferred commands. Application code outside systems remains unrestricted.");

    /// <summary>PECS3008: [SingleWriter] component is written by multiple systems.</summary>
    public static readonly DiagnosticDescriptor SingleWriterComponentHasMultipleWriters = new(
        id: "PECS3008",
        title: "Single-writer component is written by multiple systems",
        messageFormat: "Component '{0}' is marked [SingleWriter] but is written by multiple systems: {1}. Keep one owner system and use 'ref readonly'/'ReadOnlySpan' for read access.",
        category: "Paradise.ECS",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A component marked with [SingleWriter] may have write access (ref T field, Span<T> field) from at most one system per compilation. Read access via ref readonly T or ReadOnlySpan<T> is unrestricted.",
        customTags: WellKnownDiagnosticTags.CompilationEnd);
}
