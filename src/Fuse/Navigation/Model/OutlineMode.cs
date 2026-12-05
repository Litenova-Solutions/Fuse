namespace Fuse.Navigation.Model;

/// <summary>Rendering depth requested for an outline pass.</summary>
internal enum OutlineMode
{
    /// <summary>Full type and member declaration skeletons with bodies stripped.</summary>
    Skeleton,

    /// <summary>One compact line per declared type across all matched files.</summary>
    TypesOnly,
}
