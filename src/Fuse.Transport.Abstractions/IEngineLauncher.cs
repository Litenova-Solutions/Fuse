namespace Fuse.Transport.Abstractions;

/// <summary>Starts the detached per-repository Fuse engine daemon when none is running.</summary>
public interface IEngineLauncher
{
    /// <summary>Starts the engine daemon for the repository at <paramref name="repositoryRoot"/>.</summary>
    /// <param name="repositoryRoot">Absolute path of the repository root.</param>
    void Start(string repositoryRoot);
}
