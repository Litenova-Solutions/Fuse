using System.Security.Cryptography;
using System.Text;
namespace Fuse.Navigation.Decompilation;

/// <summary>
///     The on-disk cache of decompiled external types: one read-only C# file per type under
///     <c>metadata-as-source/&lt;hash&gt;/&lt;TypeName&gt;.cs</c>, where the hash names the assembly file and the
///     metadata full type name together, so a changed assembly never answers from a stale file.
/// </summary>
internal sealed class DecompiledFileCache
{
    private readonly string _rootDirectory;

    /// <summary>Creates a decompiled file cache rooted at <paramref name="rootDirectory"/>.</summary>
    public DecompiledFileCache(string rootDirectory)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        _rootDirectory = rootDirectory;
    }

    /// <summary>The cache file path for one decompiled type.</summary>
    internal string FileFor(string assemblyPath, string typeFullName, string typeName)
    {
        ArgumentNullException.ThrowIfNull(assemblyPath);
        ArgumentNullException.ThrowIfNull(typeFullName);
        ArgumentNullException.ThrowIfNull(typeName);
        return Path.Combine(_rootDirectory, HashFor(assemblyPath, typeFullName), SafeFileName(typeName) + ".cs");
    }

    /// <summary>Reads a cached decompiled file, when one is present.</summary>
    internal static bool TryRead(string filePath, out string text)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        text = "";
        try
        {
            if (!File.Exists(filePath))
                return false;
            text = File.ReadAllText(filePath);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            text = "";
            return false;
        }
    }

    /// <summary>
    ///     Stores decompiled text as a read-only file through a temporary sibling, so a reader never sees a partial
    ///     file and a later store can replace an earlier one.
    /// </summary>
    internal static void Store(string filePath, string text)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(text);
        var directory = Path.GetDirectoryName(filePath) ?? throw new ArgumentException("The cache file path has no directory.", nameof(filePath));
        Directory.CreateDirectory(directory);
        var temporary = filePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, text);
            if (File.Exists(filePath))
                File.SetAttributes(filePath, FileAttributes.Normal);
            File.Move(temporary, filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        File.SetAttributes(filePath, FileAttributes.ReadOnly);
    }

    /// <summary>The first sixteen hex characters of the SHA-256 hash of the assembly path and type name.</summary>
    private static string HashFor(string assemblyPath, string typeFullName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(assemblyPath + "\n" + typeFullName));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    /// <summary><paramref name="typeName"/> with file-name characters replaced, for use as a cache file name.</summary>
    private static string SafeFileName(string typeName)
    {
        var chars = typeName.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Path.GetInvalidFileNameChars().Contains(chars[i]))
                chars[i] = '_';
        }

        return new string(chars);
    }
}
