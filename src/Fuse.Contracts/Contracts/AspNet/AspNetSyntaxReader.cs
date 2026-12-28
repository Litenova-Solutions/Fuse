using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Contracts;

/// <summary>
///     Reads attribute names and arguments, string templates, and invocation names from ASP.NET Core syntax.
/// </summary>
internal sealed class AspNetSyntaxReader
{
    /// <summary>Creates an ASP.NET syntax reader.</summary>
    public AspNetSyntaxReader()
    {
    }

    internal string AttributeName(AttributeSyntax attribute) => attribute.Name switch
    {
        IdentifierNameSyntax identifier => StripSuffix(identifier.Identifier.Text),
        QualifiedNameSyntax qualified => StripSuffix(qualified.Right.Identifier.Text),
        AliasQualifiedNameSyntax alias => StripSuffix(alias.Name.Identifier.Text),
        _ => attribute.Name.ToString(),
    };

    private string StripSuffix(string name) =>
        name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;

    internal string? VerbOfAttribute(string name) => name switch
    {
        "HttpGet" => "GET",
        "HttpPost" => "POST",
        "HttpPut" => "PUT",
        "HttpDelete" => "DELETE",
        "HttpPatch" => "PATCH",
        "HttpHead" => "HEAD",
        "HttpOptions" => "OPTIONS",
        _ => null,
    };

    internal string? StringAttributeArgument(SyntaxList<AttributeListSyntax> lists, string attributeName)
    {
        foreach (var attribute in lists.SelectMany(l => l.Attributes).Where(a => AttributeName(a) == attributeName))
        {
            if (StringAttributeArgument(attribute) is { } value)
                return value;
        }

        return null;
    }

    internal string? FirstRouteTemplate(SyntaxList<AttributeListSyntax> lists) => StringAttributeArgument(lists, "Route");

    internal string? StringAttributeArgument(AttributeSyntax attribute)
    {
        if (attribute.ArgumentList is null || attribute.ArgumentList.Arguments.Count == 0)
            return null;
        return StringTemplateOf(attribute.ArgumentList.Arguments[0].Expression);
    }

    internal string? StringTemplateOf(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.Value as string,
        InterpolatedStringExpressionSyntax interpolated => InterpolatedText(interpolated),
        _ => null,
    };

    private string InterpolatedText(InterpolatedStringExpressionSyntax interpolated)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var part in interpolated.Contents)
        {
            if (part is InterpolatedStringTextSyntax text)
                builder.Append(text.TextToken.ValueText);
            else if (part is InterpolationSyntax interpolation)
                builder.Append('{').Append(interpolation.Expression.ToString().Trim()).Append('}');
        }

        return builder.ToString();
    }

    internal string? NamedStringArgument(AttributeSyntax attribute, string name)
    {
        if (attribute.ArgumentList is null)
            return null;
        foreach (var argument in attribute.ArgumentList.Arguments)
        {
            if (argument.NameEquals is not null && argument.NameEquals.Name.Identifier.Text == name)
                return StringTemplateOf(argument.Expression);
            if (argument.NameColon is not null && argument.NameColon.Name.Identifier.Text == name)
                return StringTemplateOf(argument.Expression);
        }

        return null;
    }

    internal string? FirstStringArgument(ArgumentListSyntax arguments)
    {
        foreach (var argument in arguments.Arguments)
        {
            if (StringTemplateOf(argument.Expression) is { } value)
                return value;
        }

        return null;
    }

    internal string InvocationName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.Text,
        IdentifierNameSyntax identifier => identifier.Identifier.Text,
        _ => "",
    };
}

