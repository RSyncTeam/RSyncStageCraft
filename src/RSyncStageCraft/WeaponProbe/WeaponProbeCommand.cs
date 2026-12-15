#if RSC_DEVELOPMENT
namespace RSyncStageCraft;

/// <summary>
/// The Debug visibility probe draws one saved look in three ways.
/// The edit is implemented by
/// <see cref="Core.Actors.Humans.WeaponVisibilityEdit"/>.
/// </summary>
internal enum WeaponProbeMode
{
    /// <summary>The stored state, applied unchanged: today's path.</summary>
    Saved,

    /// <summary>The temporary copy with <c>Equipment.Weapon</c> set to <c>{"Show":false,"Apply":true}</c>.</summary>
    Hidden,

    /// <summary>The temporary copy with <c>Equipment.Weapon</c> set to <c>{"Show":true,"Apply":true}</c>.</summary>
    Shown,
}

/// <summary>The weapon visibility probe's console steps.</summary>
internal enum WeaponProbeStep
{
    None,
    Spawn,
    Status,
    Remove,
}

/// <summary>
/// The <c>/rscwv</c> arguments, Debug only: <c>spawn &lt;saved look&gt;
/// saved|hidden|shown</c> (the label may contain spaces; the last word is the
/// mode), <c>status</c> and <c>remove</c>. Words are matched exactly, in lower
/// case; anything else is <see cref="WeaponProbeStep.None"/>. The label is
/// checked later by the store's own label rules, not here.
/// </summary>
internal static class WeaponProbeCommand
{
    internal const string Command = "/rscwv";

    internal const string Usage = Command + " spawn <saved look> saved|hidden|shown, " + Command + " status, " + Command + " remove";

    internal static WeaponProbeStep TryParse(string? arguments, out string label, out WeaponProbeMode mode)
    {
        label = string.Empty;
        mode = WeaponProbeMode.Saved;
        var text = arguments?.Trim() ?? string.Empty;
        if (text == "status")
            return WeaponProbeStep.Status;
        if (text == "remove")
            return WeaponProbeStep.Remove;
        const string spawn = "spawn ";
        if (!text.StartsWith(spawn, StringComparison.Ordinal))
            return WeaponProbeStep.None;
        var rest = text[spawn.Length..].Trim();
        var last = rest.LastIndexOf(' ');
        if (last <= 0)
            return WeaponProbeStep.None;
        WeaponProbeMode? chosen = rest[(last + 1)..] switch
        {
            "saved" => WeaponProbeMode.Saved,
            "hidden" => WeaponProbeMode.Hidden,
            "shown" => WeaponProbeMode.Shown,
            _ => null,
        };
        var name = rest[..last].Trim();
        if (chosen is not { } found || name.Length == 0)
            return WeaponProbeStep.None;
        label = name;
        mode = found;
        return WeaponProbeStep.Spawn;
    }
}
#endif
