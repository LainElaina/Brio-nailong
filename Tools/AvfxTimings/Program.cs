using Lumina;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

if (args.Length != 2) throw new ArgumentException("Usage: AvfxTimings <sqpack> <Brio/Resources/Embedded/Data>");
using var gd = new GameData(args[0]);
var existing = File.ReadLines(Path.Combine(args[1], "avfx_durations.csv"))
    .Skip(1).Select(row => row.Split(',')).Where(row => int.TryParse(row[1], out int ms) && ms > 0)
    .Select(row => row[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
using var input = new GZipStream(File.OpenRead(Path.Combine(args[1], "WorldObjectPaths.json.gz")), CompressionMode.Decompress);
using var catalog = JsonDocument.Parse(input);
using var output = new StringWriter { NewLine = "\n" };
output.WriteLine("path,durationMs,source,size");
var stats = new Dictionary<string, int>();
var dualBound = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
foreach (var row in catalog.RootElement.GetProperty("AvfxPaths").EnumerateArray())
{
    var path = row.GetString()!;
    var data = gd.GetFile(path)?.Data;
    if (data == null) { Count("missing"); continue; }
    // A recorded duration says nothing about the binder. Scan these files too.
    if (HasDualBinding(data)) dualBound.Add(path);
    if (existing.Contains(path)) { Count("original"); continue; }
    int frames;
    try { frames = TimelineEnd(data); }
    catch (InvalidDataException) { Count("unsupported"); continue; }
    if (frames <= 0) { Count("open/loop/unknown"); continue; }
    output.WriteLine($"{path},{(frames * 1000 + 30) / 60},CN-Timeline={frames},{data.Length}");
    Count("finite");
}
foreach (var pair in stats) Console.WriteLine($"{pair.Key}: {pair.Value}");
if (stats.GetValueOrDefault("finite") == 0) throw new InvalidDataException("No usable timelines.");
if (dualBound.Count == 0) throw new InvalidDataException("No dual-bound effects.");
Console.WriteLine($"dual-bound candidates: {dualBound.Count}");
File.WriteAllText(Path.Combine(args[1], "avfx_dual_bound.txt"), string.Join('\n', dualBound) + "\n");
File.WriteAllText(Path.Combine(args[1], "avfx_timeline.csv"), output.ToString());
void Count(string key) => stats[key] = stats.GetValueOrDefault(key) + 1;

// VFXEditor BinderType: Linear, Spline, LinearAdjust. The two endpoints must
// belong to one binder. Presence alone does not imply an active timeline.
static bool HasDualBinding(ReadOnlySpan<byte> file)
{
    var root = Pop(ref file, out var magic);
    if (magic != "AVFX" || !file.IsEmpty) throw new InvalidDataException();
    while (!root.IsEmpty)
    {
        var binder = Pop(ref root, out var key);
        if (key != "Bind") continue;
        int kind = -1, start = -1, goal = -1;
        while (!binder.IsEmpty)
        {
            var field = Pop(ref binder, out var tag);
            if (tag == "BnVr" && field.Length == 4) kind = BinaryPrimitives.ReadInt32LittleEndian(field);
            // Three-letter AVFX tags have a leading zero after byte reversal.
            if (tag == "PrpS") start = Number(field, "\0BPT", -1);
            if (tag == "PrpG") goal = Number(field, "\0BPT", -1);
        }
        if (kind is 1 or 2 or 4 && start == 0 && goal == 1) return true;
    }
    return false;
}

// The normal scheduler starts timelines at StTm. Only accept bounded, enabled
// items with an explicit end. EdTm excludes the tail of emitted particles.
static int TimelineEnd(ReadOnlySpan<byte> file)
{
    var root = Pop(ref file, out var magic);
    if (magic != "AVFX" || !file.IsEmpty) throw new InvalidDataException();
    var schedule = new List<(int Start, int Timeline)>();
    var timelines = new List<int>();
    bool main = true;
    while (!root.IsEmpty)
    {
        var part = Pop(ref root, out var key);
        if (key == "Schd" && main)
        {
            main = false;
            while (!part.IsEmpty)
            {
                var item = Pop(ref part, out var tag);
                if (tag != "Item" || Number(item, "bEna") == 0) continue;
                schedule.Add((Number(item, "StTm"), Number(item, "TlNo")));
            }
        }
        else if (key == "TmLn")
        {
            var last = 0;
            if (Number(part, "LpEd") > 0) { timelines.Add(0); continue; }
            while (!part.IsEmpty)
            {
                var item = Pop(ref part, out var tag);
                if (tag != "Item" || Number(item, "bEna") == 0) continue;
                var start = Number(item, "StTm");
                var end = Number(item, "EdTm");
                if (start < 0 || end <= start || end > 36000) { last = 0; break; }
                last = Math.Max(last, end);
            }
            timelines.Add(last);
        }
    }
    int result = 0;
    foreach (var (start, index) in schedule)
    {
        if ((uint)index >= timelines.Count || start is < 0 or > 36000 || timelines[index] == 0) return 0;
        result = Math.Max(result, start + timelines[index]);
    }
    return result;
}

static int Number(ReadOnlySpan<byte> fields, string key, int? missing = null)
{
    while (!fields.IsEmpty)
    {
        var value = Pop(ref fields, out var tag);
        if (tag == key && value.Length == 4) return BinaryPrimitives.ReadInt32LittleEndian(value);
    }
    return missing ?? throw new InvalidDataException();
}

static ReadOnlySpan<byte> Pop(ref ReadOnlySpan<byte> data, out string key)
{
    if (data.Length < 8) throw new InvalidDataException();
    key = new string([(char)data[3], (char)data[2], (char)data[1], (char)data[0]]);
    var size = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
    if (size < 0 || size > data.Length - 8) throw new InvalidDataException();
    var padded = (size + 3) & ~3;
    if (padded > data.Length - 8) throw new InvalidDataException();
    var payload = data.Slice(8, size);
    data = data[(8 + padded)..];
    return payload;
}
