using System.Text;
using Fuse.Paths;
using Fuse.Repo.Git;
using Fuse.Repo.Tracking;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Unit;

/// <summary>
///     The git readers and path comparisons the tracker stands on: packed refs in SHA-1 and SHA-256
///     repositories, an unborn HEAD beside branches that hold commits, ignored paths read in one batch, a
///     baseline read that stays aligned after a miss, the volume case comparison probed for the root, and
///     <c>.fuseignore</c> kept out of the changed sources a seed and a disk confirmation take.
/// </summary>
public class GitReaderHardeningTests
{
    [Fact]
    public void Packed_refs_resolve_in_a_sha1_repository()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Calc.cs"] = "namespace Lib;\n\npublic class Calc { }\n",
        });
        PackRefs(repo.Root.Path);
        var expected = FixtureRepo.Run(repo.Root.Path, "git", "rev-parse", "HEAD").Trim();

        Assert.Equal(40, expected.Length);
        Assert.Equal(expected, new GitHead(repo.Root.Path).Read());
    }

    [Fact]
    public void Packed_refs_resolve_in_a_sha256_repository()
    {
        var directory = FixtureRepo.NewDirectory();
        var supported = true;
        try
        {
            FixtureRepo.Run(directory, "git", "init", "-q", "--object-format=sha256");
        }
        catch (InvalidOperationException)
        {
            supported = false;
        }

        Assert.SkipUnless(supported, "git without SHA-256 repository support");
        try
        {
            File.WriteAllText(Path.Combine(directory, "Calc.cs"), "public class Calc { }\n");
            FixtureRepo.Run(directory, "git", "config", "core.autocrlf", "false");
            FixtureRepo.Run(directory, "git", "add", "-A");
            FixtureRepo.Run(directory, "git", "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "init");
            PackRefs(directory);
            var expected = FixtureRepo.Run(directory, "git", "rev-parse", "HEAD").Trim();

            Assert.Equal(64, expected.Length);
            Assert.Equal(expected, new GitHead(directory).Read());
        }
        finally
        {
            WorktreeHarness.DeleteWithRetries(directory);
        }
    }

    [Fact]
    public async Task An_unborn_head_beside_committed_branches_reads_as_no_head()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Calc.cs"] = "namespace Lib;\n\npublic class Calc { }\n",
        });
        FixtureRepo.Run(repo.Root.Path, "git", "symbolic-ref", "HEAD", "refs/heads/unborn-branch");

        Assert.Null(new GitHead(repo.Root.Path).Read());
        Assert.Null(await new HeadResolver(repo.Root).ResolveAsync(null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Ignored_paths_are_named_in_one_batch_and_tracked_files_are_not_ignored()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            [".gitignore"] = "ignored/\n",
            ["Lib/Calc.cs"] = "namespace Lib;\n\npublic class Calc { }\n",
        });
        repo.Write("ignored/data.txt", "x\n");
        repo.Write("notes/keep.txt", "x\n");
        var cancellationToken = TestContext.Current.CancellationToken;

        var ignored = await GitStatus.IgnoredPathsAsync(
            repo.Root,
            [repo.PathOf("ignored/data.txt"), repo.PathOf("notes/keep.txt"), repo.PathOf("Lib/Calc.cs")],
            cancellationToken);

        Assert.Equal([repo.PathOf("ignored/data.txt")], ignored.OrderBy(p => p.Relative, StringComparer.Ordinal).ToList());
        Assert.Empty(await GitStatus.IgnoredPathsAsync(repo.Root, [], cancellationToken));
    }

    [Fact]
    public void A_missing_baseline_reads_null_and_the_next_read_stays_aligned()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Calc.cs"] = "namespace Lib;\n\npublic class Calc { }\n",
        });
        var head = new GitHead(repo.Root.Path).Read();
        Assert.NotNull(head);
        using var reader = new GitBlobReader(repo.Root.Path);

        Assert.Null(reader.Read(head, "Lib/Missing.cs"));
        Assert.Equal("namespace Lib;\n\npublic class Calc { }\n", Encoding.UTF8.GetString(reader.Read(head, "Lib/Calc.cs")!));
        Assert.Null(reader.Read(head, "Lib"));
        Assert.Equal("namespace Lib;\n\npublic class Calc { }\n", Encoding.UTF8.GetString(reader.Read(head, "Lib/Calc.cs")!));
    }

    [Fact]
    public void Path_comparison_matches_the_probbed_volume()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["caseprobe.txt"] = "x\n",
        });
        var expectedInsensitive = File.Exists(Path.Combine(repo.Root.Path, "CASEPROBE.TXT"));

        Assert.Equal(expectedInsensitive, RepoRoot.ProbeVolumeIsCaseInsensitive(repo.Root.Path));
        Assert.Equal(
            expectedInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal,
            repo.Root.PathComparison);
        var lower = repo.PathOf("caseprobe.txt");
        var upper = repo.PathOf("CASEPROBE.TXT");
        Assert.Equal(expectedInsensitive, lower == upper);
        if (expectedInsensitive)
            Assert.Equal(lower.GetHashCode(), upper.GetHashCode());
    }

    [Fact]
    public async Task A_fuseignored_changed_source_never_enters_the_changed_set()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            [".fuseignore"] = "Lib/Ignored.cs\n",
            ["Lib/Lib.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />\n",
            ["Lib/Calc.cs"] = "namespace Lib;\n\npublic class Calc { }\n",
            ["Lib/Ignored.cs"] = "namespace Lib;\n\npublic class Ignored { }\n",
        });
        using var tracker = new ChangeTracker(repo.Root, new WatchedPaths(repo.Root));
        var cancellationToken = TestContext.Current.CancellationToken;
        repo.Replace("Lib/Calc.cs", "Calc { }", "Calc { public int A => 1; }");
        repo.Replace("Lib/Ignored.cs", "Ignored { }", "Ignored { public int A => 1; }");
        await tracker.InitializeAsync(cancellationToken);

        Assert.Contains(repo.PathOf("Lib/Calc.cs"), tracker.Changed);
        Assert.DoesNotContain(repo.PathOf("Lib/Ignored.cs"), tracker.Changed);

        repo.Replace("Lib/Ignored.cs", "public int A => 1;", "public int A => 2;");
        await tracker.SyncAsync([], cancellationToken, confirmWithDisk: true);

        Assert.DoesNotContain(repo.PathOf("Lib/Ignored.cs"), tracker.Changed);
    }

    [Fact]
    public void Canonicalize_resolves_a_path_longer_than_the_first_windows_buffer()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "requires a file system whose path limit exceeds 1024 bytes");
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Calc.cs"] = "namespace Lib;\n\npublic class Calc { }\n",
        });
        var deep = repo.Root.Path;
        var segment = 0;
        while (deep.Length < 1100)
            deep = Path.Combine(deep, new string('a', 40) + "-" + segment++);
        Directory.CreateDirectory(deep);
        var alias = Path.Combine(repo.Root.Path, "alias");
        Directory.CreateSymbolicLink(alias, Path.GetDirectoryName(deep)!);
        var throughAlias = Path.Combine(alias, Path.GetFileName(deep), "Calc.cs");

        var resolved = RepoRoot.Canonicalize(throughAlias);

        Assert.True(resolved.Length > 1024);
        Assert.Equal(Path.Combine(deep, "Calc.cs"), resolved);
    }

    /// <summary>Packs every ref of the repository at <paramref name="root"/> and removes the loose ref HEAD names.</summary>
    private static void PackRefs(string root)
    {
        var headRef = FixtureRepo.Run(root, "git", "symbolic-ref", "HEAD").Trim();
        FixtureRepo.Run(root, "git", "pack-refs", "--all");
        var loose = Path.Combine(root, ".git", headRef.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(loose))
            File.Delete(loose);
    }
}
