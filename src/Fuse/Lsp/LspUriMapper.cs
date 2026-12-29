namespace Fuse.Lsp;

/// <summary>Converts between RFC 8089 <c>file://</c> LSP URIs and local file system paths cleanly across platforms.</summary>
internal sealed class LspUriMapper
{
    internal string ToFilePath(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return "";
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
        {
            var local = parsed.LocalPath;
            if (OperatingSystem.IsWindows() && local.Length >= 3 && local[0] == '/' && local[2] == ':')
                local = local[1..];
            return Path.GetFullPath(local);
        }

        return uri;
    }

    internal string ToUri(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return "";
        if (filePath.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return filePath;
        var full = Path.GetFullPath(filePath);
        return new Uri(full).AbsoluteUri;
    }
}
