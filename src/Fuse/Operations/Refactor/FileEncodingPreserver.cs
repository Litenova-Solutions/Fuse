using System.Security.Cryptography;
using System.Text;
using Fuse.Protocol.Refactor;
namespace Fuse.Operations.Refactor;

/// <summary>
///     Decodes a source file's bytes into text and writes edited text back with the exact original byte order mark and
///     line ending style, so applying a refactoring never re-encodes a file it touches. The hash it computes matches
///     the engine's <c>BaseSha256</c>: SHA-256 over the UTF-8 bytes of the text with every line ending normalized to
///     <c>\n</c>.
/// </summary>
internal static class FileEncodingPreserver
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>A file decoded from disk: its text with original line endings, and the marks the write restores.</summary>
    /// <param name="Text">The decoded text with its original line endings.</param>
    /// <param name="HasBom">True when the bytes start with a UTF-8 byte order mark, which the write restores.</param>
    /// <param name="Newline">The file's dominant line ending, <c>\r\n</c> or <c>\n</c>, which the write restores.</param>
    internal sealed record DecodedFile(string Text, bool HasBom, string Newline);

    /// <summary>
    ///     Decodes <paramref name="bytes"/> as UTF-8, noting the byte order mark and the dominant line ending.
    /// </summary>
    /// <exception cref="DecoderFallbackException"><paramref name="bytes"/> is not valid UTF-8.</exception>
    internal static DecodedFile Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var hasBom = StartsWithBom(bytes);
        var text = StrictUtf8.GetString(bytes, hasBom ? Utf8Bom.Length : 0, bytes.Length - (hasBom ? Utf8Bom.Length : 0));
        return new DecodedFile(text, hasBom, DominantNewline(text));
    }

    /// <summary>True when <paramref name="bytes"/> starts with a UTF-8 byte order mark.</summary>
    private static bool StartsWithBom(byte[] bytes) =>
        bytes.Length >= Utf8Bom.Length
        && bytes[0] == Utf8Bom[0]
        && bytes[1] == Utf8Bom[1]
        && bytes[2] == Utf8Bom[2];

    /// <summary>The file's dominant line ending: <c>\r\n</c> when carriage returns outnumber lone line feeds, else <c>\n</c>.</summary>
    private static string DominantNewline(string text)
    {
        var carriageReturns = 0;
        var lineFeeds = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n')
                continue;
            lineFeeds++;
            if (i > 0 && text[i - 1] == '\r')
                carriageReturns++;
        }

        return carriageReturns > lineFeeds - carriageReturns ? "\r\n" : "\n";
    }

    /// <summary>Normalizes <paramref name="file"/> to the text the plan hash covers: every line ending is <c>\n</c>.</summary>
    internal static string Normalize(DecodedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return NormalizeText(file.Text);
    }

    /// <summary>Normalizes <paramref name="text"/> to the text the plan hash covers: every line ending is <c>\n</c>.</summary>
    internal static string NormalizeText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
    }

    /// <summary>Hex SHA-256 of the UTF-8 bytes of <paramref name="normalizedText"/>, matching the engine's <c>BaseSha256</c>.</summary>
    internal static string BaseSha256(string normalizedText)
    {
        ArgumentNullException.ThrowIfNull(normalizedText);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedText)));
    }

    /// <summary>
    ///     Applies <paramref name="edits"/> to <paramref name="normalizedText"/> in reverse offset order, so an early
    ///     edit never shifts the offsets of a later one.
    /// </summary>
    /// <exception cref="InvalidOperationException">An edit lies outside the text, overlaps another, or has no replacement text.</exception>
    internal static string ApplyEdits(string normalizedText, IReadOnlyList<TextSpanEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(normalizedText);
        ArgumentNullException.ThrowIfNull(edits);
        var ordered = edits.OrderBy(edit => edit.Start).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var edit = ordered[i];
            if (edit.NewText is null)
                throw new InvalidOperationException($"edit {i} has no replacement text");
            if (edit.Start < 0 || edit.Length < 0 || edit.Start + edit.Length > normalizedText.Length)
                throw new InvalidOperationException($"edit {i} spans [{edit.Start},{edit.Start + edit.Length}) of a {normalizedText.Length} character file");
            if (i > 0 && edit.Start < ordered[i - 1].Start + ordered[i - 1].Length)
                throw new InvalidOperationException($"edit {i} overlaps the previous edit");
        }

        var result = normalizedText;
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            var edit = ordered[i];
            result = result[..edit.Start] + edit.NewText + result[(edit.Start + edit.Length)..];
        }

        return result;
    }

    /// <summary>Encodes <paramref name="normalizedText"/> with <paramref name="hasBom"/> and <paramref name="newline"/>, the marks <see cref="Decode"/> read.</summary>
    internal static byte[] Encode(string normalizedText, bool hasBom, string newline)
    {
        ArgumentNullException.ThrowIfNull(normalizedText);
        if (newline is not "\n" and not "\r\n")
            throw new ArgumentException("newline is not a line ending the decoder reads", nameof(newline));
        var withEndings = newline == "\r\n" ? normalizedText.Replace("\n", "\r\n", StringComparison.Ordinal) : normalizedText;
        var body = Encoding.UTF8.GetBytes(withEndings);
        if (!hasBom)
            return body;
        return [.. Utf8Bom, .. body];
    }
}
