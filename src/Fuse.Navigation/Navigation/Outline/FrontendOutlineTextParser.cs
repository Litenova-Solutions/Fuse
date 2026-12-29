using Fuse.Navigation.Model;
using Fuse.Paths;
namespace Fuse.Navigation.Outline;

/// <summary>Parses the frontend backend outline text: one declaration per line as <c>path:line signature</c>, grouped by file with flat declarations in worker order.</summary>
internal sealed class FrontendOutlineTextParser
{
    /// <summary>The declaration kinds a frontend outline line can open with.</summary>
    private static readonly string[] DeclarationKinds =
        ["class", "interface", "enum", "type", "struct", "record", "function", "const", "let", "var", "namespace", "method", "property", "field", "export"];

    /// <summary>The frontend declaration kinds counted as types in an outline's type count.</summary>
    private static readonly string[] TypeKinds = ["class", "interface", "enum", "type", "struct", "record"];

    /// <summary>Creates a frontend outline parser. Parsing is stateless, so one value serves every outline.</summary>
    public FrontendOutlineTextParser()
    {
    }

    /// <summary>
    ///     Parses the backend outline text. Lines without a path, line number, and signature prefix name no file
    ///     this outliner can place and are skipped. Declarations are flat, in the order the worker reports them.
    /// </summary>
    /// <param name="root">The repository owning the files.</param>
    /// <param name="text">The outline text, or null when the backend outlined nothing.</param>
    /// <returns>The outlined frontend files sorted by path, and how many type declarations they hold.</returns>
    internal static (List<OutlinedFileResult> Files, int TypeCount) ParseFrontendOutline(RepoRoot root, string? text)
    {
        ArgumentNullException.ThrowIfNull(root);
        var byPath = new Dictionary<RepoPath, List<OutlinedDeclarationResult>>();
        var types = 0;
        if (!string.IsNullOrWhiteSpace(text))
        {
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (string.IsNullOrWhiteSpace(line) || !TryParseFrontendLine(line, out var pathText, out var lineNumber, out var signature))
                    continue;
                RepoPath path;
                try
                {
                    path = root.PathOf(pathText);
                }
                catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
                {
                    continue;
                }

                var kind = DeclarationKindOf(signature);
                if (TypeKinds.Any(t => string.Equals(t, kind, StringComparison.OrdinalIgnoreCase)))
                    types++;
                if (!byPath.TryGetValue(path, out var declarations))
                    byPath[path] = declarations = [];
                declarations.Add(new OutlinedDeclarationResult(kind, signature, lineNumber, null, [], []));
            }
        }

        var files = byPath
            .OrderBy(pair => pair.Key.Relative, StringComparer.Ordinal)
            .Select(pair => new OutlinedFileResult(pair.Key, null, pair.Value))
            .ToList();
        return (files, types);
    }

    /// <summary>Splits one frontend outline line into its path, 1-based line number, and signature.</summary>
    private static bool TryParseFrontendLine(string line, out string pathText, out int lineNumber, out string signature)
    {
        pathText = "";
        lineNumber = 0;
        signature = "";
        var colon = line.LastIndexOf(':');
        while (colon > 0)
        {
            var tail = line[(colon + 1)..].Trim();
            var digits = 0;
            while (digits < tail.Length && char.IsDigit(tail[digits]))
                digits++;
            if (digits > 0
                && digits < tail.Length
                && tail[digits] == ' '
                && int.TryParse(tail[..digits], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out lineNumber)
                && lineNumber >= 1)
            {
                pathText = line[..colon].Trim();
                signature = tail[(digits + 1)..].Trim();
                return pathText.Length > 0 && signature.Length > 0;
            }

            colon = colon > 0 ? line.LastIndexOf(':', colon - 1) : -1;
        }

        return false;
    }

    /// <summary>The declaration kind a frontend signature opens with, or <c>declaration</c> when it opens with another word.</summary>
    private static string DeclarationKindOf(string signature)
    {
        var separator = signature.IndexOfAny([' ', '\t', '(']);
        var first = separator > 0 ? signature[..separator] : signature;
        return DeclarationKinds.Any(k => string.Equals(k, first, StringComparison.OrdinalIgnoreCase))
            ? first.ToLowerInvariant()
            : "declaration";
    }
}
