using Fuse.Graph;
using Fuse.Paths;
using Fuse.Refactor.Transforms;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Unit;

/// <summary>
///     The namespace a file should declare is its project's root namespace plus one segment per folder under the project
///     directory, with invalid identifier characters replaced. A <c>.editorconfig</c> <c>root_namespace</c> replaces the
///     project's root namespace, and a file outside the project directory takes only the root namespace.
/// </summary>
public class NamespaceResolverTests
{
    private static readonly RepoRoot Root = FixtureRepo.CheckoutRoot;

    [Fact]
    public void A_file_in_the_project_directory_takes_the_root_namespace() =>
        Assert.Equal("App", NamespaceResolver.ExpectedNamespace(Project("App"), Root.PathOf("App/Program.cs")));

    [Fact]
    public void Each_folder_under_the_project_directory_adds_one_segment() =>
        Assert.Equal("App.Features.Orders", NamespaceResolver.ExpectedNamespace(Project("App"), Root.PathOf("App/Features/Orders/Order.cs")));

    [Fact]
    public void Invalid_characters_in_a_folder_name_become_underscores() =>
        Assert.Equal("App.Features.My_Feature", NamespaceResolver.ExpectedNamespace(Project("App"), Root.PathOf("App/Features/My Feature/Thing.cs")));

    [Fact]
    public void A_dot_inside_a_folder_name_becomes_an_underscore_in_its_one_segment() =>
        Assert.Equal("App.My_Widget_Feature", NamespaceResolver.ExpectedNamespace(Project("App"), Root.PathOf("App/My.Widget Feature/Thing.cs")));

    [Fact]
    public void A_folder_that_starts_with_a_digit_gains_a_leading_underscore() =>
        Assert.Equal("App._2D", NamespaceResolver.ExpectedNamespace(Project("App"), Root.PathOf("App/2D/Shape.cs")));

    [Fact]
    public void The_root_namespace_is_sanitized_one_segment_at_a_time() =>
        Assert.Equal("My_Company.Product_Line", NamespaceResolver.ExpectedNamespace(Project("My-Company.Product Line"), Root.PathOf("App/Program.cs")));

    [Fact]
    public void An_editorconfig_root_namespace_replaces_the_project_root_namespace() =>
        Assert.Equal("Contoso.Web.Pages", NamespaceResolver.ExpectedNamespace(Project("App"), Root.PathOf("App/Pages/Home.cs"), "Contoso.Web"));

    [Fact]
    public void An_editorconfig_root_namespace_is_trimmed_before_use() =>
        Assert.Equal("Contoso.Web.Pages", NamespaceResolver.ExpectedNamespace(Project("App"), Root.PathOf("App/Pages/Home.cs"), "  Contoso.Web  "));

    [Fact]
    public void A_blank_editorconfig_root_namespace_falls_back_to_the_project_root_namespace() =>
        Assert.Equal("App.Pages", NamespaceResolver.ExpectedNamespace(Project("App"), Root.PathOf("App/Pages/Home.cs"), "   "));

    [Fact]
    public void A_destination_folder_without_the_cs_extension_is_the_folder_itself() =>
        Assert.Equal("App.Features.Orders", NamespaceResolver.ExpectedNamespace(Project("App"), Root.PathOf("App/Features/Orders")));

    [Fact]
    public void A_file_outside_the_project_directory_takes_only_the_root_namespace() =>
        Assert.Equal("App", NamespaceResolver.ExpectedNamespace(Project("App"), Root.PathOf("Lib/Calc.cs")));

    [Fact]
    public void A_project_without_a_root_namespace_takes_the_folder_segments() =>
        Assert.Equal("Features.Orders", NamespaceResolver.ExpectedNamespace(Project(""), Root.PathOf("App/Features/Orders/Order.cs")));

    [Fact]
    public void A_project_without_a_root_namespace_at_its_own_directory_has_an_empty_namespace() =>
        Assert.Equal("", NamespaceResolver.ExpectedNamespace(Project(""), Root.PathOf("App/Program.cs")));

    [Fact]
    public void A_null_project_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => NamespaceResolver.ExpectedNamespace(null!, Root.PathOf("App/Program.cs")));
    }

    [Fact]
    public void An_empty_path_is_refused()
    {
        Assert.Throws<ArgumentException>(() => NamespaceResolver.ExpectedNamespace(Project("App"), default));
    }

    /// <summary>The project that owns the <c>App</c> folder; its other members are never read by the resolver.</summary>
    private static ProjectNode Project(string rootNamespace) => new()
    {
        Path = Root.PathOf("App/App.csproj"),
        Name = "App",
        RootNamespace = rootNamespace,
        Directory = Root.PathOf("App"),
        References = [],
        Sources = new HashSet<RepoPath>(),
        EvaluationInputs = new HashSet<RepoPath>(),
        AssetsFile = Root.PathOf("App/obj/project.assets.json"),
        IsTest = false,
        IsExecutable = false,
        UsesTestingPlatform = false,
        Framework = TestFramework.Unknown,
        RequiresContainerRuntime = false,
        TargetPaths = [],
    };
}
