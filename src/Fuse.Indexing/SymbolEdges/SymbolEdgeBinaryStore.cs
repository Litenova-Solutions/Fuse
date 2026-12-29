using System.Security.Cryptography;
using System.Text;
using Fuse.Paths;
namespace Fuse.Workspace.Indexing;

/// <summary>Reads and writes the symbol edge graph in the binary format the engine loads instead of rescanning.</summary>
internal sealed class SymbolEdgeBinaryStore
{
    private const uint BinaryMagic = 0x58444546; // "FEDX"
    private const int BinaryVersion = 1;

    private readonly RepoRoot _root;

    internal SymbolEdgeBinaryStore(RepoRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        _root = root;
    }

    /// <summary>Directory under the shared state directory where the edge graph files live.</summary>
    internal string IndexDirectory => Path.Combine(_root.SharedStateDirectory, "symbol-edge-index");

    /// <summary>Returns the persisted file path for <paramref name="key"/>.</summary>
    /// <param name="key">Cache key naming the binary file, or null for the default key.</param>
    internal string FilePathFor(string? key)
    {
        var name = string.IsNullOrWhiteSpace(key)
            ? "workspace"
            : key.Length <= 64 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                ? key
                : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];
        return Path.Combine(IndexDirectory, name + ".bin");
    }

    /// <summary>Writes <paramref name="entries"/> to <paramref name="target"/> through a temporary file under the write lock.</summary>
    /// <param name="target">The persisted file path to replace.</param>
    /// <param name="entries">Document entries to persist, in path order.</param>
    internal void Save(string target, IReadOnlyList<SymbolEdgeDocumentEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(entries);
        Directory.CreateDirectory(IndexDirectory);
        using var writeLock = TokenIndexStore.AcquireWriteLock(IndexDirectory);
        if (writeLock is null)
            return;
        var temp = $"{target}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        WriteBinary(temp, entries);
        File.Move(temp, target, overwrite: true);
    }

    /// <summary>Serializes <paramref name="entries"/> to <paramref name="path"/> in the FEDX format.</summary>
    /// <param name="path">The file to write.</param>
    /// <param name="entries">Document entries to serialize.</param>
    internal static void WriteBinary(string path, IReadOnlyList<SymbolEdgeDocumentEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(entries);
        var stringIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var strings = new List<string>();
        int IdOf(string value)
        {
            if (stringIds.TryGetValue(value, out var id))
                return id;
            id = strings.Count;
            strings.Add(value);
            stringIds[value] = id;
            return id;
        }

        foreach (var doc in entries)
        {
            IdOf(doc.ProjectName);
            foreach (var n in doc.Nodes)
            {
                IdOf(n.Id);
                IdOf(n.DisplayName);
                IdOf(n.SimpleName);
                IdOf(n.Kind);
                IdOf(n.Project);
                IdOf(n.FilePath);
            }

            foreach (var e in doc.Edges)
            {
                IdOf(e.FromId);
                IdOf(e.ToId);
                IdOf(e.FilePath);
            }
        }

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(BinaryMagic);
        writer.Write(BinaryVersion);

        writer.Write7BitEncodedInt(strings.Count);
        foreach (var s in strings)
            writer.Write(s);

        writer.Write7BitEncodedInt(entries.Count);
        foreach (var doc in entries)
        {
            writer.Write(doc.Path.Relative);
            writer.Write7BitEncodedInt(IdOf(doc.ProjectName));
            writer.Write(doc.Length);
            writer.Write(doc.WrittenTicks);
            writer.Write(doc.Checksum);
            writer.Write(doc.IsSemantic);

            writer.Write7BitEncodedInt(doc.Nodes.Length);
            foreach (var n in doc.Nodes)
            {
                writer.Write7BitEncodedInt(IdOf(n.Id));
                writer.Write7BitEncodedInt(IdOf(n.DisplayName));
                writer.Write7BitEncodedInt(IdOf(n.SimpleName));
                writer.Write7BitEncodedInt(IdOf(n.Kind));
                writer.Write7BitEncodedInt(IdOf(n.Project));
                writer.Write7BitEncodedInt(IdOf(n.FilePath));
                writer.Write7BitEncodedInt(n.Line);
                writer.Write7BitEncodedInt(n.Column);
            }

            writer.Write7BitEncodedInt(doc.Edges.Length);
            foreach (var e in doc.Edges)
            {
                writer.Write7BitEncodedInt(IdOf(e.FromId));
                writer.Write7BitEncodedInt(IdOf(e.ToId));
                writer.Write((byte)e.Kind);
                writer.Write7BitEncodedInt(IdOf(e.FilePath));
                writer.Write7BitEncodedInt(e.Line);
                writer.Write7BitEncodedInt(e.Column);
                writer.Write(e.IsSemantic);
            }
        }
    }

    /// <summary>Reads the FEDX file at <paramref name="path"/> back into document entries.</summary>
    /// <param name="path">The file to read.</param>
    internal List<SymbolEdgeDocumentEntry> ReadBinary(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        if (reader.ReadUInt32() != BinaryMagic || reader.ReadInt32() != BinaryVersion)
            throw new InvalidDataException("unsupported symbol edge index header");

        var stringCount = reader.Read7BitEncodedInt();
        if (stringCount < 0 || stringCount > stream.Length)
            throw new InvalidDataException("symbol edge index string table out of range");
        var strings = new string[stringCount];
        for (var i = 0; i < stringCount; i++)
            strings[i] = reader.ReadString();

        string StringAt(int idx) => (uint)idx < (uint)strings.Length
            ? strings[idx]
            : throw new InvalidDataException("symbol edge index string id out of range");

        var docCount = reader.Read7BitEncodedInt();
        if (docCount < 0 || docCount > stream.Length)
            throw new InvalidDataException("symbol edge index document table out of range");
        var result = new List<SymbolEdgeDocumentEntry>(docCount);
        for (var i = 0; i < docCount; i++)
        {
            var rel = reader.ReadString();
            var projectName = StringAt(reader.Read7BitEncodedInt());
            var length = reader.ReadInt64();
            var ticks = reader.ReadInt64();
            var checksum = reader.ReadString();
            var isSemantic = reader.ReadBoolean();

            var nodeCount = reader.Read7BitEncodedInt();
            if (nodeCount < 0 || nodeCount > stream.Length)
                throw new InvalidDataException("symbol edge index node count out of range");
            var nodes = nodeCount == 0 ? [] : new IndexedNode[nodeCount];
            for (var n = 0; n < nodeCount; n++)
            {
                nodes[n] = new IndexedNode(
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    reader.Read7BitEncodedInt(),
                    reader.Read7BitEncodedInt());
            }

            var edgeCount = reader.Read7BitEncodedInt();
            if (edgeCount < 0 || edgeCount > stream.Length)
                throw new InvalidDataException("symbol edge index edge count out of range");
            var edges = edgeCount == 0 ? [] : new IndexedEdge[edgeCount];
            for (var e = 0; e < edgeCount; e++)
            {
                edges[e] = new IndexedEdge(
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    (SymbolEdgeKind)reader.ReadByte(),
                    StringAt(reader.Read7BitEncodedInt()),
                    reader.Read7BitEncodedInt(),
                    reader.Read7BitEncodedInt(),
                    reader.ReadBoolean());
            }

            result.Add(new SymbolEdgeDocumentEntry(_root.PathOf(rel), projectName, length, ticks, checksum, isSemantic, nodes, edges));
        }

        return result;
    }
}
