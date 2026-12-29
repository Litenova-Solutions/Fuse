using Fuse.Navigation.Decompilation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Tests.Ide;

public class DecompilerTests
{
    [Fact]
    public async Task Decompiles_bcl_DateOnly_to_cached_file_and_locates_type_and_member()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), "fuse-decompile-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tree = CSharpSyntaxTree.ParseText("public sealed class Holder { public System.DateOnly Today { get; } }", cancellationToken: TestContext.Current.CancellationToken);
            var refs = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            };
            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            var systemRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
            if (File.Exists(systemRuntime))
                refs.Add(MetadataReference.CreateFromFile(systemRuntime));

            var compilation = CSharpCompilation.Create(
                "DecompileTest",
                [tree],
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var dateOnlyType = compilation.GetTypeByMetadataName("System.DateOnly");
            Assert.NotNull(dateOnlyType);

            var decompiler = new IlSpySymbolDecompiler(cacheDir);
            var typeLoc = await decompiler.DecompileToCachedFileAsync(dateOnlyType, compilation, TestContext.Current.CancellationToken);
            Assert.NotNull(typeLoc);
            Assert.True(File.Exists(typeLoc.FilePath));
            var decompiledText = await File.ReadAllTextAsync(typeLoc.FilePath, TestContext.Current.CancellationToken);
            Assert.Contains("struct DateOnly", decompiledText, StringComparison.Ordinal);

            var dayNumber = dateOnlyType.GetMembers("DayNumber").FirstOrDefault();
            Assert.NotNull(dayNumber);
            var memberLoc = await decompiler.DecompileToCachedFileAsync(dayNumber, compilation, TestContext.Current.CancellationToken);
            Assert.NotNull(memberLoc);
            Assert.Equal(typeLoc.FilePath, memberLoc.FilePath);
            Assert.True(memberLoc.Line >= typeLoc.Line);
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                // Decompiled metadata-as-source files are marked read-only; clear the flag before deleting on Windows.
                foreach (var file in Directory.EnumerateFiles(cacheDir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(cacheDir, recursive: true);
            }
        }
    }
}
