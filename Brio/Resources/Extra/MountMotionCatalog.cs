using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using ActionSheet = Lumina.Excel.Sheets.Action;

namespace Brio.Resources.Extra;

internal sealed class MountMotionCatalog
{
    internal sealed record Ride(ushort Id, string Model, string Label, ushort Seats);
    internal sealed record Motion(ushort Id, string Key, string Label, string Model, bool Rider, int Group)
    {
        internal bool Matches(Ride ride, int group, string query)
            => (Model.Length == 0 || ride.Model == Model) && (group == 0 || Group == group) &&
               (Label.Contains(query, StringComparison.OrdinalIgnoreCase) || Key.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    internal readonly List<Ride> Rides = [];
    internal readonly List<Motion> Motions = [];

    internal MountMotionCatalog(GameDataProvider game)
    {
        var models = game.GetExcelSheet<ModelChara>();
        foreach(var mount in game.FilteredMounts)
        {
            if(mount.RowId is 0 or > (uint)short.MaxValue || !models.TryGetRow(mount.ModelChara.RowId, out var row) ||
               row.Type is not (2 or 3) || row.Model == 0) continue;
            string model = ActionTimelineLookup.ModelKey(row);
            var name = ActionTimelineLookup.MountName(mount);
            Rides.Add(new((ushort)mount.RowId, model, $"{name}  #{mount.RowId} · {model} · 模型 {row.RowId}", mount.ExtraSeats));
        }

        var named = new Dictionary<uint, List<string>>();
        var mountKeys = new HashSet<uint>();
        foreach(var row in game.ActionTimelines)
            if(row.Key.ToString().StartsWith("mount_sp/", StringComparison.Ordinal)) mountKeys.Add(row.RowId);
        foreach(var skill in game.GetExcelSheet<ActionSheet>())
        {
            void Add(uint id, string suffix)
            {
                if(!mountKeys.Contains(id)) return;
                string name = skill.Name.ToString();
                if(string.IsNullOrWhiteSpace(name)) return;
                if(!named.TryGetValue(id, out var list)) named[id] = list = [];
                list.Add($"{name}{suffix} #{skill.RowId}");
            }
            Add(skill.AnimationEnd.RowId, "");
            Add(skill.ActionTimelineHit.RowId, "（命中）");
        }

        foreach(var row in game.ActionTimelines)
        {
            if(row.RowId is 0 or > ushort.MaxValue) continue;
            string key = row.Key.ToString();
            if(ActionTimelineLookup.Category(key) != "坐骑") continue;
            var model = ActionTimelineLookup.MotionModel(key);
            var group = key.Split('/')[0] switch { "mount" => 1, "flying_mount" => 2, "swim_mount" => 3, _ => 4 };
            bool rider = group == 1 || key.Contains("/rider_", StringComparison.Ordinal);
            var title = named.TryGetValue(row.RowId, out var names) ? string.Join("、", names)
                : ActionTimelineLookup.MotionTitle(key);
            Motions.Add(new((ushort)row.RowId, key, $"{row.RowId}  {title}", model, rider, group));
        }
    }
}
