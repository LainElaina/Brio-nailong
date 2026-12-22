using System;
using System.Collections.Generic;
using System.IO;

namespace Brio.Resources.Extra;

internal static class AvfxTimeline
{
    private static readonly Lazy<Dictionary<string, int>> Estimates = new(() => Read("avfx_timeline.csv"));
    private static readonly Lazy<Dictionary<string, int>> Original = new(() => Read("avfx_durations.csv"));

    public static void WarmUp()
    {
        _ = Estimates.Value;
        _ = Original.Value;
    }

    public static int Count => Estimates.Value.Count;
    public static int Estimate(string path) => Estimates.Value.GetValueOrDefault(path.Replace('\\', '/'));

    public static string Describe(string path)
    {
        if (Original.Value.TryGetValue(path, out var ms))
            return $"内置时长表 · {ms / 1000.0:0.###} 秒";
        int estimate = Estimate(path);
        return estimate > 0
            ? $"国服时间轴估算 · {estimate / 1000.0:0.###} 秒（不含粒子余辉）"
            : "时长未知 · 可能循环或由外部控制";
    }

    private static Dictionary<string, int> Read(string name)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var stream = typeof(AvfxTimeline).Assembly.GetManifestResourceStream("Brio.Resources.Embedded.Data." + name);
        if (stream == null) return result;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } row)
        {
            var fields = row.Split(',', 3);
            if (fields.Length >= 2 && int.TryParse(fields[1], out int ms) && ms > 0)
                result[fields[0]] = ms;
        }
        return result;
    }
}
