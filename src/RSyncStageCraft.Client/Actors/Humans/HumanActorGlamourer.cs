using System.Text;
using System.Text.Json;
using RSyncStageCraft.Core.Diagnostics;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// HV-3's whole Glamourer surface (the pinned Glamourer.Api 2.8.2
/// subscribers), by object index only. There is no by-name call, no
/// <c>DeletePlayerState</c>, no <c>UnlockAll</c>, no design application and
/// no event subscription. The only lock is the HV-5 entry's own, made by the
/// apply with this spawn's key. Every call is made on the game thread. A
/// provider that does not answer throws; the stage treats every throw after an apply was
/// requested as an uncertain state. The only implementation is the plugin's
/// HV-3 adapter.
/// </summary>
public interface IHumanActorGlamourer
{
    /// <summary><c>Glamourer.ApiVersion.V2</c>, or null.</summary>
    (int Major, int Minor)? ApiVersion { get; }

    /// <summary>The installed, loaded Glamourer plugin's version (read only), or null.</summary>
    string? GlamourerVersion { get; }

    /// <summary>The installed, loaded Penumbra plugin's version (read only), or null.</summary>
    string? PenumbraVersion { get; }

    /// <summary>Changes whenever any plugin loads or unloads.</summary>
    long Generation { get; }

    /// <summary><c>Glamourer.UnlockState(index, key)</c>: the answer code.</summary>
    int UnlockState(int objectIndex, uint key);

    /// <summary><c>Glamourer.ApplyState(base64, index, key, flags)</c>: the answer code.</summary>
    int ApplyState(string base64State, int objectIndex, uint key, ulong flags);

    /// <summary><c>Glamourer.GetState(index, key)</c>: the code, and each armour or accessory slot's item id (null when unanswered).</summary>
    (int Code, IReadOnlyDictionary<string, ulong>? Items) GetState(int objectIndex, uint key);

    /// <summary>
    /// The same <c>Glamourer.GetState(index, key)</c> read, as the
    /// whole state's compact JSON text (null unless Success), for the readback
    /// against a catalogue entry's stored reference. Read only.
    /// </summary>
    (int Code, string? Json) GetStateJson(int objectIndex, uint key);

    /// <summary><c>Glamourer.RevertState(index, key, flags)</c>: the answer code.</summary>
    int RevertState(int objectIndex, uint key, ulong flags);

    /// <summary><c>Glamourer.CanUnlock(index, key)</c>.</summary>
    (int Code, bool IsLocked, bool CanUnlock) CanUnlock(int objectIndex, uint key);
}

public enum HumanGlamourerState
{
    None,

    Applied,

    /// <summary>An apply was requested and its outcome is not known: a state may exist.</summary>
    Uncertain,

    /// <summary>Reverted by index and read back as not locked: the reported residue of a clean run.</summary>
    Reverted,

    /// <summary>Applied or uncertain, then left without a revert (ownership, a changed provider, or a failed revert).</summary>
    Left,
}

/// <summary>
/// One Glamourer state for HV-2's actor, equipment only,
/// by object index only. Called by <see cref="HumanActorBaseline"/> only.
/// <list type="number">
/// <item>The gate: Glamourer API (1, ≥8), Glamourer exactly 1.7.1.3 and
/// Penumbra exactly 1.7.2.1, the builds whose source this stage was checked
/// against; the plugin generation is recorded.</item>
/// <item>The early probe, before HV-2 adds its mod: <c>UnlockState</c> must
/// answer NothingDone (no state for the actor's identity). It changes nothing:
/// the key is this spawn's, and no state exists yet that it could lock or
/// unlock.</item>
/// <item>After HV-2 has shown the actor: the probe again, then
/// <c>ApplyState</c> (flags 0x02: equipment only, no lock, no Once), then
/// <c>GetState</c>, back to back. RSC makes no other call between them and
/// subscribes to nothing, so no RSC code runs in between; Glamourer's own
/// events and other plugins' handlers run inside these calls, and their effect
/// is caught by the readback.</item>
/// <item>Cleanup, before the Penumbra release: <c>RevertState</c> (0x02) and
/// <c>CanUnlock</c>. The reverted state is left in Glamourer's memory, unlocked
/// and with its equipment sources back to the game's; it is never deleted.</item>
/// </list>
/// Any state that is applied, uncertain or left is reported as a cleanup
/// failure, never a clean pass. Nothing here deletes, unlocks by name or
/// reloads anything.
/// <para>With
/// <see cref="Entry"/> set, the apply sends the entry's stored state with its
/// flags (Equipment and Customization), and the readback compares the
/// actor's whole state, every top-level component, with the entry's stored
/// reference; the revert uses the same flags. Without it, HV-3 and HV-4 are
/// unchanged.</para>
/// <para>Actor-state lock (entries only): the apply adds
/// <see cref="Lock"/> to the entry's stored flags (sent as 0x0E; the stored
/// flags stay 0x06), so the state is held by Glamourer's cooperative state
/// lock under this spawn's key while RSC owns the actor. It is not a security
/// boundary. After the readback, and after any reread, the lock is confirmed
/// with <c>CanUnlock</c> under the key (locked, can unlock) and under key 0
/// (locked, cannot unlock); a missing lock halts the actor, with no polling and
/// no repair. The cleanup is unchanged: <c>RevertState</c> with the key and
/// 0x06, which Glamourer 1.7.1.3 unlocks before restoring, then the
/// not-locked check. There is no separate unlock call, no retry and no forced
/// unlock. The apply, and each provider call these steps add, is preceded by
/// a fresh ownership check (the <c>owner</c> callback), and a lost actor gets
/// no further call; the baseline checks ownership again after the cleanup
/// returns. RSC does not log its per-spawn key; Glamourer's own
/// diagnostic logging may.</para>
/// </summary>
public sealed class HumanActorGlamourerStage
{
    public const int RequiredApiMajor = 1;
    public const int MinimumApiMinor = 8;
    public const string RequiredGlamourerVersion = "1.7.1.3";
    public const string RequiredPenumbraVersion = "1.7.2.1";

    /// <summary><c>ApplyFlag.Equipment</c> alone, for the apply and the revert.</summary>
    public const ulong EquipmentOnly = 0x02;

    /// <summary><c>ApplyFlag.Equipment | ApplyFlag.Customization</c>, as stored: no lock and no Once.</summary>
    public const ulong EquipmentAndCustomization = 0x06;

    /// <summary>
    /// <c>ApplyFlag.Lock</c> (Glamourer.Api 2.8.2): added by the entry apply only,
    /// never stored and never sent with the revert.
    /// </summary>
    public const ulong Lock = 0x08;

    public const int Success = 0;
    public const int NothingDone = 1;
    public const int ActorNotFound = 2;
    public const int ActorNotHuman = 3;
    public const int InvalidKey = 6;
    public const int InvalidState = 7;

    /// <summary>
    /// The armour and accessory slots, each set to Glamourer's "Nothing" item:
    /// <c>uint.MaxValue − 128 − slot.ToSlot()</c>, where <c>ToSlot</c> maps the
    /// left ring to the right ring, so both rings share one id.
    /// </summary>
    public static readonly IReadOnlyList<(string Slot, ulong ItemId)> Slots =
    [
        ("Head", uint.MaxValue - 128u - 3u),
        ("Body", uint.MaxValue - 128u - 4u),
        ("Hands", uint.MaxValue - 128u - 5u),
        ("Legs", uint.MaxValue - 128u - 7u),
        ("Feet", uint.MaxValue - 128u - 8u),
        ("Ears", uint.MaxValue - 128u - 9u),
        ("Neck", uint.MaxValue - 128u - 10u),
        ("Wrists", uint.MaxValue - 128u - 11u),
        ("RFinger", uint.MaxValue - 128u - 12u),
        ("LFinger", uint.MaxValue - 128u - 12u),
    ];

    /// <summary>The fixed synthetic design: JSON text (a DesignBase: no Identifier), base64-encoded as UTF-8.</summary>
    public static string PayloadJson { get; } = BuildJson();

    public static string Payload { get; } = Convert.ToBase64String(Encoding.UTF8.GetBytes(PayloadJson));

    private readonly IHumanActorGlamourer glamourer;
    private readonly Action<string> log;
    private readonly string prefix;
    private long generation = long.MinValue;
    private uint key;
    private bool busy;

    public HumanActorGlamourerStage(IHumanActorGlamourer glamourer, Action<string> log, string prefix)
    {
        this.glamourer = glamourer ?? throw new ArgumentNullException(nameof(glamourer));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
    }

    /// <summary>Test seam: where the per-spawn key comes from (production: <see cref="HumanPuppetKey.Create()"/>).</summary>
    internal Func<uint> KeySource { get; set; } = HumanPuppetKey.Create;

    /// <summary>
    /// The catalogue entry's state, flags and readback reference,
    /// set by <see cref="UseEntry"/> before a spawn; null for HV-3 and HV-4.
    /// Read only by <see cref="Apply"/> and the cleanup.
    /// </summary>
    public HumanGlamourerPayload? Entry { get; private set; }

    /// <summary>
    /// Sets <see cref="Entry"/> for the next spawn. Refused (with the
    /// reason) unless nothing is applied: the cleanup must use the flags the
    /// state was applied with.
    /// </summary>
    public string? UseEntry(HumanGlamourerPayload? entry)
    {
        if (busy)
            return "glamourer: the stage is in a Glamourer call";
        if (State is not (HumanGlamourerState.None or HumanGlamourerState.Reverted))
            return $"glamourer: the last spawn's state is {State}, not cleaned up";
        // The readback's applied scope is verified for 0x06 only (see HumanGlamourerComparison).
        if (entry is not null && entry.Flags != EquipmentAndCustomization)
            return $"glamourer: an entry is applied with flags 0x{EquipmentAndCustomization:X2} only, not 0x{entry.Flags:X2}";
        Entry = entry;
        return null;
    }

    /// <summary>The flags of the state applied or to be applied (and so of the cleanup).</summary>
    private ulong Flags => Entry?.Flags ?? EquipmentOnly;

    public HumanGlamourerState State { get; private set; }

    /// <summary>States this load reverted and read back as not locked: the accepted residue, one per clean spawn.</summary>
    public int RevertedStates { get; private set; }

    /// <summary>Cleanup problems: any state applied, uncertain or left, and every failed revert or lock check.</summary>
    public int CleanupFailures { get; private set; }

    /// <summary>
    /// The early probe (step 2), after the actor's Penumbra parent reads −1 and
    /// before any temporary mod: null when no Glamourer state exists for the
    /// actor's identity. <paramref name="unowned"/> is the baseline's checks
    /// (null while the actor is provably RSC's and alone with its name).
    /// </summary>
    public string? EarlyProbe(int objectIndex, string? unowned)
    {
        if (Enter() is { } reentered)
            return "glamourer: " + reentered;
        try
        {
            if (unowned is not null)
                return "glamourer: " + unowned;
            // A new spawn: only after nothing was applied or the last state was cleanly reverted.
            if (State is not (HumanGlamourerState.None or HumanGlamourerState.Reverted))
                return $"glamourer: the last spawn's state is {State}, not cleaned up";
            State = HumanGlamourerState.None;
            key = 0;
            if (Gate() is { } refused)
                return refused;
            var next = KeySource();
            if (!HumanPuppetKey.IsPermitted(next))
                return "glamourer: the key source returned a reserved key";
            key = next;
            return Probe(objectIndex, "before the Penumbra mod");
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>
    /// Once, when the first human draw object of an actor whose
    /// collection was assigned before its first draw appears: the probe again,
    /// with the key the early probe drew and against the plugin generation its
    /// gate recorded. Nothing is gated, keyed or reset again, so an early probe
    /// is required first and nothing may be applied yet. Null when no
    /// Glamourer state exists for the actor's identity.
    /// </summary>
    public string? ProbeAfterFirstDraw(int objectIndex, string? unowned)
    {
        if (Enter() is { } reentered)
            return "glamourer: " + reentered;
        try
        {
            if (unowned is not null)
                return "glamourer: " + unowned;
            if (State != HumanGlamourerState.None || key == 0)
                return "glamourer: the probe after the first draw is not in order";
            if (Changed() is { } changed)
                return "glamourer: " + changed;
            return Probe(objectIndex, "after the first draw");
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>
    /// Step 3: null when applied and read back (and, for an entry, locked);
    /// otherwise why not (the state is then None, Uncertain or Applied).
    /// <paramref name="owner"/> is the baseline's checks, made again before
    /// each provider call after the apply; null makes no fresh check.
    /// </summary>
    public string? Apply(int objectIndex, string? unowned, Func<string?>? owner = null)
    {
        if (Enter() is { } reentered)
            return "glamourer: " + reentered;
        try
        {
            if (State != HumanGlamourerState.None || key == 0)
                return "glamourer: the apply is not in order";
            if (unowned is not null)
                return "glamourer: " + unowned;
            if (Changed() is { } changed)
                return changed;
            if (Probe(objectIndex, "before the apply") is { } probe)
                return probe;
            // For saved entries, the object may have changed inside the probe; nothing is applied then.
            if (Entry is not null && Fresh(owner) is { } lostAtProbe)
                return $"glamourer: {lostAtProbe} (after the probe before the apply); no apply was made";

            // From here a state may exist until the answer proves otherwise.
            State = HumanGlamourerState.Uncertain;
            int answer;
            try
            {
                // The entry's state is locked with this spawn's key; the stored flags are not changed.
                answer = Entry is { } locking
                    ? glamourer.ApplyState(locking.State, objectIndex, key, locking.Flags | Lock)
                    : glamourer.ApplyState(Payload, objectIndex, key, Flags);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return $"glamourer: the apply did not answer ({exception.GetType().Name}); a state may exist";
            }
            switch (answer)
            {
                case Success:
                    break;
                case InvalidState or ActorNotFound:
                    // Both answers come before Glamourer finds or creates the state.
                    State = HumanGlamourerState.None;
                    return $"glamourer: the apply was refused ({Describe(answer)}); no state was created";
                default:
                    // ActorNotHuman comes after the state was created; InvalidKey means a state appeared
                    // since the probe; anything else is unknown. The state stays uncertain.
                    return $"glamourer: the apply answered {Describe(answer)}; a state may exist";
            }

            if (Entry is { } entry)
            {
                if (Fresh(owner) is { } lostAfterApply)
                    return $"glamourer: {lostAfterApply} (after the apply); the state is uncertain and may be locked";
                return EntryReadback(objectIndex, entry, owner);
            }
            (int Code, IReadOnlyDictionary<string, ulong>? Items) read;
            try
            {
                read = glamourer.GetState(objectIndex, key);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return $"glamourer: the readback did not answer ({exception.GetType().Name}); the state is uncertain";
            }
            if (read.Code != Success || read.Items is null)
                return $"glamourer: the readback answered {Describe(read.Code)}; the state is uncertain";
            var matching = Slots.Count(slot => read.Items.TryGetValue(slot.Slot, out var item) && item == slot.ItemId);
            if (matching != Slots.Count)
                return $"glamourer: the readback matched {matching} of {Slots.Count} slot(s); the state is uncertain";
            State = HumanGlamourerState.Applied;
            log.Routine(prefix + $"glamourer: API {glamourer.ApiVersion?.Major}.{glamourer.ApiVersion?.Minor}, Glamourer {RequiredGlamourerVersion}, " +
                $"Penumbra {RequiredPenumbraVersion}; parent -1; probe: no state (twice); apply Success (equipment only, unlocked); " +
                $"readback {matching} of {Slots.Count} slot(s).");
            return null;
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>
    /// After a redraw seen while the actor was visible, the
    /// entry's state is read back again and compared with the stored reference
    /// as after the apply, and its lock is confirmed again. Nothing is applied,
    /// reverted, locked or unlocked: a difference or a missing lock is never
    /// repaired, it halts the actor. Null when equal and locked; otherwise why
    /// not. The state stays applied either way, so the cleanup reverts it with
    /// the entry's flags. <paramref name="owner"/> as for <see cref="Apply"/>.
    /// </summary>
    public string? Reread(int objectIndex, string? unowned, Func<string?>? owner = null)
    {
        if (Enter() is { } reentered)
            return "glamourer: " + reentered;
        try
        {
            if (State != HumanGlamourerState.Applied || Entry is not { } entry || key == 0)
                return "glamourer: the reread is not in order";
            if (unowned is not null)
                return "glamourer: " + unowned;
            if (Changed() is { } changed)
                return "glamourer: " + changed;
            return EntryReadback(objectIndex, entry, owner, again: true);
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>
    /// Cleanup, before the Penumbra release, while the actor still exists.
    /// <paramref name="unowned"/> is the baseline's checks; when it is not null
    /// no call is made. <paramref name="owner"/> makes them again between the
    /// revert and the lock check. Null when nothing was applied or the state
    /// was reverted and read back as not locked; otherwise the cleanup failure.
    /// The revert with the key and the stored flags is also the unlock:
    /// Glamourer 1.7.1.3 unlocks a state under its key before restoring it.
    /// </summary>
    public string? Revert(int objectIndex, string? unowned, Func<string?>? owner = null)
    {
        if (Enter() is { } reentered)
            return Fail(reentered);
        try
        {
            if (State is HumanGlamourerState.None)
            {
                if (key != 0)
                    log.Routine(prefix + "glamourer cleanup: nothing applied; no Glamourer state created by RSC.");
                return null;
            }
            if (State is not (HumanGlamourerState.Applied or HumanGlamourerState.Uncertain))
                return null;
            if (unowned is not null)
                return Leave("revert not called: " + unowned);
            if (Changed() is { } changed)
                return Leave("revert not called: " + changed);
            int answer;
            try
            {
                answer = glamourer.RevertState(objectIndex, key, Flags);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return Leave($"the revert did not answer ({exception.GetType().Name})");
            }
            if (answer != Success)
                return Leave($"the revert answered {Describe(answer)}");
            if (Fresh(owner) is { } lostAfterRevert)
                return Leave("lock check not called after the revert: " + lostAfterRevert);
            (int Code, bool IsLocked, bool CanUnlock) locked;
            try
            {
                locked = glamourer.CanUnlock(objectIndex, 0);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return Leave($"the lock check did not answer ({exception.GetType().Name})");
            }
            if (locked.Code != Success || locked.IsLocked)
                return Leave(locked.Code != Success ? $"the lock check answered {Describe(locked.Code)}" : "the state is still locked");
            var wasUncertain = State is HumanGlamourerState.Uncertain;
            State = HumanGlamourerState.Reverted;
            RevertedStates++;
            log.Routine(prefix + "glamourer cleanup: revert Success; locked no.");
            // The equipment sources are not readable through the API: "reverted" is RevertState's Success answer.
            log.Routine(prefix + "glamourer residue: 1 in-memory state for this spawn's synthetic name, unlocked, reverted (revert answered Success); " +
                $"{RevertedStates} this load; cleared when Glamourer unloads; nothing deleted.");
            if (wasUncertain)
                return Fail("the apply's outcome was uncertain; the state was reverted, but the run is not clean");
            return null;
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>The actor is no longer provably RSC's: no call is made, and an applied or uncertain state is left and reported.</summary>
    public void Abandon(string why)
    {
        if (State is HumanGlamourerState.Applied or HumanGlamourerState.Uncertain)
            Leave("no call after the loss of ownership: " + why);
    }

    public string Status() => $"glamourer {State}, reverted states {RevertedStates}, cleanup failures {CleanupFailures}";

    /// <summary>
    /// The readback of an entry's state, back to back with the apply (or
    /// again after a redraw), then the lock confirmation. The state is Applied
    /// once every component is equal; it stays Applied when the lock is then
    /// found missing, so the cleanup still reverts it.
    /// </summary>
    private string? EntryReadback(int objectIndex, HumanGlamourerPayload entry, Func<string?>? owner, bool again = false)
    {
        (int Code, string? Json) read;
        try
        {
            read = glamourer.GetStateJson(objectIndex, key);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"glamourer: the readback did not answer ({exception.GetType().Name}); the state is uncertain";
        }
        if (read.Code != Success || read.Json is null)
            return $"glamourer: the readback answered {Describe(read.Code)}; the state is uncertain";
        if (HumanGlamourerComparison.Compare(entry.Reference, read.Json) is not { } compared)
            return "glamourer: the readback or the stored reference is not a JSON object; the state is uncertain";
        if (compared.Differing.Count > 0)
            return $"glamourer: the readback differs from the stored reference in {string.Join(", ", compared.Differing)} " +
                $"(fields: {compared.FieldList()}); the state is uncertain";
        State = HumanGlamourerState.Applied;
        // A matching-key read succeeds whether or not the state is locked: equality alone does not show the lock.
        if (ConfirmLocked(objectIndex, owner, again ? "after the reread" : "after the readback") is { } unlocked)
            return unlocked;
        if (again)
        {
            log.Routine(prefix + $"glamourer: read back again after the redraw (no apply): equal to the stored reference in every applied field " +
                $"({HumanGlamourerComparison.Components(read.Json)}; {compared.Unapplied} field(s) the entry does not apply not compared); " +
                "still locked under this spawn's key; " + WeaponScope(compared));
            log.Routine(prefix + "glamourer: weapon read back again (Equipment.Weapon only): " + HumanGlamourerComparison.WeaponReadback(entry.Reference, read.Json) + ".");
            return null;
        }
        log.Routine(prefix + $"glamourer: API {glamourer.ApiVersion?.Major}.{glamourer.ApiVersion?.Minor}, Glamourer {RequiredGlamourerVersion}, " +
            $"Penumbra {RequiredPenumbraVersion}; parent -1; probe: no state (twice); apply Success (flags 0x{(entry.Flags | Lock):X2}: " +
            $"the entry's 0x{entry.Flags:X2} and Glamourer's cooperative lock under this spawn's key); " +
            $"readback equal to the stored reference in every applied field ({HumanGlamourerComparison.Components(read.Json)}; " +
            $"{compared.Unapplied} field(s) the entry does not apply not compared); lock confirmed; " + WeaponScope(compared));
        // Protocol 8: the scoped read-back of the sheathed weapon, after Glamourer's apply (Show and Apply only).
        log.Routine(prefix + "glamourer: weapon read back (Equipment.Weapon only): " + HumanGlamourerComparison.WeaponReadback(entry.Reference, read.Json) + ".");
        return null;
    }

    /// <summary>
    /// The entry's lock, read twice and never changed: under this spawn's key
    /// it must read locked and unlockable, and under key 0 locked and not
    /// unlockable. Each read is preceded by a fresh ownership check. Null when
    /// both hold; otherwise why not, with the state left Applied (no polling,
    /// no repair).
    /// </summary>
    private string? ConfirmLocked(int objectIndex, Func<string?>? owner, string when)
    {
        foreach (var (asKey, keyName, expectUnlockable) in new[] { (key, "this spawn's key", true), (0u, "key 0", false) })
        {
            if (Fresh(owner) is { } lost)
                return $"glamourer: {lost} (before the lock check {when}); the state is applied and locked or unknown";
            (int Code, bool IsLocked, bool CanUnlock) read;
            try
            {
                read = glamourer.CanUnlock(objectIndex, asKey);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return $"glamourer: the lock check {when} with {keyName} did not answer ({exception.GetType().Name}); the state is applied";
            }
            if (read.Code != Success)
                return $"glamourer: the lock check {when} with {keyName} answered {Describe(read.Code)}; the state is applied";
            if (!read.IsLocked)
                return $"glamourer: the state is not locked {when}; the state is applied and is not repaired";
            if (read.CanUnlock != expectUnlockable)
                return $"glamourer: the lock check {when} with {keyName} reads " +
                    (expectUnlockable ? "not unlockable: the state is locked under another key" : "unlockable without the key") +
                    "; the state is applied and is not repaired";
        }
        return null;
    }

    /// <summary>The baseline's checks, made again now; null when they hold or when no callback was given.</summary>
    private static string? Fresh(Func<string?>? owner) => owner?.Invoke();

    /// <summary>
    /// The weapon scope as logged. Slot names and counts only.
    /// The weapon material entries left out are counted too; no key is printed.
    /// </summary>
    private static string WeaponScope(HumanGlamourerComparisonResult compared) =>
        $"weapon scope {HumanGlamourerComparison.WeaponPolicy}: {string.Join(" and ", HumanGlamourerComparison.WeaponSlots)} not compared " +
        $"({compared.ExcludedWeaponSlots} slot entr{(compared.ExcludedWeaponSlots == 1 ? "y" : "ies")} left out; Glamourer's weapon compatibility applies); " +
        $"main- and off-hand material entries not compared ({compared.ExcludedWeaponMaterials} valid weapon key(s) left out); " +
        "every other equipment slot, meta state, material entry and customization strict.";

    private string? Gate()
    {
        try
        {
            var api = glamourer.ApiVersion;
            if (api is null || api.Value.Major != RequiredApiMajor || api.Value.Minor < MinimumApiMinor)
                return $"glamourer: API {(api is { } a ? $"{a.Major}.{a.Minor}" : "unanswered")} is not {RequiredApiMajor}.{MinimumApiMinor} or later";
            if (!string.Equals(glamourer.GlamourerVersion, RequiredGlamourerVersion, StringComparison.Ordinal))
                return $"glamourer: Glamourer {glamourer.GlamourerVersion ?? "not loaded"} is not {RequiredGlamourerVersion}";
            if (!string.Equals(glamourer.PenumbraVersion, RequiredPenumbraVersion, StringComparison.Ordinal))
                return $"glamourer: Penumbra {glamourer.PenumbraVersion ?? "not loaded"} is not {RequiredPenumbraVersion}";
            generation = glamourer.Generation;
            return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"glamourer: the gate could not be read ({exception.GetType().Name})";
        }
    }

    private string? Changed()
    {
        try
        {
            return glamourer.Generation == generation ? null : "a plugin loaded or unloaded since the gate";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"the plugin generation could not be read ({exception.GetType().Name})";
        }
    }

    private string? Probe(int objectIndex, string when)
    {
        int answer;
        try
        {
            answer = glamourer.UnlockState(objectIndex, key);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"glamourer: the probe {when} did not answer ({exception.GetType().Name})";
        }
        return answer switch
        {
            NothingDone => null,
            Success => $"glamourer: a Glamourer state already exists for the actor ({when}); not touched",
            InvalidKey => $"glamourer: a Glamourer state locked by someone else exists for the actor ({when}); not touched",
            _ => $"glamourer: the probe {when} answered {Describe(answer)}",
        };
    }

    private string? Enter()
    {
        if (busy)
            return "the stage was entered again during a Glamourer call";
        busy = true;
        return null;
    }

    private string Leave(string why)
    {
        State = HumanGlamourerState.Left;
        // The entry's state was applied with the lock: a left or unanswered one may still be locked, and its final state is unknown.
        log(prefix + (Entry is null
            ? "glamourer residue: an applied or uncertain state for this spawn's synthetic name is left in Glamourer's memory; CLEANUP FAILURE."
            : "glamourer residue: an applied or uncertain state for this spawn's synthetic name may be left in Glamourer's memory, " +
                "possibly still locked under this spawn's key; its final state is unknown; CLEANUP FAILURE."));
        return Fail(why);
    }

    private string Fail(string why)
    {
        CleanupFailures++;
        log(prefix + "glamourer cleanup failure: " + why + ".");
        return "glamourer cleanup: " + why;
    }

    private static string Describe(int code) => code switch
    {
        Success => "Success",
        NothingDone => "NothingDone",
        ActorNotFound => "ActorNotFound",
        ActorNotHuman => "ActorNotHuman",
        InvalidKey => "InvalidKey",
        InvalidState => "InvalidState",
        _ => $"code {code}",
    };

    private static string BuildJson()
    {
        var text = new StringBuilder("{\"FileVersion\":1,\"Equipment\":{");
        foreach (var (slot, item) in Slots)
            text.Append($"\"{slot}\":{{\"ItemId\":{item},\"Apply\":true,\"ApplyStain\":false,\"Stain\":0,\"Stain2\":0}},");
        text.Append("\"Hat\":{\"Show\":true,\"Apply\":false},\"VieraEars\":{\"Show\":true,\"Apply\":false},")
            .Append("\"Visor\":{\"IsToggled\":false,\"Apply\":false},\"Weapon\":{\"Show\":true,\"Apply\":false}},")
            // Race and clan are stated (Hyur 1, Midlander 1: what Glamourer 1.7.1.3 defaults Unknown to, with a
            // warning) and never applied; the equipment-only flags remove every customize application anyway.
            .Append("\"Customize\":{\"ModelId\":0,\"Race\":{\"Value\":1,\"Apply\":false},\"Clan\":{\"Value\":1,\"Apply\":false}}}");
        return text.ToString();
    }
}

/// <summary>
/// A catalogue entry's Glamourer state (opaque base64, as stored),
/// the flags it is applied with, and the stored structured reference the
/// readback is compared with.
/// </summary>
public sealed record HumanGlamourerPayload(string State, ulong Flags, string Reference)
{
    /// <summary>Never the stored data.</summary>
    public override string ToString() => $"Glamourer payload (flags 0x{Flags:X2})";
}

/// <summary>
/// The readback comparison: the components that differ in an applied field,
/// the number of unapplied fields left out, and the names of
/// the differing fields (at most <see cref="HumanGlamourerComparison.MaxFields"/>,
/// component, slot or entry and field names only, never a value or an item
/// id), how many more differ, and how many weapon slots policy W-1 left out.
/// Include the number of valid weapon material keys omitted by the policy
/// (<see cref="HumanGlamourerComparison.IsWeaponMaterialKey"/>).
/// </summary>
public sealed record HumanGlamourerComparisonResult(
    IReadOnlyList<string> Differing, int Unapplied, IReadOnlyList<string> Fields, int MoreFields, int ExcludedWeaponSlots,
    int ExcludedWeaponMaterials)
{
    /// <summary>The bounded field names for a diagnostic, or an empty string when none differ.</summary>
    public string FieldList() => Fields.Count == 0 ? ""
        : string.Join(", ", Fields) + (MoreFields > 0 ? FormattableString.Invariant($", and {MoreFields} more") : "");
}

/// <summary>
/// The readback compared with the stored
/// reference in every field it marks applied, and in no field it leaves unmarked.
/// Verified by reading Glamourer 1.7.1.3 (tag commit 82cb3b99) with its pinned
/// Glamourer.Api 2.8.2 (ea569211) and Penumbra.GameData (c4f068c4):
/// <list type="bullet">
/// <item>The stored state and reference are exported with
/// <c>ApplicationRules.All</c>; <c>ApplyState</c> with Equipment and
/// Customization (0x06) removes nothing from the stored design's own
/// application (the meta states, crests, stains, bonus items, parameters and
/// materials included). Glamourer may still apply a marked field differently:
/// a main or off hand incompatible with the copy's weapon type is not applied,
/// a highlight colour is replaced while highlights are off, and a
/// customization the design's fix-up drops stays marked. Each of these makes
/// the readback differ, so the spawn refuses hidden; it never shows a look
/// other than the stored one.</item>
/// <item>Apply the weapon scope policy <see cref="WeaponPolicy"/>
/// to the <c>Equipment</c> entries <c>MainHand</c> and
/// <c>OffHand</c> (each slot's item, stains, crest and application markers)
/// are not compared, on either side, so Glamourer's own weapon
/// compatibility decides what the hands hold (a weapon of another job is
/// left as the receiver's). Weapon reproduction is not part of the
/// guaranteed shared appearance. Nothing else is relaxed: every other
/// <c>Equipment</c> entry (armour, accessories, <c>Hands</c>) and the
/// <c>Hat</c>, <c>VieraEars</c>, <c>Visor</c> and <c>Weapon</c> (weapon
/// visibility) meta states stay strict, as do <c>Bonus</c>,
/// <c>Customize</c>, <c>Parameters</c> and <c>Materials</c>. No job, weapon
/// write or weapon hiding is involved.</item>
/// <item>Under the same policy, in <c>Materials</c>, the entries
/// whose key is a valid main-hand or off-hand key
/// (<see cref="IsWeaponMaterialKey"/>) are left out on both sides. The key
/// rules are Glamourer's own <c>MaterialValueIndex</c> validity rules
/// (<c>ToKey</c>, <c>ValidateSlot</c>, <c>ValidateMaterial</c>,
/// <c>ValidateRow</c>, written as <c>{key:X8}</c> by
/// <c>DesignBase.SerializeMaterials</c>). Every other key, the human's
/// (<c>01…</c>), a malformed one and any key outside those rules, stays
/// strict.</item>
/// <item>The structured export marks each field's application next to it:
/// <c>Apply</c> (an item, bonus item, customization value, meta state or
/// parameter), <c>ApplyStain</c> (<c>Stain</c>, <c>Stain2</c>, …),
/// <c>ApplyCrest</c> (<c>Crest</c>), and a material's <c>Enabled</c>.</item>
/// <item>Not compared: the race customization. <c>AllRelevant</c> leaves it
/// unmarked, but Glamourer applies it together with the clan; the spawn's
/// race, clan, gender and body-type match and the whole-skeleton check after
/// Glamourer cover it. Crests outside the head, body and off-hand slots are
/// not applied.</item>
/// </list>
/// So: <c>FileVersion</c> and any component not listed here are compared
/// whole; in <c>Equipment</c>, <c>Bonus</c>, <c>Customize</c> and
/// <c>Parameters</c> each entry's application markers must be equal, and a
/// field is compared exactly when the reference marks it applied and left out
/// otherwise; in <c>Materials</c> the entries the reference enables must be
/// equal and the readback may enable no other. Values are never reported.
/// </summary>
public static class HumanGlamourerComparison
{
    /// <summary>The policy that determines which weapon fields to compare.</summary>
    public const string WeaponPolicy = "W-1";

    /// <summary>The <c>Equipment</c> slots policy W-1 leaves out of the comparison.</summary>
    public static readonly IReadOnlyList<string> WeaponSlots = ["MainHand", "OffHand"];

    /// <summary>At most this many differing field names are reported.</summary>
    public const int MaxFields = 8;

    /// <summary>Glamourer's <c>MaterialValueIndex.DrawObjectType.Mainhand</c>.</summary>
    private const uint MainhandType = 2;

    /// <summary>Glamourer's <c>MaterialValueIndex.DrawObjectType.Offhand</c>.</summary>
    private const uint OffhandType = 3;

    /// <summary>Glamourer's <c>MaterialService.MaterialsPerModel</c>: a material index is below it.</summary>
    private const uint MaterialsPerModel = 10;

    /// <summary>Penumbra.GameData's <c>ColorTable.NumRows</c>: a row index is below it.</summary>
    private const uint ColorTableRows = 32;

    /// <summary>
    /// Whether a <c>Materials</c> key is a valid main-hand or
    /// off-hand key under Glamourer 82cb3b99's <c>MaterialValueIndex</c>
    /// rules: exactly eight upper-case hexadecimal digits (<c>{key:X8}</c>)
    /// packing the draw object type, slot, material and row a byte each
    /// (<c>ToKey</c>); the type is <c>Mainhand</c> or <c>Offhand</c>; the
    /// slot is 0, the only one <c>ValidateSlot</c> accepts for a weapon; the
    /// material index is below <see cref="MaterialsPerModel"/>; the row index
    /// is below <see cref="ColorTableRows"/>. Anything else is not a weapon
    /// key and receives no exemption.
    /// </summary>
    public static bool IsWeaponMaterialKey(string key)
    {
        if (key is not { Length: 8 } || !key.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
            return false;
        var value = uint.Parse(key, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture);
        var type = value >> 24;
        var slot = (value >> 16) & 0xFF;
        var material = (value >> 8) & 0xFF;
        var row = value & 0xFF;
        return type is MainhandType or OffhandType && slot == 0 && material < MaterialsPerModel && row < ColorTableRows;
    }

    private static readonly string[] GatedComponents = ["Equipment", "Bonus", "Customize", "Parameters"];
    private static readonly string[] Gates = ["Apply", "ApplyStain", "ApplyCrest"];

    /// <summary>The comparison, or null when either text is not a JSON object (or repeats a name).</summary>
    public static HumanGlamourerComparisonResult? Compare(string reference, string readback)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(readback);
        try
        {
            using var left = JsonDocument.Parse(reference, new JsonDocumentOptions { MaxDepth = 64 });
            using var right = JsonDocument.Parse(readback, new JsonDocumentOptions { MaxDepth = 64 });
            if (Properties(left.RootElement) is not { } mine || Properties(right.RootElement) is not { } theirs)
                return null;
            var differing = new List<string>();
            var fields = new Fields();
            var unapplied = 0;
            var excluded = 0;
            var excludedMaterials = 0;
            foreach (var name in mine.Keys.Union(theirs.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var hasMine = mine.TryGetValue(name, out var a);
                var hasTheirs = theirs.TryGetValue(name, out var b);
                var before = fields.Total;
                bool equal;
                if (!hasMine || !hasTheirs)
                    equal = name == "Materials" && Materials(hasMine ? a : null, hasTheirs ? b : null, ref unapplied, ref excludedMaterials, fields) is true;
                else if (GatedComponents.Contains(name, StringComparer.Ordinal))
                    equal = Gated(name, a, b, ref unapplied, ref excluded, fields) is true;
                else if (name == "Materials")
                    equal = Materials(a, b, ref unapplied, ref excludedMaterials, fields) is true;
                else
                    equal = JsonElement.DeepEquals(a, b);
                if (!equal)
                {
                    // A component name is reported only as a plain identifier, like every other name.
                    differing.Add(Name(name));
                    if (fields.Total == before)
                        fields.Add(Name(name));
                }
            }
            return new HumanGlamourerComparisonResult(differing, unapplied, fields.Names, fields.Total - fields.Names.Count, excluded,
                excludedMaterials);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The sorted names of the top-level components that differ in an applied
    /// field, or null when either text is not a JSON object.
    /// </summary>
    public static IReadOnlyList<string>? Differences(string reference, string readback) => Compare(reference, readback)?.Differing;

    /// <summary>
    /// A gated component: each entry's markers equal, then each field the
    /// reference applies equal. Policy W-1: the weapon slots of
    /// <c>Equipment</c> are left out on both sides.
    /// </summary>
    private static bool? Gated(string component, JsonElement reference, JsonElement readback, ref int unapplied, ref int excluded, Fields fields)
    {
        if (Properties(reference) is not { } mine || Properties(readback) is not { } theirs)
            return JsonElement.DeepEquals(reference, readback);
        var equal = true;
        foreach (var name in mine.Keys.Union(theirs.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (component == "Equipment" && WeaponSlots.Contains(name, StringComparer.Ordinal))
            {
                excluded++;
                continue;
            }
            var path = component + "." + Name(name);
            if (!mine.TryGetValue(name, out var a) || !theirs.TryGetValue(name, out var b))
            {
                fields.Add(path);
                equal = false;
                continue;
            }
            if (a.ValueKind != JsonValueKind.Object || b.ValueKind != JsonValueKind.Object)
            {
                if (!JsonElement.DeepEquals(a, b))
                {
                    fields.Add(path);
                    equal = false;
                }
                continue;
            }
            if (Entry(path, a, b, ref unapplied, fields) is not true)
                equal = false;
        }
        return equal;
    }

    /// <summary>One entry of a gated component; each differing marker or applied field is named.</summary>
    private static bool? Entry(string path, JsonElement reference, JsonElement readback, ref int unapplied, Fields fields)
    {
        if (Properties(reference) is not { } mine || Properties(readback) is not { } theirs)
        {
            fields.Add(path);
            return false;
        }
        var equal = true;
        foreach (var gate in Gates)
        {
            if (Flag(mine, gate) != Flag(theirs, gate))
            {
                fields.Add(path + "." + gate);
                equal = false;
            }
        }
        foreach (var field in mine.Keys.Union(theirs.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (Gates.Contains(field, StringComparer.Ordinal))
                continue;
            if (!Flag(mine, GateOf(field)))
            {
                unapplied++;
                continue;
            }
            if (!mine.TryGetValue(field, out var a) || !theirs.TryGetValue(field, out var b) || !JsonElement.DeepEquals(a, b))
            {
                fields.Add(path + "." + Name(field));
                equal = false;
            }
        }
        return equal;
    }

    /// <summary>
    /// The materials: every entry the reference enables equal; no other entry
    /// enabled in the readback. A valid weapon key
    /// (<see cref="IsWeaponMaterialKey"/>) is left out on both sides and counted.
    /// </summary>
    private static bool? Materials(JsonElement? reference, JsonElement? readback, ref int unapplied, ref int excluded, Fields fields)
    {
        var mine = reference is { } r ? Properties(r) : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var theirs = readback is { } b ? Properties(b) : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (mine is null || theirs is null)
            return false;
        var equal = true;
        foreach (var name in mine.Keys.Union(theirs.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (IsWeaponMaterialKey(name))
            {
                excluded++;
                continue;
            }
            var applied = mine.TryGetValue(name, out var a) && Enabled(a);
            var present = theirs.TryGetValue(name, out var c);
            if (!applied)
            {
                if (present && Enabled(c))
                {
                    fields.Add("Materials." + Name(name));
                    equal = false;
                    continue;
                }
                unapplied++;
                continue;
            }
            if (!present || !JsonElement.DeepEquals(a, c))
            {
                fields.Add("Materials." + Name(name));
                equal = false;
            }
        }
        return equal;
    }

    /// <summary>
    /// A JSON member name as reported: letters and digits only, at most 32,
    /// as Glamourer's slot, entry and field identifiers are; anything else is
    /// reported as "?" so no other text reaches a log.
    /// </summary>
    private static string Name(string name) =>
        name.Length is > 0 and <= 32 && name.All(char.IsAsciiLetterOrDigit) ? name : "?";

    /// <summary>The differing field names, bounded; the total counts every one.</summary>
    private sealed class Fields
    {
        private readonly List<string> names = [];

        public IReadOnlyList<string> Names => names;

        public int Total { get; private set; }

        public void Add(string name)
        {
            Total++;
            if (names.Count < MaxFields)
                names.Add(name);
        }
    }

    private static bool Enabled(JsonElement material) =>
        material.ValueKind == JsonValueKind.Object && material.TryGetProperty("Enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True;

    /// <summary>The marker that applies <paramref name="field"/>: ApplyCrest for Crest, ApplyStain for the stains, Apply otherwise.</summary>
    private static string GateOf(string field) =>
        field == "Crest" ? "ApplyCrest" : field.StartsWith("Stain", StringComparison.Ordinal) ? "ApplyStain" : "Apply";

    /// <summary>A marker's value; an absent marker is false (Glamourer writes only true ones).</summary>
    private static bool Flag(Dictionary<string, JsonElement> entry, string gate) =>
        entry.TryGetValue(gate, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>The top-level component names, comma-separated (at most 16, each a plain identifier or "?"), or "none".</summary>
    public static string Components(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            var names = document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.EnumerateObject().Select(property => Name(property.Name)).Take(16).ToList()
                : new List<string>();
            return names.Count == 0 ? "none" : string.Join(", ", names);
        }
        catch (JsonException)
        {
            return "none";
        }
    }

    /// <summary>
    /// Protocol 8: the post-apply read-back of the sheathed weapon only,
    /// <c>Equipment.Weapon</c>'s <c>Show</c> and <c>Apply</c> in the readback
    /// beside the reference's, as logged. No other member is read or printed.
    /// </summary>
    public static string WeaponReadback(string reference, string readback)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(readback);
        var mine = Weapon(reference);
        var theirs = Weapon(readback);
        if (mine is not { } applied || theirs is not { } read)
            return $"the reference {Describe(mine)}, the readback {Describe(theirs)}";
        if (!applied.Apply)
            return $"not applied by the reference (the game draws it); the readback {Describe(theirs)}";
        return applied == read
            ? $"{Describe(theirs)}, as the reference applies it"
            : $"{Describe(theirs)}, but the reference applies {Describe(mine)}";
    }

    /// <summary><c>Equipment.Weapon</c>'s two members, or null when the text is not an object holding it.</summary>
    private static (bool? Show, bool Apply)? Weapon(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("Equipment", out var equipment) || equipment.ValueKind != JsonValueKind.Object ||
                !equipment.TryGetProperty("Weapon", out var weapon) || weapon.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            bool? show = weapon.TryGetProperty("Show", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.ValueKind == JsonValueKind.True
                : null;
            return (show, weapon.TryGetProperty("Apply", out var apply) && apply.ValueKind == JsonValueKind.True);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Describe((bool? Show, bool Apply)? weapon) => weapon switch
    {
        null => "has no Equipment.Weapon",
        { Show: null } w => w.Apply ? "with no Show, applied" : "with no Show, not applied",
        { } w => (w.Show == true ? "shown" : "hidden") + (w.Apply ? ", applied" : ", not applied"),
    };

    /// <summary>An object's properties by name, or null when it is not an object or a name repeats.</summary>
    private static Dictionary<string, JsonElement>? Properties(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!properties.TryAdd(property.Name, property.Value.Clone()))
                return null;
        }
        return properties;
    }
}
