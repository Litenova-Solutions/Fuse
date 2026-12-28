using Fuse.Protocol.Lsp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Ide.Support;

/// <summary>Converts Roslyn text spans and 1-based Fuse positions to 0-based LSP ranges and locations.</summary>
internal sealed class LspRangeMapper
{
    internal LspRange FromSpan(SourceText text, TextSpan span)
    {
        ArgumentNullException.ThrowIfNull(text);
        var clampedStart = Math.Clamp(span.Start, 0, text.Length);
        var clampedEnd = Math.Clamp(span.End, clampedStart, text.Length);
        var lineSpan = text.Lines.GetLinePositionSpan(TextSpan.FromBounds(clampedStart, clampedEnd));
        return FromLinePositionSpan(lineSpan);
    }

    internal LspRange FromLinePositionSpan(LinePositionSpan span) => new()
    {
        StartLine = Math.Max(0, span.Start.Line),
        StartCharacter = Math.Max(0, span.Start.Character),
        EndLine = Math.Max(0, span.End.Line),
        EndCharacter = Math.Max(0, span.End.Character),
    };

    internal LspRange FromFileLinePositionSpan(FileLinePositionSpan span) =>
        FromLinePositionSpan(span.Span);

    internal LspRange FromOneBasedPoint(int oneBasedLine, int oneBasedColumn, int length = 1)
    {
        var line = Math.Max(0, oneBasedLine - 1);
        var col = Math.Max(0, oneBasedColumn - 1);
        return new LspRange
        {
            StartLine = line,
            StartCharacter = col,
            EndLine = line,
            EndCharacter = col + Math.Max(1, length),
        };
    }

    internal LspLocation? ToLocation(Location location)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (!location.IsInSource || location.SourceTree?.FilePath is not { Length: > 0 } filePath)
            return null;
        return new LspLocation
        {
            FilePath = filePath,
            Range = FromFileLinePositionSpan(location.GetLineSpan()),
        };
    }

    internal LspRange ClampRange(SourceText text, LspRange range)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(range);
        var maxLine = Math.Max(0, text.Lines.Count - 1);
        var startLine = Math.Clamp(range.StartLine, 0, maxLine);
        var endLine = Math.Clamp(range.EndLine, startLine, maxLine);
        var startChar = Math.Clamp(range.StartCharacter, 0, text.Lines[startLine].Span.Length);
        var endChar = Math.Clamp(range.EndCharacter, 0, text.Lines[endLine].Span.Length);
        return new LspRange
        {
            StartLine = startLine,
            StartCharacter = startChar,
            EndLine = endLine,
            EndCharacter = endChar,
        };
    }
}
