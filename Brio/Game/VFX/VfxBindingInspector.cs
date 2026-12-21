using System;
using System.Collections.Concurrent;
using System.IO;
using Brio.Game.Core;
using Lumina.Data;

namespace Brio.Game.VFX;

public static class VfxBindingInspector
{
    private const int MaxProbeBytes = 8388608;

    private static readonly ConcurrentDictionary<string, bool> ActorBoundCache = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, string> ReasonCache = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static int _probeLogged;

    public static int MaxProbeLogs { get; set; } = 5;

    public static bool IsActorBound(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        string text = path.Trim();
        if (ActorBoundCache.TryGetValue(text, out var value))
        {
            return value;
        }
        bool flag = Detect(text, out string reason);
        ActorBoundCache[text] = flag;
        ReasonCache[text] = reason;
        if (_probeLogged < MaxProbeLogs)
        {
            _probeLogged++;
            Brio.Log.Info($"[BrioVfx] 特效绑定判定：{(flag ? "actor-bound（必须挂角色）" : "静态（可单独生成）")} 依据={reason} path={text}");
        }
        return flag;
    }

    public static string Describe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "空路径";
        }
        IsActorBound(path);
        if (!ReasonCache.TryGetValue(path.Trim(), out string? value))
        {
            return "未命中";
        }
        return value;
    }

    public static void ClearCache()
    {
        ActorBoundCache.Clear();
        ReasonCache.Clear();
        _probeLogged = 0;
    }

    private static bool Detect(string path, out string reason)
    {
        if (StatusVfxDatabase.IsStatusVfxPath(path))
        {
            reason = "状态特效路径库";
            return true;
        }
        if (path.StartsWith("vfx/action/", StringComparison.OrdinalIgnoreCase))
        {
            reason = "vfx/action 前缀";
            return true;
        }
        if (ProbeBoneBindings(path, out var items, out var boundItems) < 0)
        {
            reason = "avfx 读取/解析失败，按静态处理";
            return false;
        }
        if (boundItems > 0)
        {
            reason = $"AVFX 绑定点 {boundItems}/{items} 条时间线条目";
            return true;
        }
        reason = $"AVFX 无绑定点（{items} 条时间线条目）";
        return false;
    }

    private unsafe static int ProbeBoneBindings(string path, out int items, out int boundItems)
    {
        items = 0;
        boundItems = 0;
        try
        {
            if (!string.Equals(Path.GetExtension(path), ".avfx", StringComparison.OrdinalIgnoreCase))
            {
                return -1;
            }
            FileResource? file = Brio.DataManager.GetFile(path);
            if (file == null)
            {
                return -1;
            }
            byte[] data = file.Data;
            if (data == null || data.Length <= 8)
            {
                return -1;
            }
            int len = Math.Min(data.Length, 8388608);
            fixed (byte* data2 = data)
            {
                VFXService.ProbeActorBindings(data2, len, out items, out boundItems);
            }
            return 0;
        }
        catch (Exception exception)
        {
            Brio.Log.Debug(exception, "[BrioVfx] 读取 avfx 判定绑定点失败（按静态处理）: " + path);
            return -1;
        }
    }
}
