using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Contracts;

/// <summary>
///     Walks controller classes and records one endpoint per HTTP verb attribute on each action method.
/// </summary>
internal sealed class ControllerEndpointWalker
{
    private readonly AspNetSyntaxReader _syntax;
    private readonly RouteNormalizer _routes;
    private readonly EndpointTypeNameCollector _types;

    /// <summary>Creates a controller endpoint walker.</summary>
    /// <param name="syntax">Reads attribute names and string arguments from syntax.</param>
    /// <param name="routes">Normalizes and joins route templates.</param>
    /// <param name="types">Collects referenced DTO type names.</param>
    public ControllerEndpointWalker(AspNetSyntaxReader syntax, RouteNormalizer routes, EndpointTypeNameCollector types)
    {
        _syntax = syntax;
        _routes = routes;
        _types = types;
    }

    internal void Walk(
        CompilationUnitSyntax root,
        string path,
        IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName,
        List<EndpointInfo> endpoints)
    {
        foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            var methods = type.Members.OfType<MethodDeclarationSyntax>().ToList();
            var httpMethods = methods.Where(m => m.AttributeLists.SelectMany(a => a.Attributes).Any(a => _syntax.VerbOfAttribute(_syntax.AttributeName(a)) != null)).ToList();
            var classRoute = _syntax.FirstRouteTemplate(type.AttributeLists);
            var hasRoute = type.AttributeLists.SelectMany(a => a.Attributes).Any(a => _syntax.AttributeName(a) == "Route");
            var hasApi = type.AttributeLists.SelectMany(a => a.Attributes).Any(a => _syntax.AttributeName(a) == "ApiController");
            if (!hasRoute && !hasApi && httpMethods.Count == 0)
                continue;
            var area = _syntax.StringAttributeArgument(type.AttributeLists, "Area");
            var controller = type.Identifier.Text.EndsWith("Controller", StringComparison.Ordinal)
                ? type.Identifier.Text[..^"Controller".Length]
                : type.Identifier.Text;
            var prefix = classRoute ?? "";
            if (area != null && !_routes.IsAbsoluteTemplate(prefix) && !_routes.HasRouteSegment(_routes.ReplaceTokens(prefix, controller, "", area), area))
                prefix = _routes.Combine(area, prefix);
            foreach (var method in methods)
            {
                var templates = new List<string>();
                var verbs = new List<string>();
                foreach (var attribute in method.AttributeLists.SelectMany(a => a.Attributes))
                {
                    var name = _syntax.AttributeName(attribute);
                    if (name == "Route")
                    {
                        var template = _syntax.StringAttributeArgument(attribute) ?? "";
                        templates.Add(template);
                    }
                    else if (_syntax.VerbOfAttribute(name) is { } verb)
                    {
                        verbs.Add(verb);
                        templates.Add(_syntax.StringAttributeArgument(attribute) ?? "");
                    }
                }

                if (verbs.Count == 0)
                    continue;
                var requestNames = _types.ReferencedTypeNames(method.ParameterList.Parameters.Select(p => p.Type), typesByName);
                var responseNames = new HashSet<string>(_types.ResponseTypeNames(method.ReturnType, typesByName), StringComparer.Ordinal);
                foreach (var found in _types.BodyTypeNames(method, typesByName))
                    responseNames.Add(found);
                for (var i = 0; i < verbs.Count; i++)
                {
                    var actionTemplate = i < templates.Count ? templates[i] : "";
                    var full = _routes.Combine(_routes.ReplaceTokens(prefix, controller, method.Identifier.Text, area), _routes.ReplaceTokens(actionTemplate, controller, method.Identifier.Text, area));
                    endpoints.Add(new EndpointInfo(verbs[i], _routes.Normalize(full), method.Identifier.Text, path, [.. requestNames], [.. responseNames], method.GetLocation().GetLineSpan().StartLinePosition.Line + 1));
                }
            }
        }
    }
}

