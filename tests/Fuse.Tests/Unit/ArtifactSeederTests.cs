using Fuse.Operations.Build.Admission;
using Fuse.Protocol.Swarm;
namespace Fuse.Tests.Unit;

/// <summary>
///     An isolated slot seeded from warm HEAD output lets MSBuild skip building upstream project references, and
///     any changed upstream declaration or missing output keeps the normal build under admission instead.
/// </summary>
public class ArtifactSeederTests
{
    private const string Configuration = "Debug";
    private const string Framework = "net10.0";

    [Fact]
    public void Seeds_upstream_bin_and_obj_into_the_slot_and_passes_skip_project_references()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.True(result.Seeded);
        Assert.Null(result.Reason);
        Assert.Equal(5, result.FilesSeeded);
        Assert.Equal(result.FilesSeeded, result.FilesLinked + result.FilesCopied);
        Assert.Equal([ArtifactSeeder.SkipProjectReferencesArgument], result.Arguments);
        Assert.Equal("lib assembly", File.ReadAllText(Path.Combine(upstream.DestinationBinDirectory, "Lib.dll")));
        Assert.Equal("lib symbols", File.ReadAllText(Path.Combine(upstream.DestinationBinDirectory, "Lib.pdb")));
        Assert.Contains("lib dependencies", File.ReadAllText(Path.Combine(upstream.DestinationBinDirectory, "Lib.deps.json")));
        Assert.Equal("lib intermediate", File.ReadAllText(Path.Combine(upstream.DestinationObjDirectory, "Lib.dll")));
        Assert.Contains("lib assets", File.ReadAllText(Path.Combine(upstream.DestinationObjDirectory, "project.assets.json")));
    }

    [Fact]
    public void Links_only_assemblies_and_program_databases_and_copies_the_rest()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        var linked = new List<string>();

        var result = ArtifactSeeder.TrySeed(
            fixture.Slot,
            [fixture.LeafProject],
            [],
            upstreamDeclarationsUnchanged: true,
            [upstream],
            log: null,
            hardLinkCreator: (source, temp) =>
            {
                linked.Add(source);
                File.Copy(source, temp);
                return ArtifactSeeder.HardLinkResult.Created;
            });

        Assert.True(result.Seeded);
        Assert.Equal(3, result.FilesLinked);
        Assert.Equal(2, result.FilesCopied);
        Assert.All(linked, path => Assert.True(
            path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase),
            path));
    }

    [Fact]
    public void Unsupported_hardlinks_fall_back_to_one_probe_and_copies()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        var probes = 0;

        var result = ArtifactSeeder.TrySeed(
            fixture.Slot,
            [fixture.LeafProject],
            [],
            upstreamDeclarationsUnchanged: true,
            [upstream],
            log: null,
            hardLinkCreator: (_, _) =>
            {
                probes++;
                return ArtifactSeeder.HardLinkResult.Unsupported;
            });

        Assert.True(result.Seeded);
        Assert.Equal(1, probes);
        Assert.Equal(0, result.FilesLinked);
        Assert.Equal(5, result.FilesCopied);
        Assert.Equal("lib assembly", File.ReadAllText(Path.Combine(upstream.DestinationBinDirectory, "Lib.dll")));
    }

    [Fact]
    public void Per_file_link_failures_copy_that_file_and_try_the_next()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        var probes = 0;

        var result = ArtifactSeeder.TrySeed(
            fixture.Slot,
            [fixture.LeafProject],
            [],
            upstreamDeclarationsUnchanged: true,
            [upstream],
            log: null,
            hardLinkCreator: (_, _) =>
            {
                probes++;
                return ArtifactSeeder.HardLinkResult.PerFileFallback;
            });

        Assert.True(result.Seeded);
        Assert.Equal(3, probes);
        Assert.Equal(0, result.FilesLinked);
        Assert.Equal(5, result.FilesCopied);
    }

    [Fact]
    public void Reseeding_an_identical_slot_seeds_nothing_and_still_passes_the_argument_once()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        var arguments = new[] { "-v:q" };
        var first = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], arguments, upstreamDeclarationsUnchanged: true, [upstream]);

        var second = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], arguments, upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.True(first.Seeded);
        Assert.True(second.Seeded);
        Assert.Equal(0, second.FilesSeeded);
        Assert.Equal(["-v:q", ArtifactSeeder.SkipProjectReferencesArgument], second.Arguments);
    }

    [Fact]
    public void Changed_upstream_declarations_skip_seeding_and_keep_the_arguments()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        var arguments = new[] { "-c", "Release" };

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], arguments, upstreamDeclarationsUnchanged: false, [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("declares differently from HEAD", result.Reason, StringComparison.Ordinal);
        Assert.Equal(arguments, result.Arguments);
        Assert.False(Directory.Exists(upstream.DestinationBinDirectory));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Verify_report_metadata_decides_seeding(bool upstreamUnchanged)
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        var report = new BuildVerifyReport(
            Eligible: true,
            Mode: "roslyn-virtual",
            Succeeded: true,
            ElapsedMs: 1,
            UpstreamDeclarationsUnchanged: upstreamUnchanged);

        var result = ArtifactSeeder.TrySeedForVerifyReport(fixture.Slot, [fixture.LeafProject], [], report, [upstream]);

        Assert.Equal(upstreamUnchanged, result.Seeded);
    }

    [Fact]
    public void Missing_verify_report_skips_seeding()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");

        var result = ArtifactSeeder.TrySeedForVerifyReport(fixture.Slot, [fixture.LeafProject], [], report: null, [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("declares differently from HEAD", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_upstream_assembly_skips_the_whole_seed_and_leaves_the_slot_untouched()
    {
        using var fixture = new Fixture();
        var good = fixture.MakeUpstream("Good");
        var missing = fixture.MakeUpstream("Lib", assembly: false);

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: true, [good, missing]);

        Assert.False(result.Seeded);
        Assert.Contains("Lib", result.Reason, StringComparison.Ordinal);
        Assert.Contains("no compiled assembly", result.Reason, StringComparison.Ordinal);
        Assert.False(Directory.Exists(good.DestinationBinDirectory));
        Assert.Empty(result.Arguments);
    }

    [Fact]
    public void Missing_upstream_intermediate_output_skips_seeding()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib", intermediate: false);

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("no intermediate output", result.Reason, StringComparison.Ordinal);
        Assert.False(Directory.Exists(upstream.DestinationBinDirectory));
    }

    [Fact]
    public void Assembly_named_differently_from_the_project_still_seeds()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib", assemblyName: "Other");

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.True(result.Seeded);
        Assert.Equal("lib assembly", File.ReadAllText(Path.Combine(upstream.DestinationBinDirectory, "Other.dll")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void No_isolated_slot_skips_seeding(string? slot)
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");

        var result = ArtifactSeeder.TrySeed(slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("no isolated artifacts slot", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void More_than_one_leaf_project_skips_seeding()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");

        var result = ArtifactSeeder.TrySeed(
            fixture.Slot,
            [fixture.LeafProject, Path.Combine(fixture.Root, "App", "App.csproj")],
            [],
            upstreamDeclarationsUnchanged: true,
            [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("single leaf project, not 2", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_solution_leaf_skips_seeding()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        var solution = Path.Combine(fixture.Root, "App.slnx");

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [solution], [], upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("not a .csproj leaf project", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void No_upstream_references_skips_seeding()
    {
        using var fixture = new Fixture();

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: true, []);

        Assert.False(result.Seeded);
        Assert.Contains("no upstream project references", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_leaf_project_as_its_own_upstream_skips_seeding()
    {
        using var fixture = new Fixture();
        var leafAsUpstream = ArtifactSeeder.UpstreamProject.Create(fixture.LeafProject, fixture.Slot, Configuration, Framework);

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: true, [leafAsUpstream]);

        Assert.False(result.Seeded);
        Assert.Contains("leaf project itself", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Duplicate_upstream_entries_seed_once()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: true, [upstream, upstream]);

        Assert.True(result.Seeded);
        Assert.Equal(5, result.FilesSeeded);
    }

    [Theory]
    [InlineData("-p:BuildProjectReferences=true")]
    [InlineData("-p:BuildProjectReferences=false")]
    [InlineData("--property:BuildProjectReferences=false")]
    [InlineData("-p:BuildProjectReferences=false;Configuration=Release")]
    public void Arguments_that_already_set_build_project_references_stand(string argument)
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [argument], upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("already set BuildProjectReferences", result.Reason, StringComparison.Ordinal);
        Assert.Equal([argument], result.Arguments);
    }

    [Theory]
    [InlineData("-p:OutputPath=out")]
    [InlineData("--property:RunAnalyzers=false")]
    public void Custom_msbuild_property_skips_seeding(string argument, params string[] extra)
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        string[] arguments = [argument, .. extra];

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], arguments, upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("custom MSBuild properties", result.Reason, StringComparison.Ordinal);
        Assert.Equal(arguments, result.Arguments);
    }

    [Fact]
    public void Custom_msbuild_property_in_separate_argument_skips_seeding()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], ["-p", "OutputPath=out"], upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("custom MSBuild properties", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-t:Clean")]
    [InlineData("-t:Rebuild")]
    [InlineData("--target:Clean")]
    [InlineData("-t:Build;Clean")]
    public void A_target_other_than_build_skips_seeding(string argument)
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [argument], upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("not Build", result.Reason, StringComparison.Ordinal);
        Assert.Equal([argument], result.Arguments);
    }

    [Theory]
    [InlineData("-t:Build")]
    [InlineData("-t:build")]
    [InlineData("--target", "Build")]
    public void An_explicit_build_target_still_seeds(string argument, params string[] extra)
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        string[] arguments = [argument, .. extra];

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], arguments, upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.True(result.Seeded);
        Assert.Contains(ArtifactSeeder.SkipProjectReferencesArgument, result.Arguments);
    }

    [Fact]
    public void Arguments_naming_a_different_artifacts_path_skip_seeding()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        var otherSlot = Path.Combine(fixture.Root, "other-slot");

        var result = ArtifactSeeder.TrySeed(
            fixture.Slot,
            [fixture.LeafProject],
            ["--artifacts-path", otherSlot],
            upstreamDeclarationsUnchanged: true,
            [upstream]);

        Assert.False(result.Seeded);
        Assert.Contains("already name the artifacts path", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Arguments_naming_the_seeded_slot_still_seed()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");

        var result = ArtifactSeeder.TrySeed(
            fixture.Slot,
            [fixture.LeafProject],
            [$"--artifacts-path={fixture.Slot}"],
            upstreamDeclarationsUnchanged: true,
            [upstream]);

        Assert.True(result.Seeded);
    }

    [Fact]
    public void Copied_files_keep_the_source_write_time()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        var source = Path.Combine(upstream.SourceBinDirectory, "Lib.deps.json");
        var written = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, written);

        var result = ArtifactSeeder.TrySeed(
            fixture.Slot,
            [fixture.LeafProject],
            [],
            upstreamDeclarationsUnchanged: true,
            [upstream],
            log: null,
            hardLinkCreator: (_, _) => ArtifactSeeder.HardLinkResult.Unsupported);

        Assert.True(result.Seeded);
        Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(upstream.DestinationBinDirectory, "Lib.deps.json")));
    }

    [Fact]
    public void An_existing_different_slot_file_is_replaced_with_the_warm_output()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        Directory.CreateDirectory(upstream.DestinationBinDirectory);
        File.WriteAllText(Path.Combine(upstream.DestinationBinDirectory, "Lib.dll"), "stale contents with a different length");

        var result = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: true, [upstream]);

        Assert.True(result.Seeded);
        Assert.Equal("lib assembly", File.ReadAllText(Path.Combine(upstream.DestinationBinDirectory, "Lib.dll")));
        Assert.Equal("lib assembly", File.ReadAllText(Path.Combine(upstream.SourceBinDirectory, "Lib.dll")));
    }

    [Fact]
    public void The_log_receives_the_skip_reason_and_the_seed_summary()
    {
        using var fixture = new Fixture();
        var upstream = fixture.MakeUpstream("Lib");
        var lines = new List<string>();

        var skipped = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: false, [upstream], lines.Add);
        var seeded = ArtifactSeeder.TrySeed(fixture.Slot, [fixture.LeafProject], [], upstreamDeclarationsUnchanged: true, [upstream], lines.Add);

        Assert.False(skipped.Seeded);
        Assert.True(seeded.Seeded);
        Assert.Equal(2, lines.Count);
        Assert.Contains("declares differently", lines[0], StringComparison.Ordinal);
        Assert.Contains("seeded 5 file(s)", lines[1], StringComparison.Ordinal);
        Assert.Contains(ArtifactSeeder.SkipProjectReferencesArgument, lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Artifact_and_default_directories_name_the_expected_layout()
    {
        Assert.Equal(
            Path.Combine("slot", "bin", "Lib", "Release", "net9.0"),
            ArtifactSeeder.ArtifactsBinDirectory("slot", "Lib", "Release", "net9.0"));
        Assert.Equal(
            Path.Combine("slot", "obj", "Lib", "Release", "net9.0"),
            ArtifactSeeder.ArtifactsObjDirectory("slot", "Lib", "Release", "net9.0"));

        var project = Path.Combine("repo", "Lib", "Lib.csproj");
        Assert.Equal(
            Path.Combine("repo", "Lib", "bin", "Release", "net9.0"),
            ArtifactSeeder.DefaultBinDirectory(project, "Release", "net9.0"));
        Assert.Equal(
            Path.Combine("repo", "Lib", "obj", "Release", "net9.0"),
            ArtifactSeeder.DefaultObjDirectory(project, "Release", "net9.0"));
    }

    [Fact]
    public void Upstream_project_creation_derives_names_and_folders_and_honours_a_name_override()
    {
        using var fixture = new Fixture();
        var projectPath = Path.Combine(fixture.Root, "Lib", "Lib.csproj");

        var derived = ArtifactSeeder.UpstreamProject.Create(projectPath, fixture.Slot, Configuration, Framework);
        var named = ArtifactSeeder.UpstreamProject.Create(projectPath, fixture.Slot, Configuration, Framework, projectName: "Renamed");

        Assert.Equal(Path.GetFullPath(projectPath), derived.ProjectPath);
        Assert.Equal("Lib", derived.Name);
        Assert.Equal(Path.Combine(fixture.Root, "Lib", "bin", Configuration, Framework), derived.SourceBinDirectory);
        Assert.Equal(Path.Combine(fixture.Root, "Lib", "obj", Configuration, Framework), derived.SourceObjDirectory);
        Assert.Equal(Path.Combine(fixture.Slot, "bin", "Lib", Configuration, Framework), derived.DestinationBinDirectory);
        Assert.Equal(Path.Combine(fixture.Slot, "obj", "Lib", Configuration, Framework), derived.DestinationObjDirectory);
        Assert.Equal("Renamed", named.Name);
        Assert.Equal(Path.Combine(fixture.Slot, "bin", "Renamed", Configuration, Framework), named.DestinationBinDirectory);
        Assert.Throws<ArgumentException>(() => ArtifactSeeder.UpstreamProject.Create(" ", fixture.Slot, Configuration, Framework));
        Assert.Throws<ArgumentException>(() => ArtifactSeeder.UpstreamProject.Create(projectPath, fixture.Slot, "", Framework));
    }

    [Fact]
    public void Configuration_reads_the_build_switches_or_defaults()
    {
        Assert.Equal(ArtifactSeeder.DefaultConfiguration, ArtifactSeeder.ConfigurationFromArguments([]));
        Assert.Equal("Release", ArtifactSeeder.ConfigurationFromArguments(["-c", "Release"]));
        Assert.Equal("Release", ArtifactSeeder.ConfigurationFromArguments(["-c:Release"]));
        Assert.Equal("Release", ArtifactSeeder.ConfigurationFromArguments(["--configuration=Release"]));
        Assert.Equal("Release", ArtifactSeeder.ConfigurationFromArguments(["--configuration", "Release"]));
    }

    [Fact]
    public void Framework_reads_the_build_switches_or_none()
    {
        Assert.Null(ArtifactSeeder.FrameworkFromArguments([]));
        Assert.Null(ArtifactSeeder.FrameworkFromArguments(["-c", "Release"]));
        Assert.Equal("net10.0", ArtifactSeeder.FrameworkFromArguments(["-f", "net10.0"]));
        Assert.Equal("net9.0", ArtifactSeeder.FrameworkFromArguments(["--framework=net9.0"]));
        Assert.Equal("net9.0", ArtifactSeeder.FrameworkFromArguments(["-f:net9.0"]));
    }

    /// <summary>One temp repository tree: a leaf project, an isolated slot, and upstream projects with warm output.</summary>
    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Root = Path.Combine(Path.GetTempPath(), $"fuse-artifact-seeder-{Guid.NewGuid():N}");
            Slot = Path.Combine(Root, "slot");
            LeafProject = Path.Combine(Root, "App", "App.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(LeafProject)!);
            File.WriteAllText(LeafProject, "<Project />");
        }

        public string Root { get; }

        public string Slot { get; }

        public string LeafProject { get; }

        /// <summary>An upstream project with warm bin and obj output, or the named part missing when asked.</summary>
        public ArtifactSeeder.UpstreamProject MakeUpstream(string name, bool assembly = true, bool intermediate = true, string? assemblyName = null)
        {
            var projectPath = Path.Combine(Root, name, name + ".csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
            File.WriteAllText(projectPath, "<Project />");
            var upstream = ArtifactSeeder.UpstreamProject.Create(projectPath, Slot, Configuration, Framework);
            var written = assemblyName ?? name;
            Directory.CreateDirectory(upstream.SourceBinDirectory);
            if (assembly)
            {
                File.WriteAllText(Path.Combine(upstream.SourceBinDirectory, written + ".dll"), "lib assembly");
                File.WriteAllText(Path.Combine(upstream.SourceBinDirectory, written + ".pdb"), "lib symbols");
            }

            File.WriteAllText(Path.Combine(upstream.SourceBinDirectory, name + ".deps.json"), "lib dependencies");
            if (intermediate)
            {
                Directory.CreateDirectory(upstream.SourceObjDirectory);
                File.WriteAllText(Path.Combine(upstream.SourceObjDirectory, written + ".dll"), "lib intermediate");
                File.WriteAllText(Path.Combine(upstream.SourceObjDirectory, "project.assets.json"), "lib assets");
            }

            return upstream;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
