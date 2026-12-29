using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Contracts;

/// <summary>One type declaration found in a solution walk.</summary>
/// <param name="Name">Declared type name.</param>
/// <param name="DocumentPath">Repository-relative path of the declaring file.</param>
/// <param name="ProjectKey">Project the declaration was found in.</param>
/// <param name="Declaration">The type declaration syntax.</param>
internal sealed record TypeDeclInfo(string Name, string DocumentPath, string ProjectKey, MemberDeclarationSyntax Declaration);
