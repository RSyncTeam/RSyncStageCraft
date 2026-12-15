using RSyncStageCraft.Core.Diagnostics;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// HV-4's whole Customize+ surface (IPC API 6.4, by label), by object index
/// for the parent entry and the apply and by the provider's receipt for the
/// deletion. There is no deletion by object index, no persistent profile
/// call and no event subscription. Every call is made on the game thread. A
/// provider that does not answer throws; the stage treats every throw after
/// an apply was requested as an uncertain profile. The only implementation is
/// the plugin's HV-4 adapter.
/// </summary>
public interface IHumanActorCustomizePlus
{
    /// <summary>The installed, loaded Customize+ plugin's version (read only); null only when none is loaded; throws when the list cannot be read.</summary>
    string? PluginVersion { get; }

    /// <summary><c>CustomizePlus.General.GetApiVersion</c>, or null.</summary>
    (int Major, int Minor)? ApiVersion { get; }

    /// <summary><c>CustomizePlus.General.IsValid</c>.</summary>
    bool IsValid { get; }

    /// <summary>Changes whenever any plugin loads or unloads.</summary>
    long Generation { get; }

    /// <summary><c>CustomizePlus.GameState.GetCutsceneParentIndex(index)</c>.</summary>
    int GetParent(int objectIndex);

    /// <summary><c>CustomizePlus.GameState.SetCutsceneParentIndex(index, parent)</c>: the answer code.</summary>
    int SetParent(int objectIndex, int parent);

    /// <summary><c>CustomizePlus.Profile.SetTemporaryProfileOnCharacter(index, json)</c>: the code and the provider's receipt.</summary>
    (int Code, Guid? Profile) SetTemporaryProfile(ushort objectIndex, string profileJson);

    /// <summary><c>CustomizePlus.Profile.DeleteTemporaryProfileByUniqueId(receipt)</c>: the answer code.</summary>
    int DeleteTemporaryProfile(Guid profile);

    /// <summary>
    /// Read only, never logged in detail: the owner's (index 0) active normal
    /// profile and the normal profile list, as one comparable fingerprint.
    /// Neither read can see a temporary profile.
    /// </summary>
    string OwnerProfiles();
}

/// <summary>
/// An injected payload for the one temporary profile, in
/// place of the fixed test scale: the entry's canonical profile text and the
/// log line's description (counts only: no bone name and no value).
/// </summary>
public sealed record HumanCustomizePlusPayload(string Json, string Description)
{
    /// <summary>Never the payload.</summary>
    public override string ToString() => "Customize+ payload";
}

public enum HumanCustomizePlusState
{
    None,

    /// <summary>The apply answered Success with a new receipt.</summary>
    Applied,

    /// <summary>An apply was requested and its outcome is not known: a profile may exist, and RSC holds no receipt.</summary>
    Uncertain,

    /// <summary>Deleted by its receipt (Success).</summary>
    Removed,

    /// <summary>Not found by its receipt, or ended with an unloaded Customize+: nothing of RSC's remains in Customize+.</summary>
    Gone,

    /// <summary>Applied or uncertain, then left without a successful deletion.</summary>
    Left,
}

/// <summary>
/// One Customize+ temporary profile for HV-3's actor,
/// called by <see cref="HumanActorBaseline"/> only.
/// <list type="number">
/// <item>The gate: Customize+ exactly 2.2.1.3 (the installed build whose
/// tagged source this stage was checked against), IPC API exactly (6, 4),
/// <c>IsValid</c>; the plugin generation is recorded.</item>
/// <item>The detach, once the Penumbra parent reads −1 and before the
/// collection: Customize+ keeps its own copy-parent table, which resolves an
/// object to its copy source. The actor's entry is set to −1 and read back.</item>
/// <item>On the update after HV-3's readback: the checks, the generation, the
/// parent again, the owner fingerprint, then one
/// <c>SetTemporaryProfileOnCharacter</c> with the fixed payload.</item>
/// <item>Cleanup, first, before the Glamourer revert: deletion by the receipt
/// only. It names RSC's profile and no object, so it is not gated on the
/// object. An uncertain apply holds no receipt and is never cleaned by
/// object index: it is reported as uncertain.</item>
/// </list>
/// The owner fingerprint cannot detect temporary profiles; it shows only that
/// the owner's normal profiles did not change.
/// <para>The detach runs for every HV-5 spawn. With
/// <see cref="AllowAbsent"/>, a Customize+ that is not loaded at the detach
/// is recorded instead of refused: there is then no copy-parent table to
/// clear, nothing is applied, and <see cref="StillDetached"/> refuses once
/// any plugin has loaded or unloaded since (the actor is then halted). A
/// loaded Customize+ is gated and detached exactly as for HV-4.</para>
/// </summary>
public sealed class HumanActorCustomizePlusStage
{
    public const string RequiredVersion = "2.2.1.3";
    public const int RequiredApiMajor = 6;
    public const int RequiredApiMinor = 4;

    public const int Success = 0;
    public const int InvalidCharacter = 1;
    public const int CorruptedProfile = 2;
    public const int ProfileNotFound = 3;
    public const int InvalidArgument = 4;
    public const int UnknownError = 255;

    /// <summary>The fixed synthetic profile: the whole model drawn 1.15 times larger through the root bone, every field explicit.</summary>
    public const string PayloadJson =
        "{\"Bones\":{\"n_root\":{\"Translation\":{\"X\":0.0,\"Y\":0.0,\"Z\":0.0},\"Rotation\":{\"X\":0.0,\"Y\":0.0,\"Z\":0.0}," +
        "\"Scaling\":{\"X\":1.15,\"Y\":1.15,\"Z\":1.15},\"ChildScaling\":{\"X\":1.0,\"Y\":1.0,\"Z\":1.0}," +
        "\"PropagateTranslation\":false,\"PropagateRotation\":false,\"PropagateScale\":false,\"ChildScaleIndependent\":false}}}";

    private readonly IHumanActorCustomizePlus customizePlus;
    private readonly Action<string> log;
    private readonly string prefix;
    private readonly HashSet<Guid> seen = [];
    private long generation = long.MinValue;
    private bool detached;
    private Guid receipt;
    private string? ownerBefore;
    private bool busy;

    public HumanActorCustomizePlusStage(IHumanActorCustomizePlus customizePlus, Action<string> log, string prefix)
    {
        this.customizePlus = customizePlus ?? throw new ArgumentNullException(nameof(customizePlus));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
    }

    public HumanCustomizePlusState State { get; private set; }

    /// <summary>HV-5 only: a Customize+ that is not loaded at the detach is recorded, not refused. False for HV-4.</summary>
    public bool AllowAbsent { get; init; }

    /// <summary>Customize+ was not loaded at this spawn's detach (only with <see cref="AllowAbsent"/>).</summary>
    public bool Absent { get; private set; }

    /// <summary>Profiles this load deleted by their receipt.</summary>
    public int RemovedProfiles { get; private set; }

    /// <summary>Cleanup problems: any profile applied, uncertain or left, and every failed deletion.</summary>
    public int CleanupFailures { get; private set; }

    /// <summary>
    /// Step 2. Null when the gate passed and the actor's Customize+ parent
    /// reads −1; otherwise why not. <paramref name="unowned"/> is the
    /// baseline's checks.
    /// </summary>
    public string? Detach(int objectIndex, string? unowned)
    {
        if (Enter() is { } reentered)
            return "customize+: " + reentered;
        try
        {
            if (unowned is not null)
                return "customize+: " + unowned;
            if (State is not (HumanCustomizePlusState.None or HumanCustomizePlusState.Removed or HumanCustomizePlusState.Gone))
                return $"customize+: the last spawn's profile is {State}, not cleaned up";
            State = HumanCustomizePlusState.None;
            detached = false;
            receipt = Guid.Empty;
            ownerBefore = null;
            Absent = false;
            if (AllowAbsent && NotLoaded() is { } absent)
            {
                if (absent.Length > 0)
                    return "customize+: " + absent;
                Absent = true;
                log.Routine(prefix + "customize+: not loaded; no copy-parent entry to clear; nothing is applied, and the actor is halted if " +
                    "any plugin loads or unloads before it is shown or while it exists.");
                return null;
            }
            if (Gate() is { } refused)
                return "customize+: " + refused;
            int parent;
            try
            {
                parent = customizePlus.GetParent(objectIndex);
                if (parent != -1)
                {
                    var answer = customizePlus.SetParent(objectIndex, -1);
                    var after = customizePlus.GetParent(objectIndex);
                    if (answer != Success || after != -1)
                        return $"customize+: the actor's Customize+ parent ({parent}) could not be cleared ({Describe(answer)}, now {after})";
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return $"customize+: the parent could not be read or cleared ({exception.GetType().Name})";
            }
            detached = true;
            log.Routine(prefix + $"customize+: Customize+ {RequiredVersion}, API {RequiredApiMajor}.{RequiredApiMinor}, valid; " +
                $"parent {(parent == -1 ? "-1" : $"{parent}, now -1")}.");
            return null;
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>
    /// HV-5, read only, before the show and on every update after it: null
    /// while no plugin has loaded or unloaded since the detach and, with a
    /// loaded Customize+, the actor's parent still reads −1; otherwise why not.
    /// </summary>
    public string? StillDetached(int objectIndex)
    {
        if (Changed() is { } changed)
            return "customize+: " + changed;
        if (Absent)
            return null;
        return detached && ParentDetached(objectIndex) ? null : "customize+: the actor's Customize+ parent does not read -1";
    }

    /// <summary>HV-5, read only, on every update while the actor exists: null while no plugin has loaded or unloaded since the detach.</summary>
    public string? PluginsUnchanged() => Changed() is { } changed ? "customize+: " + changed : null;

    /// <summary>True when the actor's Customize+ parent reads −1 (read only, total).</summary>
    public bool ParentDetached(int objectIndex)
    {
        try
        {
            return customizePlus.GetParent(objectIndex) == -1;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// Step 3: null when applied with a new receipt; otherwise why not (the
    /// state is then None, Uncertain or Applied). With no
    /// <paramref name="payload"/>, the fixed <see cref="PayloadJson"/> (HV-4
    /// and D14); with one, its text, by the same single call, the
    /// same receipt and the same removal. <paramref name="owner"/> is the
    /// baseline's checks, made again after the owner-profile read and before
    /// the apply; null makes no fresh check.
    /// </summary>
    public string? Apply(int objectIndex, string? unowned, HumanCustomizePlusPayload? payload = null, Func<string?>? owner = null)
    {
        if (Enter() is { } reentered)
            return "customize+: " + reentered;
        try
        {
            if (State != HumanCustomizePlusState.None || !detached || objectIndex is < 0 or > ushort.MaxValue)
                return "customize+: the apply is not in order";
            if (payload is not null && (string.IsNullOrEmpty(payload.Json) || payload.Description is null))
                return "customize+: the entry's profile is missing";
            if (unowned is not null)
                return "customize+: " + unowned;
            if (Changed() is { } changed)
                return "customize+: " + changed;
            // The owner's normal profiles are read only for a diagnostic comparison. The owner may edit them at any time
            // (an actor's stored profile and the owner's own are independent), so a failed read never refuses or stops anything.
            try
            {
                ownerBefore = customizePlus.OwnerProfiles();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ownerBefore = null;
                log(prefix + $"customize+ note: the owner's normal profiles could not be read before the apply ({exception.GetType().Name}); " +
                    "no comparison will be made (diagnostic only, not a stop).");
            }
            // The read is a provider call, so the actor, its parent and the plugin generation are checked again
            // after it, whether it answered or threw. Nothing is applied on checks made before it.
            const string AfterRead = " (after the owner-profile read before the apply); no apply was made";
            if (owner?.Invoke() is { } lostAtRead)
                return "customize+: " + lostAtRead + AfterRead;
            if (Changed() is { } changedAtRead)
                return "customize+: " + changedAtRead + AfterRead;

            // From here a profile may exist until the answer proves otherwise.
            State = HumanCustomizePlusState.Uncertain;
            (int Code, Guid? Profile) answer;
            try
            {
                answer = customizePlus.SetTemporaryProfile((ushort)objectIndex, payload?.Json ?? PayloadJson);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return $"customize+: the apply did not answer ({exception.GetType().Name}); a profile may exist; CLEANUP UNCERTAIN";
            }
            if (answer.Code is InvalidCharacter or CorruptedProfile)
            {
                // Both answers come before Customize+ builds or adds a profile.
                State = HumanCustomizePlusState.None;
                return $"customize+: the apply was refused ({Describe(answer.Code)}); no profile was created";
            }
            if (answer.Code != Success || answer.Profile is not { } profile || profile == Guid.Empty || !seen.Add(profile))
            {
                // UnknownError can follow the insertion; a missing or reused receipt cannot be trusted.
                return $"customize+: the apply answered {Describe(answer.Code)}{(answer.Code == Success ? " without a new receipt" : "")}; " +
                    "a profile may exist; CLEANUP UNCERTAIN";
            }
            receipt = profile;
            State = HumanCustomizePlusState.Applied;
            if (!ParentDetached(objectIndex))
                return "customize+: the actor's Customize+ parent no longer reads -1 after the apply";
            log.Routine(prefix + (payload is null
                ? $"customize+: temporary profile Success, receipt {Tag(receipt)}; parent -1; "
                : $"customize+: entry profile applied, receipt {Tag(receipt)}, {payload.Description}; parent -1; ") +
                (ownerBefore is null ? "owner's normal profiles not read (diagnostic only)." : "owner's normal profiles read (temporary profiles cannot be read)."));
            return null;
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>
    /// Cleanup, first, while the actor may still exist: deletion by the
    /// receipt only, never by object index. Null when nothing was applied or
    /// nothing of RSC's remains; otherwise the cleanup failure. The owner's
    /// normal profiles are then compared for a diagnostic line only.
    /// </summary>
    public string? Remove()
    {
        if (Enter() is { } reentered)
            return Fail(reentered);
        try
        {
            switch (State)
            {
                case HumanCustomizePlusState.None:
                    if (detached || Absent)
                        log.Routine(prefix + "customize+ cleanup: nothing applied; no Customize+ profile requested by RSC.");
                    detached = false;
                    Absent = false;
                    return null;
                case HumanCustomizePlusState.Uncertain:
                    // Owning the actor does not prove owning whichever profile targets it.
                    return Leave("the apply was ambiguous and RSC holds no receipt; no deletion by object index", "CLEANUP UNCERTAIN");
                case HumanCustomizePlusState.Applied:
                    break;
                default:
                    return null;
            }
            if (Changed() is not null)
            {
                // A plugin loaded or unloaded: Customize+ is gated again before the receipt is used.
                string? version;
                try
                {
                    version = customizePlus.PluginVersion;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    return Leave($"the plugin list could not be read after a plugin change ({exception.GetType().Name})", "CLEANUP FAILURE");
                }
                if (version is null)
                {
                    State = HumanCustomizePlusState.Gone;
                    detached = false;
                    log.Routine(prefix + $"customize+ cleanup: Customize+ not loaded; its in-memory temporary profile (receipt {Tag(receipt)}) ended with it; " +
                        "no call made.");
                    return null;
                }
                if (Gate() is { } refused)
                    return Leave("no deletion after a plugin change: " + refused, "CLEANUP FAILURE");
                log.Routine(prefix + "customize+ cleanup: a plugin loaded or unloaded since the gate; Customize+ gated again.");
            }
            int answer;
            try
            {
                answer = customizePlus.DeleteTemporaryProfile(receipt);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return Leave($"the deletion did not answer ({exception.GetType().Name})", "CLEANUP FAILURE");
            }
            detached = false;
            if (answer == Success)
            {
                State = HumanCustomizePlusState.Removed;
                RemovedProfiles++;
                log.Routine(prefix + $"customize+ cleanup: removed by receipt {Tag(receipt)} (Success).");
            }
            else if (answer == ProfileNotFound)
            {
                // Replaced, reloaded or removed by Customize+ itself: nothing of RSC's remains, and nothing else is touched.
                State = HumanCustomizePlusState.Gone;
                log.Routine(prefix + $"customize+ cleanup: receipt {Tag(receipt)} already gone (ProfileNotFound); no other call.");
            }
            else
            {
                return Leave($"the deletion answered {Describe(answer)}", "CLEANUP FAILURE");
            }
            CompareOwnerProfiles();
            return null;
        }
        finally
        {
            busy = false;
        }
    }

    public string Status() => $"customize+ {State}, removed profiles {RemovedProfiles}, cleanup failures {CleanupFailures}";

    /// <summary>
    /// After a successful removal by receipt, a diagnostic comparison of
    /// the owner's normal profiles with the read before the apply. It logs
    /// only: a difference (the owner's own edit is allowed while an actor is
    /// placed) or an unreadable profile never stops, never invalidates the
    /// removal, and is never corrected.
    /// </summary>
    private void CompareOwnerProfiles()
    {
        if (ownerBefore is null)
        {
            log.Routine(prefix + "customize+ note: the owner's normal profiles were not compared (not read before the apply; diagnostic only).");
            return;
        }
        string after;
        try
        {
            after = customizePlus.OwnerProfiles();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            log(prefix + $"customize+ note: the owner's normal profiles could not be read after the removal ({exception.GetType().Name}); " +
                "not compared (diagnostic only, not a stop).");
            return;
        }
        if (string.Equals(after, ownerBefore, StringComparison.Ordinal))
        {
            log.Routine(prefix + "customize+: owner's normal profiles unchanged (temporary profiles cannot be read).");
            return;
        }
        log.Routine(prefix + "customize+ note: the owner's normal profiles changed between the apply and the removal (diagnostic only, not a stop); " +
            "nothing corrected.");
    }

    /// <summary>
    /// Null when Customize+ is loaded; an empty text when it is not
    /// (the generation is then recorded); otherwise why the plugin list could
    /// not be read.
    /// </summary>
    private string? NotLoaded()
    {
        try
        {
            if (customizePlus.PluginVersion is not null)
                return null;
            generation = customizePlus.Generation;
            return string.Empty;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"the plugin list could not be read ({exception.GetType().Name})";
        }
    }

    private string? Gate()
    {
        try
        {
            if (!string.Equals(customizePlus.PluginVersion, RequiredVersion, StringComparison.Ordinal))
                return $"Customize+ {customizePlus.PluginVersion ?? "not loaded"} is not {RequiredVersion}";
            var api = customizePlus.ApiVersion;
            if (api is not (RequiredApiMajor, RequiredApiMinor))
                return $"API {(api is { } a ? $"{a.Major}.{a.Minor}" : "unanswered")} is not {RequiredApiMajor}.{RequiredApiMinor}";
            if (!customizePlus.IsValid)
                return "Customize+ does not report itself valid";
            generation = customizePlus.Generation;
            return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"the gate could not be read ({exception.GetType().Name})";
        }
    }

    private string? Changed()
    {
        try
        {
            return customizePlus.Generation == generation ? null : "a plugin loaded or unloaded since the gate";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"the plugin generation could not be read ({exception.GetType().Name})";
        }
    }

    private string? Enter()
    {
        if (busy)
            return "the stage was entered again during a Customize+ call";
        busy = true;
        return null;
    }

    private string Leave(string why, string verdict)
    {
        State = HumanCustomizePlusState.Left;
        detached = false;
        log(prefix + "customize+ residue: an applied or uncertain temporary profile for this spawn's synthetic name may remain in " +
            $"Customize+'s memory until Customize+ drops it or unloads; {verdict}.");
        return Fail(why);
    }

    private string Fail(string why)
    {
        CleanupFailures++;
        log(prefix + "customize+ cleanup failure: " + why + ".");
        return "customize+ cleanup: " + why;
    }

    /// <summary>A correlation tag: the receipt's first 8 hex digits, never the whole receipt.</summary>
    private static string Tag(Guid profile) => profile.ToString("N")[..8];

    private static string Describe(int code) => code switch
    {
        Success => "Success",
        InvalidCharacter => "InvalidCharacter",
        CorruptedProfile => "CorruptedProfile",
        ProfileNotFound => "ProfileNotFound",
        InvalidArgument => "InvalidArgument",
        UnknownError => "UnknownError",
        _ => $"code {code}",
    };
}
