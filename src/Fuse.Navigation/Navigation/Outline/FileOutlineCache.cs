using System.Collections.Concurrent;
using Fuse.Navigation.Model;
using Microsoft.CodeAnalysis;
namespace Fuse.Navigation.Outline;

/// <summary>
///     The bounded per-file outline cache: loaded documents keyed by document identity and text version, and disk
///     files keyed by path, write time, and length. A cache at capacity drops every entry rather than evicting one
///     by one.
/// </summary>
internal sealed class FileOutlineCache
{
    /// <summary>How many outlined files each cache holds before it drops them all.</summary>
    private const int MaxCacheEntries = 4000;

    private readonly ConcurrentDictionary<(DocumentId Id, VersionStamp Version, bool TypesOnly), OutlinedFileResult> _loaded = new();
    private readonly ConcurrentDictionary<(string Path, long WriteTicksUtc, long Length, bool TypesOnly), OutlinedFileResult> _disk = new();

    /// <summary>Creates an empty outline cache.</summary>
    public FileOutlineCache()
    {
    }

    /// <summary>Drops all cached per-file outlines, called when the engine sheds caches.</summary>
    internal void Clear()
    {
        _loaded.Clear();
        _disk.Clear();
    }

    /// <summary>The cached outline of a loaded document version, when present.</summary>
    internal bool TryGetLoaded(DocumentId id, VersionStamp version, bool typesOnly, out OutlinedFileResult? outlined) =>
        _loaded.TryGetValue((id, version, typesOnly), out outlined);

    /// <summary>Caches the outline of a loaded document version, dropping every entry first at capacity.</summary>
    internal void StoreLoaded(DocumentId id, VersionStamp version, bool typesOnly, OutlinedFileResult outlined)
    {
        ArgumentNullException.ThrowIfNull(outlined);
        if (_loaded.Count >= MaxCacheEntries)
            _loaded.Clear();
        _loaded[(id, version, typesOnly)] = outlined;
    }

    /// <summary>The cached outline of a disk file with the given stamp, when present.</summary>
    internal bool TryGetDisk(string path, long writeTicksUtc, long length, bool typesOnly, out OutlinedFileResult? outlined) =>
        _disk.TryGetValue((path, writeTicksUtc, length, typesOnly), out outlined);

    /// <summary>Caches the outline of a disk file, dropping every entry first at capacity.</summary>
    internal void StoreDisk(string path, long writeTicksUtc, long length, bool typesOnly, OutlinedFileResult outlined)
    {
        ArgumentNullException.ThrowIfNull(outlined);
        if (_disk.Count >= MaxCacheEntries)
            _disk.Clear();
        _disk[(path, writeTicksUtc, length, typesOnly)] = outlined;
    }
}
