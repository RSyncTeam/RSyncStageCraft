using Dalamud.Configuration;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft;

/// <summary>
/// Plugin settings saved by Dalamud as plain JSON. The access key is NOT
/// stored here; it lives in a DPAPI-protected file (ProtectedAccessKeyStore).
/// </summary>
[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public Core.Furniture.BuildingPreferences Building { get; set; } = new();

    // Offset in game viewport pixels, independent of the monitor's desktop origin.
    public sealed record PanelPosition(float X, float Y);
    public PanelPosition? ObjectControlsPosition { get; set; }

    public bool LayoutSortByDate { get; set; }
    public bool LayoutSortDescending { get; set; }

    public int Version { get; set; } = 1;
    public int ProtocolVersion { get; set; } = ProtocolConstants.CurrentVersion;

    /// <summary>The RSC server's WebSocket address (wss://...).</summary>
    public string ServerEndpoint { get; set; } = ServerConnectionSettings.DefaultEndpoint;

    /// <summary>Connect automatically when the plugin loads.</summary>
    public bool ConnectEnabled { get; set; }
    public bool ConfirmLookReplacement { get; set; } = true;
    public bool ConfirmPropDeletion { get; set; } = true;
    public bool ShareBc7 { get; set; }
    public string? LastMainTab { get; set; }
    public HashSet<string> FavoriteBodyPoses { get; set; } = [];
    public string BodyCategory { get; set; } = "All";
    public PanelPosition? BodyWindowOrigin { get; set; }
    public PanelPosition? BodyWindowSize { get; set; }
    public HashSet<uint> FavoriteCreatures { get; set; } = [];
    public int ExpandedSettings { get; set; } = 1;
    // Optional virtual folders. Never store physical paths or asset data.
    public float LibrarySplitRatio { get; set; } = .37f;
    public bool LibraryFoldersFirst { get; set; } = true;
    public Dictionary<string,string[]> AppearanceFolders { get; set; } = new();
    public int SceneSort { get; set; }
    public int TransferWarningMb { get; set; } = 500;

    /// <summary>
    /// Settings, Storage, "Compress new files". Off by default (a missing
    /// property reads as false); applied to the storage folders at each load
    /// while on, and cleared from the folders RSC set when turned off.
    /// No longer read by any operational path. The
    /// saved file's property is read once, as the migration input, when no
    /// preference authority (<c>compression-preference.json</c>) exists yet;
    /// after that this is only a best-effort copy for older builds, written
    /// from the authority by every save of this build.
    /// </summary>
    public bool CompressNewFiles { get; set; }
}
