using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>Protocol 8: what a saved look's own Glamourer reference says about the sheathed weapon.</summary>
public enum HumanSavedWeapon
{
    /// <summary>The bundle has not been downloaded here yet, or its reference could not be read.</summary>
    NotYetKnown,

    /// <summary>The saved look applies <c>Equipment.Weapon</c> with the weapon shown.</summary>
    Shown,

    /// <summary>The saved look applies <c>Equipment.Weapon</c> with the weapon hidden.</summary>
    Hidden,

    /// <summary>The saved look does not apply <c>Equipment.Weapon</c>: the game draws it as it would.</summary>
    AsTheGameDrawsIt,
}

/// <summary>
/// Protocol 8: one shared human's weapon visibility, as the selected actor's
/// settings show it, and the Glamourer payload a spawn applies for it. Only
/// sheathed weapons of human actors, through Glamourer.
/// </summary>
public static class HumanWeaponDisplay
{
    public const string CheckboxLabel = "Show sheathed weapon";
    public const string UseSavedLabel = "Use saved look's setting";
    public const string AsSavedLook = "as saved look";
    public const string AsSavedLookNotYetKnown = "as saved look (not yet known)";
    public const string AsTheGameDrawsIt = "as the game draws it";
    public const string RedrawNotice = "A change briefly redraws this human on every client; its place and facing stay.";

    /// <summary>The saved look's own setting, from its reference (read only; never applied).</summary>
    public static HumanSavedWeapon SavedOf(string? reference)
    {
        if (WeaponVisibilityEdit.StoredWeapon(reference) is not { } stored)
            return HumanSavedWeapon.NotYetKnown;
        if (!stored.Apply || stored.Show is not { } show)
            return HumanSavedWeapon.AsTheGameDrawsIt;
        return show ? HumanSavedWeapon.Shown : HumanSavedWeapon.Hidden;
    }

    /// <summary>The checkbox: ticked when the weapon is shown as the setting stands; for As saved look, the saved look's own value.</summary>
    public static bool Ticked(HumanWeaponVisibility value, HumanSavedWeapon saved) => value switch
    {
        HumanWeaponVisibility.Shown => true,
        HumanWeaponVisibility.Hidden => false,
        _ => saved == HumanSavedWeapon.Shown,
    };

    /// <summary>The note beside the checkbox: only for As saved look, where the checkbox follows the saved look.</summary>
    public static string? Note(HumanWeaponVisibility value, HumanSavedWeapon saved) => value != HumanWeaponVisibility.AsSavedLook
        ? null
        : saved switch
        {
            HumanSavedWeapon.Shown or HumanSavedWeapon.Hidden => AsSavedLook,
            HumanSavedWeapon.AsTheGameDrawsIt => AsTheGameDrawsIt,
            _ => AsSavedLookNotYetKnown,
        };

    /// <summary>The setting a click on the checkbox sends: the opposite of what it shows.</summary>
    public static HumanWeaponVisibility Toggled(bool ticked) => ticked ? HumanWeaponVisibility.Hidden : HumanWeaponVisibility.Shown;

    /// <summary>The read-only text for another owner's human.</summary>
    public static string Describe(HumanWeaponVisibility value, HumanSavedWeapon saved) => value switch
    {
        HumanWeaponVisibility.Shown => "Sheathed weapon: shown.",
        HumanWeaponVisibility.Hidden => "Sheathed weapon: hidden.",
        _ => $"Sheathed weapon: {Note(value, saved)}.",
    };

    /// <summary>
    /// Off the framework thread, during the background preparation: the
    /// Glamourer payload for <paramref name="value"/>. As saved look applies the
    /// stored state and reference unchanged; Hidden and Shown apply the visibility edit's
    /// in-memory copy, edited at <c>Equipment.Weapon</c> only, in the same one
    /// keyed apply, with the edited reference for every later comparison. Null
    /// with the reason when the visibility edit refuses; nothing is applied then.
    /// </summary>
    public static HumanGlamourerPayload? Payload(string state, string reference, HumanWeaponVisibility value, out string? refusal)
    {
        refusal = null;
        switch (value)
        {
            case HumanWeaponVisibility.AsSavedLook:
                return new HumanGlamourerPayload(state, HumanActorGlamourerStage.EquipmentAndCustomization, reference);
            case HumanWeaponVisibility.Hidden:
            case HumanWeaponVisibility.Shown:
                if (WeaponVisibilityEdit.Edit(state, reference, value == HumanWeaponVisibility.Shown, out var why) is not { } copy)
                {
                    refusal = "its weapon setting could not be applied: " + why;
                    return null;
                }
                return new HumanGlamourerPayload(copy.State, HumanActorGlamourerStage.EquipmentAndCustomization, copy.Reference);
            default:
                refusal = "its weapon setting is not known";
                return null;
        }
    }
}
