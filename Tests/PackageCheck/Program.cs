using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

// Only invoke managed helpers in a package built from this checkout. Never start the plugin.
if (args.Length < 2) throw new ArgumentException("Expected package.zip, scratch folder, optional ffmpeg.exe");
var output = Path.GetFullPath(args[1]);
var bin = Path.Combine(output, "bin-" + Guid.NewGuid().ToString("N"));
ZipFile.ExtractToDirectory(args[0], bin);
var host = Environment.GetEnvironmentVariable("DALAMUD_HOME") ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncherCN", "addon", "Hooks", "dev");
AssemblyLoadContext.Default.Resolving += (ctx, id) =>
{
    foreach (var dir in new[] { bin, host })
    {
        string path = Path.Combine(dir, id.Name + ".dll");
        if (File.Exists(path)) return ctx.LoadFromAssemblyPath(path);
    }
    return null;
};
static void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}
var asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(bin, "Brio.dll"));
var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(bin, "Brio.json"))).RootElement;
var nailong = asm.GetName().Version! >= new Version(0, 8, 2, 2);
Check(manifest.GetProperty("Name").GetString() == (nailong ? "Brio 奶龙版" : "Brio Plus") &&
    manifest.GetProperty("InternalName").GetString() == "Brio" &&
    manifest.GetProperty("DalamudApiLevel").GetInt32() == 15 &&
    manifest.GetProperty("AssemblyVersion").GetString() == asm.GetName().Version!.ToString(), "CN manifest " + asm.GetName().Version);
Check(File.Exists(Path.Combine(bin, "runtimes/win-x64/native/blake3_dotnet.dll")), "native x64 dependency");
foreach (var reference in asm.GetReferencedAssemblies()) Assembly.Load(reference);
Check(asm.GetTypes().Length > 100, "resolve plugin types against CN host");
string Resource(string name)
{
    using var stream = asm.GetManifestResourceStream("Brio.Resources.Embedded." + name)!;
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd();
}
var bones = JsonDocument.Parse(Resource("Language.en.json")).RootElement.GetProperty("bones");
Check(bones.GetProperty("n_root").GetString() == "根骨骼", "Chinese translations");
foreach (var icon in new[] { "Head", "UnknownIcon", "IconBorder", "StatusEffect", "LegacyTattoo" })
{
    using var stream = asm.GetManifestResourceStream($"Brio.Resources.Embedded.Images.{icon}.png")!;
    using var png = new Bitmap(stream);
    Check(png.Width > 0 && png.Height > 0, icon);
}
if (asm.GetName().Version!.Build == 1) return;
if (args[0].EndsWith("-r3.zip", StringComparison.OrdinalIgnoreCase) ||
    asm.GetType("Brio.Services.NailongLaugh") != null)
{
    Check(manifest.GetProperty("IconUrl").GetString() == "https://raw.githubusercontent.com/LainElaina/Brio-nailong/main/Resources/Images/Nailong.png",
        "Nailong plugin icon URL");
    using var large = new Bitmap(Path.Combine(bin, "images", "icon.png"));
    using var imageStream = asm.GetManifestResourceStream("Brio.Resources.Embedded.Images.Nailong.png")!;
    using var small = new Bitmap(imageStream);
    Check(large.Width == 256 && large.Height == 256 && small.Width == 64 && small.Height == 64, "launcher and embedded icons");
    using var sound = asm.GetManifestResourceStream("Brio.Resources.Embedded.Sounds.NailongLaugh.wav")!;
    using var player = new System.Media.SoundPlayer(sound);
    player.Load();
    Check(player.IsLoadCompleted && sound.Length == 108044 && File.Exists(Path.Combine(bin, "ThirdParty/Nailong/LICENSE.txt")),
        "offline 2.25s PCM laugh and source notice");
    var settings = Activator.CreateInstance(asm.GetType("Brio.Config.InterfaceConfiguration", true)!)!;
    Check((bool)settings.GetType().GetProperty("PlayNailongLaugh")!.GetValue(settings)!, "click sound enabled by default");
    var laughType = asm.GetType("Brio.Services.NailongLaugh", true)!;
    using var laugh = (IDisposable)Activator.CreateInstance(laughType)!;
    var play = laughType.GetMethod("Play")!.CreateDelegate<Action<bool>>(laugh);
    var active = laughType.GetField("_playing", BindingFlags.NonPublic | BindingFlags.Instance)!;
    play(false);
    Check(active.GetValue(laugh) == null, "muted click does not start audio");
    if (args.Contains("--play-laugh"))
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        play(true);
        var first = active.GetValue(laugh);
        play(true);
        Check(first != null && ReferenceEquals(first, active.GetValue(laugh)), "rapid clicks share one playback");
        Check(SpinWait.SpinUntil(() => active.GetValue(laugh) == null, 6000) && timer.ElapsedMilliseconds >= 2000,
            "Windows playback completed and released the player");
    }
    laugh.Dispose();
    play(true);
    Check(active.GetValue(laugh) == null, "unloaded plugin cannot start audio");
}
if (asm.GetName().Version! >= new Version(0, 8, 2, 1))
{
    using var data = asm.GetManifestResourceStream("Brio.Resources.Embedded.Data.WorldObjectPaths.json.gz")!;
    var pathType = asm.GetType("Brio.Resources.Extra.PathDatabase", true)!;
    var storeType = asm.GetType("Brio.Resources.Extra.PathStore", true)!;
    var db = pathType.GetMethod("LoadFromGz")!.Invoke(null, [data, Activator.CreateInstance(storeType), Activator.CreateInstance(storeType)])!;
    var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var (property, extension, count) in new[] { ("Models", ".mdl", 149816), ("Vfx", ".avfx", 52972), ("SharedGroups", ".sgb", 7788) })
    {
        var index = pathType.GetProperty(property)!.GetValue(db)!;
        var paths = (System.Collections.IEnumerable)index.GetType().GetProperty("Paths")!.GetValue(index)!;
        var size = known.Count;
        var pathField = asm.GetType("Brio.Resources.Extra.GamePathInfo", true)!.GetProperty("Path")!;
        foreach (var entry in paths)
        {
            string path = (string)pathField.GetValue(entry)!;
            if (!path.EndsWith(extension, StringComparison.Ordinal) || !known.Add(path))
                throw new InvalidDataException(path);
        }
        Check(known.Count - size == count, $"{property} {count} unique paths");
    }
    var missing = (IReadOnlyList<string>)pathType.GetProperty("MissingPreviewPaths")!.GetValue(db)!;
    if (nailong)
    {
        Check(asm.GetType("Brio.Brio", true)!.GetField("Name")!.GetRawConstantValue()!.Equals("Brio 奶龙版")
              && manifest.GetProperty("RepoUrl").GetString() == "https://github.com/LainElaina/Brio-nailong", "title and repository");
        foreach (var (kind, expected) in new[] { ("BulkThumbnail", 8916), ("BulkVfxCapture", 7386) })
        {
            var cap = asm.GetType($"Brio.Capabilities.World.{kind}Capability", true)!;
            var queue = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(cap);
            var entries = new List<string>();
            cap.GetField("<Paths>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(queue, entries);
            cap.GetMethod("AddPaths")!.Invoke(queue, [missing.Concat(missing)]);
            Check(entries.Count == expected && entries.Distinct().Count() == expected, $"{kind} queue {expected} unique entries");
        }
        var catalog = asm.GetType("Brio.Resources.Extra.MountMotionCatalog", true)!;
        var rideType = catalog.GetNestedType("Ride", BindingFlags.NonPublic)!;
        var motionType = catalog.GetNestedType("Motion", BindingFlags.NonPublic)!;
        var ride = Activator.CreateInstance(rideType, [(ushort)419, "m0996", "星芒雪橇", (ushort)0])!;
        var motion = Activator.CreateInstance(motionType, [(ushort)15086, "mount_sp/m0996/mon_sp001", "15086  星芒铃铛", "m0996", false, 4])!;
        var other = Activator.CreateInstance(rideType, [(ushort)1, "d0001", "专属陆行鸟", (ushort)0])!;
        var matches = motionType.GetMethod("Matches", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Check((bool)matches.Invoke(motion, [ride, 4, "星芒"])! && (bool)matches.Invoke(motion, [ride, 0, "15086"])!
            && !(bool)matches.Invoke(motion, [other, 0, ""])! && !(bool)matches.Invoke(motion, [ride, 1, ""])!,
            "mount model and category filtering");
    }
    Check(missing.All(known.Contains) && missing.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 16302
        && missing.Count(s => s.EndsWith(".mdl")) == 8070 && missing.Count(s => s.EndsWith(".sgb")) == 846
        && missing.Count(s => s.EndsWith(".avfx")) == 7386, "preview backlog is a subset of the catalog");

    using var clientData = asm.GetManifestResourceStream("Brio.Resources.Embedded.Data.WorldObjectPaths.json.gz")!;
    var legacy = new HashSet<string>();
    Func<string, bool> unavailable = path => { legacy.Add(path); return false; };
    var filtered = pathType.GetMethod("LoadForClient")!.Invoke(null,
        [clientData, Activator.CreateInstance(storeType), Activator.CreateInstance(storeType), unavailable])!;
    Check(legacy.Count == 209 && legacy.IsSubsetOf(known) && !legacy.Overlaps(missing), "only unmatched legacy paths need client validation");
    if (nailong)
    {
        var previews = asm.GetType("Brio.Services.ModelPreviewService", true)!;
        var resolver = new AssemblyDependencyResolver(Path.Combine(bin, "Brio.dll"));
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
            resolver.ResolveUnmanagedDllToPath(name) is string lib ? System.Runtime.InteropServices.NativeLibrary.Load(lib) : 0;
        var decode = previews.GetMethod("Decode")!.CreateDelegate<Func<byte[], byte[]>>();
        byte[] pixel = Convert.FromBase64String("UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA");
        Check(decode(pixel).AsSpan(0, 8).SequenceEqual(new byte[] {137, 80, 78, 71, 13, 10, 26, 10}), "decode WebP with packaged native library");
        try { decode(new byte[12]); throw new Exception("invalid image accepted"); }
        catch (InvalidDataException) { Check(true, "reject invalid preview"); }
        var address = previews.GetMethod("Address")!.CreateDelegate<Func<string, ushort, string?>>();
        var readCode = pathType.GetMethod("PreviewCode")!;
        var codes = readCode.CreateDelegate<Func<string, ushort>>(db);
        var clientCodes = readCode.CreateDelegate<Func<string, ushort>>(filtered);
        var all = known.Where(p => p.EndsWith(".mdl")).Order(StringComparer.Ordinal).ToArray();
        var previewRows = string.Concat(all.Select(p => $"{p}\t{codes(p)}\n"));
        Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(previewRows))) ==
            "10C2F44160AF4854DFFDD6DC4477E63507412F30138D15A409477E0CBCBF0299", "snapshot of all path-to-preview mappings");
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in all)
        {
            var code = codes(path);
            if (clientCodes(path) != (legacy.Contains(path) ? 0 : code)) throw new InvalidDataException(path);
            string? url = address(path, code);
            if (code is 1 or 2)
            {
                if (url == null || !urls.Add(url)) throw new InvalidDataException(path);
            }
            else if (url != null || (code >= 4 && !path.StartsWith("chara/"))) throw new InvalidDataException(path);
        }
        Check(urls.Count == 123323 && all.Count(p => codes(p) == 2) == 19542, "unique confirmed preview URLs");
        Check(all.Count(p => codes(p) >= 4) == 18126 && all.Where(p => codes(p) >= 4).Select(codes).Distinct().Count() == 4653,
            "in-game icon references");
        Check(all.Count(p => codes(p) == 3) == 8070 && missing.Where(p => p.EndsWith(".mdl")).All(p => codes(p) == 3),
            "skip all known missing models");
        Check(codes("bg/ffxiv/fst_f1/twn/common/bgparts/f1t0_a0_drglo.mdl") == 0 &&
            codes("bg/ffxiv/fst_f1/twn/f1ta/bgparts/f1t0_a0_drglo.mdl") == 1 &&
            codes("bg/ex1/01_roc_r2/common/bgparts/r200_a0_itm14.mdl") == 2 &&
            codes("chara/weapon/w0101/obj/body/b0010/model/w0101b0010.mdl") == 30295, "directory-specific exceptions");
        Check(urls.Contains("https://xiv-preview.top/img/prev/m~bg~ex1~01_roc_r2~dun~r2d1~bgplate~0098.webp")
            && urls.Contains("https://xiv-preview.top/img/aqa_c1_m0005_0a.webp"), "XIV-preview path formats");
        Check(new[] { "bg/../file.mdl", "bg/file?x.mdl", "vfx/test.avfx", "https://example.org/file.mdl" }
            .All(path => address(path, 1) == null && address(path, 2) == null), "reject non-model and unsafe paths");

        var videoMethod = previews.GetMethod("ReadVideo", BindingFlags.NonPublic | BindingFlags.Static)!;
        var requests = new List<string>();
        async Task TestVideo(string? exe, bool limited)
        {
            requests.Clear();
            Func<string, CancellationToken, Task<byte[]>> get = (url, _) =>
            {
                requests.Add(url);
                if (limited) throw new HttpRequestException("test", null, System.Net.HttpStatusCode.TooManyRequests);
                return Task.FromResult(pixel);
            };
            var pending = (Task)videoMethod.Invoke(null, ["https://xiv-preview.top/img/avfx/test.mp4", exe, get, CancellationToken.None])!;
            await pending;
        }
        TestVideo(null, false).GetAwaiter().GetResult();
        Check(requests.SequenceEqual(["https://xiv-preview.top/img/avfx/test.webp"]), "no FFmpeg requests poster only");
        TestVideo("unused.exe", false).GetAwaiter().GetResult();
        Check(requests.Count == 2 && requests.Last().EndsWith(".webp"), "invalid MP4 falls back to WebP");
        try { TestVideo("unused.exe", true).GetAwaiter().GetResult(); throw new Exception("rate limit ignored"); }
        catch (HttpRequestException) { Check(requests.Count == 1, "no poster request when rate limited"); }
        var resolve = pathType.GetMethod("CatalogPreview")!.CreateDelegate<Func<string, string?>>(filtered);
        var mediaAddress = previews.GetMethod("MediaAddress")!.CreateDelegate<Func<string?, string?>>();
        var media = known.Where(p => !legacy.Contains(p) && !p.EndsWith(".mdl")).Order(StringComparer.Ordinal)
            .ToDictionary(p => p, p => resolve(p) ?? throw new InvalidDataException(p));
        var dualText = Resource("Data.avfx_dual_bound.txt").ReplaceLineEndings("\n");
        var dualPaths = dualText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Check(dualPaths.Length == 1954 && dualPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() == dualPaths.Length &&
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(dualText))) ==
                "44FAA1ED39A3A246A20C8F073481FE2728D7D011E8CACF653040186318DF5425", "1,954 unique CN dual-bound AVFX paths");
        var vfxIndex = pathType.GetProperty("Vfx")!.GetValue(filtered)!;
        var vfxPaths = vfxIndex.GetType().GetProperty("Paths")!.GetValue(vfxIndex)!;
        var catalogType = asm.GetType("Brio.UI.Windows.CatalogWindow", true)!;
        var selectDual = catalogType.GetMethod("LoadDualBoundVfx", BindingFlags.Static | BindingFlags.NonPublic)!;
        var candidates = (System.Collections.IEnumerable)selectDual.Invoke(null, [vfxPaths])!;
        var pathProperty = asm.GetType("Brio.Resources.Extra.GamePathInfo", true)!.GetProperty("Path")!;
        var expectedDual = dualPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string ReadPath(object item) => (string)pathProperty.GetValue(item)!;
        var actualDual = candidates.Cast<object>().Select(ReadPath).ToArray();
        Check(actualDual.Length == dualPaths.Length && expectedDual.SetEquals(actualDual) &&
            actualDual.SequenceEqual(((System.Collections.IEnumerable)vfxPaths).Cast<object>().Select(ReadPath).Where(expectedDual.Contains)),
            "dual-bound filter matches the available catalog in order");
        var signature = string.Concat(media.Select(x => $"{x.Key}\t{x.Value}\n"));
        Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(signature))) ==
            "D054245C7732740007D428D2032034433FBE7CE6CA793FBC3547C71857446AEF", "all SGB/AVFX full path mappings");
        var links = media.Where(pair => pair.Value != "").Select(pair => mediaAddress(pair.Value)).ToArray();
        Check(links.All(link => link != null) && links.Distinct().Count() == 52516 &&
            media.Count(x => x.Key.EndsWith(".sgb") && x.Value.EndsWith(".webp")) == 6942 &&
            links.Count(x => x!.EndsWith(".mp4")) == 16061 &&
            media["vfx/monster/m0295/eff/m0295idle_sp1c0c.avfx"] == "" &&
            media["vfx/monster/m0295/eff/m0295show_sp01c0h.avfx"].StartsWith("/img_override/") &&
            media["bg/ffxiv/sea_s1/shared/for_bg/sgbg_s1f3_p1_flow6b.sgb"].EndsWith("flow6B.webp"),
            "SGB and VFX media, overrides, exact letter case and distinct URLs");
        Check(new[] { "", "/img/../foo.webp", "//elsewhere/1.webp", "/img/a?b.mp4", "/img/x.html" }
            .All(x => mediaAddress(x) == null), "reject unsafe or absent media");
        var timings = asm.GetType("Brio.Resources.Extra.AvfxTimeline", true)!;
        var estimate = timings.GetMethod("Estimate")!.CreateDelegate<Func<string, int>>();
        var original = Resource("Data.avfx_durations.csv").Split('\n').Skip(1).Where(x => x.Length > 0)
            .Select(x => x.Split(',')).Where(x => int.Parse(x[1]) > 0).Select(x => x[0]).ToHashSet();
        var estimated = Resource("Data.avfx_timeline.csv").Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(x => x.Split(',')).ToArray();
        Check(estimated.Length == 22664 && original.Count == 17993 && original.IsSubsetOf(media.Keys) &&
            estimated.Select(x => x[0]).Distinct().Count() == estimated.Length &&
            estimated.All(x => media.ContainsKey(x[0]) && !original.Contains(x[0]) &&
                estimate(x[0]) == int.Parse(x[1]) && estimate(x[0]) == (int.Parse(x[2].Split('=')[1]) * 1000 + 30) / 60) &&
            estimate("other/d_fire0001_o.avfx") == 0, "unique timeline estimates with no basename fallback or overwritten values");
    }
    foreach (var (name, count) in new[] { ("Models", 149618), ("Vfx", 52961), ("SharedGroups", 7788) })
    {
        var index = pathType.GetProperty(name)!.GetValue(filtered)!;
        var paths = (System.Collections.IEnumerable)index.GetType().GetProperty("Paths")!.GetValue(index)!;
        Check(paths.Cast<object>().Count() == count, $"{name} after excluding unavailable legacy paths");
    }
}
var dtoType = asm.GetType("Brio.Services.Models.WorldObjectDTO", true)!;
var targetName = dtoType.GetProperty("ActorVfxTargetName")!;
var dto = Activator.CreateInstance(dtoType)!;
Check(targetName.GetValue(dto) == null, "legacy scene target defaults to null");
targetName.SetValue(dto, "测试角色");
Check((string?)targetName.GetValue(dto) == "测试角色", "actor binding property");
if (nailong)
{
    var caster = dtoType.GetProperty("ActorVfxCasterName")!;
    Check(caster.GetValue(dto) == null, "legacy caster follows target");
    caster.SetValue(dto, "施放者");
    Check((string?)targetName.GetValue(dto) == "测试角色" && (string?)caster.GetValue(dto) == "施放者", "independent caster and receiver");
}
object? Call(string type, string method, params object?[] values)
    => asm.GetType("Brio." + type, true)!.GetMethod(method, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, values);
var types = asm.GetType("Brio.Game.WorldObjects.WorldObjectType", true)!;
Check(string.Join(",", Enum.GetNames(types)) == "BgObject,StaticVfx,Prop,Furniture,ActorVfx,StatusVfx,TargetVfx", "scene type order");
var rows = Resource("Data.avfx_durations.csv").Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(row => row.Split(',')[0]).ToArray();
Check(rows.Length == 18003 && rows.Distinct().Count() == 18003, "AVFX resource and unique paths");
var flat = rows.Select(path => (string)Call("Core.OutputNaming", "Flatten", path)!).ToArray();
Check(flat.Distinct(StringComparer.OrdinalIgnoreCase).Count() == rows.Length &&
    rows.Zip(flat).All(pair => (bool)Call("Core.OutputNaming", "IsReversible", pair.First, pair.Second)!), "18,003 output names and round trips");
using var blank = new Bitmap(96, 96);
using var lit = new Bitmap(96, 96);
using (var graphics = Graphics.FromImage(lit)) graphics.FillRectangle(Brushes.White, 24, 24, 48, 48);
const string analysis = "Game.VFX.VfxFrameAnalysis";
Check((double)Call(analysis, "NonBlankFraction", blank, 8, 1)! == 0, "blank frame");
var coverage = ((double, double, int))Call(analysis, "DiffMetrics", lit, blank, null, 12, 0)!;
Check(coverage.Item1 == 0.25 && coverage.Item3 > 0, "frame difference");
const string encoder = "Game.VFX.VfxPreviewEncoder";
var frames = new[] { blank, lit, blank, lit };
var durations = new[] { 100, 120, 100, 120 };
var webp = Path.Combine(output, "预览 sample.webp");
var exe = (string)Call(encoder, "ResolveEncoder", "")!;
Check(exe == Path.Combine(bin, "tools", "libwebp", "img2webp.exe"), "bundled encoder");
object?[] web = [exe, frames, durations, webp, 80f, false, 96, null, null, 2, null];
Check((bool)Call(encoder, "TryEncodeAnimatedWebp", web)! && File.ReadAllBytes(webp).AsSpan().IndexOf("ANIM"u8) >= 0, "animated WebP " + web[8] + " " + web[7]);
if (args.Length > 2)
{
    foreach (var size in new[] { 96, 512 })
    {
        var mp4 = Path.Combine(output, $"预览 sample-{size}.mp4");
        object?[] video = [args[2], frames, durations, mp4, size, null, 24, null, null, null];
        Check((bool)Call(encoder, "TryEncodeMp4", video)! && video[7] == null && new FileInfo(mp4).Length > 0, $"MP4 {size}px {video[9]} {video[8]} {video[7]}");
    }
}

var decoder = asm.GetType("Brio.Services.CatalogMedia", true)!;
static int FrameCount(object result, bool motion)
{
    var frames = ((System.Collections.IEnumerable)result).Cast<object>().ToList();
    int last = 0;
    var hashes = new HashSet<string>();
    foreach (var frame in frames)
    {
        int end = (int)frame.GetType().GetProperty("EndMs")!.GetValue(frame)!;
        if (end <= last) throw new InvalidDataException("nonmonotonic timestamps");
        last = end;
        var pixels = (byte[])frame.GetType().GetProperty("Pixels")!.GetValue(frame)!;
        hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels)));
    }
    if (frames.Count is < 1 or > 48 || (motion && hashes.Count < 2)) throw new InvalidDataException("invalid or static animation");
    return frames.Count;
}
int WebpCount(string path, bool motion) => FrameCount(decoder.GetMethod("Webp")!.Invoke(null,
    [File.ReadAllBytes(path), CancellationToken.None])!, motion);
int VideoCount(string path)
{
    var task = (Task)decoder.GetMethod("Mp4")!.Invoke(null, [File.ReadAllBytes(path), args[2], CancellationToken.None])!;
    task.GetAwaiter().GetResult();
    return FrameCount(task.GetType().GetProperty("Result")!.GetValue(task)!, true);
}
Check(WebpCount(webp, true) > 1, "animated WebP contains changing frames");
if (args.Length > 2)
    Check(VideoCount(Path.Combine(output, "预览 sample-512.mp4")) > 1, "FFmpeg MP4 preview contains changing frames");
if (args.Length > 3)
{
    foreach (var file in Directory.GetFiles(args[3], "*.webp"))
        Console.WriteLine($"WebP {Path.GetFileName(file)}: {WebpCount(file, File.ReadAllBytes(file).AsSpan().IndexOf("ANMF"u8) >= 0)} frames");
    foreach (var file in Directory.GetFiles(args[3], "*.mp4"))
        Console.WriteLine($"MP4 {Path.GetFileName(file)}: {VideoCount(file)} frames");
}
