using Brio.Resources.Extra;
using Brio.Resources.Sheets;
using Lumina;
using Lumina.Data;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;

if(args.Length != 2) throw new ArgumentException("Expected game/sqpack and Brio/Resources/Embedded/Data");
using var game = new GameData(args[0], new LuminaOptions { DefaultExcelLanguage = Language.ChineseSimplified });
var actions = game.GetExcelSheet<Lumina.Excel.Sheets.Action>()!;
var timelines = game.GetExcelSheet<BrioActionTimeline>()!;
var dual = File.ReadAllLines(Path.Combine(args[1], "avfx_dual_bound.txt")).ToHashSet(StringComparer.OrdinalIgnoreCase);
using var stream = new GZipStream(File.OpenRead(Path.Combine(args[1], "WorldObjectPaths.json.gz")), CompressionMode.Decompress);
using var catalog = JsonDocument.Parse(stream);
var paths = catalog.RootElement.GetProperty("AvfxPaths").EnumerateArray().Select(p => p.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
var cache = new Dictionary<ushort, SkillTimeline>();
ushort Resolve(uint id) => id is > 0 and <= ushort.MaxValue && timelines.TryGetRow(id, out var t)
    && !string.IsNullOrWhiteSpace(t.Key.ToString()) ? (ushort)id : (ushort)0;
SkillTimeline Read(ushort id)
{
    if(cache.TryGetValue(id, out var t)) return t;
    var key = timelines.GetRow(id).Key.ToString();
    return cache[id] = SkillTimeline.Read(game.GetFile($"chara/action/{key}.tmb")?.Data);
}
bool Available(string path) => paths.Contains(path) && game.FileExists(path);
SkillPerformance Plan(uint id, SkillOptions options) =>
    SkillPerformance.FromAction(actions.GetRow(id), options, Resolve, Read, Available, dual.Contains);
void Check(bool result, string label)
{
    if(!result) throw new InvalidDataException(label);
    Console.WriteLine($"PASS {label}");
}

var all = new SkillOptions(true, true, true, true, false);
var water = Plan(11385, all);
foreach(var cue in water.Cues) Console.WriteLine($"{cue.TimeMs} {cue.Stage} {cue.Path ?? cue.Animation.ToString()}");
Check(water.MainMs == 2000 && water.HitMs == 2700 && water.Cues.Any(c => c.Stage == SkillStage.Cast && c.Animation == 6559)
    && water.Cues.Any(c => c.Stage == SkillStage.Hit && c.Animation == 1875), "Water Cannon cast, main and target reaction");
Check(water.Cues.Any(c => c.Dual && c.TimeMs == 2500 && c.Path == "vfx/aoz/mgc_rod003/eff/mgc_rod003c0c.avfx")
    && water.Cues.Any(c => c.Stage == SkillStage.Hit && c.TimeMs == 2700 && c.Path?.EndsWith("mgc_rod003t0c.avfx") == true),
    "Water Cannon dual binding and target-track effect");
Check(Plan(141, all).Cues.Any(c => c.ToCaster && c.Path == "vfx/common/eff/cmat_firct0c.avfx"), "Fire cast VFX from ActionCastVFX");
Check(Plan(119, all).Cues.Any(c => c.Dual && c.TimeMs == 1567), "Stone timed dual effect");
Check(Plan(97, all).MainMs == 0, "instant skill with a start row has no artificial cast");
var mount = Plan(2434, all);
Check(mount.Cues.Any(c => c.Animation == 1752 && c.Stage == SkillStage.Main)
    && mount.Cues.Any(c => c.Animation == 2216 && c.Stage == SkillStage.Hit), "Magitek Cannon main and hit on different actors");
var missing = SkillPerformance.Build(1, "missing", all, 0, null, 0, 100, 0, _ => SkillTimeline.Empty, _ => false, _ => false);
Check(missing.MissingMainFile && missing.Cues is [{ Animation: 100, Path: null }], "missing TMB falls back to known animation only");
Check(Plan(11385, all with { Cast = false }).Cues.All(c => c.Stage != SkillStage.Cast), "disable cast");
Check(Plan(11385, all with { Effects = false }).Cues.All(c => c.Path == null), "disable linked effects");
Check(Plan(11385, all with { Hit = false }).Cues.All(c => c.Stage != SkillStage.Hit), "disable hit and target track");
Check(Plan(11385, all with { HitDelayMs = 333 }).Cues.Where(c => c.Stage == SkillStage.Hit).Min(c => c.TimeMs) == 2333, "manual hit offset");
Check(SkillPerformance.Facing(Vector3.Zero, Vector3.UnitY) == null &&
    Vector3.Distance(Vector3.Transform(Vector3.UnitZ, SkillPerformance.Facing(Vector3.Zero, Vector3.UnitX)!.Value), Vector3.UnitX) < 0.001f,
    "horizontal facing and coincident actors");
var clock = new SkillClock();
var fired = new List<SkillCue>();
clock.Start(100);
for(int i = 0; i < water.LengthMs; i += 16) clock.Advance(water, i + 100, fired.Add);
Check(fired.SequenceEqual(water.Cues) && clock.Advance(water, water.LengthMs + 100, fired.Add) == SkillClock.State.Finished, "ordered single-shot cues");
var loop = Plan(11385, all with { Loop = true });
clock.Start(0);
fired.Clear();
Check(clock.Advance(loop, 99999, fired.Add) == SkillClock.State.Rest && fired.Count == 0, "no catch-up storm");
clock.Advance(loop, 100498, fired.Add);
Check(fired.Count == 0, "loop pause");
clock.Advance(loop, 100499, fired.Add);
Check(fired.SequenceEqual(loop.Cues.Where(c => c.TimeMs == 0)), "loop restarts once");
clock.Start(101000);
fired.Clear();
clock.Advance(missing, 101010, fired.Add);
Check(fired.SequenceEqual(missing.Cues), "replacing a running performance abandons old cues");
try { SkillTimeline.Read("TMLB"u8.ToArray()); throw new Exception("bad TMB accepted"); }
catch(InvalidDataException) { Check(true, "reject truncated timeline"); }

int plans = 0, fx = 0, pairs = 0, reactions = 0;
var mains = new HashSet<ushort>();
foreach(var action in actions)
{
    var id = Resolve(action.AnimationEnd.RowId);
    if(id == 0) continue;
    mains.Add(id);
    var p = Plan(action.RowId, all);
    if(!p.Cues.Any(c => c.Animation == id) || p.Cues.Any(c => c.TimeMs < 0 || c.TimeMs >= p.LengthMs))
        throw new InvalidDataException($"Invalid cues for #{action.RowId}");
    plans++;
    if(p.Cues.Any(c => c.Path != null)) fx++;
    if(p.Cues.Any(c => c.Dual)) pairs++;
    if(p.Cues.Any(c => c.Stage == SkillStage.Hit && c.Animation != 0)) reactions++;
}
Check(plans > 0 && pairs > 0, $"CN actions: {plans} planned, {fx} with VFX, {pairs} dual, {reactions} with hit animation");
var files = mains.Select(Read).Where(t => t != SkillTimeline.Empty).ToList();
Console.WriteLine($"Main timelines: {files.Count} available, {mains.Count - files.Count} missing, {files.Count(t => t.Effects.Count > 0)} with VFX, {files.Count(t => t.Effects.Any(e => dual.Contains(e.Path)))} dual");
