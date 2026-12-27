using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Ui;

internal static class AppearanceTools
{
    internal static Vector4 Sky => new(.62f,.86f,1,1);
    internal static Vector4 Gold => new(1,.81f,.31f,1);

    // Small five-point marker with a fixed pixel gutter independent of glyph advance.
    internal static void FavoriteMarker(Vector2 center)
    {
        var draw=ImGui.GetWindowDrawList();
        var color=ImGui.GetColorU32(Gold);
        var radius=ImGui.GetTextLineHeight()*.43f;
        var last=center-new Vector2(0,radius);
        for (var i=1;i<=10;i++)
        {
            var (sin,cos)=MathF.SinCos(i*MathF.PI/5);
            var next=center+new Vector2(sin,-cos)*(i%2==0 ? radius : radius*.46f);
            draw.AddTriangleFilled(center,last,next,color);
            last=next;
        }
    }

    internal static bool Icon(FontAwesomeIcon icon,string id,string tip)
    {
        var size=ImGui.GetFrameHeight();
        var clicked=ImGui.Button("##"+id,new Vector2(size));
        Glyph(icon,ImGui.GetItemRectMin()+new Vector2(size/2));
        HumanLookControls.ItemTooltip(tip);
        return clicked;
    }

    internal static void Glyph(FontAwesomeIcon icon,Vector2 center)
    {
        using var font=ImRaii.PushFont(UiBuilder.IconFont);
        var label=icon.ToIconString();
        var origin=center-ImGui.CalcTextSize(label)/2;
        ImGui.GetWindowDrawList().AddText(new Vector2(MathF.Round(origin.X),MathF.Round(origin.Y)),
            ImGui.GetColorU32(ImGuiCol.Text),label);
    }

    internal static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    internal static string Join(string parent,string leaf) => parent.Length==0 ? leaf : parent+"/"+leaf;
    internal static string Parent(string path) => path.LastIndexOf('/') is var i && i>=0 ? path[..i] : "";
    internal static string Leaf(string path) => path[(path.LastIndexOf('/')+1)..];
    internal static bool Inside(string path,string branch) => Names.Equals(path,branch) ||
        path.StartsWith(branch+"/",StringComparison.OrdinalIgnoreCase);
    internal static IEnumerable<string> Ancestors(string path)
    {
        while (path.Length>0) { yield return path; path=Parent(path); }
    }

    internal static string? CheckMove(string source,string target,IEnumerable<string> paths)
    {
        if (target.Length==0 || AppearanceForm.Check("",target,"")!=null) return "Choose a valid folder name.";
        if (source.Length>0 && target.StartsWith(source+"/",StringComparison.OrdinalIgnoreCase))
            return "A folder cannot move inside itself.";
        foreach (var path in paths)
        {
            if (source.Length>0 && Inside(path,source))
            {
                if (AppearanceForm.Check("",target+path[source.Length..],"")!=null)
                    return "A nested folder would exceed the path or depth limit.";
            }
            else if (Inside(path,target)) return "That folder already exists.";
        }
        return null;
    }

    internal static string[] Rewrite(IEnumerable<string> paths,string from,string? to)
    {
        var result=new HashSet<string>(Names);
        foreach (var path in paths)
        {
            if (from.Length==0 || !Inside(path,from)) result.Add(path);
            else if (to!=null) result.Add(to+path[from.Length..]);
        }
        if (to!=null) result.Add(to);
        return result.OrderBy(x=>x,Names).ToArray();
    }

    internal static string[] Tree(IEnumerable<string> folders) =>
        folders.SelectMany(Ancestors).Distinct(Names)
            .OrderBy(x=>x.Replace('/','\0'),Names).ToArray();
}
