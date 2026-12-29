using Fuse.Paths;
using Fuse.Workspace.Overlays;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Tests.Ide;

public class OpenDocumentOverlayTests
{
    [Fact]
    public async Task Overlay_isolates_buffers_per_client_and_never_touches_disk()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "fuse-overlay-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, ".git"));
            var filePath = Path.Combine(tempDir, "Sample.cs");
            const string diskText = "public class Sample { public int Value => 1; }";
            await File.WriteAllTextAsync(filePath, diskText, TestContext.Current.CancellationToken);

            var root = RepoRoot.Find(tempDir);
            Assert.NotNull(root);
            var repoPath = root.PathOf(filePath);

            using var workspace = new AdhocWorkspace();
            var project = workspace.AddProject("SampleProj", LanguageNames.CSharp);
            var doc = workspace.AddDocument(
                DocumentInfo.Create(
                    DocumentId.CreateNewId(project.Id),
                    "Sample.cs",
                    loader: TextLoader.From(TextAndVersion.Create(SourceText.From(diskText), VersionStamp.Create())),
                    filePath: repoPath.Absolute));
            var baseSolution = doc.Project.Solution;

            var overlay = new OpenDocumentOverlay();
            const string clientAText = "public class Sample { public int Value => 42; }";
            overlay.SetDocument("client-a", repoPath, clientAText, version: 1);

            var solutionA = overlay.ApplyTo(baseSolution, root, "client-a");
            var solutionB = overlay.ApplyTo(baseSolution, root, "client-b");

            var textA = (await solutionA.GetDocument(doc.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString();
            var textB = (await solutionB.GetDocument(doc.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString();

            Assert.Equal(clientAText, textA);
            Assert.Equal(diskText, textB);
            Assert.Equal(diskText, await File.ReadAllTextAsync(filePath, TestContext.Current.CancellationToken));

            overlay.RemoveDocument("client-a", repoPath);
            Assert.Empty(overlay.GetClientBuffers("client-a"));

            overlay.SetDocument("client-a", repoPath, clientAText, version: 2);
            overlay.ClearClient("client-a");
            Assert.Empty(overlay.GetClientBuffers("client-a"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Overlay_preserves_solution_identity_across_repeated_reads_and_skips_identical_text()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "fuse-overlay-cache-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, ".git"));
            var filePath = Path.Combine(tempDir, "Sample.cs");
            const string diskText = "public class Sample { public int Value => 1; }";
            File.WriteAllText(filePath, diskText);

            var root = RepoRoot.Find(tempDir);
            Assert.NotNull(root);
            var repoPath = root.PathOf(filePath);

            using var workspace = new AdhocWorkspace();
            var project = workspace.AddProject("SampleProj", LanguageNames.CSharp);
            var doc = workspace.AddDocument(
                DocumentInfo.Create(
                    DocumentId.CreateNewId(project.Id),
                    "Sample.cs",
                    loader: TextLoader.From(TextAndVersion.Create(SourceText.From(diskText), VersionStamp.Create())),
                    filePath: repoPath.Absolute));
            var baseSolution = doc.Project.Solution;
            // Warm TryGetText on the document just as Roslyn does once read.
            _ = await doc.GetTextAsync(TestContext.Current.CancellationToken);

            var overlay = new OpenDocumentOverlay();

            // Setting identical text leaves baseSolution untouched.
            overlay.SetDocument("client-a", repoPath, diskText, version: 1);
            var unchanged = overlay.ApplyTo(baseSolution, root, "client-a");
            Assert.Same(baseSolution, unchanged);

            // Setting modified text builds one overlaid Solution and reuses the exact instance on subsequent reads.
            const string editedText = "public class Sample { public int Value => 99; }";
            overlay.SetDocument("client-a", repoPath, editedText, version: 2);
            var firstOverlaid = overlay.ApplyTo(baseSolution, root, "client-a");
            var secondOverlaid = overlay.ApplyTo(baseSolution, root, "client-a");
            Assert.NotSame(baseSolution, firstOverlaid);
            Assert.Same(firstOverlaid, secondOverlaid);

            // Further edits bump revision and produce a new Solution instance.
            overlay.SetDocument("client-a", repoPath, "public class Sample { public int Value => 100; }", version: 3);
            var thirdOverlaid = overlay.ApplyTo(baseSolution, root, "client-a");
            Assert.NotSame(firstOverlaid, thirdOverlaid);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Overlay_applies_incremental_ranged_edits_and_caches_multiple_base_solutions_simultaneously()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "fuse-overlay-inc-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, ".git"));
            var filePath = Path.Combine(tempDir, "Sample.cs");
            const string diskText = "public class Sample\n{\n    public int First => 1;\n    public int Second => 2;\n}\n";
            File.WriteAllText(filePath, diskText);

            var root = RepoRoot.Find(tempDir)!;
            var repoPath = root.PathOf(filePath);

            using var workspace1 = new AdhocWorkspace();
            var proj1 = workspace1.AddProject("SampleProj", LanguageNames.CSharp);
            var doc1 = workspace1.AddDocument(DocumentInfo.Create(
                DocumentId.CreateNewId(proj1.Id),
                "Sample.cs",
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(diskText), VersionStamp.Create())),
                filePath: repoPath.Absolute));
            var baseSolution1 = doc1.Project.Solution;

            using var workspace2 = new AdhocWorkspace();
            var proj2 = workspace2.AddProject("SampleProj", LanguageNames.CSharp);
            var doc2 = workspace2.AddDocument(DocumentInfo.Create(
                DocumentId.CreateNewId(proj2.Id),
                "Sample.cs",
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(diskText), VersionStamp.Create())),
                filePath: repoPath.Absolute));
            var baseSolution2 = doc2.Project.Solution;

            var overlay = new OpenDocumentOverlay();
            var applied = overlay.TryApplyChanges(
                "client-a",
                repoPath,
                () => SourceText.From(diskText),
                [
                    (2, 24, 2, 25, "10"),
                    (3, 25, 3, 26, "200"),
                ],
                version: 2);
            Assert.True(applied);

            var overlaid1a = overlay.ApplyTo(baseSolution1, root, "client-a");
            var overlaid2a = overlay.ApplyTo(baseSolution2, root, "client-a");
            var overlaid1b = overlay.ApplyTo(baseSolution1, root, "client-a");
            var overlaid2b = overlay.ApplyTo(baseSolution2, root, "client-a");

            // ConditionalWeakTable caches both base solutions simultaneously without thrashing each other.
            Assert.Same(overlaid1a, overlaid1b);
            Assert.Same(overlaid2a, overlaid2b);

            var updatedText = (await overlaid1a.GetDocument(doc1.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString();
            Assert.Contains("First => 10;", updatedText, StringComparison.Ordinal);
            Assert.Contains("Second => 200;", updatedText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
