namespace Fuse.Protocol.Refactor;

/// <summary>One non-overlapping character span replacement in a file's decoded text.</summary>
/// <param name="Start">0-based UTF-16 character offset in the base document text.</param>
/// <param name="Length">Number of UTF-16 characters to replace.</param>
/// <param name="NewText">Replacement text.</param>
internal sealed record TextSpanEdit(int Start, int Length, string NewText);
