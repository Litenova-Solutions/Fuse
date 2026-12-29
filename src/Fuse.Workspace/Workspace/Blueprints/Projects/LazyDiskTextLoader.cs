using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Workspace.Blueprints.Projects;

/// <summary>
///     Lazy <see cref="TextLoader"/> for blueprint <c>AdditionalFiles</c> backed by
///     <see cref="BlueprintResourceCache"/> so loading projects with thousands of shared analyzer files
///     avoids eager disk reads and shares one decoded <see cref="SourceText"/> across all projects.
/// </summary>
internal sealed class LazyDiskTextLoader : TextLoader
{
    private readonly BlueprintResourceCache _shared;
    private readonly string _diskPath;
    private readonly string _virtualPath;

    public LazyDiskTextLoader(BlueprintResourceCache shared, string diskPath, string? virtualPath = null)
    {
        ArgumentNullException.ThrowIfNull(shared);
        ArgumentException.ThrowIfNullOrEmpty(diskPath);
        _shared = shared;
        _diskPath = diskPath;
        _virtualPath = virtualPath ?? diskPath;
    }

    public override Task<TextAndVersion> LoadTextAndVersionAsync(LoadTextOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var loaded = _shared.GetOrReadSharedFileText(_diskPath, _virtualPath)
            ?? TextAndVersion.Create(SourceText.From("", Encoding.UTF8, SourceHashAlgorithm.Sha256), VersionStamp.Create(), _virtualPath);
        return Task.FromResult(loaded);
    }
}
