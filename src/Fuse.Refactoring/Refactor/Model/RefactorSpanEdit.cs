namespace Fuse.Refactor.Model;

/// <summary>One non-overlapping UTF-16 span replacement in a file's decoded base text.</summary>
/// <param name="Start">0-based start offset in the base text.</param>
/// <param name="Length">Length of the replaced span.</param>
/// <param name="NewText">Replacement text.</param>
internal sealed record RefactorSpanEdit(int Start, int Length, string NewText);
