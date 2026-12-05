namespace Fuse.Refactor.Model;

/// <summary>One frozen surface guard violation supplied to <c>RefactorGuardCheck</c> without coupling <c>Fuse.Refactor</c> to <c>Fuse.Engine</c>.</summary>
/// <param name="GuardName">Name of the session guard whose frozen pattern matched.</param>
/// <param name="ViolatedPattern">Frozen path pattern that matched.</param>
/// <param name="Declaration">Changed declaration header that violated the frozen pattern.</param>
internal sealed record RefactorGuardViolation(
    string GuardName,
    string ViolatedPattern,
    string Declaration);
