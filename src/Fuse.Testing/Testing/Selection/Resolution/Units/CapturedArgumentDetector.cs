using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Testing.Selection;

/// <summary>Decides whether an argument is captured through a parameter, so a comparison fails instead of renaming it.</summary>
internal sealed class CapturedArgumentDetector
{
    private readonly SemanticModel _model;

    /// <param name="model">The semantic model arguments bind in.</param>
    public CapturedArgumentDetector(SemanticModel model)
    {
        _model = model;
    }

    /// <summary>True when <paramref name="node"/> sits in an argument whose text a <c>CallerArgumentExpression</c> captures.</summary>
    internal bool IsCapturedArgument(SyntaxNode node)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is ArgumentSyntax argument && ArgumentIsCaptured(argument))
                return true;
            if (current is AttributeArgumentSyntax attribute && AttributeArgumentIsCaptured(attribute))
                return true;
        }

        return false;
    }

    /// <summary>True when <paramref name="argument"/> binds to a parameter whose text a <c>CallerArgumentExpression</c> captures.</summary>
    internal bool ArgumentIsCaptured(ArgumentSyntax argument)
    {
        if (argument.Parent is BracketedArgumentListSyntax bracket && bracket.Parent is ElementAccessExpressionSyntax element)
            return IndexerArgumentIsCaptured(element, bracket, argument);
        if (argument.Parent is not ArgumentListSyntax list)
            return false;
        var method = list.Parent switch
        {
            InvocationExpressionSyntax invocation => _model.GetSymbolInfo(invocation).Symbol as IMethodSymbol
                ?? _model.GetSymbolInfo(invocation.Expression).Symbol as IMethodSymbol,
            ObjectCreationExpressionSyntax creation => _model.GetSymbolInfo(creation).Symbol as IMethodSymbol,
            ImplicitObjectCreationExpressionSyntax implicitCreation => _model.GetSymbolInfo(implicitCreation).Symbol as IMethodSymbol,
            ConstructorInitializerSyntax initializer => _model.GetSymbolInfo(initializer).Symbol as IMethodSymbol,
            _ => null,
        };
        return method is not null && Captures(method.Parameters, BoundName(list.Arguments, argument, method.Parameters));
    }

    /// <summary>True when the indexer argument <paramref name="argument"/> binds to a captured parameter.</summary>
    internal bool IndexerArgumentIsCaptured(ElementAccessExpressionSyntax element, BracketedArgumentListSyntax bracket, ArgumentSyntax argument)
    {
        if (_model.GetSymbolInfo(element).Symbol is not IPropertySymbol indexer)
            return false;
        string? name;
        if (argument.NameColon is not null)
        {
            name = argument.NameColon.Name.Identifier.Text;
        }
        else
        {
            var index = IndexOf(bracket.Arguments, argument);
            name = index >= 0 && index < indexer.Parameters.Length ? indexer.Parameters[index].Name : null;
        }

        return Captures(indexer.Parameters, name);
    }

    /// <summary>True when the attribute argument <paramref name="argument"/> binds to a captured constructor parameter.</summary>
    internal bool AttributeArgumentIsCaptured(AttributeArgumentSyntax argument)
    {
        if (argument.Parent is not AttributeArgumentListSyntax list || list.Parent is not AttributeSyntax attribute)
            return false;
        // `Name = value` sets a property, not a constructor parameter.
        if (argument.NameEquals is not null)
            return false;
        if (_model.GetSymbolInfo(attribute).Symbol is not IMethodSymbol constructor)
            return false;
        string? name;
        if (argument.NameColon is not null)
        {
            name = argument.NameColon.Name.Identifier.Text;
        }
        else
        {
            var index = IndexOf(list.Arguments, argument);
            if (index < 0)
                return false;
            name = index < constructor.Parameters.Length ? constructor.Parameters[index].Name
                : constructor.Parameters.Length > 0 && constructor.Parameters[^1].IsParams ? constructor.Parameters[^1].Name : null;
        }

        return Captures(constructor.Parameters, name);
    }

    /// <summary>The parameter <paramref name="argument"/> binds to, or null when it binds to none.</summary>
    private static string? BoundName(SeparatedSyntaxList<ArgumentSyntax> arguments, ArgumentSyntax argument, IReadOnlyList<IParameterSymbol> parameters)
    {
        if (argument.NameColon is not null)
            return argument.NameColon.Name.Identifier.Text;
        var index = IndexOf(arguments, argument);
        if (index < 0)
            return null;
        if (index < parameters.Count)
            return parameters[index].Name;
        return parameters.Count > 0 && parameters[^1].IsParams ? parameters[^1].Name : null;
    }

    /// <summary>True when a parameter in <paramref name="parameters"/> captures <paramref name="name"/> with a <c>CallerArgumentExpression</c>.</summary>
    private static bool Captures(IReadOnlyList<IParameterSymbol> parameters, string? name)
    {
        if (name is null)
            return false;
        foreach (var parameter in parameters)
        {
            foreach (var attribute in parameter.GetAttributes())
            {
                if (attribute.AttributeClass?.Name is not ("CallerArgumentExpressionAttribute" or "CallerArgumentExpression"))
                    continue;
                // The attribute names the parameter whose text it captures; when it cannot be read, the text could be this argument's.
                if (attribute.ConstructorArguments.Length == 0 || attribute.ConstructorArguments[0].Value is not string captured)
                    return true;
                if (captured == name)
                    return true;
            }
        }

        return false;
    }

    /// <summary>The position of <paramref name="argument"/> in <paramref name="arguments"/>, by identity, or -1.</summary>
    private static int IndexOf(SeparatedSyntaxList<ArgumentSyntax> arguments, ArgumentSyntax argument)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (ReferenceEquals(arguments[i], argument))
                return i;
        }

        return -1;
    }

    /// <summary>The position of <paramref name="argument"/> in <paramref name="arguments"/>, by identity, or -1.</summary>
    private static int IndexOf(SeparatedSyntaxList<AttributeArgumentSyntax> arguments, AttributeArgumentSyntax argument)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (ReferenceEquals(arguments[i], argument))
                return i;
        }

        return -1;
    }
}
