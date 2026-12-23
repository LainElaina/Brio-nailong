using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Brio.Resources.Extra;

// Read only the reachable TMLB actor -> track -> event graph. Offsets in these
// records are relative to the payload (+8), not the start of the file.
// Field names follow VFXEditor/Formats/TmbFormat (C012, TMAC, TMTR, TMDH).
internal sealed record SkillTimeline(int LengthMs, int? ImpactMs, List<SkillEffect> Effects)
{
    public static readonly SkillTimeline Empty = new(0, null, []);
    private static int Ms(int frame) => (frame * 1000 + 15) / 30;

    public static SkillTimeline Read(byte[]? bytes)
    {
        if(bytes == null) return Empty;
        int Int(int p) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(p));
        short Short(int p) => BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(p));
        bool Tag(int p, ReadOnlySpan<byte> tag) => bytes.AsSpan(p, 4).SequenceEqual(tag);
        if(bytes.Length < 12 || !Tag(0, "TMLB"u8) || Int(4) != bytes.Length || Int(8) is < 1 or > 16384)
            throw new InvalidDataException("TMLB header");

        int list = -1, length = 0, pos = 12;
        Dictionary<short, int> records = [];
        for(int i = 0; i < Int(8); i++)
        {
            if(pos > bytes.Length - 8) throw new InvalidDataException("TMLB record header");
            int size = Int(pos + 4);
            if(size < 8 || size > bytes.Length - pos) throw new InvalidDataException("TMLB record length");
            if(Tag(pos, "TMDH"u8) && size >= 16) length = Short(pos + 12);
            else if(Tag(pos, "TMAL"u8) && size >= 16) list = pos;
            else if(size >= 12 && (Tag(pos, "TMAC"u8) || Tag(pos, "TMTR"u8) || Tag(pos, "C012"u8) || Tag(pos, "C011"u8)))
                records[Short(pos + 8)] = pos;
            pos += size;
        }

        int Offset(int record, int field)
        {
            long absolute = record + 8L + Int(record + field);
            if(absolute < pos || absolute >= bytes.Length) throw new InvalidDataException("TMLB offset");
            return (int)absolute;
        }
        IEnumerable<int> Children(int record, int field)
        {
            if(Int(record + 4) < field + 8) throw new InvalidDataException("TMLB references");
            int count = Int(record + field + 4);
            if(count == 0) yield break;
            int start = Offset(record, field);
            if(count < 0 || count > (bytes.Length - start) / 2 || count > 16384)
                throw new InvalidDataException("TMLB reference count");
            for(int i = 0; i < count; ++i)
                if(records.TryGetValue(Short(start + 2 * i), out int child)) yield return child;
        }

        int? targetFrame = null, textFrame = null;
        List<SkillEffect> effects = [];
        HashSet<int> visited = [];
        if(list < 0) return Empty;
        foreach(int actor in Children(list, 8))
        {
            if(!Tag(actor, "TMAC"u8) || !visited.Add(actor)) continue;
            var role = Short(actor + 10);
            if(role is not (1 or 2)) continue;
            foreach(int track in Children(actor, 20))
            {
                if(!Tag(track, "TMTR"u8) || !visited.Add(track)) continue;
                foreach(int entry in Children(track, 12))
                {
                    if(!visited.Add(entry)) continue;
                    int frame = Short(entry + 10) + Short(track + 10);
                    if(frame is < 0 or > 1800) continue;
                    if(Tag(entry, "C011"u8)) textFrame = Math.Min(textFrame ?? frame, frame);
                    if(!Tag(entry, "C012"u8) || Int(entry + 4) < 32 || Int(entry + 20) == 0) continue;
                    int start = Offset(entry, 20);
                    int end = Array.IndexOf(bytes, (byte)0, start, Math.Min(512, bytes.Length - start));
                    if(end <= start) continue;
                    string path = Encoding.UTF8.GetString(bytes, start, end - start).Replace('\\', '/').ToLowerInvariant();
                    if(!path.EndsWith(".avfx", StringComparison.Ordinal) || path.Contains("..")) continue;
                    if(role == 2) targetFrame = Math.Min(targetFrame ?? frame, frame);
                    effects.Add(new(Ms(frame), path, role == 2, bytes[entry + 24], bytes[entry + 28]));
                }
            }
        }
        int? hit = targetFrame ?? textFrame;
        return new(Ms(Math.Clamp(length, 0, 1800)), hit.HasValue ? Ms(hit.Value) : null, effects);
    }
}

internal readonly record struct SkillEffect(int TimeMs, string Path, bool TargetTrack, byte Origin, byte Goal);
