namespace Fuse.Languages.Model;

/// <summary>One verified in-memory frontend auto-fix proposal (for example, ESLint fix verified by parse and re-lint).</summary>
/// <param name="Path">Repository-relative path with forward slashes.</param>
/// <param name="FixedContent">Proposed replacement file text.</param>
/// <param name="ErrorsBefore">Introduced error count before applying the fix.</param>
/// <param name="ErrorsAfter">Introduced error count after applying the fix.</param>
/// <param name="Verified">True when syntax parsing succeeded and introduced errors strictly decreased.</param>
internal sealed record FrontendAutoFixResult(
    string Path,
    string FixedContent,
    int ErrorsBefore,
    int ErrorsAfter,
    bool Verified);
