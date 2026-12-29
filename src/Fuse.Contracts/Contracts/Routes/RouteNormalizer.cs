
namespace Fuse.Contracts;

/// <summary>
///     Normalizes route templates for contract keys and joins route template fragments.
/// </summary>
internal sealed class RouteNormalizer
{
    /// <summary>Creates a route normalizer.</summary>
    public RouteNormalizer()
    {
    }

    /// <summary>
    ///     Normalizes a route template for contract keys: literal segments lowercased, route constraints, optional
    ///     markers, catch-all markers, and defaults stripped from parameters, duplicate slashes collapsed, and no
    ///     trailing slash except the root.
    /// </summary>
    /// <param name="route">The route template as written.</param>
    /// <returns>The normalized route.</returns>
    public string Normalize(string route)
    {
        var trimmed = route.Trim();
        if (trimmed.StartsWith("~/", StringComparison.Ordinal))
            trimmed = trimmed[1..];
        if (trimmed.Length == 0 || trimmed == "/")
            return "/";
        if (!trimmed.StartsWith('/'))
            trimmed = "/" + trimmed;
        var segments = new List<string>();
        foreach (var segment in trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var builder = new System.Text.StringBuilder();
            var depth = 0;
            var parameter = new System.Text.StringBuilder();
            foreach (var character in segment)
            {
                if (character == '{' && depth == 0)
                {
                    depth = 1;
                    builder.Append('{');
                    parameter.Clear();
                }
                else if (depth == 1 && character == '}')
                {
                    depth = 0;
                    builder.Append(ParameterName(parameter.ToString()));
                    builder.Append('}');
                }
                else if (depth == 1)
                {
                    parameter.Append(character);
                }
                else
                {
                    builder.Append(char.ToLowerInvariant(character));
                }
            }

            if (depth == 1)
            {
                builder.Append(ParameterName(parameter.ToString()));
                builder.Append('}');
            }

            segments.Add(builder.ToString());
        }

        return segments.Count == 0 ? "/" : "/" + string.Join("/", segments);
    }

    private string ParameterName(string raw)
    {
        var name = raw.Trim().TrimStart('*');
        var cut = name.Length;
        foreach (var separator in new[] { ':', '?', '=', '(' })
        {
            var at = name.IndexOf(separator);
            if (at >= 0 && at < cut)
                cut = at;
        }

        return name[..cut].Trim();
    }

    internal bool IsAbsoluteTemplate(string template) =>
        template.StartsWith('/') || template.StartsWith("~/", StringComparison.Ordinal);

    internal bool HasRouteSegment(string template, string segment)
    {
        foreach (var part in template.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(part.Trim(), segment, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    internal string JoinTemplates(string left, string right)
    {
        if (string.IsNullOrEmpty(right))
            return left;
        if (right.StartsWith("~/", StringComparison.Ordinal))
            right = right[1..];
        if (string.IsNullOrEmpty(left))
            return right;
        return left.TrimEnd('/') + "/" + right.TrimStart('/');
    }

    internal string Combine(string left, string right)
    {
        if (string.IsNullOrEmpty(right))
            return left;
        if (IsAbsoluteTemplate(right))
            return right.StartsWith("~/", StringComparison.Ordinal) ? right[1..] : right;
        if (string.IsNullOrEmpty(left))
            return right;
        return left.TrimEnd('/') + "/" + right.TrimStart('/');
    }

    internal string ReplaceTokens(string template, string controller, string action, string? area)
    {
        var result = template;
        result = ReplaceToken(result, "[controller]", controller);
        result = ReplaceToken(result, "[action]", action);
        result = ReplaceToken(result, "[area]", area ?? "");
        return result;
    }

    private string ReplaceToken(string template, string token, string value)
    {
        var at = template.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        while (at >= 0)
        {
            template = string.Concat(template.AsSpan(0, at), value, template.AsSpan(at + token.Length));
            at = template.IndexOf(token, at + value.Length, StringComparison.OrdinalIgnoreCase);
        }

        return template;
    }
}

