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
                    filePath: filePath));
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
}
