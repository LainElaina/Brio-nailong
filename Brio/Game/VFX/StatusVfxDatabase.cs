using System;
using System.Collections.Generic;
using Brio.Resources;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Brio.Game.VFX;

public static class StatusVfxDatabase
{
    private static readonly HashSet<string> Paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static bool _loaded;

    public static IReadOnlyCollection<string> AllPaths
    {
        get
        {
            EnsureLoaded();
            return Paths;
        }
    }

    public static bool IsStatusVfxPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        EnsureLoaded();
        return Paths.Contains(path.Trim());
    }

    public static void Rebuild()
    {
        Paths.Clear();
        _loaded = false;
        EnsureLoaded();
    }

    private static void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;
        try
        {
            foreach (Status item in GameDataProvider.Instance.GetExcelSheet<Status>())
            {
                foreach (string vfxPath in GetVfxPaths(item))
                {
                    Paths.Add(vfxPath);
                }
            }
            Brio.Log.Info($"[StatusVfx] 状态特效路径库已构建：{Paths.Count} 条");
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "构建状态特效路径库失败");
        }
    }

    public static List<string> GetVfxPaths(Status status)
    {
        List<string> list = new List<string>();
        string text = ToVfxPath(status.HitEffect.ValueNullable?.Location.ValueNullable?.Location.ExtractText());
        if (!string.IsNullOrEmpty(text))
        {
            list.Add(text);
        }
        Collection<RowRef<Lumina.Excel.Sheets.VFX>>? collection = status.VFX.ValueNullable?.VFX;
        if (collection.HasValue)
        {
            foreach (RowRef<Lumina.Excel.Sheets.VFX> item in collection.Value)
            {
                string text2 = ToVfxPath(item.ValueNullable?.Location.ExtractText());
                if (!string.IsNullOrEmpty(text2) && !list.Contains(text2))
                {
                    list.Add(text2);
                }
            }
        }
        return list;
    }

    private static string ToVfxPath(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }
        if (!key.StartsWith("vfx/", StringComparison.OrdinalIgnoreCase))
        {
            return "vfx/common/eff/" + key + ".avfx";
        }
        return key;
    }
}
