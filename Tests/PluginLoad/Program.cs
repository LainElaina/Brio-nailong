using System.Reflection;
using System.Runtime.Loader;
using Brio.UI.Entitites;

var rows = new List<Row> { new("a"), new("b"), new("b"), new ImageRow("b"), new("c") };
var picks = new BatchSelection<Row>();
picks.Click(rows, rows[4], false, false);
picks.Click(rows, rows[2], true, false);
if (picks.Count != 3 || !picks.Contains(rows[3])) throw new Exception("Reverse range");
picks.Click(rows, rows[3], true, false);
if (picks.Count != 2 || picks.Contains(rows[2])) throw new Exception("Range shrink");
picks.Click(rows, rows[0], false, false);
picks.Click(rows, rows[1], true, true);
if (picks.Count != 4) throw new Exception("Additive range");
Console.WriteLine("PASS Shift range, reverse, resize and Ctrl+Shift");
picks.Click(rows, rows[1], false, false);
picks.SameName(rows, r => r.Name);
if (picks.Count != 2 || !picks.Contains(rows[1]) || !picks.Contains(rows[2])) throw new Exception("Same name");
picks.Retain([rows[1], new Row("b")]);
if (picks.Count != 1 || picks.Contains(rows[2])) throw new Exception("Reused identity");
picks.Retain([]);
if (picks.Anchor != null || picks.Count != 0) throw new Exception("Stale anchor");
Console.WriteLine("PASS exact same kind/name, stale rows and reused identities");

// Exercise the actual preview service, including the renderer process, with a
// memory-loaded DLL and a texture sink in place of the game's graphics device.
if (args.Length != 2) throw new ArgumentException("Expected extracted plugin folder and game/sqpack");
var bin = Path.GetFullPath(args[0]);
var home = Environment.GetEnvironmentVariable("DALAMUD_HOME")!;
AssemblyLoadContext.Default.Resolving += (ctx, id) =>
{
    foreach (var folder in new[] { bin, home })
    {
        var path = Path.Combine(folder, id.Name + ".dll");
        if (File.Exists(path)) return ctx.LoadFromAssemblyPath(path);
    }
    return null;
};
using var input = File.OpenRead(Path.Combine(bin, "Brio.dll"));
var dll = AssemblyLoadContext.Default.LoadFromStream(input);
if (dll.Location != "") throw new Exception("Expected in-memory load");
var root = dll.GetType("Brio.Brio", true)!.GetProperty("PluginDirectory", BindingFlags.Static | BindingFlags.NonPublic)!;
var type = dll.GetType("Brio.Services.FViewerPreview", true)!;
var provider = type.GetConstructors()[0].GetParameters()[0].ParameterType;
var mock = DispatchProxy.Create(provider, typeof(TextureSink));
IDisposable Start() => (IDisposable)Activator.CreateInstance(type, mock, args[1])!;
string Status(IDisposable viewer) => (string)type.GetProperty("Status")!.GetValue(viewer)!;
bool Failed(IDisposable viewer) => (bool)type.GetProperty("Failed")!.GetValue(viewer)!;

void CheckMissing(string? path, string expected)
{
    root.SetValue(null, path);
    using var viewer = Start();
    if (!SpinWait.SpinUntil(() => Failed(viewer), 3000) || !Status(viewer).Contains(expected))
        throw new Exception(Status(viewer));
    Console.WriteLine("PASS " + Status(viewer));
}

CheckMissing(null, "安装位置");
CheckMissing(Path.Combine(bin, "absent"), "FViewerHost.exe");
root.SetValue(null, bin);
using (var service = Start())
{
    foreach (var path in new[] { "vfx/action/ab_swd_abl029/eff/ab_swd029_t0p.avfx",
                                 "bgcommon/vfx/eff/w_fire208n1y.avfx",
                                 "vfx/action/ab_2bw015/eff/ab_2bw015c1c.avfx" })
    {
        type.GetMethod("Select")!.Invoke(service, [path]);
        int before = TextureSink.Count;
        var deadline = Environment.TickCount64 + 48000;
        do
        {
            type.GetMethod("Update")!.Invoke(service, null);
            if (Failed(service) || Environment.TickCount64 >= deadline) throw new Exception(Status(service));
            Thread.Sleep(20);
        } while (TextureSink.Count < before + 3 || type.GetProperty("Image")!.GetValue(service) == null);
        Console.WriteLine("PASS memory load " + path);
    }
}
if (!SpinWait.SpinUntil(() => TextureSink.Count == TextureSink.Disposed, 2500)) throw new Exception("Texture leak");
Console.WriteLine($"PASS released {TextureSink.Disposed} textures");

public class TextureSink : DispatchProxy
{
    public static int Count, Disposed;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "Dispose") { Interlocked.Increment(ref Disposed); return null; }
        if (method.Name != "CreateFromImageAsync") throw new Exception(method.Name);
        var data = (ReadOnlyMemory<byte>)args![0]!;
        if (data.Length < 1000 || !data.Span.Slice(1,3).SequenceEqual("PNG"u8)) throw new Exception("Invalid PNG");
        Interlocked.Increment(ref Count);
        var imageType = method.ReturnType.GetGenericArguments()[0];
        var view = Create(imageType, typeof(TextureSink));
        return typeof(Task).GetMethod("FromResult")!.MakeGenericMethod(imageType).Invoke(null, [view]);
    }
}

internal record Row(string Name);
internal record ImageRow(string Name) : Row(Name);
