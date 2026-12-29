using System.Diagnostics;
using System.Text;
using Fuse.Paths;
namespace Fuse.Tests.Fixtures;

/// <summary>
///     A real git repository with restored and built .NET projects in a temp directory, copied from a template
///     that is created once per test run. Disposing deletes the directory.
/// </summary>
internal sealed class FixtureRepo : IDisposable
{
    private static readonly Lazy<RepoRoot> Checkout = new(() =>
        RepoRoot.Find(AppContext.BaseDirectory) ?? throw new InvalidOperationException($"no git repository above {AppContext.BaseDirectory}"));

    private FixtureRepo(string path)
    {
        Path = path;
        Root = RepoRoot.Find(path) ?? throw new InvalidOperationException($"no repository at {path}");
    }

    /// <summary>The directory as created (possibly an 8.3 or non-canonical spelling).</summary>
    public string Path { get; }

    public RepoRoot Root { get; }

    /// <summary>
    ///     The root of the Fuse checkout the tests run from, for a test that builds repository paths but reads no file
    ///     through them, so it needs no repository of its own.
    /// </summary>
    public static RepoRoot CheckoutRoot => Checkout.Value;

    /// <summary>Copies the standard template (see <see cref="FixtureTemplate"/>) and restores it in its new location.</summary>
    public static FixtureRepo CreateStandard() => CreateStandard(NewDirectory());

    /// <summary>The standard template restored under <paramref name="target"/>, for a path whose spelling matters.</summary>
    public static FixtureRepo CreateStandard(string target)
    {
        var template = FixtureTemplate.Standard.Value;
        CopyDirectory(template, target);
        RelocateFixtureRestoreOutputs(template, target);
        return new FixtureRepo(target);
    }

    /// <summary>Creates an empty repository with one commit of <paramref name="files"/>, without restoring.</summary>
    public static FixtureRepo CreateEmpty(IReadOnlyDictionary<string, string> files)
    {
        var target = NewDirectory();
        foreach (var (relative, content) in files)
        {
            var path = System.IO.Path.Combine(target, relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Lf(content));
        }

        GitInit(target);
        return new FixtureRepo(target);
    }

    public string Full(string relative) => System.IO.Path.GetFullPath(System.IO.Path.Combine(Root.Path, relative));

    /// <summary>The repository path of a repository-relative file, as the engine names it.</summary>
    public RepoPath PathOf(string relative) => Root.PathOf(relative);

    public string Read(string relative) => Lf(File.ReadAllText(Full(relative)));

    /// <summary>Writes a file with LF line endings, so edits written as C# literals match regardless of checkout settings.</summary>
    public void Write(string relative, string content)
    {
        var path = Full(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Lf(content));
    }

    internal static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    public void Replace(string relative, string oldText, string newText)
    {
        oldText = Lf(oldText);
        newText = Lf(newText);
        var content = Read(relative);
        if (!content.Contains(oldText, StringComparison.Ordinal))
            throw new InvalidOperationException($"'{oldText}' not found in {relative}");
        Write(relative, content.Replace(oldText, newText, StringComparison.Ordinal));
    }

    public void Delete(string relative) => File.Delete(Full(relative));

    public void Commit(string message = "change")
    {
        Run(Root.Path, "git", "add", "-A");
        Run(Root.Path, "git", "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", message);
    }


    /// <summary>
    ///     The SDK selection every fixture repository uses, the same as the repository's own global.json. A machine with a
    ///     newer major SDK installed would otherwise build the fixtures with it, because a fixture outside the repository
    ///     finds no global.json of its own.
    /// </summary>
    internal const string SdkSelection = "\"sdk\": { \"version\": \"11.0.101\", \"rollForward\": \"latestFeature\" }";

    private static readonly Lazy<string> TestsRoot = new(CreateTestsRoot, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static string NewDirectory()
    {
        var path = System.IO.Path.Combine(TestsRoot.Value, Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    ///     A directory whose own name is not ASCII, under <c>fuse-tests</c>. Everything else about the repository is the
    ///     standard template, so a difference in behaviour can only come from the path.
    /// </summary>
    internal static string NewNonAsciiDirectory()
    {
        var path = System.IO.Path.Combine(TestsRoot.Value, "blåbærgrød-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>The folder every fixture of this test process lives under, named for the process so parallel test processes never share machine-global fixture state.</summary>
    internal static string TestRootDirectory => TestsRoot.Value;

    /// <summary>The per-process <c>fuse-tests</c> folder, with a global.json that selects the SDK for all of them.</summary>
    private static string CreateTestsRoot()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fuse-tests-" + Environment.ProcessId);
        Directory.CreateDirectory(root);
        var globalJson = System.IO.Path.Combine(root, "global.json");
        var content = "{ " + SdkSelection + " }\n";
        if (!File.Exists(globalJson) || File.ReadAllText(globalJson) != content)
        {
            // Another test process can write the same file at the same time; each writes the same text.
            var temporary = globalJson + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temporary, content);
            File.Move(temporary, globalJson, overwrite: true);
        }

        return root;
    }

    internal static void GitInit(string directory)
    {
        Run(directory, "git", "init", "-q");
        Run(directory, "git", "config", "core.autocrlf", "false");
        Run(directory, "git", "add", "-A");
        Run(directory, "git", "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "init");
    }

    internal static string Run(string directory, string file, params string[] arguments)
    {
        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        if (file == "dotnet")
        {
            psi.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
            psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        }
        // An in-process engine test registers one SDK's MSBuild in this process; the child resolves its own from the
        // fixture's global.json instead.
        foreach (var variable in Fuse.Dotnet.Processes.ProcessRunner.MsBuildLocatorVariables)
            psi.Environment.Remove(variable);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{file} {string.Join(' ', arguments)} failed in {directory}:\n{stdout.Result}\n{stderr.Result}");
        return stdout.Result;
    }

    internal static void CopyDirectory(string source, string target)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(System.IO.Path.Combine(target, System.IO.Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = System.IO.Path.Combine(target, System.IO.Path.GetRelativePath(source, file));
            File.Copy(file, destination, overwrite: true);
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(file));
        }

        // Directory times last: creating the entries above stamps them again, and freshness reads a directory newer
        // than the build output as a changed file set.
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.SetLastWriteTimeUtc(System.IO.Path.Combine(target, System.IO.Path.GetRelativePath(source, directory)), Directory.GetLastWriteTimeUtc(directory));
    }

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly HashSet<string> RelocatableRestoreExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json",
        ".props",
        ".targets",
        ".txt",
        ".editorconfig",
    };

    /// <summary>
    ///     Rewrites the template root path to <paramref name="target"/> inside NuGet and MSBuild text metadata files
    ///     under every <c>obj</c> folder instead of running a fresh <c>dotnet restore</c> per copied fixture.
    /// </summary>
    private static void RelocateFixtureRestoreOutputs(string template, string target)
    {
        var rawTemplate = System.IO.Path.GetFullPath(template);
        var rawTarget = System.IO.Path.GetFullPath(target);
        var canonicalTemplate = RepoRoot.Canonicalize(template);
        var canonicalTarget = RepoRoot.Canonicalize(target);

        var pairs = new List<(string From, string To)>();
        AddPathVariants(pairs, rawTemplate, rawTarget);
        if (!string.Equals(canonicalTemplate, rawTemplate, StringComparison.Ordinal))
            AddPathVariants(pairs, canonicalTemplate, canonicalTarget);

        foreach (var objDir in Directory.EnumerateDirectories(target, "obj", SearchOption.AllDirectories))
        {
            var objMtime = Directory.GetLastWriteTimeUtc(objDir);
            foreach (var file in Directory.EnumerateFiles(objDir, "*", SearchOption.AllDirectories))
            {
                var name = System.IO.Path.GetFileName(file);
                var ext = System.IO.Path.GetExtension(file);
                if (!string.Equals(name, "project.nuget.cache", StringComparison.OrdinalIgnoreCase) &&
                    !RelocatableRestoreExtensions.Contains(ext))
                {
                    continue;
                }

                var original = File.ReadAllText(file);
                var updated = original;
                foreach (var (from, to) in pairs)
                {
                    if (updated.Contains(from, StringComparison.Ordinal))
                        updated = updated.Replace(from, to, StringComparison.Ordinal);
                }

                if (!string.Equals(updated, original, StringComparison.Ordinal))
                {
                    var fileMtime = File.GetLastWriteTimeUtc(file);
                    File.WriteAllText(file, updated, Utf8NoBom);
                    File.SetLastWriteTimeUtc(file, fileMtime);
                }
            }

            Directory.SetLastWriteTimeUtc(objDir, objMtime);
        }
    }

    private static void AddPathVariants(List<(string From, string To)> pairs, string from, string to)
    {
        if (System.IO.Path.DirectorySeparatorChar == '\\')
        {
            pairs.Add((from.Replace("\\", "\\\\", StringComparison.Ordinal), to.Replace("\\", "\\\\", StringComparison.Ordinal)));
            pairs.Add((from.Replace('\\', '/'), to.Replace('\\', '/')));
            pairs.Add((from, to));
            return;
        }

        pairs.Add((from, to));
    }

    /// <summary>
    ///     Deletes the repository, its state directory and its shared state directory. An in-process engine records no root, so without this every
    ///     test run would leave state directories in the user's local application data that no cleanup can remove.
    /// </summary>
    public void Dispose()
    {
        DeleteDirectory(Path);
        DeleteDirectory(Root.StateDirectory);
        if (Root.SharedStateDirectory != Root.StateDirectory)
            DeleteDirectory(Root.SharedStateDirectory);
    }

    private static void DeleteDirectory(string directory)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (!Directory.Exists(directory))
                    return;
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A BuildHost, test host or engine may still be releasing files.
                Thread.Sleep(300);
            }
        }
    }
}
