using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.UI.Windows.Specialized;

internal static class CapturePathList
{
    public static unsafe void Draw(IReadOnlyList<string> paths, Action<string> remove)
    {
        ImBrio.SeparatorText($"路径清单（{paths.Count:N0} 条）");
        using var child = ImRaii.Child("##capture_paths", new Vector2(0, 120), border: true);
        if(!child.Success || paths.Count == 0) return;
        string? removed = null;
        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        try
        {
            clipper.Begin(paths.Count);
            while(clipper.Step())
            {
                for(int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                {
                    if(ImGui.SmallButton($"移除##capture_path_{i}")) removed = paths[i];
                    ImGui.SameLine();
                    ImGui.TextUnformatted(paths[i]);
                }
            }
            clipper.End();
        }
        finally { clipper.Destroy(); }
        if(removed != null) remove(removed);
    }
}
