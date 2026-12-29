using System.Reflection;
using System.Security.Cryptography;
using Fuse.Paths;
namespace Fuse.Languages.Frontend;

/// <summary>
///     Extracts embedded <c>.mjs</c> frontend worker scripts from the Fuse assembly into an engine-local directory
///     using atomic GUID temporary writes and SHA-256 verification, so every RID and packaging mode runs identical
///     scripts without depending on loose files beside the binary.
/// </summary>
internal static class WorkerExtractor
{
    private const string ResourcePrefix = "Fuse.Languages.Frontend.Workers.";

    /// <summary>All embedded worker module file names extracted together so relative imports resolve.</summary>
    internal static readonly string[] WorkerFiles =
    [
        "frontend-worker.mjs",
        "ts-ast-scanner.mjs",
        "eslint-runner.mjs",
        "vitest-runner.mjs",
    ];

    /// <summary>Extracts all embedded worker scripts into the default workers folder under <see cref="LocalState.BaseDirectory"/>.</summary>
    public static string EnsureExtracted() => EnsureExtracted(DefaultWorkersDirectory());

    /// <summary>
    ///     Extracts all embedded worker scripts into <paramref name="directory"/>, skipping files whose SHA-256 already
    ///     matches the embedded bytes. Returns <paramref name="directory"/>.
    /// </summary>
    public static string EnsureExtracted(string directory)
    {
        Directory.CreateDirectory(directory);
        var assembly = typeof(WorkerExtractor).Assembly;
        foreach (var fileName in WorkerFiles)
        {
            var bytes = ReadEmbeddedBytes(assembly, ResourcePrefix + fileName);
            var targetPath = Path.Combine(directory, fileName);
            if (FileMatchesHash(targetPath, bytes))
                continue;
            WriteAtomically(targetPath, bytes);
        }

        return directory;
    }

    /// <summary>Resolves the extracted path of one worker script, extracting first if needed.</summary>
    public static string WorkerScriptPath(string fileName, string? directory = null) =>
        Path.Combine(directory is null ? EnsureExtracted() : EnsureExtracted(directory), fileName);

    private static string DefaultWorkersDirectory()
    {
        var assembly = typeof(WorkerExtractor).Assembly;
        var moduleId = assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];
        return Path.Combine(LocalState.BaseDirectory, "workers", moduleId);
    }

    private static byte[] ReadEmbeddedBytes(Assembly assembly, string resourceName)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"embedded frontend worker resource '{resourceName}' is missing");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static bool FileMatchesHash(string path, byte[] expectedBytes)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            var existing = File.ReadAllBytes(path);
            if (existing.Length != expectedBytes.Length)
                return false;
            return SHA256.HashData(existing).AsSpan().SequenceEqual(SHA256.HashData(expectedBytes));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void WriteAtomically(string targetPath, byte[] bytes)
    {
        var temp = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, targetPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
