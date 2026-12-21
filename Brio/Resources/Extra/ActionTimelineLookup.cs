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
    internal static string MountName(Mount mount)
    {
        string name = mount.Singular.ToString();
        return string.IsNullOrWhiteSpace(name) ? "未命名坐骑" : name;
    }

    internal static string ModelKey(ModelChara row) => $"{(row.Type == 3 ? 'm' : 'd')}{row.Model:D4}";

    internal static string MotionModel(string key)
    {
        if(!key.StartsWith("mount_sp/", StringComparison.Ordinal)) return "";
        var end = key.IndexOf('/', 9);
        return end > 9 ? key[9..end] : "";
    }

    internal static string MotionTitle(string key)
    {
        var slash = key.IndexOf('/');
        var group = key[..slash];
        var motion = key[(slash + 1)..];
        var prefix = group switch
        {
            "flying_mount" => "飞行", "swim_mount" => "水中", "mount" => "地面", _ => "专属"
        };
        var title = motion switch
        {
            "mount_idle" => "骑乘待机", "mount_start" => "上坐骑", "mount_idle_start" => "进入骑乘待机",
            "mount_run" => "骑乘奔跑", "mount_walk" => "骑乘行走", "mount_jump" => "骑乘跳跃",
            "mount_dead" => "骑乘倒下", "mount_add_idle" => "附加待机",
            "battle_mount_idle" => "战斗待机", "battle_mount_run" => "战斗奔跑",
            "mount_turn_loop_l" or "rider_turn_loop_l" => "骑手左转",
            "mount_turn_loop_r" or "rider_turn_loop_r" => "骑手右转",
            "u_swim_mt_start" => "水下骑乘开始",
            "mon_sp_a_start" => "特殊动作 A 起手", "mon_sp_b_start" => "特殊动作 B 起手",
            "mon_sp_a_loop" => "特殊动作 A 循环", "mon_sp_b_loop" => "特殊动作 B 循环",
            "event_action_start" => "剧情动作起手", "event_action_loop" => "剧情动作循环",
            "event_action_end" => "剧情动作结束", "start/call_start" => "召唤起手",
            "start/call_loop" => "召唤循环", "start/call_end" => "召唤结束",
            "idle" => "坐骑待机", "run" => "坐骑奔跑", "walk" => "坐骑行走",
            "walk_b" => "后退", "walk_l" => "向左走", "walk_r" => "向右走", "walk_sp" => "特殊行走",
            "run_l" => "向左跑", "run_r" => "向右跑", "turn_loop_l" => "坐骑左转", "turn_loop_r" => "坐骑右转",
            "falling" => "坠落", "glide" => "滑翔", "up" => "上升", "down" => "下降",
            "takeoff" => "起飞", "landing" => "着陆", "flying_dead" => "倒下",
            "rider_idle" => "骑手待机", "rider_run" => "骑手奔跑", "rider_glide" => "骑手滑翔",
            "rider_falling" => "骑手坠落",
            _ => motion
        };
        return $"{prefix} · {title}";
    }

    internal enum Stage { Action, Cast, Hit }

    internal static Dictionary<uint, string> MountsByAction(IEnumerable<Mount> mounts, ExcelSheet<MountAction> mountActions)
    {
        Dictionary<uint, List<string>> names = [];
        foreach(var mount in mounts)
        {
            var group = mount.MountAction.RowId;
            if(group == 0 || !mountActions.TryGetRow(group, out var actions))
                continue;

            var name = MountName(mount);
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
            string name = MountName(mount);
            var key = ModelKey(model);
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
        var category = Category(key);
        if(category == "坐骑")
        {
            if(mounts.TryGetValue(MotionModel(key), out var names))
                return $"[坐骑] {names} · {key}";
            return $"[坐骑] {MotionTitle(key)} · {key}";
        }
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
