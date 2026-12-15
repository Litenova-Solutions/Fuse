namespace Fuse.Check.Model;

/// <summary>
///     One secondary source location related to a <see cref="CompilerError"/>, such as a conflicting declaration or
///     TypeScript elaboration frame.
/// </summary>
/// <param name="Path">Repository-relative path with forward slashes.</param>
/// <param name="Line">One-based line.</param>
/// <param name="Column">One-based column.</param>
/// <param name="Message">Related location message.</param>
internal sealed record DiagnosticRelatedLocation(string Path, int Line, int Column, string Message);
