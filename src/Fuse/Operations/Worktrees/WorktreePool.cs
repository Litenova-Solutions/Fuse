using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Fuse.Client;
using Fuse.Dotnet.Processes;
using Fuse.Identity;
using Fuse.Paths;
namespace Fuse.Operations.Worktrees;

/// <summary>
///     The lazy managed git worktree pool of one plan: <c>&lt;shared state&gt;/pool/&lt;planId&gt;/slot-&lt;n&gt;</c> worktrees plus
///     an <c>integration</c> worktree, all under Fuse's local state and never inside the main working tree. Slots are
///     created on first claim at the integration commit; later claims reuse a slot with <c>git reset --hard</c> and
///     <c>git clean -fd</c> (without <c>-x</c>, so ignored <c>bin/</c>, <c>obj/</c> and <c>node_modules/</c> survive and both
///     <c>fuse check</c> and test runs work in the slot). The first claim of a slot (and any claim after the recorded
///     blueprint or lockfile keys changed) runs one .NET restore and one offline frontend install; the keys are kept in a
///     restore-state file beside the slot, outside the worktree, so a reuse never deletes them. Every removal first
///     releases the slot's engine overlay (a <c>fuse stop</c> scoped to that worktree), which is what makes removal safe
///     on Windows, where a running engine locks the files a remove would delete.
/// </summary>
internal sealed class WorktreePool
{
    /// <summary>The longest plan id the pool accepts, in characters.</summary>
    internal const int MaxPlanIdLength = 128;

    /// <summary>The slot name of the plan's integration worktree.</summary>
    internal const string IntegrationSlotName = "integration";

    /// <summary>How long a git worktree operation may write no output before it is stopped.</summary>
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How long a restore or frontend install may write no output before it is stopped.</summary>
    private static readonly TimeSpan RestoreTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Directory names whose contents a restore-key scan and a restore target search skip.</summary>
    private static readonly string[] SkippedDirectoryNames = ["bin", "obj", "node_modules", ".git"];

    /// <summary>The most input files a restore-key scan hashes for one slot.</summary>
    private const int MaxInputFiles = 8192;

    /// <summary>The most frontend packages one slot installs for.</summary>
    private const int MaxFrontendPackages = 64;

    private readonly RepoRoot _root;
    private readonly IProcessRunner _runner;
    private readonly string _sharedStateDirectory;
    private readonly Func<string, CancellationToken, Task> _releaseOverlay;

    /// <summary>
    ///     Creates the pool of <paramref name="root"/>. <paramref name="sharedStateDirectory"/> overrides the shared state
    ///     directory the pool lives under (a test names a temporary folder); <paramref name="releaseOverlay"/> replaces the
    ///     scoped engine stop (a test records the calls instead).
    /// </summary>
    /// <param name="root">The repository whose worktrees the pool manages.</param>
    /// <param name="runner">The runner git, restore and install processes start through.</param>
    /// <param name="sharedStateDirectory">The folder the <c>pool</c> folder lives in, or null for the repository's shared state directory.</param>
    /// <param name="releaseOverlay">Releases one worktree's engine overlay before the pool resets or removes it, or null for the scoped engine stop.</param>
    public WorktreePool(
        RepoRoot root,
        IProcessRunner runner,
        string? sharedStateDirectory = null,
        Func<string, CancellationToken, Task>? releaseOverlay = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(runner);
        _root = root;
        _runner = runner;
        _sharedStateDirectory = RepoRoot.Canonicalize(sharedStateDirectory ?? root.SharedStateDirectory);
        _releaseOverlay = releaseOverlay ?? ReleaseOverlayDefaultAsync;
    }

    /// <summary>The folder holding every plan pool of this repository.</summary>
    public string PoolBaseDirectory => Path.Combine(_sharedStateDirectory, "pool");

    /// <summary>The folder of <paramref name="planId"/>'s pool: its slots and its integration worktree.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <returns>The pool folder.</returns>
    /// <exception cref="ArgumentException"><paramref name="planId"/> is not a valid plan id.</exception>
    public string PoolRoot(string planId)
    {
        if (!IsValidPlanId(planId))
            throw new ArgumentException($"plan id '{planId}' is not valid", nameof(planId));
        return Path.Combine(_sharedStateDirectory, "pool", planId);
    }

    /// <summary>The directory of one numbered slot of <paramref name="planId"/>.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="slotName">The slot name, such as <c>slot-1</c>.</param>
    /// <returns>The slot directory.</returns>
    /// <exception cref="ArgumentException">The plan id or the slot name is not valid.</exception>
    public string SlotPath(string planId, string slotName)
    {
        if (!TrySlotNumber(slotName, out _))
            throw new ArgumentException($"slot name '{slotName}' is not valid", nameof(slotName));
        return Path.Combine(PoolRoot(planId), slotName);
    }

    /// <summary>The directory of <paramref name="planId"/>'s integration worktree.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <returns>The integration directory.</returns>
    /// <exception cref="ArgumentException"><paramref name="planId"/> is not a valid plan id.</exception>
    public string IntegrationPath(string planId) => Path.Combine(PoolRoot(planId), IntegrationSlotName);

    /// <summary>True when <paramref name="planId"/> can name a pool folder: 1 to 128 letters, digits, <c>-</c>, <c>_</c> or <c>.</c>, starting alphanumeric, with no <c>..</c> and no trailing dot, so it can never escape the pool folder.</summary>
    /// <param name="planId">The plan identifier to test.</param>
    /// <returns>True when the plan id is valid.</returns>
    public static bool IsValidPlanId(string? planId) =>
        !string.IsNullOrEmpty(planId)
        && planId.Length <= MaxPlanIdLength
        && char.IsLetterOrDigit(planId[0])
        && planId.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
        && !planId.Contains("..", StringComparison.Ordinal)
        && !planId.EndsWith('.');

    /// <summary>The canonical name of slot <paramref name="number"/>.</summary>
    /// <param name="number">The slot number, from 1 to <see cref="PlanLimits.MaxWorkers"/>.</param>
    /// <returns>The slot name, such as <c>slot-1</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="number"/> is outside the slot range.</exception>
    public static string SlotNameFor(int number)
    {
        if (number < 1 || number > PlanLimits.MaxWorkers)
            throw new ArgumentOutOfRangeException(nameof(number), number, $"slot numbers run from 1 to {PlanLimits.MaxWorkers}");
        return "slot-" + number.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>True when <paramref name="slotName"/> is the canonical name of a slot, with its number in <paramref name="number"/>.</summary>
    /// <param name="slotName">The slot name to test.</param>
    /// <param name="number">The slot number when the name is valid.</param>
    /// <returns>True when the name is a slot name in range.</returns>
    public static bool TrySlotNumber(string? slotName, out int number)
    {
        number = 0;
        if (slotName is null || !slotName.StartsWith("slot-", StringComparison.Ordinal))
            return false;
        if (!int.TryParse(slotName[5..], NumberStyles.None, CultureInfo.InvariantCulture, out number))
            return false;
        return number >= 1 && number <= PlanLimits.MaxWorkers
            && string.Equals(slotName, SlotNameFor(number), StringComparison.Ordinal);
    }

    /// <summary>True when <paramref name="value"/> is a commit id: 40 hex characters in a SHA-1 repository, 64 in a SHA-256 one.</summary>
    /// <param name="value">The value to test.</param>
    /// <returns>True when the value is a commit id.</returns>
    internal static bool IsObjectId(string? value)
    {
        if (value is null || value.Length is not (40 or 64))
            return false;
        return value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');
    }

    /// <summary>What preparing one pool worktree did.</summary>
    /// <param name="Error">Why the worktree is not ready, or null when it is ready.</param>
    /// <param name="Slot">The prepared slot, or null when <paramref name="Error"/> names a refusal.</param>
    /// <param name="Created">True when this call created the worktree; false when it reused one already there.</param>
    /// <param name="Restored">True when this call ran a restore or a frontend install in the worktree.</param>
    public sealed record Provision(string? Error, WorktreeSlot? Slot, bool Created, bool Restored);

    /// <summary>The slots of one plan reconciled against <c>git worktree list</c>.</summary>
    /// <param name="Slots">Every slot directory and every stale registration under the plan pool, in slot order.</param>
    /// <param name="Error">Why git could not be asked, or null when the list is complete.</param>
    public sealed record SlotList(IReadOnlyList<WorktreeSlot> Slots, string? Error);

    /// <summary>
    ///     Makes <paramref name="slotName"/> of <paramref name="planId"/> ready at <paramref name="integrationOid"/>:
    ///     creates the worktree on first use, or releases its engine overlay and resets it to the commit on reuse. A
    ///     directory git does not register is an orphan of a crash-interrupted removal and is deleted and recreated.
    ///     A first creation, and a reuse whose blueprint or lockfile keys changed, restores the slot.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="slotName">The slot name, such as <c>slot-1</c>.</param>
    /// <param name="integrationOid">The integration commit the worktree must sit at.</param>
    /// <param name="cancellationToken">Cancels the git and restore processes.</param>
    /// <param name="skipFrontend">When true, skips frontend package installation for backend-only slices.</param>
    /// <param name="sliceFiles">Optional repo-relative files owned by the slice; when they resolve to enclosing project files, only those projects are restored.</param>
    /// <returns>The prepared slot, or the refusal when it could not be prepared.</returns>
    public async Task<Provision> EnsureSlotAsync(
        string planId,
        string slotName,
        string integrationOid,
        CancellationToken cancellationToken,
        bool skipFrontend = false,
        IReadOnlyList<string>? sliceFiles = null)
    {
        if (!IsValidPlanId(planId))
            return new Provision($"plan id '{planId}' is not valid", null, false, false);
        if (!TrySlotNumber(slotName, out _))
            return new Provision($"slot name '{slotName}' is not valid; name a slot such as slot-1", null, false, false);
        if (!IsObjectId(integrationOid))
            return new Provision($"integration commit '{integrationOid}' is not a commit id", null, false, false);
        var path = SlotPath(planId, slotName);
        var (error, created, restored) = await EnsureWorktreeAsync(path, integrationOid, slotName, skipFrontend, sliceFiles, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            return new Provision(error, null, created, false);
        return new Provision(null, new WorktreeSlot(slotName, path, Registered: true, Exists: Directory.Exists(path)), created, restored);
    }

    /// <summary>
    ///     Makes the plan's integration worktree exist at <paramref name="integrationOid"/>, creating it on first use or
    ///     resetting it on reuse, with the same restore rule as a numbered slot.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="integrationOid">The integration commit the worktree must sit at.</param>
    /// <param name="cancellationToken">Cancels the git and restore processes.</param>
    /// <returns>The prepared integration worktree, or the refusal when it could not be prepared.</returns>
    public async Task<Provision> EnsureIntegrationAsync(string planId, string integrationOid, CancellationToken cancellationToken)
    {
        if (!IsValidPlanId(planId))
            return new Provision($"plan id '{planId}' is not valid", null, false, false);
        if (!IsObjectId(integrationOid))
            return new Provision($"integration commit '{integrationOid}' is not a commit id", null, false, false);
        var path = IntegrationPath(planId);
        var (error, created, restored) = await EnsureWorktreeAsync(path, integrationOid, IntegrationSlotName, skipFrontend: false, sliceFiles: null, cancellationToken).ConfigureAwait(false);
        if (error is not null)
            return new Provision(error, null, created, false);
        return new Provision(null, new WorktreeSlot(IntegrationSlotName, path, Registered: true, Exists: Directory.Exists(path)), created, restored);
    }

    /// <summary>The plan ids that have a pool folder, in name order; empty when no plan was ever claimed.</summary>
    /// <returns>The plan pool names.</returns>
    public IReadOnlyList<string> ListPlanIds()
    {
        if (!Directory.Exists(PoolBaseDirectory))
            return [];
        return [.. Directory.EnumerateDirectories(PoolBaseDirectory)
            .Select(Path.GetFileName)
            .Where(name => name is not null && IsValidPlanId(name))
            .Select(name => name!)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    ///     Every slot of <paramref name="planId"/> reconciled against <c>git worktree list</c>: the directories on disk
    ///     with whether git registers them, plus registrations whose directory is gone. When git cannot be asked, the
    ///     disk slots are returned unregistered with the failure in <see cref="SlotList.Error"/>; nothing is guessed
    ///     into a removal from that list alone.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="cancellationToken">Cancels the git process.</param>
    /// <returns>The reconciled slots.</returns>
    public async Task<SlotList> ListSlotsAsync(string planId, CancellationToken cancellationToken)
    {
        if (!IsValidPlanId(planId))
            return new SlotList([], $"plan id '{planId}' is not valid");
        var poolRoot = PoolRoot(planId);
        var (registered, error) = await RegisteredWorktreesAsync(cancellationToken).ConfigureAwait(false);
        var byPath = new Dictionary<string, WorktreeSlot>(StringComparer.FromComparison(_root.PathComparison));
        if (Directory.Exists(poolRoot))
        {
            foreach (var directory in Directory.EnumerateDirectories(poolRoot))
            {
                var name = Path.GetFileName(directory);
                if (name is null || (name != IntegrationSlotName && !TrySlotNumber(name, out _)))
                    continue;
                var full = Path.GetFullPath(directory);
                byPath[full] = new WorktreeSlot(name, full, Registered: registered?.Contains(full) ?? false, Exists: true);
            }
        }

        if (registered is not null)
        {
            var prefix = poolRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var path in registered)
            {
                if (byPath.ContainsKey(path) || !path.StartsWith(prefix, _root.PathComparison))
                    continue;
                var name = Path.GetFileName(path);
                if (name is not null)
                    byPath[path] = new WorktreeSlot(name, path, Registered: true, Exists: false);
            }
        }

        var slots = byPath.Values
            .OrderBy(slot => slot.Number ?? int.MaxValue)
            .ThenBy(slot => slot.SlotName, StringComparer.Ordinal)
            .ToList();
        return new SlotList(slots, error);
    }

    /// <summary>Releases one slot: its engine overlay first, then its worktree registration and directory and its restore-state file.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="slotName">The slot name, such as <c>slot-1</c>.</param>
    /// <param name="cancellationToken">Cancels the git process.</param>
    /// <returns>Why the slot remains, or null when it is gone.</returns>
    public async Task<string?> RemoveSlotAsync(string planId, string slotName, CancellationToken cancellationToken)
    {
        if (!IsValidPlanId(planId))
            return $"plan id '{planId}' is not valid";
        if (!TrySlotNumber(slotName, out _))
            return $"slot name '{slotName}' is not valid; name a slot such as slot-1";
        var error = await RemoveWorktreeAsync(SlotPath(planId, slotName), cancellationToken).ConfigureAwait(false);
        DeleteFileQuietly(RestoreStatePath(PoolRoot(planId), slotName));
        return error;
    }

    /// <summary>Releases the plan's integration worktree: its engine overlay first, then its registration, directory and restore-state file.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="cancellationToken">Cancels the git process.</param>
    /// <returns>Why the integration worktree remains, or null when it is gone.</returns>
    public async Task<string?> RemoveIntegrationAsync(string planId, CancellationToken cancellationToken)
    {
        if (!IsValidPlanId(planId))
            return $"plan id '{planId}' is not valid";
        var error = await RemoveWorktreeAsync(IntegrationPath(planId), cancellationToken).ConfigureAwait(false);
        DeleteFileQuietly(RestoreStatePath(PoolRoot(planId), IntegrationSlotName));
        return error;
    }

    /// <summary>
    ///     Removes every slot and the integration worktree of <paramref name="planId"/>, each released overlay-first, then
    ///     every restore-state file and the pool folder itself when empty. Removals continue past a failure so one stuck
    ///     slot never strands the rest; the failures are named together.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="cancellationToken">Cancels the git processes.</param>
    /// <returns>Why part of the pool remains, or null when the pool is gone.</returns>
    public async Task<string?> TeardownPlanAsync(string planId, CancellationToken cancellationToken)
    {
        if (!IsValidPlanId(planId))
            return $"plan id '{planId}' is not valid";
        var errors = new List<string>();
        var (slots, listError) = await ListSlotsAsync(planId, cancellationToken).ConfigureAwait(false);
        if (listError is not null)
            errors.Add(listError);
        foreach (var slot in slots)
        {
            var error = slot.SlotName == IntegrationSlotName
                ? await RemoveIntegrationAsync(planId, cancellationToken).ConfigureAwait(false)
                : await RemoveSlotAsync(planId, slot.SlotName, cancellationToken).ConfigureAwait(false);
            if (error is not null)
                errors.Add($"{slot.SlotName}: {error}");
        }

        var poolRoot = PoolRoot(planId);
        if (Directory.Exists(poolRoot))
        {
            foreach (var stateFile in Directory.EnumerateFiles(poolRoot, "*.restore.json"))
                DeleteFileQuietly(stateFile);
            try
            {
                Directory.Delete(poolRoot, recursive: false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add($"pool folder {poolRoot} was not empty and remains");
            }
        }

        if (await PruneStaleRegistrationsAsync(cancellationToken).ConfigureAwait(false) is { } pruneError)
            errors.Add(pruneError);
        return errors.Count == 0 ? null : string.Join("; ", errors);
    }

    /// <summary>Drops git registrations whose worktree directory is gone (<c>git worktree prune</c>).</summary>
    /// <param name="cancellationToken">Cancels the git process.</param>
    /// <returns>Why the prune failed, or null when it ran.</returns>
    public async Task<string?> PruneStaleRegistrationsAsync(CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(["worktree", "prune"], cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 ? null : $"git worktree prune failed in {_root.Path} ({FirstLine(result.Output)})";
    }

    /// <summary>
    ///     Releases the engine overlay of the worktree at <paramref name="worktreePath"/>: a stop scoped to that worktree,
    ///     which releases the worktree from the shared engine while the engine keeps serving the others. Best effort: a
    ///     worktree no engine serves, and a release that fails, leave the caller to its remove, whose own failure is then
    ///     reported. This runs before every reset and every remove, so no engine holds files the pool is about to change.
    /// </summary>
    /// <param name="worktreePath">The worktree directory to release.</param>
    /// <param name="cancellationToken">Cancels the wait for the engine to release.</param>
    public async Task ReleaseOverlayAsync(string worktreePath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(worktreePath);
        try
        {
            await _releaseOverlay(worktreePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Best effort: the remove that follows reports its own failure when the overlay stayed.
        }
    }

    /// <summary>
    ///     The shared creation and reuse path of <see cref="EnsureSlotAsync"/> and <see cref="EnsureIntegrationAsync"/>:
    ///     reconcile the directory against git's registrations, create or reset it at <paramref name="integrationOid"/>,
    ///     then restore it when it is new or its input keys changed.
    /// </summary>
    /// <param name="worktreePath">The worktree directory to prepare.</param>
    /// <param name="integrationOid">The integration commit the worktree must sit at.</param>
    /// <param name="stateName">The slot name whose restore-state file records the restored keys.</param>
    /// <param name="skipFrontend">When true, skips frontend package installation.</param>
    /// <param name="sliceFiles">Optional slice-owned relative files used to scope .NET restore targets.</param>
    /// <param name="cancellationToken">Cancels the git and restore processes.</param>
    /// <returns>The failure, whether the worktree was created, and whether it was restored.</returns>
    private async Task<(string? Error, bool Created, bool Restored)> EnsureWorktreeAsync(
        string worktreePath,
        string integrationOid,
        string stateName,
        bool skipFrontend,
        IReadOnlyList<string>? sliceFiles,
        CancellationToken cancellationToken)
    {
        worktreePath = RepoRoot.Canonicalize(Path.GetFullPath(worktreePath));
        var poolRoot = Path.GetDirectoryName(worktreePath) ?? PoolBaseDirectory;
        Directory.CreateDirectory(poolRoot);
        var (registered, listError) = await RegisteredWorktreesAsync(cancellationToken).ConfigureAwait(false);
        if (listError is not null)
            return (listError, false, false);

        if (Directory.Exists(worktreePath) && !registered!.Contains(worktreePath))
        {
            // The directory is there but git does not know it: a removal a crash interrupted, or a folder nobody
            // registered. Release any overlay, delete it and let the creation below register a clean worktree.
            await ReleaseOverlayAsync(worktreePath, cancellationToken).ConfigureAwait(false);
            DeleteDirectory(worktreePath);
            _ = await PruneStaleRegistrationsAsync(cancellationToken).ConfigureAwait(false);
        }

        var created = false;
        if (!Directory.Exists(worktreePath))
        {
            var add = await RunGitAsync(["worktree", "add", "--detach", worktreePath, integrationOid], cancellationToken).ConfigureAwait(false);
            if (add.ExitCode != 0)
                return ($"git worktree add for {stateName} failed in {_root.Path} ({FirstLine(add.Output)}); the worktree was not created", false, false);
            created = true;
        }
        else
        {
            // Reuse for a new claim: release the overlay, then reset the tracked files and clean untracked ones.
            // clean -fd omits -x on purpose, so ignored output survives: obj/project.assets.json from the restore,
            // bin/ build output and node_modules/ from the frontend install.
            await ReleaseOverlayAsync(worktreePath, cancellationToken).ConfigureAwait(false);
            var reset = await RunGitAsync(["-C", worktreePath, "reset", "--hard", integrationOid], cancellationToken).ConfigureAwait(false);
            if (reset.ExitCode != 0)
                return ($"git reset --hard {integrationOid} failed in {worktreePath} ({FirstLine(reset.Output)})", false, false);
            var clean = await RunGitAsync(["-C", worktreePath, "clean", "-fd"], cancellationToken).ConfigureAwait(false);
            if (clean.ExitCode != 0)
                return ($"git clean -fd failed in {worktreePath} ({FirstLine(clean.Output)})", false, false);
        }

        var (restoreError, restored) = await RestoreIfNeededAsync(
            poolRoot, stateName, worktreePath, force: created, skipFrontend, sliceFiles, cancellationToken).ConfigureAwait(false);
        if (restoreError is not null)
            return (restoreError, created, false);
        return (null, created, restored);
    }

    /// <summary>
    ///     Removes one worktree: overlay release first, then <c>git worktree remove --force</c>, then, when git refuses
    ///     or leaves the directory, the directory itself and a registration prune.
    /// </summary>
    /// <param name="worktreePath">The worktree directory to remove.</param>
    /// <param name="cancellationToken">Cancels the git process.</param>
    /// <returns>Why the worktree remains, or null when it is gone.</returns>
    private async Task<string?> RemoveWorktreeAsync(string worktreePath, CancellationToken cancellationToken)
    {
        await ReleaseOverlayAsync(worktreePath, cancellationToken).ConfigureAwait(false);
        var remove = await RunGitAsync(["worktree", "remove", "--force", worktreePath], cancellationToken).ConfigureAwait(false);
        if (remove.ExitCode == 0 && Directory.Exists(worktreePath))
            DeleteDirectory(worktreePath);
        if (Directory.Exists(worktreePath))
        {
            DeleteDirectory(worktreePath);
            _ = await PruneStaleRegistrationsAsync(cancellationToken).ConfigureAwait(false);
        }

        return Directory.Exists(worktreePath)
            ? $"worktree at {worktreePath} could not be removed ({FirstLine(remove.Output)}); remove it with `git worktree remove --force {worktreePath}`"
            : null;
    }

    /// <summary>The worktree directories <c>git worktree list</c> registers, or the failure when git cannot be asked.</summary>
    /// <param name="cancellationToken">Cancels the git process.</param>
    /// <returns>The registered paths, or null with the failure.</returns>
    private async Task<(HashSet<string>? Registered, string? Error)> RegisteredWorktreesAsync(CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(["worktree", "list", "--porcelain"], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return (null, $"git worktree list failed in {_root.Path} ({FirstLine(result.Output)})");
        var registered = new HashSet<string>(StringComparer.FromComparison(_root.PathComparison));
        foreach (var line in result.Output.Split('\n'))
        {
            if (!line.StartsWith("worktree ", StringComparison.Ordinal))
                continue;
            var spelled = line["worktree ".Length..].Trim();
            if (spelled.Length >= 2 && spelled[0] == '"' && spelled[^1] == '"')
                spelled = spelled[1..^1];
            try
            {
                registered.Add(RepoRoot.Canonicalize(Path.GetFullPath(spelled)));
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                // A registration git cannot spell as a path is skipped; the slot it names reads as unregistered.
            }
        }

        return (registered, null);
    }

    /// <summary>
    ///     Runs the slot restore when the slot is new (<paramref name="force"/>) or its recorded blueprint or lockfile
    ///     keys no longer match the files on disk, then records the current keys. A failed restore records nothing, so
    ///     the next claim runs it again.
    /// </summary>
    /// <param name="poolRoot">The plan pool folder holding the restore-state file.</param>
    /// <param name="stateName">The slot name.</param>
    /// <param name="slotPath">The worktree directory.</param>
    /// <param name="force">True on first creation, when a leftover state file must not suppress the restore.</param>
    /// <param name="skipFrontend">When true, skips frontend package installation and keeps the stored frontend key.</param>
    /// <param name="sliceFiles">Optional slice-owned relative files used to scope .NET restore targets.</param>
    /// <param name="cancellationToken">Cancels the restore processes.</param>
    /// <returns>The failure, and whether a restore or install actually ran.</returns>
    private async Task<(string? Error, bool Restored)> RestoreIfNeededAsync(
        string poolRoot,
        string stateName,
        string slotPath,
        bool force,
        bool skipFrontend,
        IReadOnlyList<string>? sliceFiles,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(slotPath))
            return (null, false);
        var keys = ComputeRestoreKeys(slotPath);
        var targets = RestoreTargetsOf(slotPath, sliceFiles);
        var effectiveDotnetKey = targets.Count > 0 && sliceFiles is { Count: > 0 }
            ? keys.DotnetKey + "|" + string.Join(";", targets.Select(t => Path.GetRelativePath(slotPath, t).Replace('\\', '/')))
            : keys.DotnetKey;
        var statePath = RestoreStatePath(poolRoot, stateName);
        var stored = ReadRestoreState(statePath);
        var restored = false;
        if ((force || !string.Equals(stored.DotnetKey, effectiveDotnetKey, StringComparison.Ordinal)) && keys.DotnetFileCount > 0)
        {
            if (await RestoreDotnetAsync(slotPath, targets, cancellationToken).ConfigureAwait(false) is { } dotnetError)
                return (dotnetError, false);
            restored = true;
        }

        var recordedFrontendKey = stored.FrontendKey ?? "";
        if (!skipFrontend)
        {
            if ((force || !string.Equals(stored.FrontendKey, keys.FrontendKey, StringComparison.Ordinal)) && keys.FrontendFileCount > 0)
            {
                if (await RestoreFrontendAsync(slotPath, cancellationToken).ConfigureAwait(false) is { } frontendError)
                    return (frontendError, false);
                restored = true;
            }

            recordedFrontendKey = keys.FrontendKey;
        }

        WriteRestoreState(statePath, effectiveDotnetKey, recordedFrontendKey);
        return (null, restored);
    }

    /// <summary>
    ///     Restores the slot's .NET projects: the slice's enclosing project(s) when scoped, else the solution at the
    ///     slot root when one exists, else every project file, with <c>--locked-mode</c> when any project lockfile is present.
    /// </summary>
    /// <param name="slotPath">The worktree directory.</param>
    /// <param name="targets">The resolved project or solution targets to restore.</param>
    /// <param name="cancellationToken">Cancels the restore processes.</param>
    /// <returns>The failure, or null when restored (or nothing needed restoring).</returns>
    private async Task<string?> RestoreDotnetAsync(string slotPath, List<string> targets, CancellationToken cancellationToken)
    {
        LinkLocalNuGetFeeds(slotPath);
        if (targets.Count == 0)
            return null;
        var locked = EnumerateInputFiles(slotPath, name => name.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase)).Count > 0;
        foreach (var target in targets)
        {
            var arguments = new List<string> { "restore", target };
            if (locked)
                arguments.Add("--locked-mode");
            var result = await RunProcessAsync("dotnet", arguments, slotPath, scrubNodeVariables: false, RestoreTimeout, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0 && locked)
            {
                result = await RunProcessAsync("dotnet", ["restore", target], slotPath, scrubNodeVariables: false, RestoreTimeout, cancellationToken).ConfigureAwait(false);
            }

            if (result.ExitCode != 0)
                return $"dotnet restore for {Path.GetRelativePath(slotPath, target)} failed in {slotPath} ({FirstErrorOrLine(result.Output)}); the slot is not restored and the next claim runs it again";
        }

        return null;
    }

    /// <summary>
    ///     Links any relative local NuGet feed folders named in the worktree's <c>nuget.config</c> that exist in the main
    ///     repository (such as gitignored local feeds) but are absent from the worktree checkout.
    /// </summary>
    /// <param name="slotPath">The worktree directory.</param>
    private void LinkLocalNuGetFeeds(string slotPath)
    {
        foreach (var fileName in new[] { "nuget.config", "NuGet.Config", "NuGet.config" })
        {
            var configPath = Path.Combine(slotPath, fileName);
            if (!File.Exists(configPath))
                continue;
            try
            {
                var doc = XDocument.Load(configPath);
                var sources = doc.Root?.Element("packageSources")?.Elements("add");
                if (sources is null)
                    continue;
                foreach (var source in sources)
                {
                    var raw = source.Attribute("value")?.Value?.Trim();
                    if (string.IsNullOrEmpty(raw)
                        || raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        || Path.IsPathRooted(raw))
                        continue;
                    var normalized = raw.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                    var mainFeed = Path.GetFullPath(Path.Combine(_root.Path, normalized));
                    var slotFeed = Path.GetFullPath(Path.Combine(slotPath, normalized));
                    if (!slotFeed.StartsWith(slotPath, _root.PathComparison)
                        || Directory.Exists(slotFeed)
                        || File.Exists(slotFeed)
                        || !Directory.Exists(mainFeed))
                        continue;
                    if (Path.GetDirectoryName(slotFeed) is { Length: > 0 } parent)
                        Directory.CreateDirectory(parent);
                    Directory.CreateSymbolicLink(slotFeed, mainFeed);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                // Ignore malformed config or symlink failures; dotnet restore reports any missing source cleanly.
            }
        }
    }

    /// <summary>The first error line from <paramref name="output"/> when one exists, else its first non-empty line.</summary>
    /// <param name="output">Combined process output.</param>
    /// <returns>One concise diagnostic line.</returns>
    private static string FirstErrorOrLine(string output)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Contains("error ", StringComparison.OrdinalIgnoreCase))
                return line;
        }

        return FirstLine(output);
    }

    /// <summary>
    ///     The restore targets for a slot: when <paramref name="sliceFiles"/> resolves to enclosing project files inside
    ///     <paramref name="slotPath"/>, returns those distinct project files so a single-module slice does not restore an
    ///     entire 100+ project solution; otherwise returns the solution at the slot root or every project file, bounded.
    /// </summary>
    /// <param name="slotPath">The worktree directory.</param>
    /// <param name="sliceFiles">Optional slice-owned relative file paths.</param>
    /// <returns>The restore targets in a deterministic order.</returns>
    private static List<string> RestoreTargetsOf(string slotPath, IReadOnlyList<string>? sliceFiles)
    {
        if (sliceFiles is { Count: > 0 })
        {
            var slotFull = Path.GetFullPath(slotPath);
            var scoped = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var raw in sliceFiles)
            {
                var candidate = Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(Path.Combine(slotFull, raw));
                if (!candidate.StartsWith(slotFull, StringComparison.Ordinal))
                    continue;
                if (IsProjectFileName(Path.GetFileName(candidate)) && File.Exists(candidate))
                {
                    scoped.Add(candidate);
                    continue;
                }

                for (var dir = Path.GetDirectoryName(candidate);
                     dir is not null && dir.StartsWith(slotFull, StringComparison.Ordinal);
                     dir = Path.GetDirectoryName(dir))
                {
                    if (Directory.Exists(dir))
                    {
                        var found = false;
                        foreach (var proj in Directory.EnumerateFiles(dir, "*.*proj", SearchOption.TopDirectoryOnly))
                        {
                            if (!IsProjectFileName(Path.GetFileName(proj)))
                                continue;
                            scoped.Add(Path.GetFullPath(proj));
                            found = true;
                        }

                        if (found)
                            break;
                    }

                    if (string.Equals(dir, slotFull, StringComparison.Ordinal))
                        break;
                }
            }

            if (scoped.Count > 0)
                return [.. scoped.Take(PlanLimits.MaxWorkers)];
        }

        foreach (var pattern in new[] { "*.slnx", "*.sln" })
        {
            var solutions = Directory.EnumerateFiles(slotPath, pattern, SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
                .ToList();
            if (solutions.Count > 0)
                return solutions.Take(1).ToList();
        }

        return [.. EnumerateInputFiles(slotPath, IsProjectFileName)
            .Select(relative => Path.GetFullPath(Path.Combine(slotPath, relative)))
            .Take(PlanLimits.MaxWorkers)];
    }

    /// <summary>
    ///     Installs every frontend package in the slot offline with its package manager's frozen install
    ///     (<c>pnpm install --frozen-lockfile --prefer-offline</c>, <c>npm ci</c>, <c>yarn install --frozen-lockfile</c>,
    ///     <c>bun install --frozen-lockfile</c>), scrubbing the Node variables from the child environment.
    /// </summary>
    /// <param name="slotPath">The worktree directory.</param>
    /// <param name="cancellationToken">Cancels the install processes.</param>
    /// <returns>The failure, or null when installed (or no package named its manager).</returns>
    private async Task<string?> RestoreFrontendAsync(string slotPath, CancellationToken cancellationToken)
    {
        var packages = EnumerateInputFiles(slotPath, name => name.Equals("package.json", StringComparison.OrdinalIgnoreCase));
        foreach (var relative in packages.Take(MaxFrontendPackages))
        {
            var directory = Path.GetDirectoryName(Path.Combine(slotPath, relative)) ?? slotPath;
            var (fileName, arguments) = PackageManagerOf(directory, slotPath) switch
            {
                "pnpm" => ("pnpm", new[] { "install", "--frozen-lockfile", "--prefer-offline" }),
                "npm" => ("npm", File.Exists(Path.Combine(directory, "package-lock.json")) ? new[] { "ci" } : new[] { "install", "--prefer-offline" }),
                "yarn" => ("yarn", new[] { "install", "--frozen-lockfile" }),
                "bun" => ("bun", new[] { "install", "--frozen-lockfile" }),
                _ => (null, Array.Empty<string>()),
            };
            if (fileName is null)
                continue;
            var result = await RunProcessAsync(fileName, arguments, directory, scrubNodeVariables: true, RestoreTimeout, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
                return $"{fileName} install for {relative} failed in {directory} ({FirstLine(result.Output)}); the slot is not restored and the next claim runs it again";
        }

        return null;
    }

    /// <summary>
    ///     The package manager of the package at <paramref name="directory"/>: its manifest <c>packageManager</c>
    ///     declaration when it names one, else the nearest lockfile at or above it up to <paramref name="slotPath"/>.
    /// </summary>
    /// <param name="directory">The package directory.</param>
    /// <param name="slotPath">The worktree directory the search must not climb past.</param>
    /// <returns><c>pnpm</c>, <c>npm</c>, <c>yarn</c>, <c>bun</c> or <c>unknown</c>.</returns>
    private static string PackageManagerOf(string directory, string slotPath)
    {
        try
        {
            var manifest = Path.Combine(directory, "package.json");
            if (File.Exists(manifest))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                if (document.RootElement.TryGetProperty("packageManager", out var declared)
                    && declared.ValueKind == JsonValueKind.String
                    && declared.GetString() is { } text)
                {
                    var name = text.Split('@')[0].Trim().ToLowerInvariant();
                    if (name is "pnpm" or "npm" or "yarn" or "bun")
                        return name;
                }
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // An unreadable manifest names no manager; the lockfile walk below still can.
        }

        for (string? current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.Exists(Path.Combine(current, "pnpm-lock.yaml")))
                return "pnpm";
            if (File.Exists(Path.Combine(current, "package-lock.json")))
                return "npm";
            if (File.Exists(Path.Combine(current, "yarn.lock")))
                return "yarn";
            if (File.Exists(Path.Combine(current, "bun.lockb")) || File.Exists(Path.Combine(current, "bun.lock")))
                return "bun";
            if (string.Equals(Path.GetFullPath(current), Path.GetFullPath(slotPath), StringComparison.Ordinal))
                break;
        }

        return "unknown";
    }

    /// <summary>The restore keys of the worktree at <paramref name="slotPath"/>: one hash over its .NET blueprint inputs and lockfiles, one over its frontend package manifests and lockfiles.</summary>
    /// <param name="slotPath">The worktree directory.</param>
    /// <returns>The .NET key and the frontend key; each is the empty-content hash when no such input exists.</returns>
    internal static (string DotnetKey, string FrontendKey) RestoreKeysOf(string slotPath)
    {
        var keys = ComputeRestoreKeys(slotPath);
        return (keys.DotnetKey, keys.FrontendKey);
    }

    /// <summary>The restore keys of a worktree with the input file counts that decide whether a restore can run at all.</summary>
    /// <param name="slotPath">The worktree directory.</param>
    /// <returns>The two keys and their file counts.</returns>
    private static (string DotnetKey, string FrontendKey, int DotnetFileCount, int FrontendFileCount) ComputeRestoreKeys(string slotPath)
    {
        var dotnetFiles = EnumerateInputFiles(slotPath, IsDotnetInputName);
        var frontendFiles = EnumerateInputFiles(slotPath, IsFrontendInputName);
        return (HashInputFiles(slotPath, dotnetFiles), HashInputFiles(slotPath, frontendFiles), dotnetFiles.Count, frontendFiles.Count);
    }

    /// <summary>True for a file that changes how .NET projects evaluate or restore.</summary>
    /// <param name="name">The file name.</param>
    /// <returns>True for project, props, targets, global-json, nuget-config and lock files.</returns>
    private static bool IsDotnetInputName(string name) =>
        IsProjectFileName(name)
        || name.Equals("global.json", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Directory.Build.targets", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
        || name.Equals("nuget.config", StringComparison.OrdinalIgnoreCase)
        || name.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a project file name.</summary>
    /// <param name="name">The file name.</param>
    /// <returns>True for <c>.csproj</c>, <c>.fsproj</c> and <c>.vbproj</c> names.</returns>
    private static bool IsProjectFileName(string name) =>
        name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a file that changes how a frontend package installs.</summary>
    /// <param name="name">The file name.</param>
    /// <returns>True for package manifests, the pnpm workspace file and lockfiles.</returns>
    private static bool IsFrontendInputName(string name) =>
        name.Equals("package.json", StringComparison.OrdinalIgnoreCase)
        || name.Equals("pnpm-workspace.yaml", StringComparison.OrdinalIgnoreCase)
        || name.Equals("pnpm-lock.yaml", StringComparison.OrdinalIgnoreCase)
        || name.Equals("package-lock.json", StringComparison.OrdinalIgnoreCase)
        || name.Equals("yarn.lock", StringComparison.OrdinalIgnoreCase)
        || name.Equals("bun.lockb", StringComparison.OrdinalIgnoreCase)
        || name.Equals("bun.lock", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     The worktree-relative paths (forward slashes, in name order) of the files under <paramref name="slotPath"/>
    ///     whose file name satisfies <paramref name="namePredicate"/>, skipping output and package folders. The scan is
    ///     bounded so a slot with a huge tree still keys deterministically.
    /// </summary>
    /// <param name="slotPath">The worktree directory.</param>
    /// <param name="namePredicate">Tests a file name.</param>
    /// <returns>The relative paths.</returns>
    private static List<string> EnumerateInputFiles(string slotPath, Func<string, bool> namePredicate)
    {
        var files = new List<string>();
        if (!Directory.Exists(slotPath))
            return files;
        foreach (var file in Directory.EnumerateFiles(slotPath, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(slotPath, file).Replace('\\', '/');
            if (relative.Split('/').Any(segment => SkippedDirectoryNames.Any(skipped => segment.Equals(skipped, StringComparison.OrdinalIgnoreCase))))
                continue;
            if (namePredicate(Path.GetFileName(file)))
                files.Add(relative);
            if (files.Count >= MaxInputFiles)
                break;
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    /// <summary>Hashes the named files of a worktree: each relative path with the SHA-256 of its content, in order.</summary>
    /// <param name="slotPath">The worktree directory.</param>
    /// <param name="relativeFiles">The relative paths to hash.</param>
    /// <returns>The lowercase hex hash; the empty-content hash for no files.</returns>
    private static string HashInputFiles(string slotPath, IReadOnlyList<string> relativeFiles)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var relative in relativeFiles)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(relative + "\n"));
            try
            {
                hash.AppendData(SHA256.HashData(File.ReadAllBytes(Path.Combine(slotPath, relative))));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                hash.AppendData(Encoding.UTF8.GetBytes("<unreadable>"));
            }

            hash.AppendData(Encoding.UTF8.GetBytes("\n"));
        }

        return Convert.ToHexStringLower(hash.GetCurrentHash());
    }

    /// <summary>The restore-state file of one slot, beside its worktree directory so neither a reset nor a clean touches it.</summary>
    /// <param name="poolRoot">The plan pool folder.</param>
    /// <param name="stateName">The slot name.</param>
    /// <returns>The state file path.</returns>
    private static string RestoreStatePath(string poolRoot, string stateName) => Path.Combine(poolRoot, stateName + ".restore.json");

    /// <summary>The keys a slot recorded at its last successful restore; nulls when the file is missing or unreadable.</summary>
    /// <param name="statePath">The restore-state file.</param>
    /// <returns>The stored .NET and frontend keys.</returns>
    private static (string? DotnetKey, string? FrontendKey) ReadRestoreState(string statePath)
    {
        try
        {
            if (!File.Exists(statePath))
                return (null, null);
            using var document = JsonDocument.Parse(File.ReadAllText(statePath));
            var root = document.RootElement;
            var dotnet = root.TryGetProperty("dotnet", out var dotnetProperty) && dotnetProperty.ValueKind == JsonValueKind.String
                ? dotnetProperty.GetString()
                : null;
            var frontend = root.TryGetProperty("frontend", out var frontendProperty) && frontendProperty.ValueKind == JsonValueKind.String
                ? frontendProperty.GetString()
                : null;
            return (dotnet, frontend);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return (null, null);
        }
    }

    /// <summary>Records the keys of a successful restore, atomically (a temporary file renamed over the state file). A state file that cannot be written only costs a restore on the next claim.</summary>
    /// <param name="statePath">The restore-state file.</param>
    /// <param name="dotnetKey">The .NET key just restored.</param>
    /// <param name="frontendKey">The frontend key just restored.</param>
    private static void WriteRestoreState(string statePath, string dotnetKey, string frontendKey)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            var json = new JsonObject { ["dotnet"] = dotnetKey, ["frontend"] = frontendKey };
            var temporary = statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, json.ToJsonString());
            File.Move(temporary, statePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // The next claim restores again; a lost state file never passes as restored.
        }
    }

    /// <summary>Runs git in the repository root with an argument list.</summary>
    /// <param name="arguments">The git arguments.</param>
    /// <param name="cancellationToken">Cancels the process.</param>
    /// <returns>The exit code and captured output.</returns>
    private Task<ProcessResult> RunGitAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        RunProcessAsync("git", arguments, _root.Path, scrubNodeVariables: false, GitTimeout, cancellationToken);

    /// <summary>
    ///     Runs one child process through the runner. The real runner additionally scrubs <c>NODE_OPTIONS</c> and
    ///     <c>NODE_PATH</c> when <paramref name="scrubNodeVariables"/> is set, which a test runner cannot express.
    /// </summary>
    /// <param name="fileName">The program to run.</param>
    /// <param name="arguments">Arguments, passed without shell interpretation.</param>
    /// <param name="workingDirectory">The directory the process runs in.</param>
    /// <param name="scrubNodeVariables">True to strip the Node variables from the child environment.</param>
    /// <param name="inactivityTimeout">How long the process may write no output before it is stopped.</param>
    /// <param name="cancellationToken">Cancels the process.</param>
    /// <returns>The exit code and captured output.</returns>
    private async Task<ProcessResult> RunProcessAsync(
        string fileName, IReadOnlyList<string> arguments, string workingDirectory,
        bool scrubNodeVariables, TimeSpan inactivityTimeout, CancellationToken cancellationToken)
    {
        if (ReferenceEquals(_runner, ProcessRunner.Default))
        {
            return await ProcessRunner.RunAsync(
                fileName, arguments, workingDirectory, inactivityTimeout,
                scrubNodeVariables ? new ProcessLaunchOptions(ScrubNodeVariables: true) : null,
                cancellationToken).ConfigureAwait(false);
        }

        return await _runner.RunAsync(fileName, arguments, workingDirectory, inactivityTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The default overlay release: a <c>fuse stop</c> scoped to the worktree, through the engine stopper.</summary>
    /// <param name="worktreePath">The worktree directory to release.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    private static async Task ReleaseOverlayDefaultAsync(string worktreePath, CancellationToken cancellationToken)
    {
        try
        {
            if (RepoRoot.Find(worktreePath) is { } slotRoot)
                await EngineStopper.StopOrReleaseAsync(slotRoot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // No engine serves the worktree, or it would not release; the caller's remove reports what remains.
        }
    }

    /// <summary>The first line of <paramref name="output"/>, or <c>no output</c> when there is none.</summary>
    /// <param name="output">Captured child output.</param>
    /// <returns>The first line.</returns>
    private static string FirstLine(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no output";

    /// <summary>Deletes a directory tree when it can; a directory that stays is the caller's to report.</summary>
    /// <param name="directory">The directory to delete.</param>
    private static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The caller checks whether the directory remains and reports it.
        }
    }

    /// <summary>Deletes one file when it can.</summary>
    /// <param name="file">The file to delete.</param>
    private static void DeleteFileQuietly(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A restore-state file that remains is overwritten by the next claim or removed with the pool folder.
        }
    }
}
