using System;
using System.Collections.Generic;
using System.IO;

namespace Brio.Resources.Extra;

internal static class DualBoundVfx
{
    private static readonly Lazy<HashSet<string>> Paths = new(() =>
    {
        using var stream = typeof(DualBoundVfx).Assembly.GetManifestResourceStream("Brio.Resources.Embedded.Data.avfx_dual_bound.txt");
        if(stream == null) return [];
        using var reader = new StreamReader(stream);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while(reader.ReadLine() is { } path)
            paths.Add(path);
        return paths;
    });

    public static bool Contains(string path) => Paths.Value.Contains(path);
}
