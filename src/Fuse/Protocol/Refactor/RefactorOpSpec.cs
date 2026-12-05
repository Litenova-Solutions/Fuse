using System.Text.Json.Serialization;
using Fuse.Protocol.Navigation;
namespace Fuse.Protocol.Refactor;

/// <summary>One semantic refactoring operation requested over the pipe.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "op")]
[JsonDerivedType(typeof(Rename), nameof(Rename))]
[JsonDerivedType(typeof(Move), nameof(Move))]
[JsonDerivedType(typeof(AdjustNamespaces), nameof(AdjustNamespaces))]
[JsonDerivedType(typeof(FixUsings), nameof(FixUsings))]
[JsonDerivedType(typeof(Batch), nameof(Batch))]
internal abstract record RefactorOpSpec
{
    private RefactorOpSpec()
    {
    }

    /// <summary>Renames a symbol and optionally renames its declaring file.</summary>
    public sealed record Rename(
        SymbolTargetSpec Target,
        string NewName,
        bool KeepFileName = false,
        bool RenameOverloads = false,
        bool RenameInComments = false) : RefactorOpSpec;

    /// <summary>Moves one or more C# files or folders to <paramref name="Destination"/> and updates namespaces and references.</summary>
    public sealed record Move(
        string[] Sources,
        string Destination,
        bool UpdateNamespace = true) : RefactorOpSpec
    {
        /// <summary>Source paths to move, never null after deserialization.</summary>
        public string[] Sources { get; init; } = Sources ?? [];
    }

    /// <summary>Reconciles namespace declarations and references under <paramref name="Paths"/> to match MSBuild <c>RootNamespace</c> and folders.</summary>
    public sealed record AdjustNamespaces(string[] Paths) : RefactorOpSpec
    {
        /// <summary>Target paths or directories, never null after deserialization.</summary>
        public string[] Paths { get; init; } = Paths ?? [];
    }

    /// <summary>Adds unambiguous missing usings and removes unused usings in <paramref name="Paths"/>.</summary>
    public sealed record FixUsings(string[] Paths) : RefactorOpSpec
    {
        /// <summary>Target paths or directories, never null after deserialization.</summary>
        public string[] Paths { get; init; } = Paths ?? [];
    }

    /// <summary>Executes an ordered list of refactoring operations as one atomic transaction.</summary>
    public sealed record Batch(RefactorOpSpec[] Operations) : RefactorOpSpec
    {
        /// <summary>Ordered child operations, never null after deserialization.</summary>
        public RefactorOpSpec[] Operations { get; init; } = Operations ?? [];
    }
}
