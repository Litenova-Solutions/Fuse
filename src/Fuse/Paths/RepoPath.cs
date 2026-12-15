namespace Fuse.Paths;

/// <summary>
///     A file or directory of the repository, by its absolute path. Two values are equal when they name the same entry
///     the way the volume holding the repository compares paths, probed once for its root: ignoring case on a
///     case-insensitive volume, ordinally on a case-sensitive one. So a
///     <see cref="HashSet{T}"/> or <see cref="Dictionary{TKey, TValue}"/> of paths needs no comparer.
/// </summary>
/// <remarks>
///     <para>
///         Every value comes from <see cref="RepoRoot.PathOf"/>, which canonicalizes a path given through another
///         spelling of the root (a junction, a symlink, a <c>subst</c> drive), so one file has one value. A path outside
///         the root is a value too, such as a project a <c>ProjectReference</c> names in a sibling folder; its
///         <see cref="Relative"/> form starts with <c>../</c>.
///     </para>
///     <para>
///         The hash code is computed once, when the value is created, because paths are looked up far more often than
///         they are created. The default value holds no path; no root returns it.
///     </para>
/// </remarks>
internal readonly struct RepoPath : IEquatable<RepoPath>
{
    private readonly RepoRoot _root;
    private readonly int _hash;
    private readonly string? _relative;

    /// <summary>Only <see cref="RepoRoot.PathOf"/> calls this, with the absolute path it has already canonicalized.</summary>
    internal RepoPath(RepoRoot root, string absolute)
    {
        _root = root;
        Absolute = absolute;
        _hash = absolute.GetHashCode(EffectiveComparison);
        _relative = Path.GetRelativePath(root.Path, absolute).Replace('\\', '/');
    }

    /// <summary>
    ///     How the operating system's usual volume compares two spellings of a path, for code that holds no
    ///     <see cref="RepoRoot"/> to ask. A value of this struct compares by its own root's probed volume instead.
    /// </summary>
    internal static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>How this value's root volume compares two spellings of a path.</summary>
    private StringComparison EffectiveComparison => _root?.PathComparison ?? Comparison;

    /// <summary>The repository root that produced this path.</summary>
    internal RepoRoot Root => _root;

    /// <summary>The absolute path, in the spelling the root gave it. File system, Roslyn and MSBuild calls take this.</summary>
    public string Absolute { get; }

    /// <summary>
    ///     The path relative to the repository root with forward slashes, as git and the wire write it. It is computed
    ///     once when the value is created, because paths are read by relative form far more often than they are made.
    /// </summary>
    public string Relative => _relative ?? Path.GetRelativePath(_root.Path, Absolute).Replace('\\', '/');

    /// <summary>The last segment of the path: the file name with its extension, or the directory name.</summary>
    public string FileName => Path.GetFileName(Absolute);

    public static bool operator ==(RepoPath left, RepoPath right) => left.Equals(right);

    public static bool operator !=(RepoPath left, RepoPath right) => !left.Equals(right);

    /// <summary>True when this path lies inside <paramref name="directory"/>, at any depth. A directory is not inside itself.</summary>
    public bool IsUnder(RepoPath directory) => directory.Encloses(Absolute);

    /// <summary>
    ///     True when <paramref name="absolute"/> lies inside this directory in the same spelling, at any depth, compared the
    ///     way the file system does. Like <see cref="Matches"/> it canonicalizes nothing and allocates nothing, so a scan
    ///     over every document Roslyn holds can test each path before turning the few that match into values.
    /// </summary>
    public bool Encloses(string? absolute)
    {
        if (absolute is null)
            return false;
        var length = Absolute.Length;
        while (length > 0 && IsSeparator(Absolute[length - 1]))
            length--;
        return absolute.Length > length
               && IsSeparator(absolute[length])
               && absolute.AsSpan(0, length).Equals(Absolute.AsSpan(0, length), EffectiveComparison);
    }

    /// <summary>
    ///     True when <paramref name="absolute"/> is this path in the same spelling, compared the way the file system does.
    ///     It canonicalizes nothing, so it is for a path Roslyn or MSBuild reports, which keeps the spelling the evaluation
    ///     gave the project; <see cref="RepoRoot.PathOf"/> turns any other spelling into a value to compare.
    /// </summary>
    public bool Matches(string? absolute) => string.Equals(Absolute, absolute, EffectiveComparison);

    public bool Equals(RepoPath other) => _hash == other._hash && string.Equals(Absolute, other.Absolute, EffectiveComparison);

    public override bool Equals(object? obj) => obj is RepoPath other && Equals(other);

    public override int GetHashCode() => _hash;

    /// <summary>The absolute path, so a log line or a failed assertion names the file.</summary>
    public override string ToString() => Absolute;

    private static bool IsSeparator(char c) => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;
}
