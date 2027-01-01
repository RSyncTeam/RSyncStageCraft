using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using Lumina.Excel.Sheets;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Adapters;

internal sealed unsafe class HumanPosePort : IHumanPosePort
{
    private readonly Dictionary<string, ushort> clips = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, (string Name, uint Icon)> Details = new(StringComparer.Ordinal);
    private sealed record Clip(string Name, ushort Id, uint Emote, uint Intro, byte Mode, byte Slot, byte Type, string Key);
    private static readonly Clip[] Catalog =
    [
        new("idle", 3, 0, 0, 0, 0, 0, "normal/idle"),
        new("stand1", 3124, 91, 3123, 0, 0, 1, "emote/pose01_loop"),
        new("stand2", 3126, 92, 3125, 0, 0, 1, "emote/pose02_loop"),
        new("stand3", 3182, 107, 3181, 0, 0, 1, "emote/pose03_loop"),
        new("stand4", 3184, 108, 3183, 0, 0, 1, "emote/pose04_loop"),
        new("stand5", 7405, 218, 7404, 0, 2, 1, "emote/pose05_loop"),
        new("stand6", 7407, 219, 7406, 0, 2, 1, "emote/pose06_loop"),
        new("ground", 654, 52, 653, 1, 2, 0, "emote/jmn"),
        new("ground2", 3136, 97, 3135, 1, 2, 0, "emote/j_pose01_loop"),
        new("ground3", 3138, 98, 3137, 1, 2, 0, "emote/j_pose02_loop"),
        new("ground4", 3771, 117, 3770, 1, 2, 0, "emote/j_pose03_loop"),
        new("chair", 643, 50, 642, 2, 2, 0, "emote/sit"),
        new("chair2", 3132, 95, 3131, 2, 2, 0, "emote/s_pose01_loop"),
        new("chair3", 3134, 96, 3133, 2, 2, 0, "emote/s_pose02_loop"),
        new("chair4", 8002, 254, 8001, 2, 2, 0, "emote/s_pose03_loop"),
        new("chair5", 8004, 255, 8003, 2, 2, 0, "emote/s_pose04_loop"),
        new("sleep", 585, 88, 584, 3, 3, 0, "emote/bed_liedown_loop"),
        new("sleep2", 3142, 100, 3141, 3, 3, 0, "emote/l_pose01_loop"),
        new("sleep3", 3140, 99, 3139, 3, 3, 0, "emote/l_pose02_loop"),
    ];

    internal HumanPosePort(IDataManager data)
    {
        if (DalamudGameVersion.Read() != "2026.11.25.0000.0000" ||
            Character.Addresses.SetMode.Value == 0 || ActionTimelineSequencer.Addresses.PlayTimeline.Value == 0) return;
        foreach (var c in Catalog)
        {
            try
            {
                var t = data.GetExcelSheet<ActionTimeline>().GetRow(c.Id);
                if (t.Key.ToString() != c.Key || t.Type != c.Type || t.Slot != c.Slot ||
                    !t.IsLoop || !data.FileExists("chara/action/" + c.Key + ".tmb")) continue;
                if (c.Emote != 0)
                {
                    var e = data.GetExcelSheet<Emote>().GetRow(c.Emote);
                    if (e.UnlockLink != 0 || e.DrawsWeapon || e.EmoteMode.RowId != c.Mode ||
                        e.ActionTimeline[0].RowId != c.Id || e.ActionTimeline[1].RowId != c.Intro) continue;
                    if (c.Mode != 0)
                    {
                        var mode = data.GetExcelSheet<EmoteMode>().GetRow(c.Mode);
                        var (start, field) = c.Mode switch { 1 => (52,2), 2 => (50,3), _ => (88,5) };
                        if (mode.StartEmote.RowId != start || mode.EndEmote.RowId != start + 1 ||
                            e.ActionTimeline[field].RowId != c.Id) continue;
                    }
                }
                clips.Add(c.Name, c.Id);
                if (c.Emote != 0)
                {
                    var row = data.GetExcelSheet<Emote>().GetRow(c.Emote);
                    Details[c.Name] = (row.Name.ToString(), row.Icon);
                }
            }
            catch (Exception) { /* Changed or unavailable data disables this choice. */ }
        }
        if (!clips.ContainsKey("idle")) clips.Clear();
    }

    public ushort Resolve(string key) => clips.GetValueOrDefault(key);

    public BodyFrame Read(nint owned, ushort expected)
    {
        var actor = (Character*)owned;
        var slots = actor->Timeline.TimelineSequencer.TimelineIds;
        return new((nint)actor->DrawObject, actor->Mode == CharacterModes.Normal,
            actor->Mode == CharacterModes.AnimLock, actor->ModeParam, actor->Timeline.BaseOverride,
            slots.IndexOf(expected) >= 0, slots.IsEmpty ? (ushort)0 : slots[0], (byte)actor->Mode);
    }

    public void Apply(nint owned, PoseStep step, ushort clip)
    {
        var actor = (Character*)owned;
        switch (step)
        {
            case PoseStep.Lock: actor->SetMode(CharacterModes.AnimLock, 0); break;
            case PoseStep.Unlock: actor->SetMode(CharacterModes.Normal, 0); break;
            case PoseStep.Override: actor->Timeline.BaseOverride = clip; break;
            case PoseStep.Play: actor->Timeline.TimelineSequencer.PlayTimeline(clip); break;
            default: throw new ArgumentOutOfRangeException(nameof(step));
        }
    }
}
