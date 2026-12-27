using RSyncStageCraft.Core.Connection;

namespace RSyncStageCraft.Ui;

internal enum SettingsSection
{
    Connection,
    Storage,
    Plugins,
    Diagnostics,
    General,
    Transfers,
}

/// <summary>
/// The main window's navigation: the five tabs, the same in every
/// build, and the Settings sections, drawn exactly in this order.
/// </summary>
internal static class PluginNavigation
{
    internal static bool NeedsConnectionEditor(ServerConnectionState state, bool keyMismatch) =>
        keyMismatch || state is ServerConnectionState.NotConfigured or ServerConnectionState.SignInRefused;

    internal static IReadOnlyList<(string Label, MainTab Tab)> Tabs { get; } =
    [
        ("Scene here", MainTab.SceneHere),
        ("Furniture & lights", MainTab.FurnitureAndLights),
        ("Actors", MainTab.Actors),
        ("Appearances", MainTab.Appearances),
        ("Settings", MainTab.Settings),
    ];

    internal static IReadOnlyList<(string Label, SettingsSection Section)> SettingsSections { get; } =
    [
        ("Connection", SettingsSection.Connection),
        ("General", SettingsSection.General),
        ("Storage", SettingsSection.Storage),
        ("Appearance transfers", SettingsSection.Transfers),
        ("Plugin dependencies", SettingsSection.Plugins),
        ("Diagnostics", SettingsSection.Diagnostics),
    ];
}
