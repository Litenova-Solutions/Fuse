namespace Fuse.Refactor.Model;

/// <summary>Category of a hard conflict preventing a refactoring plan from applying safely.</summary>
internal enum RefactorConflictKind
{
    /// <summary>A target or referencing file belongs to another active session.</summary>
    SessionOwnership,

    /// <summary>A planned edit changes a declaration under a frozen surface guard pattern.</summary>
    SurfaceGuard,

    /// <summary>The rename or move introduces a type or member name collision.</summary>
    NameCollision,

    /// <summary>A missing type resolves to two or more accessible namespaces.</summary>
    AmbiguousUsing,

    /// <summary>A cross-project move targets a project that a referencing project does not reference.</summary>
    MissingProjectReference,

    /// <summary>A move destination file already exists on disk as a different file.</summary>
    DestinationExists,

    /// <summary>A target or declaring file lies outside the repository root or in generated build output.</summary>
    OutOfRepository,
}
