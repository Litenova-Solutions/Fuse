namespace Fuse.Evals;

/// <summary>
///     A repository the evals measure: where to get it, the commit to measure, the solution to build and the labels the
///     chart draws for it. A result file names the repository, and the commit is what makes its numbers reproducible later.
///     The labels describe the pinned commit, so they are true as long as the pin stands.
/// </summary>
/// <param name="Name">Folder name under the evals' state directory, and the name every result file carries.</param>
/// <param name="Url">Where to clone from.</param>
/// <param name="Commit">The commit to check out.</param>
/// <param name="Solution">The solution the truth side builds.</param>
/// <param name="CheckLabel">Row label in the chart's check group.</param>
/// <param name="TestLabel">Row label in the chart's test group.</param>
internal sealed record PinnedRepo(
    string Name,
    string? Url,
    string Commit,
    string Solution,
    string CheckLabel,
    string TestLabel)
{
    /// <summary>The generated fixture: built on the spot, so it has no source and no commit.</summary>
    public static PinnedRepo Fixture { get; } = new("fixture", null, "", "Fixture.sln", "Small solution, 5 projects", "Small solution, 5 projects");

    /// <summary>The cloned open-source repositories, in the order the chart draws them.</summary>
    public static IReadOnlyList<PinnedRepo> All { get; } =
    [
        // The counts are the .csproj entries of the pinned solution whose files exist, which is what the suites evaluate.
        // All four repositories build natively on the .NET 11 SDK and span a 15-to-263-project ladder:
        // 1. NodaTime: strict TreatWarningsAsErrors core library + massive test suite (15 projects).
        // 2. Polly: layered library with xUnit v3 on Microsoft.Testing.Platform and additional-files analyzers (15 projects).
        // 3. Jellyfin: real-world ASP.NET Core media server with OpenAPI and 17 xUnit v3 test projects (41 projects).
        // 4. OrchardCore: enterprise modular ASP.NET Core CMS and framework with 263 projects and 550 TypeScript files.
        new("NodaTime", "https://github.com/nodatime/NodaTime", "381e1113a4fe7ea6a828bfe27e1e47cda2de1efd", "src/NodaTime.slnx", "NodaTime, 15 projects", "NodaTime, 42,700 tests"),
        new("Polly", "https://github.com/App-vNext/Polly", "63b0c8b820679e060cfa7414ad91a85805643cb9", "Polly.slnx", "Polly, 15 projects", "Polly, xUnit v3 on the testing platform"),
        new("Jellyfin", "https://github.com/jellyfin/Jellyfin", "8d9b2e8f7a75476ef4a9830960d8a38991f7144a", "Jellyfin.slnx", "Jellyfin, 41 projects", "Jellyfin, 17 test projects"),
        new("OrchardCore", "https://github.com/OrchardCMS/OrchardCore", "9fe43a21021fbfe2b177ecac6fc079ad23335894", "OrchardCore.slnx", "OrchardCore, 263 projects", "OrchardCore, 28 test projects"),
    ];

    /// <summary>Deletes <see cref="StateDirectory"/>, which holds the checkouts; the generated fixture is not in it.</summary>
    public static void Clean() => Directory.Delete(StateDirectory, recursive: true);

    /// <summary>Every repository the evals measure: the fixture first, then the cloned ones.</summary>
    public static IReadOnlyList<PinnedRepo> Measured { get; } = [Fixture, .. All];

    public static PinnedRepo? Find(string name) => Measured.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    ///     Where a checkout of this repository lives. Outside the Fuse tree on purpose: a repository with no
    ///     <c>Directory.Packages.props</c> of its own inherits the one above it, so a checkout inside the Fuse repository
    ///     builds against Fuse's central package versions and fails to restore.
    /// </summary>
    public string WorkPath() => Path.Combine(StateDirectory, "repos", Name);

    /// <summary>Where the evals keep their own state, like the engine's.</summary>
    public static string StateDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "fuse", "evals");
}
