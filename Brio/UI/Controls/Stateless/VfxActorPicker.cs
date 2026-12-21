using Brio.Entities.Actor;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System.Collections.Generic;

namespace Brio.UI.Controls.Stateless;

internal static class VfxActorPicker
{
    public static bool Draw(string label, string? fallback, IReadOnlyList<ActorEntity> actors,
        ActorEntity? selected, out ActorEntity? choice, string? missingName = null)
    {
        choice = selected;
        var preview = missingName != null ? $"已离场 · {missingName}" :
            selected != null ? Name(selected) : fallback ?? "请选择演员";
        ImGui.TextUnformatted(label);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        using var combo = ImRaii.Combo($"###actor_vfx_{label}", preview);
        if (!combo.Success) return false;
        if (fallback != null && ImGui.Selectable(fallback, selected == null && missingName == null))
        {
            choice = null;
            return true;
        }
        foreach (var actor in actors)
        {
            if (ImGui.Selectable(Name(actor), ReferenceEquals(selected, actor)))
            {
                choice = actor;
                return true;
            }
        }
        if (actors.Count == 0) ImGui.TextDisabled("当前没有可用演员");
        return false;
    }

    private static string Name(ActorEntity actor) => $"{actor.FriendlyName}  #{actor.GameObject.ObjectIndex}";
}
