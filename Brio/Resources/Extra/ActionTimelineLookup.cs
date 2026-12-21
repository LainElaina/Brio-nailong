using System;
using System.Collections.Generic;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using ActionSheet = Lumina.Excel.Sheets.Action;

namespace Brio.Resources.Extra;

// Resolve references against the running client's sheets. A mount ID, a cast
// row and a skill ID are all different from a playable ActionTimeline row.
internal static class ActionTimelineLookup
{
    internal enum Stage { Action, Cast, Hit }

    internal static Dictionary<uint, string> MountsByAction(IEnumerable<Mount> mounts, ExcelSheet<MountAction> mountActions)
    {
        Dictionary<uint, List<string>> names = [];
        foreach(var mount in mounts)
        {
            var group = mount.MountAction.RowId;
            if(group == 0 || !mountActions.TryGetRow(group, out var actions))
                continue;

            var name = mount.Singular.ToString();
            if(string.IsNullOrWhiteSpace(name)) continue;
            string alias = $"{name} (坐骑#{mount.RowId})";
            foreach(var row in actions.Action)
            {
                if(row.RowId == 0) continue;
                if(!names.TryGetValue(row.RowId, out var list))
                    names[row.RowId] = list = [];
                if(!list.Contains(alias)) list.Add(alias);
            }
        }
        Dictionary<uint, string> results = [];
        foreach(var (id, aliases) in names)
            results[id] = string.Join("、", aliases);
        return results;
    }

    internal static IEnumerable<(uint TimelineId, Stage Phase)> Stages(ActionSheet action, ExcelSheet<ActionCastTimeline> casts)
    {
        var main = action.AnimationEnd.RowId;
        if(main != 0) yield return (main, Stage.Action);

        uint start = 0;
        var cast = action.AnimationStart.RowId;
        if(cast != 0 && casts.TryGetRow(cast, out var row))
            start = row.Name.RowId;
        if(start != 0 && start != main) yield return (start, Stage.Cast);

        var hit = action.ActionTimelineHit.RowId;
        if(hit != 0 && hit != main && hit != start) yield return (hit, Stage.Hit);
    }

    // A model can be shared by multiple mounts. Keep every alias, but use
    // only explicit mount_sp model segments, never a generic monster key.
    internal static Dictionary<string, string> MountsByModel(IEnumerable<Mount> mounts, ExcelSheet<ModelChara> models)
    {
        Dictionary<string, List<string>> names = [];
        foreach(var mount in mounts)
        {
            if(!models.TryGetRow(mount.ModelChara.RowId, out var model) || model.Model == 0 || model.Type is not (2 or 3))
                continue;
            string name = mount.Singular.ToString();
            if(string.IsNullOrWhiteSpace(name)) continue;
            var key = $"{(model.Type == 3 ? 'm' : 'd')}{model.Model:D4}";
            if(!names.TryGetValue(key, out var list))
                names[key] = list = [];
            list.Add($"{name} (坐骑#{mount.RowId})");
        }
        Dictionary<string, string> results = [];
        foreach(var (key, aliases) in names)
            results[key] = string.Join("、", aliases);
        return results;
    }

    internal static string Describe(string key, IReadOnlyDictionary<string, string> mounts)
    {
        if(key.StartsWith("mount_sp/", StringComparison.Ordinal))
        {
            int end = key.IndexOf('/', 9);
            if(end > 9 && mounts.TryGetValue(key[9..end], out var names))
                return $"[坐骑] {names} · {key}";
        }
        var category = Category(key);
        return category.Length == 0 ? key : $"[{category}] {key}";
    }

    internal static string Category(string key)
    {
        var slash = key.IndexOf('/');
        if(slash <= 0) return string.Empty;
        return key[..slash] switch
        {
            "mount" or "mount_sp" or "flying_mount" or "swim_mount" => "坐骑",
            "mon_sp" => "怪物",
            "human_sp" => "人形",
            "event" or "event_base" => "剧情",
            "emote" or "emote_sp" => "情感动作",
            "facial" => "表情",
            "magic" => "魔法",
            "ability" => "能力",
            "ws" => "战技",
            "normal_hit" => "命中",
            "battle" => "战斗",
            "pc_contentsaction" => "任务技能",
            "limitbreak" => "极限技",
            "music" => "演奏",
            "fishing_chair" => "钓鱼",
            _ => string.Empty,
        };
    }
}
