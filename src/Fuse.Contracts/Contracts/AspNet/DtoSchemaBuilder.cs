using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Contracts;

/// <summary>
///     Builds the wire schema (properties, discriminator, derived types, enum values) for one declared DTO type.
/// </summary>
internal sealed class DtoSchemaBuilder
{
    private readonly AspNetSyntaxReader _syntax;
    private readonly EndpointTypeNameCollector _types;

    /// <summary>Creates a DTO schema builder.</summary>
    /// <param name="syntax">Reads attribute names and string arguments from syntax.</param>
    /// <param name="types">Reads simple type names from type syntax.</param>
    public DtoSchemaBuilder(AspNetSyntaxReader syntax, EndpointTypeNameCollector types)
    {
        _syntax = syntax;
        _types = types;
    }

    internal AspNetEndpointExtractor.DtoSchema Build(TypeDeclInfo info, string? namingPolicy)
    {
        var declaration = info.Declaration;
        if (declaration is EnumDeclarationSyntax enumDeclaration)
        {
            return new AspNetEndpointExtractor.DtoSchema(
                info.Name,
                info.DocumentPath,
                [],
                null,
                [],
                [.. enumDeclaration.Members.Select(m => m.Identifier.Text)]);
        }

        var properties = new List<AspNetEndpointExtractor.DtoProperty>();
        var seenWire = new HashSet<string>(StringComparer.Ordinal);
        void AddProperty(string wireName, string clrName, string typeName, bool required)
        {
            if (seenWire.Add(wireName))
                properties.Add(new AspNetEndpointExtractor.DtoProperty(wireName, clrName, typeName, required));
        }

        if (declaration is RecordDeclarationSyntax record && record.ParameterList is not null)
        {
            foreach (var parameter in record.ParameterList.Parameters)
            {
                var wire = WireNameOf(parameter.AttributeLists, parameter.Identifier.Text, namingPolicy, out var ignored);
                if (!ignored)
                    AddProperty(wire, parameter.Identifier.Text, (parameter.Type is null ? parameter.Identifier.Text : _types.SimpleNameOfType(parameter.Type) ?? parameter.Type.ToString()), parameter.Default is null);
            }
        }

        foreach (var property in ((TypeDeclarationSyntax)declaration).Members.OfType<PropertyDeclarationSyntax>())
        {
            var isPublic = property.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword));
            if (!isPublic)
                continue;
            if (property.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)))
                continue;
            var wire = WireNameOf(property.AttributeLists, property.Identifier.Text, namingPolicy, out var ignored);
            if (ignored)
                continue;
            var required = property.Modifiers.Any(m => m.IsKind(SyntaxKind.RequiredKeyword));
            AddProperty(wire, property.Identifier.Text, _types.SimpleNameOfType(property.Type) ?? property.Type.ToString(), required);
        }

        string? discriminator = null;
        var derived = new List<AspNetEndpointExtractor.DerivedType>();
        foreach (var attribute in ((TypeDeclarationSyntax)declaration).AttributeLists.SelectMany(l => l.Attributes))
        {
            var name = _syntax.AttributeName(attribute);
            if (name == "JsonPolymorphic")
            {
                discriminator = _syntax.NamedStringArgument(attribute, "TypeDiscriminatorPropertyName") ?? "$type";
            }
            else if (name == "JsonDerivedType" && attribute.ArgumentList is not null && attribute.ArgumentList.Arguments.Count > 0)
            {
                var typeArg = attribute.ArgumentList.Arguments[0].Expression;
                var typeName = typeArg switch
                {
                    TypeOfExpressionSyntax typeOf => _types.SimpleNameOfType(typeOf.Type) ?? typeOf.Type.ToString(),
                    _ => typeArg.ToString(),
                };
                var value = attribute.ArgumentList.Arguments.Count > 1
                    ? _syntax.StringTemplateOf(attribute.ArgumentList.Arguments[1].Expression) ?? typeName
                    : typeName;
                derived.Add(new AspNetEndpointExtractor.DerivedType(typeName, value));
                discriminator ??= "$type";
            }
        }

        return new AspNetEndpointExtractor.DtoSchema(info.Name, info.DocumentPath, properties, discriminator, derived, []);
    }

    private string WireNameOf(SyntaxList<AttributeListSyntax> lists, string clrName, string? namingPolicy, out bool ignored)
    {
        ignored = false;
        foreach (var attribute in lists.SelectMany(l => l.Attributes))
        {
            var name = _syntax.AttributeName(attribute);
            if (name == "JsonIgnore")
                ignored = true;
            else if (name == "JsonPropertyName")
            {
                var value = _syntax.StringAttributeArgument(attribute);
                if (value != null)
                    return value;
            }
        }

        return namingPolicy switch
        {
            "camel" => JsonNamingPolicy.CamelCase.ConvertName(clrName),
            "snake" => JsonNamingPolicy.SnakeCaseLower.ConvertName(clrName),
            _ => clrName,
        };
    }
}

