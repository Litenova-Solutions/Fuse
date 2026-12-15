using System.Diagnostics.CodeAnalysis;

namespace Fuse.Identity;

/// <summary>
///     The content address of one test slice: a hash of everything a test project's result depends on, under which the
///     slice test cache keeps that result. Equal keys mean the same tests ran against the same inputs.
/// </summary>
internal sealed record SliceKey
{
    private SliceKey(string value) => Value = value;

    /// <summary>Expected hexadecimal character length of a SHA-256 slice key.</summary>
    public const int Sha256HexLength = 64;

    /// <summary>The key as the cache stores it: lowercase hexadecimal characters.</summary>
    public string Value { get; }

    /// <summary>Reads <paramref name="text"/> as a normalized lowercase hexadecimal key; false when blank or non-hexadecimal.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out SliceKey? key)
    {
        key = null;
        if (string.IsNullOrWhiteSpace(text) || !text.All(char.IsAsciiHexDigit))
            return false;
        key = new SliceKey(text.ToLowerInvariant());
        return true;
    }

    public override string ToString() => Value;
}
