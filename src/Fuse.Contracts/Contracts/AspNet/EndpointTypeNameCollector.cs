using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Contracts;

/// <summary>
///     Collects the DTO type names an endpoint handler references from parameter, return, and body syntax.
/// </summary>
internal sealed class EndpointTypeNameCollector
{
    /// <summary>Creates an endpoint type name collector.</summary>
    public EndpointTypeNameCollector()
    {
    }

    private static readonly string[] ResultWrappers = ["Task", "ValueTask", "ActionResult", "Ok", "Created", "Accepted", "JsonResult", "ObjectResult"];

    internal IEnumerable<string> BodyTypeNames(SyntaxNode scope, IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName)
    {
        foreach (var creation in scope.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
        {
            var name = SimpleTypeName(creation.Type);
            if (name != null && typesByName.ContainsKey(name))
                yield return name;
        }

        foreach (var invocation in scope.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            foreach (var argumentType in invocation.Expression.DescendantNodes().OfType<GenericNameSyntax>())
            {
                foreach (var found in ResponseTypeNames(argumentType, typesByName))
                    yield return found;
            }

            if (invocation.Expression is MemberAccessExpressionSyntax access && access.Name is GenericNameSyntax generic)
            {
                foreach (var found in ResponseTypeNames(generic, typesByName))
                    yield return found;
            }
        }

        foreach (var cast in scope.DescendantNodes().OfType<CastExpressionSyntax>())
        {
            var name = SimpleTypeName(cast.Type);
            if (name != null && typesByName.ContainsKey(name))
                yield return name;
        }
    }

    internal IEnumerable<string> ReferencedTypeNames(
        IEnumerable<TypeSyntax?> types,
        IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName)
    {
        foreach (var type in types)
        {
            if (type is null)
                continue;
            foreach (var name in AllTypeNames(type))
            {
                if (typesByName.ContainsKey(name))
                    yield return name;
            }
        }
    }

    internal List<string> ResponseTypeNames(TypeSyntax type, IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName)
    {
        var names = new List<string>();
        CollectResponseNames(type, typesByName, names);
        return names;
    }

    private void CollectResponseNames(TypeSyntax type, IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName, List<string> names)
    {
        switch (type)
        {
            case GenericNameSyntax generic when ResultWrappers.Contains(generic.Identifier.Text, StringComparer.Ordinal)
                || generic.Identifier.Text is "Results" or "IResult" or "TypedResults":
                foreach (var argument in generic.TypeArgumentList.Arguments)
                    CollectResponseNames(argument, typesByName, names);
                break;
            case GenericNameSyntax generic when generic.Identifier.Text.EndsWith("Result", StringComparison.Ordinal):
                foreach (var argument in generic.TypeArgumentList.Arguments)
                    CollectResponseNames(argument, typesByName, names);
                break;
            case GenericNameSyntax generic:
                foreach (var argument in generic.TypeArgumentList.Arguments)
                    CollectResponseNames(argument, typesByName, names);
                AddIfDto(SimpleNameOfType(type), typesByName, names);
                break;
            case ArrayTypeSyntax array:
                CollectResponseNames(array.ElementType, typesByName, names);
                break;
            case NullableTypeSyntax nullable:
                CollectResponseNames(nullable.ElementType, typesByName, names);
                break;
            case TupleTypeSyntax tuple:
                foreach (var element in tuple.Elements)
                    CollectResponseNames(element.Type, typesByName, names);
                break;
            default:
                AddIfDto(SimpleNameOfType(type), typesByName, names);
                break;
        }
    }

    private void AddIfDto(string? name, IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName, List<string> names)
    {
        if (name != null && typesByName.ContainsKey(name) && !names.Contains(name, StringComparer.Ordinal))
            names.Add(name);
    }

    private IEnumerable<string> AllTypeNames(TypeSyntax type)
    {
        foreach (var token in type.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)))
        {
            if (token.Parent is IdentifierNameSyntax)
                yield return token.Text;
        }
    }

    internal string? SimpleNameOfType(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.Text,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.Text,
        GenericNameSyntax generic => generic.Identifier.Text,
        ArrayTypeSyntax array => SimpleNameOfType(array.ElementType),
        NullableTypeSyntax nullable => SimpleNameOfType(nullable.ElementType),
        _ => null,
    };

    private string? SimpleTypeName(TypeSyntax type) => SimpleNameOfType(type);
}

