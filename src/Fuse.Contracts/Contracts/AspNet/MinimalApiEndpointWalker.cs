using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Contracts;

/// <summary>
///     Walks Minimal API <c>Map*</c> invocations, following <c>MapGroup</c> prefix chains, and records one endpoint per verb.
/// </summary>
internal sealed class MinimalApiEndpointWalker
{
    private static readonly string[] HttpVerbs = ["GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS"];

    private static readonly string[] MinimalVerbs = ["MapGet", "MapPost", "MapPut", "MapDelete", "MapPatch", "MapHead", "MapOptions"];

    private readonly AspNetSyntaxReader _syntax;
    private readonly RouteNormalizer _routes;
    private readonly EndpointTypeNameCollector _types;

    /// <summary>Creates a Minimal API endpoint walker.</summary>
    /// <param name="syntax">Reads invocation names and string arguments from syntax.</param>
    /// <param name="routes">Normalizes and joins route templates.</param>
    /// <param name="types">Collects referenced DTO type names.</param>
    public MinimalApiEndpointWalker(AspNetSyntaxReader syntax, RouteNormalizer routes, EndpointTypeNameCollector types)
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
        var groupPrefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        var invocations = root.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
        var declarators = root.DescendantNodes().OfType<VariableDeclaratorSyntax>().ToList();
        var assignments = root.DescendantNodes().OfType<AssignmentExpressionSyntax>().ToList();
        for (var pass = 0; pass <= invocations.Count; pass++)
        {
            var changed = false;
            foreach (var invocation in invocations)
            {
                if (_syntax.InvocationName(invocation) != "MapGroup")
                    continue;
                var template = _syntax.FirstStringArgument(invocation.ArgumentList) ?? "";
                var prefix = _routes.JoinTemplates(ReceiverPrefix(invocation.Expression, groupPrefixes), template);
                foreach (var declarator in declarators)
                {
                    if (declarator.Initializer?.Value == invocation && groupPrefixes.GetValueOrDefault(declarator.Identifier.Text) != prefix)
                    {
                        groupPrefixes[declarator.Identifier.Text] = prefix;
                        changed = true;
                    }
                }

                foreach (var assignment in assignments)
                {
                    if (assignment.Left is IdentifierNameSyntax target && assignment.Right == invocation && groupPrefixes.GetValueOrDefault(target.Identifier.Text) != prefix)
                    {
                        groupPrefixes[target.Identifier.Text] = prefix;
                        changed = true;
                    }
                }
            }

            if (!changed)
                break;
        }

        var methodsByName = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .GroupBy(m => m.Identifier.Text)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var invocation in invocations)
        {
            var name = _syntax.InvocationName(invocation);
            var isVerb = MinimalVerbs.Contains(name);
            if (!isVerb && name != "MapMethods")
                continue;
            var args = invocation.ArgumentList.Arguments;
            if (args.Count == 0)
                continue;
            var template = _syntax.StringTemplateOf(args[0].Expression) ?? "";
            var route = _routes.Normalize(_routes.JoinTemplates(ReceiverPrefix(invocation.Expression, groupPrefixes), template));
            var handler = args.Count > 1 ? args[^1].Expression : null;
            var (requestNames, responseNames) = HandlerTypeNames(handler, methodsByName, typesByName);
            var verbs = isVerb ? [name[3..].ToUpperInvariant()] : MapMethodsVerbs(args);
            if (name == "MapGet") verbs = ["GET"];
            if (name == "MapPost") verbs = ["POST"];
            if (name == "MapPut") verbs = ["PUT"];
            if (name == "MapDelete") verbs = ["DELETE"];
            if (name == "MapPatch") verbs = ["PATCH"];
            if (name == "MapHead") verbs = ["HEAD"];
            if (name == "MapOptions") verbs = ["OPTIONS"];
            foreach (var verb in verbs)
                endpoints.Add(new EndpointInfo(verb, route, null, path, [.. requestNames], [.. responseNames], invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1));
        }
    }

    private string[] MapMethodsVerbs(SeparatedSyntaxList<ArgumentSyntax> args)
    {
        var verbs = new List<string>();
        foreach (var arg in args)
        {
            foreach (var literal in arg.Expression.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>())
            {
                if (literal.IsKind(SyntaxKind.StringLiteralExpression) && literal.Token.Value is string value
                    && HttpVerbs.Contains(value.ToUpperInvariant(), StringComparer.OrdinalIgnoreCase))
                    verbs.Add(value.ToUpperInvariant());
            }
        }

        return verbs.Count == 0 ? ["GET"] : [.. verbs.Distinct(StringComparer.Ordinal)];
    }

    private (HashSet<string> Request, HashSet<string> Response) HandlerTypeNames(
        ExpressionSyntax? handler,
        Dictionary<string, MethodDeclarationSyntax> methodsByName,
        IReadOnlyDictionary<string, List<TypeDeclInfo>> typesByName)
    {
        var request = new HashSet<string>(StringComparer.Ordinal);
        var response = new HashSet<string>(StringComparer.Ordinal);
        SyntaxNode? scope = handler;
        if (handler is IdentifierNameSyntax identifier && methodsByName.TryGetValue(identifier.Identifier.Text, out var method))
        {
            foreach (var found in _types.ReferencedTypeNames(method.ParameterList.Parameters.Select(p => p.Type), typesByName))
                request.Add(found);
            foreach (var found in _types.ResponseTypeNames(method.ReturnType, typesByName))
                response.Add(found);
            foreach (var found in _types.BodyTypeNames(method, typesByName))
                response.Add(found);
            return (request, response);
        }

        if (handler is MemberAccessExpressionSyntax member && methodsByName.TryGetValue(member.Name.Identifier.Text, out var memberMethod))
        {
            foreach (var found in _types.ReferencedTypeNames(memberMethod.ParameterList.Parameters.Select(p => p.Type), typesByName))
                request.Add(found);
            foreach (var found in _types.ResponseTypeNames(memberMethod.ReturnType, typesByName))
                response.Add(found);
            foreach (var found in _types.BodyTypeNames(memberMethod, typesByName))
                response.Add(found);
            return (request, response);
        }

        if (handler is null)
            return (request, response);
        scope = handler;
        foreach (var parameter in scope.DescendantNodes().OfType<ParameterSyntax>())
        {
            foreach (var found in _types.ReferencedTypeNames([parameter.Type], typesByName))
                request.Add(found);
        }

        foreach (var found in _types.BodyTypeNames(scope, typesByName))
            response.Add(found);
        return (request, response);
    }

    private string ReceiverPrefix(ExpressionSyntax expression, IReadOnlyDictionary<string, string> groupPrefixes)
    {
        return expression switch
        {
            IdentifierNameSyntax identifier when groupPrefixes.TryGetValue(identifier.Identifier.Text, out var known) => known,
            MemberAccessExpressionSyntax access => ReceiverPrefix(access.Expression, groupPrefixes),
            InvocationExpressionSyntax invocation when _syntax.InvocationName(invocation) == "MapGroup" => _routes.JoinTemplates(
                ReceiverPrefix(invocation.Expression, groupPrefixes),
                _syntax.FirstStringArgument(invocation.ArgumentList) ?? ""),
            InvocationExpressionSyntax invocation => ReceiverPrefix(invocation.Expression, groupPrefixes),
            _ => "",
        };
    }
}

