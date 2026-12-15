using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fuse.Identity;
using Fuse.Paths;
using Fuse.Planning.Model;
namespace Fuse.Planning;

/// <summary>
///     The persistent plan store under <c>LocalState.Repositories/&lt;sharedRepoHash&gt;/plans/&lt;planId&gt;/</c>:
///     an immutable <c>plan.json</c> written once with a flushed atomic rename, and a versioned append-only
///     <c>ledger.jsonl</c> whose every line is flushed to disk (<c>Flush(flushToDisk: true)</c>) before the
///     append answers. A torn final ledger line from a crashed append is ignored on read and truncated before
///     the next append, so replay always ends at the last whole event. Every read-modify-append sequence runs
///     under one semaphore, so claims, releases, verifications, and lands serialize inside the engine; the
///     engine serves one repository at a time, so no second process appends to the same ledger. A claim holds
///     the decided lease of <see cref="SessionId.RegistrationLifetime"/> and the claimant's
///     <c>PID + startTime</c> identity: an expired claim, or one whose process is gone (or whose pid now names
///     a different process), reconciles back to ready; a claim with no recorded pid also reconciles when its
///     worktree is absent from the live worktree list the caller passes when it has one.
/// </summary>
internal sealed partial class PlanLedgerStore : IDisposable
{
    /// <summary>The decided claim lease: the lifetime a session registration holds, with no setting.</summary>
    internal static readonly TimeSpan ClaimLeaseDuration = SessionId.RegistrationLifetime;

    /// <summary>Event kind recorded when a plan is first written.</summary>
    internal const string CompiledKind = "Compiled";

    /// <summary>Event kind recorded when a slice is claimed.</summary>
    internal const string ClaimedKind = "Claimed";

    /// <summary>Event kind recorded when a claim returns its slice to ready.</summary>
    internal const string ReleasedKind = "Released";

    /// <summary>Event kind recorded when a claimed slice verifies clean.</summary>
    internal const string VerifiedKind = "Verified";

    /// <summary>Event kind recorded when verification queues rework for a slice.</summary>
    internal const string ReworkQueuedKind = "ReworkQueued";

    /// <summary>Event kind recorded when verified slices land on the integration ref.</summary>
    internal const string LandedKind = "Landed";

    /// <summary>Event kind recorded when a plan is invalidated as a whole.</summary>
    internal const string InvalidatedKind = "Invalidated";

    /// <summary>Event kind recorded when a plan is torn down.</summary>
    internal const string TornDownKind = "TornDown";

    private readonly string _plansRoot;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Builds a store over <paramref name="plansRoot"/>, the folder holding one folder per plan.</summary>
    /// <param name="plansRoot">The plans root directory.</param>
    /// <param name="clock">The clock stamping events and expiring claims; null reads the UTC clock.</param>
    public PlanLedgerStore(string plansRoot, Func<DateTimeOffset>? clock = null)
    {
        _plansRoot = plansRoot ?? throw new ArgumentNullException(nameof(plansRoot));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>The store for <paramref name="root"/>'s shared state directory, where every worktree of the repository shares its plans.</summary>
    /// <param name="root">The repository.</param>
    /// <returns>The store.</returns>
    public static PlanLedgerStore ForRepo(RepoRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return new PlanLedgerStore(Path.Combine(root.SharedStateDirectory, "plans"));
    }

    /// <summary>The folder holding the plans.</summary>
    public string PlansRoot => _plansRoot;

    /// <summary>
    ///     True when <paramref name="planId"/> is a plan identifier: 1 to 64 lowercase letters, digits, and
    ///     hyphens, starting and ending with a letter or digit.
    /// </summary>
    /// <param name="planId">The candidate identifier.</param>
    /// <returns>True when the identifier is safe as a folder name and readable in a message.</returns>
    public static bool IsValidPlanId(string? planId)
    {
        if (string.IsNullOrEmpty(planId) || planId.Length > 64)
            return false;
        if (!char.IsLetterOrDigit(planId[0]) || !char.IsLetterOrDigit(planId[^1]))
            return false;
        return planId.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
    }

    /// <summary>The directory of one plan.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <returns>The plan directory path.</returns>
    /// <exception cref="ArgumentException">The identifier is not a valid plan id.</exception>
    public string DirectoryFor(string planId)
    {
        if (!IsValidPlanId(planId))
            throw new ArgumentException($"'{planId}' is not a valid plan id: use 1 to 64 lowercase letters, digits, and hyphens", nameof(planId));
        return Path.Combine(_plansRoot, planId);
    }

    /// <summary>The immutable compiled plan file of one plan.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <returns>The <c>plan.json</c> path.</returns>
    private string PlanFile(string planId) => Path.Combine(DirectoryFor(planId), "plan.json");

    /// <summary>The append-only ledger file of one plan.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <returns>The <c>ledger.jsonl</c> path.</returns>
    private string LedgerFile(string planId) => Path.Combine(DirectoryFor(planId), "ledger.jsonl");

    /// <summary>
    ///     Writes <paramref name="plan"/> as the immutable <c>plan.json</c> of its id and records the initial
    ///     <c>Compiled</c> ledger event. Writing the same plan again answers the stored plan unchanged; writing a
    ///     different plan under a used id refuses, because a compiled plan never changes under its claimants.
    /// </summary>
    /// <param name="plan">The compiled plan to persist.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The stored plan.</returns>
    /// <exception cref="InvalidOperationException">A different plan already holds the id.</exception>
    public async Task<CompiledPlan> WriteNewPlanAsync(CompiledPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await WriteNewPlanLockedAsync(plan, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The locked body of <see cref="WriteNewPlanAsync"/>.</summary>
    /// <param name="plan">The compiled plan.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The stored plan.</returns>
    private async Task<CompiledPlan> WriteNewPlanLockedAsync(CompiledPlan plan, CancellationToken cancellationToken)
    {
        var directory = DirectoryFor(plan.PlanId);
        Directory.CreateDirectory(directory);
        var file = PlanFile(plan.PlanId);
        var text = JsonSerializer.Serialize(plan, PlanJson.Default.CompiledPlan);
        if (File.Exists(file))
        {
            var existingText = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            if (string.Equals(existingText.Trim(), text.Trim(), StringComparison.Ordinal))
                return plan;
            throw new InvalidOperationException(
                $"plan '{plan.PlanId}' is already compiled with a different tree hash; tear it down or compile under a new plan id");
        }

        var temporary = file + ".tmp-" + Guid.NewGuid().ToString("N");
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, file);
        await AppendLockedAsync(
            plan.PlanId,
            new PlanLedgerEvent(PlanLedgerEvent.CurrentFormatVersion, 0, CompiledKind, _clock()),
            cancellationToken).ConfigureAwait(false);
        return plan;
    }

    /// <summary>The stored compiled plan of <paramref name="planId"/>, or null when no plan holds that id.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The stored plan, or null.</returns>
    /// <exception cref="InvalidDataException">The stored plan does not read or is another format version.</exception>
    public async Task<CompiledPlan?> ReadPlanAsync(string planId, CancellationToken cancellationToken = default)
    {
        var file = PlanFile(planId);
        if (!File.Exists(file))
            return null;
        var text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        var plan = JsonSerializer.Deserialize(text, PlanJson.Default.CompiledPlan)
            ?? throw new InvalidDataException($"plan '{planId}' does not read");
        if (plan.FormatVersion != PlanLedgerEvent.CurrentFormatVersion)
            throw new InvalidDataException($"plan '{planId}' is format version {plan.FormatVersion}, this build reads version {PlanLedgerEvent.CurrentFormatVersion}");
        return plan;
    }

    /// <summary>
    ///     The ledger events of <paramref name="planId"/> in order. A torn final line - the partial write a
    ///     crash leaves behind - is not an event: the snapshot reports its byte length so the next append can
    ///     truncate it, and replay treats the ledger as ending at the last whole line. Corruption anywhere
    ///     else refuses instead of guessing.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The events, the torn tail length, and the byte length of the whole lines.</returns>
    /// <exception cref="InvalidDataException">A non-final ledger line does not read.</exception>
    public async Task<LedgerSnapshot> ReadLedgerAsync(string planId, CancellationToken cancellationToken = default)
    {
        var file = LedgerFile(planId);
        if (!File.Exists(file))
            return new LedgerSnapshot([], 0, 0);
        var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
        return ParseLedger(planId, bytes);
    }

    /// <summary>Parses whole ledger lines out of <paramref name="bytes"/>, naming a torn final line.</summary>
    /// <param name="planId">The plan identifier, for messages.</param>
    /// <param name="bytes">The ledger file bytes.</param>
    /// <returns>The snapshot.</returns>
    /// <exception cref="InvalidDataException">A non-final line does not read.</exception>
    private static LedgerSnapshot ParseLedger(string planId, byte[] bytes)
    {
        var events = new List<PlanLedgerEvent>();
        var offset = 0;
        var lineNumber = 0;
        while (offset < bytes.Length)
        {
            var newline = Array.IndexOf(bytes, (byte)'\n', offset);
            var end = newline < 0 ? bytes.Length : newline;
            var lineLength = end - offset;
            var isFinalLine = newline < 0 || newline == bytes.Length - 1;
            if (lineLength == 0 && isFinalLine)
            {
                offset = bytes.Length;
                break;
            }

            lineNumber++;
            var line = Encoding.UTF8.GetString(bytes, offset, lineLength).TrimEnd('\r');
            PlanLedgerEvent? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize(line, PlanJson.Default.PlanLedgerEvent);
            }
            catch (JsonException) when (isFinalLine)
            {
                return new LedgerSnapshot(events, bytes.Length - offset, offset);
            }
            catch (JsonException e)
            {
                throw new InvalidDataException($"ledger line {lineNumber} of plan '{planId}' does not read", e);
            }

            if (parsed is null || parsed.FormatVersion != PlanLedgerEvent.CurrentFormatVersion)
            {
                if (isFinalLine)
                    return new LedgerSnapshot(events, bytes.Length - offset, offset);
                throw new InvalidDataException($"ledger line {lineNumber} of plan '{planId}' does not read");
            }

            events.Add(parsed);
            offset = newline < 0 ? bytes.Length : newline + 1;
        }

        return new LedgerSnapshot(events, 0, bytes.Length);
    }

    /// <summary>
    ///     Appends one event with the next sequence number and flushes it to disk before answering. The sequence
    ///     and timestamp are the store's: a caller-built event's own values are replaced.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="template">The event to record, without its sequence number.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The stored event.</returns>
    public async Task<PlanLedgerEvent> AppendAsync(
        string planId,
        PlanLedgerEvent template,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await AppendLockedAsync(planId, template, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The locked body of <see cref="AppendAsync"/>: truncates a torn tail, then appends fsynced.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="template">The event to record.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The stored event.</returns>
    private async Task<PlanLedgerEvent> AppendLockedAsync(
        string planId,
        PlanLedgerEvent template,
        CancellationToken cancellationToken)
    {
        var file = LedgerFile(planId);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var snapshot = File.Exists(file)
            ? ParseLedger(planId, await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false))
            : new LedgerSnapshot([], 0, 0);
        var lastSeq = snapshot.Events.Count == 0 ? 0 : snapshot.Events[^1].Seq;
        var stored = template with
        {
            Seq = lastSeq + 1,
            TimestampUtc = template.TimestampUtc == default ? _clock() : template.TimestampUtc,
        };
        var line = JsonSerializer.Serialize(stored, PlanJson.Default.PlanLedgerEvent);
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        using var stream = new FileStream(
            file,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None,
            4096,
            FileOptions.Asynchronous);
        if (snapshot.TornTailBytes > 0)
            stream.SetLength(snapshot.GoodBytes);
        stream.Seek(snapshot.GoodBytes, SeekOrigin.Begin);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
        return stored;
    }

    /// <summary>
    ///     The plan of <paramref name="planId"/> with its ledger replayed: every slice's materialized state, the
    ///     current integration commit, and whether the plan is torn down. Reconciliation is not applied here;
    ///     a read never writes.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The replay.</returns>
    /// <exception cref="InvalidOperationException">No plan holds the id.</exception>
    /// <exception cref="InvalidDataException">The stored plan or a non-final ledger line does not read.</exception>
    public async Task<PlanReplay> ReplayAsync(string planId, CancellationToken cancellationToken = default)
    {
        var plan = await ReadPlanAsync(planId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"plan '{planId}' has not been compiled");
        var snapshot = await ReadLedgerAsync(planId, cancellationToken).ConfigureAwait(false);
        return Replay(plan, snapshot);
    }

    /// <summary>Replays <paramref name="snapshot"/> over <paramref name="plan"/>.</summary>
    /// <param name="plan">The compiled plan.</param>
    /// <param name="snapshot">The ledger events.</param>
    /// <returns>The replay.</returns>
    private static PlanReplay Replay(CompiledPlan plan, LedgerSnapshot snapshot)
    {
        var states = plan.Slices.ToDictionary(
            slice => slice.SliceId,
            slice => new PlanSliceState(slice.SliceId, "pending"),
            StringComparer.Ordinal);
        var integrationOid = plan.BaseHeadOid;
        var tornDown = false;
        foreach (var ledgerEvent in snapshot.Events)
        {
            switch (ledgerEvent.Kind)
            {
                case CompiledKind:
                    break;
                case ClaimedKind when ledgerEvent.SliceId is { } claimed:
                    if (states.TryGetValue(claimed, out var beforeClaim))
                    {
                        states[claimed] = beforeClaim with
                        {
                            Status = "claimed",
                            SlotName = ledgerEvent.SlotName,
                            WorktreePath = ledgerEvent.WorktreePath,
                            SessionName = ledgerEvent.SessionName,
                            Pid = ledgerEvent.Pid,
                            ProcessStartTicks = ledgerEvent.ProcessStartTicks,
                            ClaimBaseOid = ledgerEvent.ClaimBaseOid,
                            ExpiresUtc = ledgerEvent.ExpiresUtc,
                            ReworkErrors = [],
                            ConflictPartners = [],
                            LandedDeps = [],
                        };
                    }

                    break;
                case ReleasedKind when ledgerEvent.SliceId is { } released:
                    if (states.TryGetValue(released, out var beforeRelease))
                    {
                        states[released] = beforeRelease with
                        {
                            Status = "pending",
                            SlotName = null,
                            WorktreePath = null,
                            SessionName = null,
                            Pid = null,
                            ProcessStartTicks = null,
                            ClaimBaseOid = null,
                            ExpiresUtc = null,
                        };
                    }

                    break;
                case VerifiedKind when ledgerEvent.SliceId is { } verified:
                    if (states.TryGetValue(verified, out var beforeVerify))
                        states[verified] = beforeVerify with { Status = "verified" };
                    break;
                case ReworkQueuedKind when ledgerEvent.SliceId is { } rework:
                    if (states.TryGetValue(rework, out var beforeRework))
                    {
                        states[rework] = beforeRework with
                        {
                            Status = "rework",
                            SlotName = null,
                            WorktreePath = null,
                            SessionName = null,
                            Pid = null,
                            ProcessStartTicks = null,
                            ClaimBaseOid = null,
                            ExpiresUtc = null,
                            ReworkErrors = ledgerEvent.Errors ?? [],
                            ConflictPartners = ledgerEvent.ConflictPartners ?? [],
                            LandedDeps = ledgerEvent.LandedDeps ?? [],
                        };
                    }

                    break;
                case LandedKind:
                    foreach (var landed in ledgerEvent.SliceIds ?? [])
                    {
                        if (states.TryGetValue(landed, out var beforeLand))
                        {
                            states[landed] = beforeLand with
                            {
                                Status = "landed",
                                SlotName = null,
                                WorktreePath = null,
                                SessionName = null,
                                Pid = null,
                                ProcessStartTicks = null,
                                ExpiresUtc = null,
                            };
                        }
                    }

                    if (!string.IsNullOrEmpty(ledgerEvent.NewIntegrationOid))
                        integrationOid = ledgerEvent.NewIntegrationOid;
                    break;
                case InvalidatedKind:
                    foreach (var id in states.Keys.ToArray())
                    {
                        if (states[id].Status != "landed")
                            states[id] = states[id] with { Status = "invalidated" };
                    }

                    break;
                case TornDownKind:
                    tornDown = true;
                    break;
            }
        }

        var lastSeq = snapshot.Events.Count == 0 ? 0 : snapshot.Events[^1].Seq;
        return new PlanReplay(plan, states, integrationOid, tornDown, lastSeq, snapshot.TornTailBytes, snapshot.Events);
    }

    /// <summary>
    ///     Claims the next ready slice of <paramref name="planId"/> under the store lock: stale claims reconcile
    ///     first, then a slice with every dependency landed and no live claim is claimed - rework slices first,
    ///     then by wave, cost descending, and stable key. Repeating a claim with the idempotency key of a claim
    ///     still held answers that same claim without a second event, so a retried claim transaction is safe.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="idempotencyKey">The caller's retry token for this claim transaction.</param>
    /// <param name="slotName">The worktree slot the client prepared, or null for the first free slot.</param>
    /// <param name="worktreePath">The slot's worktree path as the client created it, or null.</param>
    /// <param name="pid">The claiming worker process id, or null for this process.</param>
    /// <param name="processStartTicks">The claiming process start stamp guarding pid reuse, or null.</param>
    /// <param name="liveWorktreePaths">The current <c>git worktree list</c> paths when the caller read them, or null to skip that check.</param>
    /// <param name="cancellationToken">Cancels the claim.</param>
    /// <returns>The claim outcome: the claimed slice, an idempotent replay, or a refusal reason.</returns>
    /// <exception cref="ArgumentException">The idempotency key is empty.</exception>
    public async Task<ClaimOutcome> ClaimNextAsync(
        string planId,
        string idempotencyKey,
        string? slotName,
        string? worktreePath,
        int? pid,
        long? processStartTicks,
        IReadOnlyCollection<string>? liveWorktreePaths = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new ArgumentException("a claim needs an idempotency key", nameof(idempotencyKey));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var replay = await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
            if (replay.TornDown)
                return new ClaimOutcome(false, null, null, false, $"plan '{planId}' is torn down");
            await ReconcileLockedAsync(planId, replay, liveWorktreePaths, cancellationToken).ConfigureAwait(false);
            replay = await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);

            var held = replay.Events.LastOrDefault(ledgerEvent =>
                ledgerEvent.Kind == ClaimedKind && ledgerEvent.IdempotencyKey == idempotencyKey);
            if (held?.SliceId is { } heldSlice
                && replay.States.TryGetValue(heldSlice, out var heldState)
                && heldState.Status == "claimed")
            {
                var heldPlanned = replay.Plan.Slices.First(slice => slice.SliceId == heldSlice);
                return new ClaimOutcome(true, heldState, heldPlanned, true, null);
            }

            if (slotName is not null
                && replay.States.Values.Any(state => state.SlotName == slotName && state.Status is "claimed" or "verified"))
                return new ClaimOutcome(false, null, null, false, $"slot '{slotName}' is already in use in plan '{planId}'");

            var ready = replay.Plan.Slices
                .Where(slice => IsClaimable(replay, slice))
                .OrderByDescending(slice => replay.States[slice.SliceId].Status == "rework")
                .ThenBy(slice => slice.Wave)
                .ThenByDescending(slice => slice.Cost)
                .ThenBy(slice => slice.StableKey, StringComparer.Ordinal)
                .ToArray();
            if (ready.Length == 0)
                return new ClaimOutcome(false, null, null, false, $"no ready slice in plan '{planId}'");

            var chosen = ready[0];
            var resolvedSlot = slotName ?? FirstFreeSlot(replay);
            var identity = pid is { } claimantPid
                ? new ProcessIdentity(claimantPid, processStartTicks)
                : ProcessIdentity.Current();
            var now = _clock();
            var stored = await AppendLockedAsync(
                planId,
                new PlanLedgerEvent(
                    PlanLedgerEvent.CurrentFormatVersion,
                    0,
                    ClaimedKind,
                    now,
                    SliceId: chosen.SliceId,
                    IdempotencyKey: idempotencyKey,
                    SlotName: resolvedSlot,
                    WorktreePath: worktreePath ?? "",
                    SessionName: $"{planId}-{chosen.SliceId}",
                    Pid: identity.Pid,
                    ProcessStartTicks: identity.StartTimeTicks,
                    ClaimBaseOid: replay.IntegrationOid,
                    ExpiresUtc: now + ClaimLeaseDuration),
                cancellationToken).ConfigureAwait(false);
            var updated = await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
            return new ClaimOutcome(true, updated.States[chosen.SliceId], chosen, false, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>True when <paramref name="slice"/> may be claimed from <paramref name="replay"/>: pending or rework with every dependency landed.</summary>
    /// <param name="replay">The replayed plan.</param>
    /// <param name="slice">The planned slice.</param>
    /// <returns>True when the slice is claimable.</returns>
    internal static bool IsClaimable(PlanReplay replay, PlannedSlice slice)
    {
        var state = replay.States[slice.SliceId];
        return state.Status is "pending" or "rework" && DependenciesLanded(replay, slice);
    }

    /// <summary>True when every dependency of <paramref name="slice"/> is landed in <paramref name="replay"/>.</summary>
    /// <param name="replay">The replayed plan.</param>
    /// <param name="slice">The planned slice.</param>
    /// <returns>True when all upstream slices landed.</returns>
    internal static bool DependenciesLanded(PlanReplay replay, PlannedSlice slice) =>
        slice.Dependencies.All(dependency =>
            replay.States.TryGetValue(dependency, out var upstream) && upstream.Status == "landed");

    /// <summary>The first slot name no claimed or verified slice holds, as <c>slot-1</c> upward.</summary>
    /// <param name="replay">The replayed plan.</param>
    /// <returns>The slot name.</returns>
    private static string FirstFreeSlot(PlanReplay replay)
    {
        var used = replay.States.Values
            .Where(state => state.Status is "claimed" or "verified")
            .Select(state => state.SlotName)
            .ToHashSet(StringComparer.Ordinal);
        for (var n = 1; ; n++)
        {
            var candidate = $"slot-{n}";
            if (!used.Contains(candidate))
                return candidate;
        }
    }

    /// <summary>
    ///     Releases every stale claim back to ready with a <c>Released</c> event: expired leases, claims whose
    ///     process is gone, and claims with no recorded pid whose worktree no longer exists when the caller
    ///     passed the live worktree list.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="liveWorktreePaths">The live worktree paths, or null to skip that check.</param>
    /// <param name="cancellationToken">Cancels the reconciliation.</param>
    /// <returns>The replay after reconciliation.</returns>
    public async Task<PlanReplay> ReconcileAsync(
        string planId,
        IReadOnlyCollection<string>? liveWorktreePaths = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var replay = await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
            await ReconcileLockedAsync(planId, replay, liveWorktreePaths, cancellationToken).ConfigureAwait(false);
            return await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The locked reconciliation: one <c>Released</c> event per stale claim.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="replay">The replay to reconcile.</param>
    /// <param name="liveWorktreePaths">The live worktree paths, or null.</param>
    /// <param name="cancellationToken">Cancels the appends.</param>
    private async Task ReconcileLockedAsync(
        string planId,
        PlanReplay replay,
        IReadOnlyCollection<string>? liveWorktreePaths,
        CancellationToken cancellationToken)
    {
        var now = _clock();
        foreach (var state in replay.States.Values.Where(state => state.Status == "claimed").OrderBy(state => state.SliceId, StringComparer.Ordinal))
        {
            var reason = StaleReason(state, now, liveWorktreePaths);
            if (reason is null)
                continue;
            await AppendLockedAsync(
                planId,
                new PlanLedgerEvent(
                    PlanLedgerEvent.CurrentFormatVersion,
                    0,
                    ReleasedKind,
                    now,
                    SliceId: state.SliceId,
                    Reason: reason),
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Why <paramref name="state"/>'s claim is stale, or null when it still holds. An expired lease and a
    ///     dead or reused claimant pid stale a claim on their own. A missing worktree corroborates a claim with
    ///     no live pid behind it, but never releases a live claimant on a path spelling alone.
    /// </summary>
    /// <param name="state">The claimed slice state.</param>
    /// <param name="now">The current time.</param>
    /// <param name="liveWorktreePaths">The live worktree paths, or null to skip that check.</param>
    /// <returns>The release reason, or null.</returns>
    private static string? StaleReason(PlanSliceState state, DateTimeOffset now, IReadOnlyCollection<string>? liveWorktreePaths)
    {
        if (state.ExpiresUtc is { } expires && now >= expires)
            return "claim expired";
        if (state.Pid is { } pid)
            return ProcessIdentity.IsAlive(new ProcessIdentity(pid, state.ProcessStartTicks))
                ? null
                : "claimant process exited";
        if (!string.IsNullOrEmpty(state.WorktreePath)
            && liveWorktreePaths is { Count: > 0 }
            && !liveWorktreePaths.Any(path => SameWorktree(path, state.WorktreePath)))
            return "claimed worktree no longer exists";
        return null;
    }

    /// <summary>True when two worktree paths name the same directory under the filesystem comparison.</summary>
    /// <param name="first">One path.</param>
    /// <param name="second">The other path.</param>
    /// <returns>True when they agree.</returns>
    private static bool SameWorktree(string first, string second) =>
        string.Equals(
            first.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            second.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            RepoPath.Comparison);

    /// <summary>Releases a claimed slice back to ready.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="sliceId">The slice to release.</param>
    /// <param name="reason">Why the slice is released.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The replay after the release.</returns>
    /// <exception cref="InvalidOperationException">The slice is unknown, not claimed, or the plan is torn down.</exception>
    public async Task<PlanReplay> ReleaseAsync(
        string planId,
        string sliceId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var replay = await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
            RefuseIfTornDown(replay);
            var state = StateOf(replay, sliceId);
            if (state.Status != "claimed")
                throw new InvalidOperationException($"slice '{sliceId}' in plan '{planId}' is {state.Status}, not claimed");
            await AppendLockedAsync(
                planId,
                new PlanLedgerEvent(
                    PlanLedgerEvent.CurrentFormatVersion,
                    0,
                    ReleasedKind,
                    _clock(),
                    SliceId: sliceId,
                    Reason: string.IsNullOrWhiteSpace(reason) ? "released by the claimant" : reason),
                cancellationToken).ConfigureAwait(false);
            return await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     Records a verification outcome for a claimed slice: <c>Verified</c> when it passes, otherwise
    ///     <c>ReworkQueued</c> carrying the errors, conflict partners, and landed dependencies the rework needs.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="sliceId">The slice verified.</param>
    /// <param name="passed">True when verification passed.</param>
    /// <param name="errors">Diagnostic lines when it failed.</param>
    /// <param name="conflictPartners">Conflicting slice ids when it failed.</param>
    /// <param name="landedDeps">Upstream slice ids already landed when it failed.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The replay after the outcome.</returns>
    /// <exception cref="InvalidOperationException">The slice is unknown, not claimed, or the plan is torn down.</exception>
    public async Task<PlanReplay> RecordVerifyAsync(
        string planId,
        string sliceId,
        bool passed,
        IReadOnlyList<string>? errors = null,
        IReadOnlyList<string>? conflictPartners = null,
        IReadOnlyList<string>? landedDeps = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var replay = await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
            RefuseIfTornDown(replay);
            var state = StateOf(replay, sliceId);
            if (state.Status != "claimed")
                throw new InvalidOperationException($"slice '{sliceId}' in plan '{planId}' is {state.Status}, not claimed");
            await AppendLockedAsync(
                planId,
                passed
                    ? new PlanLedgerEvent(
                        PlanLedgerEvent.CurrentFormatVersion,
                        0,
                        VerifiedKind,
                        _clock(),
                        SliceId: sliceId)
                    : new PlanLedgerEvent(
                        PlanLedgerEvent.CurrentFormatVersion,
                        0,
                        ReworkQueuedKind,
                        _clock(),
                        SliceId: sliceId,
                        Errors: errors ?? [],
                        ConflictPartners: conflictPartners ?? [],
                        LandedDeps: landedDeps ?? []),
                cancellationToken).ConfigureAwait(false);
            return await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     Records a landed green subset: every named slice must be verified, and the new integration commit
    ///     becomes the base downstream slices claim from.
    /// </summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="sliceIds">The verified slices landing together.</param>
    /// <param name="newIntegrationOid">The new commit on the integration ref.</param>
    /// <param name="subsetLabel">The subset label, for example <c>greedy-green</c>.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The replay after the land.</returns>
    /// <exception cref="InvalidOperationException">A slice is unknown or unverified, the subset is empty, or the plan is torn down.</exception>
    public async Task<PlanReplay> LandAsync(
        string planId,
        IReadOnlyList<string> sliceIds,
        string newIntegrationOid,
        string? subsetLabel = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sliceIds);
        if (string.IsNullOrWhiteSpace(newIntegrationOid))
            throw new InvalidOperationException("a land needs the new integration commit oid");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var replay = await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
            RefuseIfTornDown(replay);
            var distinct = sliceIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
            if (distinct.Length == 0)
                throw new InvalidOperationException("a land needs at least one slice id");
            foreach (var sliceId in distinct)
            {
                var state = StateOf(replay, sliceId);
                if (state.Status != "verified")
                    throw new InvalidOperationException($"slice '{sliceId}' in plan '{planId}' is {state.Status}, not verified");
            }

            await AppendLockedAsync(
                planId,
                new PlanLedgerEvent(
                    PlanLedgerEvent.CurrentFormatVersion,
                    0,
                    LandedKind,
                    _clock(),
                    SliceIds: distinct,
                    NewIntegrationOid: newIntegrationOid,
                    SubsetLabel: string.IsNullOrWhiteSpace(subsetLabel) ? "greedy-green" : subsetLabel),
                cancellationToken).ConfigureAwait(false);
            return await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Marks a plan torn down. Tearing down a torn-down plan answers its replay unchanged.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="reason">Why the plan is torn down.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The replay after teardown.</returns>
    public async Task<PlanReplay> TeardownAsync(
        string planId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var replay = await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
            if (replay.TornDown)
                return replay;
            await AppendLockedAsync(
                planId,
                new PlanLedgerEvent(
                    PlanLedgerEvent.CurrentFormatVersion,
                    0,
                    TornDownKind,
                    _clock(),
                    Reason: string.IsNullOrWhiteSpace(reason) ? "torn down" : reason),
                cancellationToken).ConfigureAwait(false);
            return await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Invalidates every unlanded slice of a plan as a whole.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="reason">Why the plan is invalidated.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The replay after invalidation.</returns>
    /// <exception cref="InvalidOperationException">The plan is torn down.</exception>
    public async Task<PlanReplay> InvalidateAsync(
        string planId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var replay = await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
            RefuseIfTornDown(replay);
            await AppendLockedAsync(
                planId,
                new PlanLedgerEvent(
                    PlanLedgerEvent.CurrentFormatVersion,
                    0,
                    InvalidatedKind,
                    _clock(),
                    Reason: string.IsNullOrWhiteSpace(reason) ? "invalidated" : reason),
                cancellationToken).ConfigureAwait(false);
            return await ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The state of one slice, refusing an id the plan does not carry.</summary>
    /// <param name="replay">The replayed plan.</param>
    /// <param name="sliceId">The slice identifier.</param>
    /// <returns>The slice state.</returns>
    /// <exception cref="InvalidOperationException">The slice is not in the plan.</exception>
    private static PlanSliceState StateOf(PlanReplay replay, string sliceId) =>
        replay.States.TryGetValue(sliceId ?? "", out var state)
            ? state
            : throw new InvalidOperationException($"plan '{replay.Plan.PlanId}' has no slice '{sliceId}'");

    /// <summary>Refuses a mutation of a torn-down plan.</summary>
    /// <param name="replay">The replayed plan.</param>
    /// <exception cref="InvalidOperationException">The plan is torn down.</exception>
    private static void RefuseIfTornDown(PlanReplay replay)
    {
        if (replay.TornDown)
            throw new InvalidOperationException($"plan '{replay.Plan.PlanId}' is torn down");
    }

    /// <summary>One ledger read: the whole events, the torn final-line byte count, and the whole-lines byte length.</summary>
    /// <param name="Events">The events that read whole.</param>
    /// <param name="TornTailBytes">Bytes of a torn final line the next append truncates.</param>
    /// <param name="GoodBytes">Bytes covered by whole lines.</param>
    internal sealed record LedgerSnapshot(
        IReadOnlyList<PlanLedgerEvent> Events,
        long TornTailBytes,
        long GoodBytes);

    /// <summary>One plan with its ledger replayed.</summary>
    /// <param name="Plan">The compiled plan.</param>
    /// <param name="States">Every slice's materialized state by slice id.</param>
    /// <param name="IntegrationOid">The current integration commit.</param>
    /// <param name="TornDown">True when a teardown event landed.</param>
    /// <param name="LastSeq">The last event sequence number, or 0.</param>
    /// <param name="TornTailBytes">Bytes of a torn final ledger line.</param>
    /// <param name="Events">The replayed events in order.</param>
    internal sealed record PlanReplay(
        CompiledPlan Plan,
        IReadOnlyDictionary<string, PlanSliceState> States,
        string IntegrationOid,
        bool TornDown,
        long LastSeq,
        long TornTailBytes,
        IReadOnlyList<PlanLedgerEvent> Events);

    /// <summary>One claim attempt's answer: the held state and slice, or the refusal reason.</summary>
    /// <param name="Claimed">True when a slice is held.</param>
    /// <param name="State">The held slice state.</param>
    /// <param name="Slice">The held planned slice.</param>
    /// <param name="IdempotentReplay">True when the idempotency key replayed an earlier claim.</param>
    /// <param name="RefusalReason">Why no slice was claimed, when refused.</param>
    internal sealed record ClaimOutcome(
        bool Claimed,
        PlanSliceState? State,
        PlannedSlice? Slice,
        bool IdempotentReplay,
        string? RefusalReason);

    /// <summary>Releases the store lock.</summary>
    public void Dispose() => _gate.Dispose();

    /// <summary>Source-generated serialization for the stored plan and its ledger events.</summary>
    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(CompiledPlan))]
    [JsonSerializable(typeof(PlannedSlice))]
    [JsonSerializable(typeof(PlannedSlice[]))]
    [JsonSerializable(typeof(IReadOnlyList<PlannedSlice>))]
    [JsonSerializable(typeof(CutEdge))]
    [JsonSerializable(typeof(CutEdge[]))]
    [JsonSerializable(typeof(IReadOnlyList<CutEdge>))]
    [JsonSerializable(typeof(IReadOnlyList<string>))]
    [JsonSerializable(typeof(string[]))]
    [JsonSerializable(typeof(PlanLedgerEvent))]
    [JsonSerializable(typeof(PlanLedgerEvent[]))]
    private sealed partial class PlanJson : JsonSerializerContext
    {
    }
}

